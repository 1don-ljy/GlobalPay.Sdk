using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexMethodsTests
{
    [Fact]
    public async Task ConfiguredCheckoutSelectionReachesClientAndConflictsNeverAuthenticate()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath switch
            {
                "/api/v1/authentication/login" => """{"token":"t"}""",
                "/api/v1/pa/payment_intents/create" =>
                    """{"id":"pi","merchant_order_id":"o","amount":10,"currency":"USD","status":"REQUIRES_PAYMENT_METHOD","client_secret":"s"}""",
                _ => """{"has_more":false,"items":[{"name":"card"},{"name":"alipay"},{"name":"wechatpay"}]}"""
            }));
        using var client = new HttpClient(handler);
        string[] codes = { "card", "alipay" };
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(o => { o.ClientId = "c"; o.ApiKey = "k"; o.CheckoutMethodCodes = codes; }).Build();
        codes[1] = "changed";
        var binding = await gateway.BindingAsync(PaymentProviders.Airwallex);
        var request = new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "attempt", Amount = Money.Usd(10) };
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(binding,
            request with { PaymentMethodCode = "alipay", PreferredMethod = PaymentMethodType.Card }));
        Assert.Empty(handler.Requests);
        var methods = await gateway.GetAllAvailablePaymentMethodsAsync(GatewayScenarios.Sandbox);
        Assert.Equal(2, methods.Count);
        Assert.All(methods, m => Assert.True(m.RequiresClientSelection));
        var result = await gateway.SubmitRoutedAsync(new PaymentRouteCriteria { WalletBrand = "alipay" }, request);
        Assert.Equal(PaymentStatus.RequiresAction, result.Status);
        Assert.Equal("alipay", result.NextAction.PaymentMethodCode);
        Assert.Equal("s", result.NextAction.ClientSecret);
    }
}
