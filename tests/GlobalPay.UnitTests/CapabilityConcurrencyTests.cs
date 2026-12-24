using GlobalPay.DependencyInjection;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static GlobalPay.PaymentCapability;

namespace GlobalPay.UnitTests;

public sealed class CapabilityConcurrencyTests
{
    private static readonly PaymentProviderKey Shop = new("shop");
    private static readonly PaymentBinding Air = new(new PaymentAddress("t", true, Shop), "reg",
        PaymentProviders.Airwallex, "client", "connected", "login");
    private static PaymentRegistration AirRow(long revision, MerchantState state = MerchantState.Active) =>
        new(Air, revision, state, AirwallexPaymentProvider.Describe(new AirwallexOptions { ProviderKey = Shop },
            supportsPayments: revision == 1, canVerifyWebhooks: revision > 1, canManageWebhooks: false));

    [Fact]
    public async Task SameKeyUnderDifferentTenantsAndEnvironmentsResolvesOnlyWithinItsOwnAddress()
    {
        var store = new TestMerchantStore();
        var live = new PaymentBinding(new PaymentAddress("t", false, Shop), "reg", PaymentProviders.Momo, "partner");
        var other = new PaymentBinding(new PaymentAddress("T", true, Shop), "reg", PaymentProviders.ZaloPay, "42");
        static PaymentConfiguration Unexpected() => throw new InvalidOperationException("Unexpected credential load");
        store.Set(AirRow(1), Unexpected);
        store.Set(new PaymentRegistration(live, 2, MerchantState.Draining, MomoPaymentProvider.Describe(
            new MomoOptions { UseSandbox = false, ProviderKey = Shop }, hasConfirmationStore: true)), Unexpected);
        store.Set(new PaymentRegistration(other, 3, MerchantState.Active, ZaloPayPaymentProvider.Describe(
            new ZaloPayOptions { ProviderKey = Shop })), Unexpected);
        var services = new ServiceCollection().AddSingleton(store);
        services.AddGlobalPay().AddAirwallex().AddMomo().AddZaloPay().UseConfigurationStore<TestMerchantStore>();
        using var root = services.BuildServiceProvider();
        var gateway = root.GetRequiredService<IPaymentGateway>();
        const PaymentCapability history = FindPayment | QueryPayment | PrepareRefund | Refund | QueryRefund;

        await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            var first = await gateway.GetCapabilitiesAsync(Air);
            var second = await gateway.GetCapabilitiesAsync(live);
            var third = await gateway.GetCapabilitiesAsync(other);
            Assert.Equal(new PaymentCapabilities(Air, 1, MerchantState.Active,
                history | CreatePayment | QueryPaymentMethods | QueryBanks), first);
            Assert.Equal(new PaymentCapabilities(live, 2, MerchantState.Draining,
                history | VerifyPaymentNotification | ConfirmPayment), second);
            Assert.Equal(new PaymentCapabilities(other, 3, MerchantState.Active,
                history | VerifyPaymentNotification | QueryPaymentMethods | GenerateOrderId |
                GenerateRefundRequestId | ValidateRefund), third);
        })));
        Assert.Equal(96, store.Reads);
        Assert.Equal(0, store.Loads);
    }

    [Fact]
    public async Task ASharedAddressDoesNotAuthorizeAnotherBindingEvenOnCacheHits()
    {
        var store = new TestMerchantStore();
        store.Set(AirRow(1), () => throw new InvalidOperationException());
        var gateway = new PaymentGatewayBuilder().AddAirwallex().UseConfigurationStore(store,
            new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(1) }).Build();
        var saved = await gateway.GetCapabilitiesAsync(Air);
        foreach (var wrong in new[]
        {
            new PaymentBinding(Air.Address, "stale", Air.ChannelKey, "client", "connected", "login"),
            new PaymentBinding(Air.Address, "reg", PaymentProviders.Momo, "client", "connected", "login"),
            new PaymentBinding(Air.Address, "reg", Air.ChannelKey, "another", "connected", "login"),
            new PaymentBinding(Air.Address, "reg", Air.ChannelKey, "client", "another", "login"),
            new PaymentBinding(Air.Address, "reg", Air.ChannelKey, "client", "connected", "another")
        })
            await Error("MERCHANT_BINDING_MISMATCH", gateway.GetCapabilitiesAsync(wrong));
        Assert.Equal(saved, await gateway.GetCapabilitiesAsync(Air));
        Assert.Equal(1, store.Reads);
        Assert.Equal(0, store.Loads);

        var missingFactory = new PaymentGatewayBuilder().AddMomo().UseConfigurationStore(store).Build();
        await Error("MERCHANT_CONFIG_INVALID", missingFactory.GetCapabilitiesAsync(Air));
    }

    private sealed class DelayedStore : IPaymentConfigurationStore
    {
        internal volatile PaymentRegistration Current = AirRow(1);
        internal int Reads;
        internal int Loads;
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken ct)
        {
            var captured = Current;
            if (Interlocked.Increment(ref Reads) == 1)
                await Release.Task; // Model an old replica response, even after cancellation.
            return captured;
        }

        public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision, CancellationToken ct)
        {
            Interlocked.Increment(ref Loads);
            throw new InvalidOperationException("No credentials should be needed");
        }
    }

    private static async Task Error(string expected, Task operation) =>
        Assert.Equal(expected, (await Assert.ThrowsAsync<GlobalPayException>(() => operation)).ProviderErrorCode);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateMetadataCannotRestorePaymentSupportAfterRotation(bool shared)
    {
        var store = new DelayedStore();
        var gateway = new PaymentGatewayBuilder().AddAirwallex().UseConfigurationStore(store,
            new PaymentResolverOptions { MetadataLifetime = shared ? TimeSpan.FromMinutes(1) : TimeSpan.Zero }).Build();
        var pending = Enumerable.Range(0, 32).Select(_ => gateway.GetCapabilitiesAsync(Air)).ToArray();
        Assert.Equal(shared ? 1 : 32, store.Reads);
        Assert.False(pending[0].IsCompleted);
        using var cancellation = new CancellationTokenSource();
        if (shared)
        {
            var joined = gateway.GetCapabilitiesAsync(Air, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined);
            Assert.Equal(1, store.Reads);
        }

        store.Current = AirRow(2, MerchantState.Draining);
        if (shared) ((IMerchantCacheInvalidator)gateway).Invalidate(Air.Address, 2);
        var latest = await gateway.GetCapabilitiesAsync(Air);
        store.Release.SetResult(true);
        Assert.Equal(new PaymentCapabilities(Air, 2, MerchantState.Draining,
            VerifyPaymentNotification | VerifyRefundNotification), latest);
        var completed = await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(latest, completed[0]);
        if (shared)
        {
            Assert.All(completed, item => Assert.Equal(latest, item));
            Assert.Equal(2, store.Reads);
        }
        else
            Assert.All(completed.Skip(1), item => Assert.True(item.Revision == 1 && item.Supports(CreatePayment)));
        await Error("MERCHANT_DISABLED", gateway.GetRegistrationAsync(new PaymentScope("t", true), Shop));

        store.Current = AirRow(3, MerchantState.Revoked);
        if (shared) ((IMerchantCacheInvalidator)gateway).Invalidate(Air.Address, 3);
        await Error("MERCHANT_DISABLED", gateway.GetCapabilitiesAsync(Air));
        await Error("MERCHANT_DISABLED", gateway.GetAirwallexBanksAsync(Air, "bank"));
        Assert.Equal(0, store.Loads);
    }

    [Fact]
    public async Task TimeoutDoesNotPoisonTheNextReadOrPublishTheLateResponse()
    {
        var store = new DelayedStore();
        var gateway = new PaymentGatewayBuilder().AddAirwallex().UseConfigurationStore(store,
            new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(1), LoadTimeout = TimeSpan.FromMilliseconds(200) }).Build();
        await Error("MERCHANT_STORE_UNAVAILABLE", gateway.GetCapabilitiesAsync(Air));
        store.Current = AirRow(2);
        var snapshot = await gateway.GetCapabilitiesAsync(Air);
        store.Release.SetResult(true);
        Assert.Equal(2, snapshot.Revision);
        Assert.Equal(VerifyPaymentNotification | VerifyRefundNotification, snapshot.Available);
        Assert.Equal(snapshot, await gateway.GetCapabilitiesAsync(Air));
        Assert.Equal(2, store.Reads);
        Assert.Equal(0, store.Loads);
    }
}
