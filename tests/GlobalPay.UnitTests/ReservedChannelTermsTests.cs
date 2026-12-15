using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ReservedChannelTermsTests
{
    private static readonly CreatePaymentRequest Order = new()
    {
        MerchantOrderId = "order", PaymentAttemptId = "attempt", Amount = Money.Vnd(50000)
    };

    private static async Task Reject(IPaymentGateway gateway, PaymentSelection selected, CreatePaymentRequest restored)
    {
        var ex = await Assert.ThrowsAsync<GlobalPayException>(() =>
            gateway.CreatePaymentAsync(selected with { Request = restored }));
        Assert.Equal("PAYMENT_ROUTE_CHANGED", ex.ProviderErrorCode);
    }

    [Fact]
    public async Task UnchangedAirwallexReservationsKeepTheirOriginalEncoding()
    {
        var gateway = new PaymentGatewayBuilder().AddAirwallex(new AirwallexOptions
        {
            ClientId = "test", ApiKey = "test"
        }).Build();
        var choice = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.Airwallex,
            Order with { Amount = Money.Usd(10) });
        Assert.Equal("wnJte2dJhmtUPjPbSmlln5ukz/JXvCf7KhjKXyb7WaM=", choice.Request.SelectionFingerprint); // 7678d8f
    }

    [Fact]
    public async Task MoMoCaptureModeSurvivesRecoveryAndRejectsChangesBeforeHttp()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"attempt","requestId":"attempt","amount":50000,"resultCode":0,"payUrl":"https://pay.example"}"""));
        using var client = new HttpClient(handler);
        var scope = new PaymentScope("a", true);
        var key = new PaymentProviderKey("shop");
        var binding = new PaymentBinding(scope.Address(key), "registration", PaymentProviders.Momo, "partner");
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo(binding, new MomoOptions
            {
                ProviderKey = key, PartnerCode = "partner", AccessKey = "a", SecretKey = "s",
                DefaultIpnUrl = "https://host.example/notify", DefaultRedirectUrl = "https://host.example/return"
            }).Build();

        var manual = new MomoPaymentOptions { AutoCapture = false };
        var automatic = new MomoPaymentOptions { AutoCapture = true };
        var hold = await gateway.ResolveBindingAsync(scope, key, Order with { ProviderOptions = manual });
        var pay = await gateway.ResolveBindingAsync(scope, key, Order with { ProviderOptions = automatic });
        var defaults = await gateway.ResolveBindingAsync(scope, key, Order);
        Assert.True(Assert.IsType<MomoPaymentOptions>(defaults.Request.ProviderOptions).AutoCapture);
        Assert.NotEqual(hold.Request.SelectionFingerprint, pay.Request.SelectionFingerprint);
        Assert.Equal(defaults.Request.SelectionFingerprint, pay.Request.SelectionFingerprint);
        Assert.Equal(44, hold.Request.SelectionFingerprint!.Length);
        Assert.Equal(2, Convert.FromBase64String(hold.Request.SelectionFingerprint)[0]);
        await Reject(gateway, hold, hold.Request with { ProviderOptions = null });
        await Reject(gateway, hold, hold.Request with { ProviderOptions = automatic });
        await Reject(gateway, pay, pay.Request with { ProviderOptions = manual });
        // Both modes had this same v1 digest in 7678d8f. Even an explicit true cannot prove the original mode.
        const string legacy = "2m+pezuq8gKncm6O5shZEdZ6CAd+Wc01KNuNzbw5ONc=";
        await Reject(gateway, pay, pay.Request with { SelectionFingerprint = legacy });
        await Reject(gateway, hold, hold.Request with { SelectionFingerprint = legacy });
        Assert.Empty(handler.Requests);
        await gateway.CreatePaymentAsync(hold);
        await gateway.CreatePaymentAsync(pay with { Request = pay.Request with { ProviderOptions = null } });
        await gateway.CreatePaymentAsync(defaults);
        Assert.Contains("\"autoCapture\":false", handler.Requests[0].Body);
        Assert.Contains("\"autoCapture\":true", handler.Requests[1].Body);
        Assert.Contains("\"autoCapture\":true", handler.Requests[2].Body);
    }

    [Theory]
    [InlineData("ATM", "domestic_card")]
    [InlineData("CC", "international_card")]
    public async Task ZaloPayDistinguishesLegacyBankFromGatewayWithSameProduct(string bank, string product)
    {
        var handler = ZaloHandler();
        using var client = new HttpClient(handler);
        var gateway = ZaloGateway(client);
        var choice = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.ZaloPay,
            Order with { ProviderOptions = new ZaloPayPaymentOptions { BankCode = bank } });
        Assert.Equal(product, choice.Request.PaymentMethodCode);
        var other = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.ZaloPay,
            Order with { PaymentMethodCode = product });
        await Reject(gateway, choice, choice.Request with { ProviderOptions = null });
        await Reject(gateway, other, other.Request with { ProviderOptions = choice.Request.ProviderOptions });
        if (bank == "ATM")
            await Reject(gateway, choice, choice.Request with
            {
                SelectionFingerprint = "vWmLHwxWWTIdKZUMjst/EFoaXlVEdHNsoBa28zXAytU=" // 7678d8f
            });
        Assert.Empty(handler.Requests);
        await gateway.CreatePaymentAsync(choice);
        Assert.Contains("bank_code=" + bank, Assert.Single(handler.Requests).Body);
    }

    [Fact]
    public async Task ZaloPayPromotesTheEffectiveRedirectAndRejectsInjectionOrReplacement()
    {
        var handler = ZaloHandler();
        using var client = new HttpClient(handler);
        var gateway = ZaloGateway(client);
        var original = new ZaloPayPaymentOptions { EmbedDataJson = """{"redirecturl":"https://a.example/"}""" };
        var changed = new ZaloPayPaymentOptions { EmbedDataJson = """{"redirecturl":"https://b.example/"}""" };
        var request = Order with { PaymentMethodCode = "gateway" };
        var scope = GatewayScenarios.Sandbox;
        var clean = await gateway.ResolveBindingAsync(scope, PaymentProviders.ZaloPay, request);
        var selected = await gateway.ResolveBindingAsync(scope, PaymentProviders.ZaloPay,
            request with { ProviderOptions = original });
        Assert.Equal("https://a.example/", selected.Request.ReturnUrl);
        await Reject(gateway, clean, clean.Request with { ProviderOptions = changed });
        await Reject(gateway, selected, selected.Request with { ProviderOptions = changed });
        await Reject(gateway, selected, selected.Request with { ProviderOptions = null, ReturnUrl = null });
        await Reject(gateway, selected, selected.Request with { ReturnUrl = "https://b.example/", ProviderOptions = changed });
        Assert.Empty(handler.Requests);
        await gateway.CreatePaymentAsync(selected with { Request = selected.Request with { ProviderOptions = null } });
        var form = System.Web.HttpUtility.ParseQueryString(Assert.Single(handler.Requests).Body);
        using var data = JsonDocument.Parse(form["embed_data"]!);
        Assert.Equal("https://a.example/", data.RootElement.GetProperty("redirecturl").GetString());
    }

    [Fact]
    public async Task AirwallexReservesCustomerAndCopiesCallerMetadata()
    {
        var handler = new RecordedHttpMessageHandler((http, _, _) => RecordedHttpMessageHandler.JsonResponse(
            http.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
                ? """{"token":"test","expires_at":"2099-01-01T00:00:00Z"}"""
                : """{"id":"pi","merchant_order_id":"order","status":"SUCCEEDED","currency":"USD","amount":10}"""));
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(new AirwallexOptions { ClientId = "test", ApiKey = "test" }).Build();
        var labels = new Dictionary<string, string> { ["label"] = "old" };
        var choice = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.Airwallex,
            Order with { Amount = Money.Usd(10), CustomerId = "customer", Metadata = labels });
        Assert.Equal(3, Convert.FromBase64String(choice.Request.SelectionFingerprint!)[0]);
        await Reject(gateway, choice, choice.Request with { CustomerId = null });
        await Reject(gateway, choice, choice.Request with { CustomerId = "other" });
        Assert.Empty(handler.Requests);
        labels["label"] = "new";
        await gateway.CreatePaymentAsync(choice);
        using var body = JsonDocument.Parse(handler.Requests.Last().Body);
        Assert.Equal("old", body.RootElement.GetProperty("metadata").GetProperty("label").GetString());
    }

    [Fact]
    public async Task ZaloPayReservesEffectiveUserAcrossRestartsAndAllowsKeyRotation()
    {
        var handler = ZaloHandler();
        using var client = new HttpClient(handler);
        IPaymentGateway Build(string user, string key) => new PaymentGatewayBuilder()
            .UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddZaloPay(new ZaloPayOptions { AppId = 42, Key1 = key, Key2 = "k2", DefaultAppUser = user }).Build();
        var gateway = Build("original", "v1");
        var selected = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.ZaloPay, Order);
        Assert.Equal(3, Convert.FromBase64String(selected.Request.SelectionFingerprint!)[0]);
        var other = Build("changed", "v2");
        await Reject(other, selected, selected.Request);
        await Reject(gateway, selected, selected.Request with { CustomerId = "other" });
        Assert.Empty(handler.Requests);
        await Build("original", "v2").CreatePaymentAsync(selected);
        await other.CreatePaymentAsync(selected with { Request = selected.Request with { CustomerId = "original" } });
        Assert.All(handler.Requests, row => Assert.Contains("app_user=original", row.Body));
    }

    [Fact]
    public async Task SignedMoMoExtraDataAndBothReservationMarkersAreCheckedOnDirectSubmission()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo(new MomoOptions { PartnerCode = "p", AccessKey = "a", SecretKey = "s",
                DefaultIpnUrl = "https://shop.test/ipn", DefaultRedirectUrl = "https://shop.test/return" }).Build();
        var options = new MomoPaymentOptions { ExtraData = "original", AutoCapture = false };
        var choice = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.Momo,
            Order with { ProviderOptions = options });
        foreach (var changed in new[]
        {
            choice.Request with { ProviderOptions = options with { ExtraData = "other" } },
            choice.Request with { ProviderOptions = null, SelectionFingerprint = null },
            choice.Request with { SelectedRoute = null }
        })
        {
            var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(choice.Binding, changed));
            Assert.Equal("PAYMENT_ROUTE_CHANGED", error.ProviderErrorCode);
        }
        Assert.Empty(handler.Requests);
    }

    private static RecordedHttpMessageHandler ZaloHandler() => new((_, _, _) =>
        RecordedHttpMessageHandler.JsonResponse("""{"return_code":1,"order_url":"https://pay.example"}"""));

    private static IPaymentGateway ZaloGateway(HttpClient client) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddZaloPay(new ZaloPayOptions
            {
                AppId = 42, Key1 = "key1", Key2 = "key2",
                EnableDomesticCard = true, EnableInternationalCard = true, EnableLegacyCardBankCodes = true,
                UtcNow = () => new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero)
            }).Build();
}
