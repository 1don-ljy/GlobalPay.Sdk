using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MomoMethodsTests
{
    [Fact]
    public async Task EveryEnabledProductUsesItsAdvertisedRequestTypeAndLimits()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"o","requestId":"o","amount":50000,"resultCode":0,"payUrl":"https://pay","qrCodeUrl":"qr"}"""));
        using var client = new HttpClient(handler);
        var options = new MomoOptions { PartnerCode = "p", AccessKey = "a", SecretKey = "s" };
        var builder = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client));
        var initial = builder.AddMomo(options).Build();
        Assert.DoesNotContain(await initial.GetAllAvailablePaymentMethodsAsync(GatewayScenarios.Sandbox), m => m.Category == PaymentMethodType.Card);
        options.EnableDomesticCard = options.EnableInternationalCard = options.EnablePayWithMethod = true;
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client)).AddMomo(options).Build();
        var methods = await gateway.GetAllAvailablePaymentMethodsAsync(GatewayScenarios.Sandbox);
        Assert.Equal(6, methods.Count);
        var request = new CreatePaymentRequest { MerchantOrderId = "o", Amount = Money.Vnd(50000) };
        foreach (var method in methods)
        {
            var result = await gateway.SubmitRoutedAsync(new PaymentRouteCriteria
            {
                PaymentMethod = method.Category, PaymentMethodCode = method.MethodCode
            }, request);
            Assert.Contains($"\"requestType\":\"{method.MethodCode}\"", handler.Requests[^1].Body);
            Assert.Equal(method.MethodCode, result.Identifiers!.PaymentMethodCode);
        }
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.SelectKeyAsync(new PaymentRouteCriteria
        {
            PaymentMethod = PaymentMethodType.Card, PaymentMethodCode = "payWithATM", Amount = Money.Vnd(9999)
        }));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.SelectKeyAsync(new PaymentRouteCriteria
        {
            PaymentMethod = PaymentMethodType.BankTransfer
        }));
        var binding = await gateway.BindingAsync(PaymentProviders.Momo);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreatePaymentAsync(binding, request with
        {
            PreferredMethod = PaymentMethodType.QrCode, ProviderOptions = new MomoPaymentOptions { RequestType = "payWithCC" }
        }));
        Assert.Equal(6, handler.Requests.Count);
    }
}
