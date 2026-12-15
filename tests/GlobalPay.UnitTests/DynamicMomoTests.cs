using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class DynamicMomoTests
{
    [Fact]
    public async Task PreparedCheckoutRequiresRulesAndATrustedEndpointBeforeReservation()
    {
        var scope = GatewayScenarios.Sandbox;
        var key = PaymentProviders.Momo;
        var binding = new PaymentBinding(scope.Address(key), "reg", key, "p");
        var store = new TestMerchantStore();
        var gateway = new PaymentGatewayBuilder().AddMomo().UseConfigurationStore(store).Build();
        var request = new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "a", Amount = Money.Vnd(50000) };
        var descriptor = MomoPaymentProvider.Describe(new MomoOptions());
        int revision = 0;
        void Set(PaymentProviderDescriptor current) =>
            store.Set(new PaymentRegistration(binding, ++revision, MerchantState.Active, current),
                () => throw new InvalidOperationException("Selection must not load credentials."));
        Set(descriptor with { Preparation = null });
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.ResolveBindingAsync(scope, key, request));
        Assert.Equal("MERCHANT_CONFIG_INVALID", error.ProviderErrorCode);
        var legacy = await gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria { ProviderKey = key }, request);
        Assert.Null(legacy.Request.SelectionFingerprint);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(legacy));
        foreach (var url in new[] { "", "http://merchant.example/ipn", "https://user@merchant.example/ipn" })
        {
            Set(MomoPaymentProvider.Describe(new MomoOptions { DefaultIpnUrl = url }));
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.ResolveBindingAsync(scope, key, request));
        }
        Assert.Equal(0, store.Loads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StrictCheckoutUsesBothDefaultsAndOrderOverridesBeforeDispatch(bool defaultIpn)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"a","requestId":"a","amount":50000,"resultCode":0,"payUrl":"https://pay.example"}"""));
        using var client = new HttpClient(handler);
        const string ipn = "https://shop.test/ipn", redirect = "https://shop.test/return";
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo(new MomoOptions
            {
                PartnerCode = "p", AccessKey = "a", SecretKey = "s", RequireCheckoutUrls = true,
                DefaultIpnUrl = defaultIpn ? ipn : "", DefaultRedirectUrl = defaultIpn ? "" : redirect
            }).Build();
        var order = new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "a", Amount = Money.Vnd(50000) };
        var key = PaymentProviders.Momo;
        var scope = GatewayScenarios.Sandbox;
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ResolveBindingAsync(scope, key, order));
        var binding = await gateway.BindingAsync(key);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreatePaymentAsync(binding, order));
        Assert.Empty(handler.Requests);
        var choice = await gateway.ResolveBindingAsync(scope, key,
            defaultIpn ? order with { ReturnUrl = redirect } : order with { NotifyUrl = ipn });
        await gateway.CreatePaymentAsync(choice);
        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.Equal(ipn, body.RootElement.GetProperty("ipnUrl").GetString());
        Assert.Equal(redirect, body.RootElement.GetProperty("redirectUrl").GetString());
    }

    [Fact]
    public async Task UnsealedRouteRequiresALegacyRegistrationEvenWhenFactorySuppliesRules()
    {
        var scope = GatewayScenarios.Sandbox;
        var key = PaymentProviders.Momo;
        var binding = new PaymentBinding(scope.Address(key), "reg", key, "p");
        var store = new TestMerchantStore();
        var options = new MomoOptions
        {
            PartnerCode = "p", AccessKey = "a", SecretKey = "s", DefaultIpnUrl = "https://merchant.test/ipn"
        };
        var descriptor = MomoPaymentProvider.Describe(options);
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"a","requestId":"a","amount":50000,"resultCode":0,"payUrl":"https://pay.example"}"""));
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo().UseConfigurationStore(store).Build();
        var order = new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "a", Amount = Money.Vnd(50000) };
        store.Set(new PaymentRegistration(binding, 1, MerchantState.Active, descriptor with { Preparation = null }),
            () => new MomoConfiguration(binding, 1, options));
        var legacy = await gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria { ProviderKey = key }, order);
        await gateway.CreatePaymentAsync(binding, legacy.Request);
        store.Set(new PaymentRegistration(binding, 2, MerchantState.Active, descriptor),
            () => new MomoConfiguration(binding, 2, options));
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(binding, legacy.Request));
        Assert.Equal("PAYMENT_ROUTE_CHANGED", error.ProviderErrorCode);
        Assert.Single(handler.Requests);
        Assert.Equal(1, store.Loads);
        await gateway.CreatePaymentAsync(binding, order);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task SelectionPinsProductAndEndpointWhilePermittingKeyRotation()
    {
        var scope = GatewayScenarios.Sandbox;
        var b = new PaymentBinding(scope.Address(PaymentProviders.Momo), "reg", PaymentProviders.Momo, "p");
        var store = new TestMerchantStore();
        void Set(int revision, string product, string endpoint, bool allowCc = true)
        {
            var options = new MomoOptions
            {
                PartnerCode = "p", AccessKey = "a", SecretKey = "s" + revision,
                DefaultRequestType = product, EnableInternationalCard = allowCc, EnableDomesticCard = true,
                DefaultIpnUrl = endpoint
            };
            store.Set(new PaymentRegistration(b, revision, MerchantState.Active, MomoPaymentProvider.Describe(options)),
                () => new MomoConfiguration(b, revision, options));
        }
        const string first = "https://merchant.example/first";
        Set(1, "payWithCC", first);
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"a","requestId":"a","amount":50000,"resultCode":0,"payUrl":"https://pay.example"}"""));
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().AddMomo().UseConfigurationStore(store)
            .UseHttpTransport(new DefaultPaymentHttpTransport(client)).Build();
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = "business", PaymentAttemptId = "a", Amount = Money.Vnd(50000),
            PreferredMethod = PaymentMethodType.Card, ProviderOptions = new MomoPaymentOptions { AutoCapture = false }
        };
        var choice = await gateway.ResolveBindingAsync(scope, b.ProviderKey, request);
        Assert.Equal("payWithCC", choice.Request.PaymentMethodCode);
        Assert.Equal("a", choice.Request.ProviderOrderId);
        Assert.Equal("a", choice.Request.ProviderRequestId);
        Assert.DoesNotContain(first, choice.ToString());
        Assert.Equal(0, store.Loads);
        Assert.Equal(1, store.Reads);
        Set(2, "payWithATM", first);
        await gateway.CreatePaymentAsync(choice);
        Assert.Equal(2, store.Reads);
        Assert.Equal(1, store.Loads);
        Assert.Contains("\"requestType\":\"payWithCC\"", Assert.Single(handler.Requests).Body);
        Assert.Contains("\"autoCapture\":false", handler.Requests[0].Body);
        Set(3, "payWithATM", "https://merchant.example/second");
        var changed = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(choice));
        Assert.Equal("PAYMENT_ROUTE_CHANGED", changed.ProviderErrorCode);
        Set(4, "payWithATM", first, false);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(choice));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ResolveBindingAsync(scope, b.ProviderKey,
            request with { PreferredMethod = PaymentMethodType.Any, Amount = Money.Vnd(5000) }));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ResolveBindingAsync(scope, b.ProviderKey,
            request with { NotifyUrl = "https://merchant.example/other" }));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ExternalMomoPinsCallbackAndUsesOriginalProductAndSettlementForRefunds()
    {
        var binding = new PaymentBinding(new PaymentAddress("tenant", true, new PaymentProviderKey("shop")),
            "id", PaymentProviders.Momo, "p");
        var options = new MomoOptions
        {
            ProviderKey = binding.ProviderKey, PartnerCode = "p", AccessKey = "a", SecretKey = "s",
            DefaultIpnUrl = "https://merchant.example/ipn/1"
        };
        var store = new TestMerchantStore();
        var snapshot = new MomoConfiguration(binding, 1, options);
        store.Set(new PaymentRegistration(binding, 1, MerchantState.Active, MomoPaymentProvider.Describe(options)), () => snapshot);
        options.PartnerCode = "wrong";
        Assert.Throws<ArgumentException>(() => new MomoConfiguration(binding, 2, options));
        var handler = new RecordedHttpMessageHandler((req, json, _) =>
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal("p", root.GetProperty("partnerCode").GetString());
            string id = root.GetProperty("requestId").GetString()!;
            string order = root.GetProperty("orderId").GetString()!;
            if (order == "refund") Assert.Equal(777, root.GetProperty("transId").GetInt64());
            else Assert.Equal("attempt", order);
            var extra = "\"transId\":777";
            if (req.RequestUri!.AbsolutePath.EndsWith("/create"))
            {
                Assert.Equal("https://merchant.example/ipn/1", root.GetProperty("ipnUrl").GetString());
                extra = "\"payUrl\":\"https://pay.example\"";
            }
            return RecordedHttpMessageHandler.JsonResponse(
                $$"""{"partnerCode":"p","orderId":"{{order}}","requestId":"{{id}}","amount":50000,"resultCode":0,{{extra}}}""");
        });
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo().UseConfigurationStore(store).Build();
        var request = new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "attempt", Amount = Money.Vnd(50000) };
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreatePaymentAsync(binding, request with
        {
            NotifyUrl = "https://other.example/ipn"
        }));
        var selection = await gateway.ResolveBindingAsync(new PaymentScope("tenant", true),
            new PaymentRouteCriteria { WalletBrand = "momo" }, request);
        var created = await gateway.CreatePaymentAsync(selection.Binding, selection.Request);
        var paid = await gateway.QueryPaymentAsync(binding, new QueryPaymentRequest
        {
            MerchantOrderId = "o", Payment = created.Identifiers, ExpectedAmount = request.Amount
        });
        Assert.Equal("captureWallet", paid.Identifiers!.PaymentMethodCode);
        var refund = await gateway.RefundAsync(binding, new RefundRequest
        {
            Payment = paid.Identifiers, MerchantOrderId = "o", MerchantRefundId = "refund", RefundAmount = request.Amount
        });
        Assert.Equal(RefundStatus.Succeeded, refund.Status);
        Assert.IsType<PaymentNotification>(await gateway.VerifyNotificationAsync(binding, MomoProtocolTests.Ipn(0)));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => gateway.VerifyNotificationAsync(binding, MomoProtocolTests.Ipn(0, "q")));
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(1, store.Loads);
    }
}
