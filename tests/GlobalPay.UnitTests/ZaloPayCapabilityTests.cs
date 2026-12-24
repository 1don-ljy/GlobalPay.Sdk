using GlobalPay.Providers.ZaloPay;
using Xunit;
using static GlobalPay.PaymentCapability;

namespace GlobalPay.UnitTests;

public sealed class ZaloPayCapabilityTests
{
    private const PaymentCapability History = QueryPayment | FindPayment | PrepareRefund | Refund |
        QueryRefund | VerifyPaymentNotification;
    private static readonly PaymentBinding Shop = new(new PaymentAddress("tenant", true, new("shop")),
        "reg", PaymentProviders.ZaloPay, "42");
    private static ZaloPayOptions Options() => new() { ProviderKey = Shop.ProviderKey, AppId = 42, Key1 = "k1", Key2 = "k2" };
    private static RefundRequest RefundOrder() => new()
    {
        MerchantOrderId = "order", MerchantRefundId = "refund", RefundAmount = Money.Vnd(50_000),
        ProviderTransactionId = "444"
    };

    [Theory]
    [InlineData(MerchantState.Active)]
    [InlineData(MerchantState.Draining)]
    public async Task OrderNumbersRequireActiveButRefundToolsRemainAvailableWhileDraining(MerchantState state)
    {
        var gateway = new PaymentGatewayBuilder().AddZaloPay(Shop, Options(), state).Build();
        var snapshot = await gateway.GetCapabilitiesAsync(Shop);
        Assert.Equal(History | GenerateRefundRequestId | ValidateRefund |
            (state == MerchantState.Active ? CreatePayment | QueryPaymentMethods | GenerateOrderId : None), snapshot.Available);
        if (state == MerchantState.Active)
            Assert.EndsWith("_attempt", await gateway.GenerateZaloPayOrderIdAsync(Shop, "attempt"));
        else
            Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(() =>
                gateway.GenerateZaloPayOrderIdAsync(Shop, "attempt"))).ProviderErrorCode);
        var request = RefundOrder();
        var id = await gateway.GenerateZaloPayRefundRequestIdAsync(Shop, request.MerchantRefundId);
        var prepared = await gateway.PrepareRefundAsync(Shop, request with { ProviderRefundRequestId = id });
        await gateway.ValidateZaloPayRefundAsync(Shop, prepared);
        Assert.Equal(prepared, await gateway.PrepareZaloPayRefundAsync(Shop, prepared));
    }

    [Fact]
    public async Task UnifiedPreparationDoesNotDependOnTheLegacyChannelAlias()
    {
        var builder = new PaymentGatewayBuilder();
        builder.AddFixedProvider(Shop, transport => new ZaloPayPaymentProvider(transport, Options()));
        var gateway = builder.Build();
        var snapshot = await gateway.GetCapabilitiesAsync(Shop);
        Assert.Equal(History | CreatePayment | QueryPaymentMethods, snapshot.Available);
        var prepared = await gateway.PrepareRefundAsync(Shop, RefundOrder());
        Assert.EndsWith("_42_refund", prepared.ProviderRefundRequestId);
        Assert.Equal("UNSUPPORTED_OPERATION", (await Assert.ThrowsAsync<GlobalPayException>(() =>
            gateway.PrepareZaloPayRefundAsync(Shop, prepared))).ProviderErrorCode);
    }
}
