using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class PaymentDirectoryTests
{
    private static FixedRegistration Fixed(string key)
    {
        var provider = new MomoPaymentProvider(new DefaultPaymentHttpTransport(),
            new MomoOptions { ProviderKey = new PaymentProviderKey(key), AccessKey = "a", SecretKey = "s", PartnerCode = "p" });
        return new FixedRegistration(provider);
    }

    private sealed class Directory : IPaymentConfigurationStore, IPaymentRegistrationDirectory, IPaymentProviderFactory
    {
        internal readonly PaymentRegistration A = Fixed("a").Registration;
        internal readonly PaymentRegistration B = Fixed("b").Registration;
        internal string SecondSnapshot = "v1";
        internal int Reads;
        public PaymentProviderKey ChannelKey => PaymentProviders.Momo;
        public IPaymentProvider Create(PaymentConfiguration configuration, IPaymentHttpTransport transport) =>
            throw new InvalidOperationException("Catalog must not materialize providers.");
        public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(address == A.Binding.Address ? A : null);
        }
        public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision,
            CancellationToken cancellationToken) => throw new InvalidOperationException("No credentials in directory.");
        public Task<PaymentRegistrationPage> GetPageAsync(PaymentScope scope, string? cursor, int pageSize,
            CancellationToken cancellationToken) => Task.FromResult(cursor == null
                ? new PaymentRegistrationPage(new[] { A }, "v1", "next")
                : new PaymentRegistrationPage(new[] { B }, SecondSnapshot));
    }

    private static PaymentProviderResolver Create(Directory store, string fixedKey, int max = 3) =>
        new(new[] { Fixed(fixedKey) }, new[] { store }, new DefaultPaymentHttpTransport(), store,
            new PaymentResolverOptions { PageSize = 1, MaxCandidates = max });

    [Fact]
    public async Task MixedSourcesRejectOwnershipConflictsAndNeverResolveUnauthorizedKeys()
    {
        var directory = new Directory();
        var resolver = Create(directory, " A ");
        var denied = new PaymentScope("other", false, Array.Empty<PaymentProviderKey>());
        await Assert.ThrowsAsync<GlobalPayException>(() => resolver.ReadAsync(denied, directory.A.Binding.ProviderKey, default));
        Assert.Equal(0, directory.Reads);
        var conflict = await Assert.ThrowsAsync<GlobalPayException>(() => resolver.ValidateAsync(default));
        Assert.Equal("MERCHANT_CONFIG_INVALID", conflict.ProviderErrorCode);
        Assert.Throws<InvalidOperationException>(() => new PaymentProviderResolver(Array.Empty<FixedRegistration>(),
            new[] { directory }, new DefaultPaymentHttpTransport(), null, new PaymentResolverOptions()));
    }

    [Fact]
    public async Task SnapshotEnumerationRejectsOverflowsForeignRowsAndTornPages()
    {
        var store = new Directory();
        var resolver = Create(store, "fixed");
        var scope = new PaymentScope(PaymentScope.DefaultTenant, true);
        var items = await resolver.ListAsync(scope, default);
        Assert.Equal(3, items.Count);
        Assert.Equal(1, store.Reads);
        Assert.Equal("MERCHANT_SCOPE_TOO_LARGE", (await Assert.ThrowsAsync<GlobalPayException>(() =>
            Create(store, "fixed", 2).ListAsync(scope, default))).ProviderErrorCode);
        await Assert.ThrowsAsync<GlobalPayException>(() => resolver.ListAsync(new PaymentScope("other", true), default));
        store.SecondSnapshot = "v2";
        await Assert.ThrowsAsync<GlobalPayException>(() => resolver.ListAsync(scope, default));
    }
}
