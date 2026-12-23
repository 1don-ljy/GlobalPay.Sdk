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
        public PaymentBinding Original => binding;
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

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task LiveSlotRejectsLaggingMetadataAfterInvalidation(int minutes)
    {
        var store = new Store { Revision = 11 };
        var cache = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(minutes) });
        var b = Binding();
        await cache.GetAsync(b, true, default);
        cache.Invalidate(b.Address, 12);
        cache.Invalidate(b.Address, 11);
        var lag = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, false, default));
        Assert.Equal("MERCHANT_STORE_UNAVAILABLE", lag.ProviderErrorCode);
        store.Revision = 12;
        store.State = MerchantState.Revoked;
        var revoked = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, false, default));
        Assert.Equal("MERCHANT_DISABLED", revoked.ProviderErrorCode);
        Assert.Equal(1, store.Loads);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(5, false)]
    [InlineData(0, true)]
    [InlineData(5, true)]
    public async Task ColdAndEvictedEntriesRequireAnAuthoritativeRead(int minutes, bool evict)
    {
        var store = new Store { Revision = 11 };
        var cache = store.Cache(new PaymentResolverOptions
        {
            MaxEntries = 1, MetadataLifetime = TimeSpan.FromMinutes(minutes)
        });
        var b = Binding();
        if (evict)
        {
            await cache.GetAsync(b, true, default);
            await cache.GetAsync(Binding("other"), true, default);
        }
        int loads = store.Loads;
        cache.Invalidate(b.Address, 12);
        store.Throw = true;
        var unavailable = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, false, default));
        Assert.Equal("MERCHANT_STORE_UNAVAILABLE", unavailable.ProviderErrorCode);
        store.Throw = false;
        store.Revision = 12;
        store.State = MerchantState.Revoked;
        var revoked = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(b, false, default));
        Assert.Equal("MERCHANT_DISABLED", revoked.ProviderErrorCode);
        Assert.Equal(loads, store.Loads);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    [InlineData(true, 5)]
    public async Task NotifiedMinimumSurvivesColdAdmissionAndProviderEviction(bool warm, int minutes)
    {
        var store = new Store { Revision = 11 };
        var cache = store.Cache(new PaymentResolverOptions
        {
            MaxEntries = 1, MetadataLifetime = TimeSpan.FromMinutes(minutes)
        });
        var original = Binding();
        if (warm) await cache.GetAsync(original, true, default);
        cache.Invalidate(original.Address, 12);
        cache.Invalidate(original.Address, 10);
        // A different tenant with the same key remains usable and forces eviction of the original slot.
        await cache.GetAsync(Binding("other"), true, default);
        int loads = store.Loads;
        var stale = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(original, false, default));
        Assert.Equal("MERCHANT_STORE_UNAVAILABLE", stale.ProviderErrorCode);
        store.Revision = 12;
        store.State = MerchantState.Revoked;
        var blocked = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(original, false, default));
        Assert.Equal("MERCHANT_DISABLED", blocked.ProviderErrorCode);
        Assert.Equal(loads, store.Loads);
    }

    [Fact]
    public void NotificationHistoryIsBoundedAndIndependentOfCatalogScans()
    {
        var cache = new Store().Cache(new PaymentResolverOptions { MaxEntries = 2 });
        var target = Binding();
        for (int i = 0; i < 100; i++) cache.Invalidate(Binding("cold-" + i).Address, 8);
        cache.Invalidate(target.Address, 12);
        cache.Invalidate(target.Address, 9);
        for (int i = 0; i < 100; i++)
        {
            var other = Binding("listed-" + i);
            cache.ObserveDirectory(new PaymentRegistration(other, 1, MerchantState.Active, Descriptor(other)));
        }
        Assert.Equal(2, cache.NotificationCount);
        var stale = new PaymentRegistration(target, 11, MerchantState.Active, Descriptor(target));
        Assert.Equal("MERCHANT_STORE_UNAVAILABLE",
            Assert.Throws<GlobalPayException>(() => cache.ObserveDirectory(stale)).ProviderErrorCode);
        cache.ObserveDirectory(new PaymentRegistration(target, 12, MerchantState.Revoked, Descriptor(target)));
    }

    [Fact]
    public async Task MissedNotificationOnlyAffectsTheNodeUsingPositiveMetadataLifetime()
    {
        var store = new Store { Revision = 11 };
        var strict = store.Cache();
        var cached = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(5) });
        var b = Binding();
        await strict.GetAsync(b, true, default);
        var original = await cached.GetAsync(b, true, default);
        store.Revision = 12;
        store.State = MerchantState.Revoked;
        Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(
            () => strict.GetAsync(b, true, default))).ProviderErrorCode);
        Assert.Same(original, await cached.GetAsync(b, true, default));
        Assert.Equal(3, store.Reads);
        cached.Invalidate(b.Address, 12);
        Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(
            () => cached.GetAsync(b, true, default))).ProviderErrorCode);
        Assert.Equal(4, store.Reads);
        Assert.Equal(2, store.Loads);
    }

    [Fact]
    public async Task FullCacheDoesNotEvictALoadWhoseLastWaiterCancelled()
    {
        var pending = new TaskCompletionSource<PaymentConfiguration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { Load = (_, _) => pending.Task };
        var cache = store.Cache(new PaymentResolverOptions { MaxEntries = 1, MetadataLifetime = TimeSpan.FromMinutes(5) });
        var first = Binding();
        using var cancel = new CancellationTokenSource();
        var abandoned = cache.GetAsync(first, true, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        var full = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(Binding("b"), true, default));
        Assert.Equal("MERCHANT_STORE_UNAVAILABLE", full.ProviderErrorCode);

        var follower = cache.GetAsync(first, true, default);
        pending.SetResult(new Config(first, 1));
        var same = await follower;
        Assert.Same(same, await cache.GetAsync(first, true, default));
        Assert.Equal(1, store.Loads);
        store.Load = null;
        Assert.NotSame(same, await cache.GetAsync(Binding("b"), true, default));
        Assert.Equal(2, store.Loads);
    }

    [Fact]
    public async Task TwoLiveAddressesCanShareCapacityEvenIfTheirHashesSelectTheSameStripe()
    {
        // This is also a regression for capacity being incorrectly divided among stripes.
        var pair = Enumerable.Range(0, 65).Select(i => Binding("t" + i))
            .GroupBy(b => b.Address.GetHashCode() & 63).First(g => g.Count() > 1).Take(2).ToArray();
        var pending = new TaskCompletionSource<PaymentConfiguration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store
        {
            Load = (b, v) => b == pair[0] ? pending.Task : Task.FromResult<PaymentConfiguration?>(new Config(b, v))
        };
        var cache = store.Cache(new PaymentResolverOptions { MaxEntries = 2, MetadataLifetime = TimeSpan.FromMinutes(1) });
        var first = cache.GetAsync(pair[0], true, default);
        var other = await cache.GetAsync(pair[1], true, default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Same(other, await cache.GetAsync(pair[1], true, default));
        // The first merchant is still loading and cannot be evicted when a third arrives.
        await cache.GetAsync(Binding("third"), true, default);
        pending.SetResult(new Config(pair[0], 1));
        Assert.Same(await first, await cache.GetAsync(pair[0], true, default));
        Assert.Equal(3, store.Creates);
        Assert.NotSame(other, await cache.GetAsync(pair[1], true, default));
    }

    [Fact]
    public async Task ParallelHitsAndEvictionNeverReturnAnotherMerchantOrAnInvalidatedRevision()
    {
        var store = new Store();
        var cache = store.Cache(new PaymentResolverOptions { MaxEntries = 24, MetadataLifetime = TimeSpan.FromMinutes(5) });
        var bindings = Enumerable.Range(0, 64).Select(i => Binding("tenant-" + i)).ToArray();
        async Task Round(long revision)
        {
            store.Revision = revision;
            foreach (var b in bindings) cache.Invalidate(b.Address, revision);
            var workers = Enumerable.Range(0, 8).Select(id => Task.Run(async () =>
            {
                for (int i = 0; i < 256; i++)
                {
                    var b = bindings[(i * 13 + id * 7) % bindings.Length];
                    var provider = Assert.IsType<Provider>(await cache.GetAsync(b, true, default));
                    Assert.Equal(b, provider.Original);
                    Assert.Equal(revision, provider.Revision);
                }
            }));
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(20));
        }
        await Round(1);
        await Round(2);
        Assert.True(store.Creates >= bindings.Length * 2);
    }

    [Fact]
    public async Task CachedPointReadsShareOneRefreshButKeepCancellationAndBindingChecksLocal()
    {
        var pending = new TaskCompletionSource<PaymentRegistration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { PendingRead = pending.Task };
        var cache = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(5) });
        var b = Binding();
        using var cancel = new CancellationTokenSource();
        var first = cache.ReadAsync(b.Address, cancel.Token);
        var others = Enumerable.Range(0, 16).Select(_ => cache.GetAsync(b, true, default)).ToArray();
        var wrong = cache.GetAsync(new PaymentBinding(b.Address, "old", Channel, b.MerchantId), true, default);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        pending.SetResult(new PaymentRegistration(b, 1, MerchantState.Active, Descriptor(b)));
        var providers = await Task.WhenAll(others);
        Assert.Equal("MERCHANT_BINDING_MISMATCH", (await Assert.ThrowsAsync<GlobalPayException>(() => wrong)).ProviderErrorCode);
        Assert.All(providers, provider => Assert.Same(providers[0], provider));
        Assert.Same(providers[0], await cache.GetAsync(b, true, default));
        Assert.Equal((1, 1, 1), (store.Reads, store.Loads, store.Creates));
    }

    [Fact]
    public async Task ConcurrentRefreshAfterExpiryReusesProviderAtSameRevision()
    {
        var store = new Store();
        var cache = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMilliseconds(200) });
        var b = Binding();
        var original = await cache.GetAsync(b, true, default);
        await Task.Delay(260);
        var pending = new TaskCompletionSource<PaymentRegistration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.PendingRead = pending.Task;
        var group = Enumerable.Range(0, 16).Select(_ => cache.GetAsync(b, true, default)).ToArray();
        pending.SetResult(new PaymentRegistration(b, 1, MerchantState.Active, Descriptor(b)));
        Assert.All(await Task.WhenAll(group), provider => Assert.Same(original, provider));
        Assert.Equal((2, 1, 1), (store.Reads, store.Loads, store.Creates));
    }

    [Fact]
    public async Task LateCallerDoesNotUseAnInFlightReadOlderThanTheConfiguredLifetime()
    {
        var pending = new TaskCompletionSource<PaymentRegistration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { PendingRead = pending.Task };
        var cache = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMilliseconds(60) });
        var b = Binding();
        using var cancel = new CancellationTokenSource();
        var first = cache.ReadAsync(b.Address, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Task.Delay(100);
        store.PendingRead = null;
        store.Revision = 2;
        store.State = MerchantState.Revoked;
        var late = cache.ReadAsync(b.Address, default);
        pending.SetResult(new PaymentRegistration(b, 1, MerchantState.Active, Descriptor(b)));
        Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(() => late)).ProviderErrorCode);
        Assert.Equal(2, store.Reads);
    }

    [Fact]
    public async Task SharedReadKeepsEachCallersMerchantStatePolicy()
    {
        var pending = new TaskCompletionSource<PaymentRegistration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { PendingRead = pending.Task };
        var cache = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(5) });
        var b = Binding();
        var payment = cache.GetAsync(b, true, default);
        var query = cache.GetAsync(b, false, default);
        pending.SetResult(new PaymentRegistration(b, 1, MerchantState.Draining, Descriptor(b)));
        Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(() => payment)).ProviderErrorCode);
        Assert.IsType<Provider>(await query);
        Assert.Equal((1, 1, 1), (store.Reads, store.Loads, store.Creates));
    }

    [Fact]
    public async Task InvalidationDetachesOldMetadataReadersAndNeverReturnsTheOldRevision()
    {
        var pending = new TaskCompletionSource<PaymentRegistration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { PendingRead = pending.Task };
        var cache = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(5) });
        var b = Binding();
        var slow = cache.ReadAsync(b.Address, default);
        var waiting = cache.GetAsync(b, true, default);
        store.PendingRead = null;
        store.Revision = 2;
        cache.Invalidate(b.Address, 2);
        var current = await cache.GetAsync(b, true, default);
        pending.SetResult(new PaymentRegistration(b, 1, MerchantState.Active, Descriptor(b)));
        Assert.Equal(2, (await slow).Revision);
        Assert.Same(current, await waiting);
        Assert.Equal(2, Assert.IsType<Provider>(current).Revision);
        Assert.Equal((2, 1, 1), (store.Reads, store.Loads, store.Creates));
    }

    [Fact]
    public async Task FailedSharedMetadataReadDoesNotCacheErrorsOrMissingRegistrations()
    {
        var pending = new TaskCompletionSource<PaymentRegistration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { PendingRead = pending.Task };
        var cache = store.Cache(new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(5) });
        var b = Binding();
        var first = cache.ReadAsync(b.Address, default);
        var second = cache.GetAsync(b, true, default);
        pending.SetException(new Exception("store detail"));
        foreach (Task call in new Task[] { first, second })
            Assert.Equal("MERCHANT_STORE_UNAVAILABLE", (await Assert.ThrowsAsync<GlobalPayException>(() => call)).ProviderErrorCode);
        Assert.Equal(1, store.Reads);
        store.PendingRead = Task.FromResult<PaymentRegistration?>(null);
        await Assert.ThrowsAsync<GlobalPayException>(() => cache.ReadAsync(b.Address, default));
        store.PendingRead = null;
        await cache.GetAsync(b, true, default);
        Assert.Equal((3, 1, 1), (store.Reads, store.Loads, store.Creates));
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
    public async Task BusySamplesCannotHideTheOnlyFreeSlotOrRetireInFlightProviders()
    {
        const int capacity = 32;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store
        {
            Load = async (b, version) =>
            {
                if (b.Address.TenantId.StartsWith("pin", StringComparison.Ordinal))
                    await release.Task;
                return new Config(b, version);
            }
        };
        var cache = store.Cache(new PaymentResolverOptions
        {
            MaxEntries = capacity, MetadataLifetime = TimeSpan.FromMinutes(5), MaxConcurrentLoads = capacity
        });
        var pinned = Enumerable.Range(1, capacity - 1).Select(i => Binding("pin" + i)).ToArray();
        var pending = pinned.Select(b => cache.GetAsync(b, true, default)).ToArray();
        try
        {
            for (int i = 0; i < 100; i++)
            {
                var address = Binding("rolling" + i);
                var provider = await cache.GetAsync(address, true, default);
                Assert.Equal(address, Assert.IsType<Provider>(provider).Original);
            }
        }
        finally { release.SetResult(); }
        var completed = await Task.WhenAll(pending);
        for (int i = 0; i < pinned.Length; i++)
            Assert.Same(completed[i], await cache.GetAsync(pinned[i], true, default));
        Assert.Equal(capacity - 1 + 100, store.Creates);
    }

    [Fact]
    public void SweepCannotExpireASlotReleasedAfterTheSweepBegan()
    {
        long second = System.Diagnostics.Stopwatch.Frequency;
        var limit = TimeSpan.FromSeconds(1);
        Assert.True(VersionedProviderCache.IdleAt(2 * second, second, limit));
        Assert.False(VersionedProviderCache.IdleAt(2 * second, second + 1, limit));
        Assert.False(VersionedProviderCache.IdleAt(2 * second, 2 * second + 1, limit));
    }

    [Fact]
    public async Task FullIdleSweepRemovesAllOldMembersAndAllowsRefill()
    {
        var store = new Store();
        var traces = new List<PaymentCacheTrace>();
        var cache = store.Cache(new PaymentResolverOptions
        {
            MaxEntries = 16, MetadataLifetime = TimeSpan.FromMinutes(5), IdleLifetime = TimeSpan.FromMilliseconds(200),
            OnCacheResolved = traces.Add
        });
        var members = Enumerable.Range(0, 16).Select(i => Binding("idle" + i)).ToArray();
        foreach (var b in members) await cache.GetAsync(b, true, default);
        await Task.Delay(300);
        await cache.GetAsync(members[0], true, default);
        Assert.Equal(16, traces.Last().IdleEvictions);
        Assert.Equal(1, traces.Last().Entries);
        foreach (var b in members) await cache.GetAsync(b, true, default);
        Assert.Equal(16, traces.Last().Entries);
        Assert.Equal(32, store.Creates);
    }

    [Fact]
    public async Task DiagnosticsReportCoalescingAndSeparateSaturationFromStoreFailure()
    {
        var pending = new TaskCompletionSource<PaymentRegistration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingLoad = new TaskCompletionSource<PaymentConfiguration?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store { PendingRead = pending.Task, Load = (_, _) => pendingLoad.Task };
        var traces = new System.Collections.Concurrent.ConcurrentQueue<PaymentCacheTrace>();
        var cache = store.Cache(new PaymentResolverOptions
        {
            MaxEntries = 1, MetadataLifetime = TimeSpan.FromMinutes(5),
            OnCacheResolved = trace => { traces.Enqueue(trace); throw new Exception("collector failed"); }
        });
        var b = Binding("private");
        var first = cache.GetAsync(b, true, default);
        var second = cache.GetAsync(b, true, default);
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(Binding("other"), true, default));
        var full = Assert.Single(traces);
        Assert.True(full.CapacityRejected);
        Assert.Equal(error.ProviderErrorCode, full.ErrorCode);
        Assert.Equal(0, full.Attempts);
        Assert.Equal(1, store.Reads);

        pending.SetResult(new PaymentRegistration(b, 1, MerchantState.Active, Descriptor(b)));
        var metadata = await cache.ReadAsync(b.Address, default);
        Assert.Equal(b, metadata.Binding);
        var loading = cache.GetAsync(b, true, default);
        var joined = cache.GetAsync(b, true, default);
        pendingLoad.SetResult(new Config(b, 1));
        var results = await Task.WhenAll(first, second, loading, joined);
        Assert.All(results, x => Assert.Same(results[0], x));
        Assert.Contains(traces, t => t.MetadataJoined);
        Assert.Contains(traces, t => t.LoadJoined);
        Assert.Single(traces, t => t.LoadStarted);
        await cache.GetAsync(b, true, default);
        Assert.True(traces.Last().MetadataHit && traces.Last().ProviderHit);
        store.PendingRead = null;
        store.Throw = true;
        await Assert.ThrowsAsync<GlobalPayException>(() => cache.GetAsync(Binding("next"), true, default));
        var unavailable = traces.Last();
        Assert.False(unavailable.CapacityRejected);
        Assert.Equal(1, unavailable.CapacityEvictions);
        Assert.Equal(full.ErrorCode, unavailable.ErrorCode);
        Assert.All(traces, t => Assert.Equal(1, t.Entries));
        Assert.DoesNotContain("private", unavailable.ToString());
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
