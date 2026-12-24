using GlobalPay.Providers.Momo;
using Xunit;
using static GlobalPay.PaymentCapability;

namespace GlobalPay.UnitTests;

public sealed class MomoCapabilityTests
{
    private const PaymentCapability History = QueryPayment | FindPayment | PrepareRefund | Refund |
        QueryRefund | VerifyPaymentNotification;

    private sealed class Journal : IMomoConfirmationStore
    {
        public Task<bool> TryReserveAsync(MomoConfirmationDecision decision, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Discovery must not reserve a hold");
        public Task CompleteAsync(MomoConfirmationDecision decision, PaymentStatus status, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Discovery must not complete a hold");
    }

    [Theory]
    [InlineData(true, false, MerchantState.Active, true)]
    [InlineData(false, false, MerchantState.Active, false)]
    [InlineData(false, true, MerchantState.Active, true)]
    [InlineData(false, true, MerchantState.Draining, true)]
    [InlineData(false, false, MerchantState.Draining, false)]
    public async Task ConfirmationFollowsTheSavedEnvironmentAndJournal(bool sandbox, bool journal,
        MerchantState state, bool confirmation)
    {
        var binding = new PaymentBinding(new PaymentAddress("tenant", sandbox, new("shop")), "reg", PaymentProviders.Momo, "p");
        var options = new MomoOptions
        {
            ProviderKey = binding.ProviderKey, UseSandbox = sandbox, PartnerCode = "p",
            AccessKey = "access", SecretKey = "secret", ConfirmationStore = journal ? new Journal() : null
        };
        var gateway = new PaymentGatewayBuilder().AddMomo(binding, options, state).Build();
        options.ConfirmationStore = journal ? null : new Journal();
        var snapshot = await gateway.GetCapabilitiesAsync(binding);
        Assert.Equal(History | (state == MerchantState.Active ? CreatePayment | QueryPaymentMethods : None) |
            (confirmation ? ConfirmPayment : None), snapshot.Available);
        Assert.Equal(confirmation, snapshot.Supports(ConfirmPayment));
    }

    [Fact]
    public async Task ProviderAloneDoesNotRegisterTheConfirmationCommand()
    {
        var gateway = new PaymentGatewayBuilder().AddProvider(transport =>
            new MomoPaymentProvider(transport, new MomoOptions { PartnerCode = "p", AccessKey = "access", SecretKey = "secret" }))
            .Build();
        var registration = await gateway.GetRegistrationAsync(new PaymentScope(PaymentScope.DefaultTenant, true), PaymentProviders.Momo);
        var result = await gateway.GetCapabilitiesAsync(registration.Binding);
        Assert.Equal(History | CreatePayment | QueryPaymentMethods, result.Available);
    }

    [Fact]
    public async Task DirectoryProjectionCanChangeJournalAndTrustedCallbackWithoutReadingSecrets()
    {
        var binding = new PaymentBinding(new PaymentAddress("t", false, PaymentProviders.Momo), "reg", PaymentProviders.Momo, "p");
        var options = new MomoOptions { UseSandbox = false };
        var store = new TestMerchantStore();
        var gateway = new PaymentGatewayBuilder().AddMomo().UseConfigurationStore(store).Build();
        async Task<PaymentCapability> Read(long revision, bool journal)
        {
            var descriptor = MomoPaymentProvider.Describe(options, hasConfirmationStore: journal);
            store.Set(new PaymentRegistration(binding, revision, MerchantState.Active, descriptor),
                () => throw new InvalidOperationException());
            return (await gateway.GetCapabilitiesAsync(binding)).Available;
        }

        Assert.Equal(History | QueryPaymentMethods, await Read(1, false));
        options.DefaultIpnUrl = "https://shop.example/ipn";
        Assert.Equal(History | CreatePayment | QueryPaymentMethods | ConfirmPayment, await Read(2, true));
        options.DefaultIpnUrl = "http://shop.example/ipn";
        Assert.Equal(History | QueryPaymentMethods | ConfirmPayment, await Read(3, true));
        Assert.Equal(0, store.Loads);
    }
}
