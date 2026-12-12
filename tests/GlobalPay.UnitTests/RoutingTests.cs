using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class RoutingTests
{
    private static MomoOptions Momo(string key, bool sandbox = true) => new()
    {
        PartnerCode = "p", AccessKey = "a", SecretKey = "s", ProviderKey = new PaymentProviderKey(key), UseSandbox = sandbox
    };

    [Fact]
    public void MultipleMerchantsAndEnvironmentsRequireScopeAndTiesAreDeterministic()
    {
        var gw = new PaymentGatewayBuilder().AddMomo(Momo("x")).AddMomo(Momo("y")).Build();
        Assert.Throws<GlobalPayException>(() => gw.ResolveProviderKey(new PaymentRouteCriteria()));
        var scoped = new PaymentRouteCriteria { ProviderKey = new PaymentProviderKey("y") };
        Assert.Equal("y", gw.ResolveProviderKey(scoped).Value);
        var mixed = new PaymentGatewayBuilder().AddMomo(Momo("x")).AddMomo(Momo("y", false)).Build();
        Assert.Equal("x", mixed.ResolveProviderKey(new PaymentRouteCriteria { UseSandbox = true }).Value);
        Assert.Throws<GlobalPayException>(() => mixed.ResolveProviderKey(new PaymentRouteCriteria()));
        var tied = new PaymentGatewayBuilder().AddZaloPay(o =>
        {
            o.AppId = 1; o.Key1 = "k"; o.Key2 = "k"; o.Priority = 10;
        }).AddMomo(Momo("a")).Build();
        Assert.Equal("a", tied.ResolveProviderKey(new PaymentRouteCriteria { Currency = Currency.VND }).Value);
        Assert.Throws<GlobalPayException>(() => tied.ResolveProviderKey(new PaymentRouteCriteria { Currency = Currency.USD }));
    }

    [Fact]
    public async Task WalletBrandCannotFallThroughToDefaultCardProduct()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"o","requestId":"o","amount":50000,"resultCode":0,"payUrl":"https://pay.example"}"""));
        using var client = new HttpClient(handler);
        var options = Momo("shop");
        options.DefaultRequestType = "payWithCC";
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client)).AddMomo(options).Build();
        var route = new PaymentRouteCriteria { WalletBrand = "momo" };
        var request = new CreatePaymentRequest { MerchantOrderId = "o", Amount = Money.Vnd(50000) };
        await gateway.CreatePaymentByRouteAsync(route, request);
        Assert.Contains("\"requestType\":\"captureWallet\"", handler.Requests.Single().Body);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentByRouteAsync(route, request with { PaymentMethodCode = "payWithCC" }));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RouteSelectsQrAndRejectsInconsistentArgumentsBeforeSending()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"o","requestId":"o","amount":50000,"resultCode":0,"qrCodeUrl":"qr","payUrl":"https://pay.example"}"""));
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client)).AddMomo(Momo("shop")).Build();
        var route = new PaymentRouteCriteria { PaymentMethod = PaymentMethodType.QrCode };
        var request = new CreatePaymentRequest { MerchantOrderId = "o", Amount = Money.Vnd(50000) };
        var result = await gateway.CreatePaymentByRouteAsync(route, request);
        Assert.Equal(NextActionType.QrCode, result.NextAction.ActionType);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreatePaymentByRouteAsync(route with { Currency = Currency.USD }, request));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreatePaymentByRouteAsync(route, request with { PreferredMethod = PaymentMethodType.Card }));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentByRouteAsync(route, request with { Amount = Money.Usd(50) }));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentByRouteAsync(route, request with { ProviderOptions = new ZaloPayPaymentOptions() }));
        Assert.Single(handler.Requests);
    }
}
