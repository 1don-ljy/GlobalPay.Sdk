using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;
using static GlobalPay.PaymentCapability;

namespace GlobalPay.UnitTests;

public sealed class AirwallexCapabilityTests
{
    private const PaymentCapability History = QueryPayment | FindPayment | PrepareRefund | Refund | QueryRefund;
    private const PaymentCapability Checkout = CreatePayment | QueryPaymentMethods | QueryBanks;
    private const PaymentCapability Verification = VerifyPaymentNotification | VerifyRefundNotification;
    private static readonly PaymentBinding Shop = new(new PaymentAddress("t", true, new("shop")),
        "registration", PaymentProviders.Airwallex, "client", "connected", "login");

    private static AirwallexOptions Options() => new()
    {
        ProviderKey = Shop.ProviderKey, ClientId = Shop.MerchantId, ApiKey = "payment-secret",
        LoginAsAccountId = Shop.LoginAsAccountId, OnBehalfOfAccountId = Shop.AccountId,
        WebhookSecret = "signing-secret", WebhookTimestampTolerance = TimeSpan.FromMinutes(3),
        WebhookManagement = new AirwallexWebhookCredentials("admin", "management-secret")
    };

    [Theory]
    [InlineData(true, true, true, true, MerchantState.Active, History | Checkout | Verification | ManageWebhooks)]
    [InlineData(true, true, true, false, MerchantState.Active, History | Checkout | Verification)]
    [InlineData(true, false, false, true, MerchantState.Active, History | Checkout)]
    [InlineData(false, true, false, true, MerchantState.Active, Verification)]
    [InlineData(false, false, true, true, MerchantState.Active, ManageWebhooks)]
    [InlineData(false, true, true, true, MerchantState.Draining, Verification)]
    [InlineData(true, true, true, true, MerchantState.Draining, History | Verification)]
    public async Task CapabilityMatrixMatchesActualRolesAndHostRegistration(bool payment, bool verify, bool management,
        bool register, MerchantState state, PaymentCapability expected)
    {
        var options = Options();
        if (!payment) options.ApiKey = "";
        if (!management) options.WebhookManagement = null;
        options.EnableWebhooks = verify;
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var builder = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(Shop, options, state, 8);
        if (register) builder.AddAirwallexWebhookManagement();
        options.EnableWebhooks = !verify;
        options.WebhookManagement = null;
        var result = await builder.Build().GetCapabilitiesAsync(Shop);
        Assert.Equal(new PaymentCapabilities(Shop, 8, state, expected), result);
        Assert.DoesNotContain("secret", result.ToString());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RedactedMetadataCanDeclareAllRolesWithoutKeysOrMaterialLoads()
    {
        var store = new TestMerchantStore();
        var options = new AirwallexOptions { ProviderKey = Shop.ProviderKey };
        var gateway = new PaymentGatewayBuilder().AddAirwallex().AddAirwallexWebhookManagement()
            .UseConfigurationStore(store).Build();
        foreach (var payments in new[] { true, false })
        {
            var descriptor = AirwallexPaymentProvider.Describe(options, payments, canVerifyWebhooks: true, canManageWebhooks: true);
            store.Set(new PaymentRegistration(Shop, payments ? 1 : 2, MerchantState.Active, descriptor),
                () => throw new InvalidOperationException());
            var result = await gateway.GetCapabilitiesAsync(Shop);
            Assert.Equal(Verification | ManageWebhooks | (payments ? History | Checkout : None), result.Available);
            Assert.Equal(payments, descriptor.SupportsPayments);
            Assert.Equal(payments, descriptor.Methods.Count > 0);
        }
        Assert.Equal(2, store.Reads);
        Assert.Equal(0, store.Loads);
    }
}
