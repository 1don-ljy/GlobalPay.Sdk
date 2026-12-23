using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexMethodsTests
{
    [Fact]
    public async Task CheckoutListingHonorsRegistrationScopeAndRequestedTransactionMode()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/login") ? """{"token":"t"}""" :
                """{"has_more":false,"items":[{"name":"card"},{"name":"alipay","transaction_mode":"recurring"}]}"""));
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(new AirwallexOptions { ClientId = "c", ApiKey = "k" }).Build();
        var binding = await gateway.BindingAsync(PaymentProviders.Airwallex);
        Assert.Empty(await gateway.GetAvailablePaymentMethodsAsync(binding,
            new AvailablePaymentMethodsQuery { CountryCode = "ZZ" }));
        Assert.Empty(await gateway.GetAvailablePaymentMethodsAsync(binding,
            new AvailablePaymentMethodsQuery { TransactionCurrency = Currency.KRW }));
        Assert.Empty(handler.Requests);
        Assert.Equal("card", Assert.Single(await gateway.GetAvailablePaymentMethodsAsync(binding)).MethodCode);
        Assert.Equal("alipay", Assert.Single(await gateway.GetAvailablePaymentMethodsAsync(binding,
            new AvailablePaymentMethodsQuery { TransactionMode = "recurring" })).MethodCode);
    }

    [Fact]
    public async Task ExplicitMerchantCanSubmitAnActiveDynamicMethodButCannotBypassItsLimits()
    {
        bool enabled = true;
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath switch
            {
                "/api/v1/authentication/login" => """{"token":"t"}""",
                "/api/v1/pa/payment_intents/create" =>
                    """{"id":"pi","merchant_order_id":"o","amount":10,"currency":"USD","status":"REQUIRES_PAYMENT_METHOD","client_secret":"s"}""",
                _ => enabled
                    ? """{"has_more":false,"items":[{"name":"alipay","transaction_currencies":["USD"],"country_codes":["HK"]}]}"""
                    : """{"has_more":false,"items":[{"name":"alipay","active":false}]}"""
            }));
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(new AirwallexOptions { ClientId = "c", ApiKey = "k" }).Build();
        var scope = GatewayScenarios.Sandbox;
        var binding = await gateway.BindingAsync(PaymentProviders.Airwallex);
        var item = Assert.Single(await gateway.GetAvailablePaymentMethodsAsync(binding,
            new AvailablePaymentMethodsQuery { CountryCode = "HK", Amount = Money.Usd(10) }));
        Assert.True(item.RequiresExplicitProvider);
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = "o", Amount = Money.Usd(10), PaymentAttemptId = "attempt",
            PreferredMethod = item.Category, PaymentMethodCode = item.MethodCode
        };
        var criteria = new PaymentRouteCriteria { CountryCode = "HK", ProviderKey = item.ProviderKey };
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.ResolveBindingAsync(scope, criteria with { ProviderKey = null }, request));
        var choice = await gateway.ResolveBindingAsync(scope, criteria, request);
        Assert.Equal("alipay", (await gateway.CreatePaymentAsync(choice)).NextAction.PaymentMethodCode);
        Assert.Equal("alipay", (await gateway.CreatePaymentAsync(binding, request)).NextAction.PaymentMethodCode);
        var wrongCountry = await gateway.ResolveBindingAsync(scope, criteria with { CountryCode = "US" }, request);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(wrongCountry));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(binding, request with { Amount = Money.Vnd(50000) }));
        enabled = false;
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(choice));
        Assert.Equal(2, handler.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/create")));
    }

    [Fact]
    public async Task UnsupportedOrderNotificationIsRejectedBeforeLogin()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(new AirwallexOptions { ClientId = "c", ApiKey = "k" }).Build();
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = "o", Amount = Money.Usd(10), PaymentAttemptId = "a", NotifyUrl = "https://merchant.example/ipn"
        };
        var binding = await gateway.BindingAsync(PaymentProviders.Airwallex);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, binding.ProviderKey, request));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreatePaymentAsync(binding, request));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PinSoleAllowlistedMethodAndRejectAmbiguousOrChangedCheckoutBeforeLogin()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal) ? """{"token":"t"}""" :
            """{"id":"pi","merchant_order_id":"o","amount":10,"currency":"USD","status":"REQUIRES_PAYMENT_METHOD","client_secret":"s"}"""));
        using var client = new HttpClient(handler);
        IPaymentGateway Build(params string[] methods) => new PaymentGatewayBuilder()
            .UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(o =>
            {
                o.ClientId = "c"; o.ApiKey = "k"; o.CheckoutMethodCodes = methods.Length == 0 ? null : methods;
            }).Build();
        var scope = GatewayScenarios.Sandbox;
        var key = PaymentProviders.Airwallex;
        var request = new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "a", Amount = Money.Usd(10) };
        var open = await Build().ResolveBindingAsync(scope, key, request);
        Assert.Null(open.Request.PaymentMethodCode);
        var sole = Build("alipay");
        var choice = await sole.ResolveBindingAsync(scope, key, request);
        Assert.Equal("alipay", choice.Request.PaymentMethodCode);
        Assert.Equal("alipay", choice.Request.SelectedRoute!.PaymentMethodCode);
        var changed = Build("card");
        foreach (var saved in new[] { open, choice })
        {
            var failure = await Assert.ThrowsAsync<GlobalPayException>(() => changed.CreatePaymentAsync(saved));
            Assert.Equal("PAYMENT_ROUTE_CHANGED", failure.ProviderErrorCode);
        }
        var multi = Build("alipay", "card");
        await Assert.ThrowsAsync<ArgumentException>(() => multi.ResolveBindingAsync(scope, key, request));
        await Assert.ThrowsAsync<ArgumentException>(() => multi.CreatePaymentAsync(choice.Binding, request));
        await Assert.ThrowsAsync<GlobalPayException>(() => multi.ResolveBindingAsync(scope, new PaymentRouteCriteria(), request));
        var card = await multi.ResolveBindingAsync(scope, new PaymentRouteCriteria { PaymentMethod = PaymentMethodType.Card }, request);
        Assert.Equal("card", card.Request.PaymentMethodCode);
        Assert.Empty(handler.Requests);
        var result = await multi.CreatePaymentAsync(choice);
        Assert.Equal("alipay", result.Identifiers!.PaymentMethodCode);
        Assert.Equal("alipay", result.NextAction.PaymentMethodCode);
    }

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
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(binding,
            request with { PaymentMethodCode = "wechatpay", PreferredMethod = PaymentMethodType.Wallet }));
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
