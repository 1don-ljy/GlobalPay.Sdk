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
    public async Task MultipleMerchantsAndEnvironmentsRequireScopeAndTiesAreDeterministic()
    {
        var gw = new PaymentGatewayBuilder().AddMomo(Momo("x")).AddMomo(Momo("y")).Build();
        await Assert.ThrowsAsync<GlobalPayException>(() => gw.SelectKeyAsync(new PaymentRouteCriteria()));
        var scoped = new PaymentRouteCriteria { ProviderKey = new PaymentProviderKey("y") };
        Assert.Equal("y", (await gw.SelectKeyAsync(scoped)).Value);
        var mixed = new PaymentGatewayBuilder().AddMomo(Momo("x")).AddMomo(Momo("y", false)).Build();
        Assert.Equal("x", (await mixed.SelectKeyAsync(new PaymentRouteCriteria { UseSandbox = true })).Value);
        await Assert.ThrowsAsync<ArgumentException>(() => mixed.SelectKeyAsync(new PaymentRouteCriteria { UseSandbox = false }));
        Assert.Equal("y", Assert.Single(await mixed.ListRegistrationsAsync(new PaymentScope(PaymentScope.DefaultTenant, false))).Binding.ProviderKey.Value);
        var tied = new PaymentGatewayBuilder().AddZaloPay(o =>
        {
            o.AppId = 1; o.Key1 = "k"; o.Key2 = "k"; o.Priority = 10;
        }).AddMomo(Momo("a")).Build();
        Assert.Equal("a", (await tied.SelectKeyAsync(new PaymentRouteCriteria { Currency = Currency.VND })).Value);
        await Assert.ThrowsAsync<GlobalPayException>(() => tied.SelectKeyAsync(new PaymentRouteCriteria { Currency = Currency.USD }));
    }

    [Fact]
    public async Task RankOnlyMerchantsWhoseImplicitProductCanAcceptTheAmount()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var options = Momo("shop");
        options.DefaultRequestType = "payWithATM";
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo(options).AddZaloPay(o => { o.AppId = 42; o.Key1 = "one"; o.Key2 = "two"; }).Build();
        var route = new PaymentRouteCriteria { CountryCode = "VN" };
        var order = new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "a", Amount = Money.Vnd(5000) };
        var scope = GatewayScenarios.Sandbox;
        var other = await gateway.ResolveBindingAsync(scope, route, order);
        Assert.Equal(PaymentProviders.ZaloPay, other.Binding.ProviderKey);
        Assert.Equal("zalopayapp", other.Request.PaymentMethodCode);
        var boundary = await gateway.ResolveBindingAsync(scope, route, order with { Amount = Money.Vnd(10000) });
        Assert.Equal(options.ProviderKey, boundary.Binding.ProviderKey);
        Assert.Equal("payWithATM", boundary.Request.PaymentMethodCode);
        var wallet = await gateway.ResolveBindingAsync(scope, route,
            order with { ProviderOptions = new MomoPaymentOptions { RequestType = "captureWallet" } });
        Assert.Equal(options.ProviderKey, wallet.Binding.ProviderKey);
        Assert.Equal("captureWallet", wallet.Request.PaymentMethodCode);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ResolveBindingAsync(scope, options.ProviderKey, order));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.ResolveBindingAsync(scope,
            route with { PaymentMethodCode = "payWithATM" }, order));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.ResolveBindingAsync(scope,
            route with { ChannelKey = PaymentProviders.Momo }, order));
        Assert.Empty(handler.Requests);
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
        await gateway.SubmitRoutedAsync(route, request);
        Assert.Contains("\"requestType\":\"captureWallet\"", handler.Requests.Single().Body);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.SubmitRoutedAsync(route, request with { PaymentMethodCode = "payWithCC" }));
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
        var result = await gateway.SubmitRoutedAsync(route, request);
        Assert.Equal(NextActionType.QrCode, result.NextAction.ActionType);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.SubmitRoutedAsync(route with { Currency = Currency.USD }, request));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.SubmitRoutedAsync(route, request with { PreferredMethod = PaymentMethodType.Card }));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.SubmitRoutedAsync(route, request with { Amount = Money.Usd(50) }));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.SubmitRoutedAsync(route, request with { ProviderOptions = new ZaloPayPaymentOptions() }));
        Assert.Single(handler.Requests);
    }
}
