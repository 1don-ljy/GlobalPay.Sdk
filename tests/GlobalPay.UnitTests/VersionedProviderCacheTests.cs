using GlobalPay.Http;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class VersionedProviderCacheTests
{
    private static readonly PaymentProviderKey Channel = new("test");
    private static PaymentBinding Binding(string tenant = "a", bool sandbox = true) =>
        new(new PaymentAddress(tenant, sandbox, new PaymentProviderKey("shop")), "registration", Channel, "merchant");

    private static PaymentProviderDescriptor Descriptor(PaymentBinding b) => new()
    {
        ProviderKey = b.ProviderKey, ChannelKey = b.ChannelKey, UseSandbox = b.Address.UseSandbox, DisplayName = "test"
    };

    private sealed class Config(PaymentBinding binding, long revision) : PaymentConfiguration(binding, revision);

    private sealed class Provider(PaymentBinding binding, long revision) : IPaymentProvider, IPaymentMerchantIdentity
    {
        public long Revision => revision;
        public string MerchantId => binding.MerchantId;
        public string? AccountId => binding.AccountId;
        public PaymentProviderKey ProviderKey => binding.ProviderKey;
        public PaymentProviderDescriptor Descriptor => VersionedProviderCacheTests.Descriptor(binding);
        public Task<PaymentResult> CreatePaymentAsync(CreatePaymentRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<PaymentResult> QueryPaymentAsync(QueryPaymentRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class Store : IPaymentConfigurationStore, IPaymentProviderFactory
    {
        internal int Reads, Loads, Creates;
        internal long Revision = 1;
        internal MerchantState State = MerchantState.Active;
        internal Func<PaymentBinding, long, Task<PaymentConfiguration?>>? Load;
        internal bool Throw;
        internal Task<PaymentRegistration?>? PendingRead;
        public PaymentProviderKey ChannelKey => Channel;

        public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Reads);
            if (PendingRead != null) return PendingRead;
            if (Throw) throw new Exception("sensitive store detail");
            var binding = Binding(address.TenantId, address.UseSandbox);
            return Task.FromResult<PaymentRegistration?>(new PaymentRegistration(binding, Revision, State, Descriptor(binding)));
        }

        public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Loads);
            return Load?.Invoke(binding, expectedRevision) ??
                Task.FromResult<PaymentConfiguration?>(new Config(binding, expectedRevision));
        }

        public IPaymentProvider Create(PaymentConfiguration configuration, IPaymentHttpTransport transport)
        {
            Interlocked.Increment(ref Creates);
            return new Provider(configuration.Binding, configuration.Revision);
        }

        internal VersionedProviderCache Cache(PaymentResolverOptions? options = null) => new(this,
            new DefaultPaymentHttpTransport(), new Dictionary<PaymentProviderKey, IPaymentProviderFactory>
            {
                [Channel] = this
            }, options ?? new PaymentResolverOptions());
    }

    [Fact]
    public async Task MetadataHasItsOwnBoundedQueueAndCancellationNeverCancelsOtherReaders()
    {
        var pending = new TaskCompletionSource<PaymentRegistration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var trace = new System.Collections.Concurrent.ConcurrentQueue<PaymentStoreReadTrace>();
        var store = new Store { PendingRead = pending.Task };
        var cache = store.Cache(new PaymentResolverOptions
        {
            MaxConcurrentMetadataReads = 2, MaxConcurrentLoads = 1,
            OnStoreReadCompleted = row => { trace.Enqueue(row); throw new Exception("probe"); }
        });
        var binding = Binding();
        var queries = Enumerable.Range(0, 16).Select(_ => cache.GetAsync(binding, true, default)).ToArray();
        Assert.Equal(2, store.Reads);
        using var cancel = new CancellationTokenSource();
        var extra = cache.ReadAsync(binding.Address, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extra);
        Assert.Equal(2, store.Reads);
        pending.SetResult(new PaymentRegistration(binding, 1, MerchantState.Active, Descriptor(binding)));
        await Task.WhenAll(queries);
        Assert.Equal(16, store.Reads);
        Assert.Equal(1, store.Loads);
        Assert.Single(trace, t => t.Kind == PaymentStoreReadKind.Configuration);
        Assert.Single(trace, t => t.ErrorCode == "CANCELLED" && !t.Started);
        Assert.Equal(16, trace.Count(t => t.Kind == PaymentStoreReadKind.Metadata && t.Started));
        Assert.All(trace, t => Assert.InRange(t.QueueTime, TimeSpan.Zero, t.Elapsed));
    }

    [Fact]
    public async Task AStoreIgnoringCancellationCannotExhaustConnectionsAfterTimeout()
    {
        var pending = new TaskCompletionSource<PaymentRegistration?>();
        var store = new Store { PendingRead = pending.Task };
        var trace = new System.Collections.Concurrent.ConcurrentQueue<PaymentStoreReadTrace>();
        var cache = store.Cache(new PaymentResolverOptions
        {
            MaxConcurrentMetadataReads = 1, LoadTimeout = TimeSpan.FromMilliseconds(150),
            OnStoreReadCompleted = trace.Enqueue
        });
        for (int i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<GlobalPayException>(() => cache.ReadAsync(Binding().Address, default));
            Assert.Equal("MERCHANT_STORE_UNAVAILABLE", error.ProviderErrorCode);
        }
        Assert.Equal(1, store.Reads);
        Assert.Equal(new[] { true, false }, trace.Select(t => t.Started));
        Assert.All(trace, t => Assert.Equal("TIMEOUT", t.ErrorCode));
        store.PendingRead = null;
        pending.SetResult(null);
        await cache.GetAsync(Binding(), true, default);
        Assert.Equal(2, store.Reads);
    }

    [Fact]
    public async Task ConcurrentColdReadersShareOneLoadAndCancellationIsLocal()
    {
        var pending = new TaskCompletionSource<PaymentConfiguration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { Load = (b, v) => b.Address.TenantId == "a" ? pending.Task :
            Task.FromResult<PaymentConfiguration?>(new Config(b, v)) };
        var cache = store.Cache();
        using var cts = new CancellationTokenSource();
        var first = cache.GetAsync(Binding(), true, cts.Token);
        var group = Enumerable.Range(0, 99).Select(_ => cache.GetAsync(Binding(), true, default)).ToArray();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(1, store.Loads);
        var other = await cache.GetAsync(Binding("b"), true, default);
        pending.SetResult(new Config(Binding(), 1));
        var providers = await Task.WhenAll(group);
        Assert.All(providers, p => Assert.Same(providers[0], p));
        Assert.NotSame(other, providers[0]);
        Assert.Equal(101, store.Reads);
        Assert.Equal(2, store.Creates);
    }

    [Fact]
    public async Task DelayedOldRevisionCannotPublishAfterInvalidationOrReorderedEvents()
    {
        var pending = new TaskCompletionSource<PaymentConfiguration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { Revision = 7, Load = (_, _) => pending.Task };
        var cache = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(1) });
        var binding = Binding();
        var slow = cache.GetAsync(binding, true, default);
        store.Revision = 8;
        store.Load = null;
        cache.Invalidate(binding.Address, 8);
        var latest = await cache.GetAsync(binding, true, default);
        cache.Invalidate(binding.Address, 7);
        cache.Invalidate(binding.Address, 8);
        pending.SetResult(new Config(binding, 7));
        Assert.Same(latest, await slow);
        Assert.Same(latest, await cache.GetAsync(binding, true, default));
        Assert.Equal(8, Assert.IsType<Provider>(latest).Revision);
        Assert.Equal(2, store.Reads);
    }

    [Fact]
    public async Task StrictReaderChecksStateAndIdentityWithoutFallingBackToWarmProvider()
    {
        var store = new Store();
        var cache = store.Cache();
        var b = Binding();
        var first = await cache.GetAsync(b, true, default);
        var other = new PaymentBinding(b.Address, b.RegistrationId, b.ChannelKey, "other");
        Assert.Equal("MERCHANT_BINDING_MISMATCH", (await Assert.ThrowsAsync<GlobalPayException>(
            () => cache.GetAsync(other, true, default))).ProviderErrorCode);
        store.Throw = true;
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, true, default));
        Assert.Equal("MERCHANT_STORE_UNAVAILABLE", error.ProviderErrorCode);
        Assert.DoesNotContain("sensitive", error.ToString());
        store.Throw = false;
        store.State = MerchantState.Draining;
        store.Revision++;
        await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, true, default));
        Assert.NotSame(first, await cache.GetAsync(b, false, default));
        store.State = MerchantState.Revoked;
        store.Revision++;
        await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, false, default));
        Assert.Equal(2, store.Loads);
    }

    [Fact]
    public async Task BoundedCacheEvictsAndRecoversAfterFailuresAndVersionRaces()
    {
        var store = new Store { Load = (_, _) => throw new Exception("secret") };
        var cache = store.Cache(new PaymentResolverOptions { MaxEntries = 1 });
        var b = Binding();
        await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, true, default));
        store.Load = (_, _) =>
        {
            store.Revision++;
            store.Load = null;
            return Task.FromResult<PaymentConfiguration?>(null);
        };
        var p = await cache.GetAsync(b, true, default);
        Assert.Equal(2, Assert.IsType<Provider>(p).Revision);
        await cache.GetAsync(Binding(sandbox: false), true, default);
        Assert.NotSame(p, await cache.GetAsync(b, true, default));
        Assert.Equal(3, store.Creates);
    }

    [Fact]
    public async Task ExpiredMetadataAndTimedOutMaterialAreNeverServed()
    {
        var stalled = new TaskCompletionSource<PaymentConfiguration?>();
        var store = new Store { Load = (_, _) => stalled.Task };
        var cache = store.Cache(new PaymentResolverOptions
        {
            MetadataLifetime = TimeSpan.FromMilliseconds(20), LoadTimeout = TimeSpan.FromMilliseconds(150)
        });
        var b = Binding();
        var failure = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, true, default));
        Assert.Equal("MERCHANT_STORE_UNAVAILABLE", failure.ProviderErrorCode);
        store.Load = null;
        await cache.GetAsync(b, true, default);
        store.State = MerchantState.Revoked;
        store.Revision++;
        await Task.Delay(60);
        await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, false, default));
        stalled.SetResult(new Config(b, 1));
        Assert.Equal(1, store.Creates);
    }
}
