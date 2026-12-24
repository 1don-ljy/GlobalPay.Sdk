using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class DynamicAirwallexTests
{
    private static PaymentBinding Binding(string shop) => new(new PaymentAddress("t", true, new PaymentProviderKey(shop)),
        "id-" + shop, PaymentProviders.Airwallex, "client-" + shop, "acct-" + shop);

    private static AirwallexOptions Options(PaymentBinding b, long version) => new()
    {
        ProviderKey = b.ProviderKey, UseSandbox = b.Address.UseSandbox, ClientId = b.MerchantId, ApiKey = b.MerchantId + version,
        OnBehalfOfAccountId = b.AccountId, WebhookAccountId = b.AccountId,
        WebhookSecret = "secret-" + version, WebhookTimestampTolerance = TimeSpan.FromMinutes(3)
    };

    private static void Update(TestMerchantStore store, PaymentBinding b, long version, MerchantState state = MerchantState.Active)
    {
        var options = Options(b, version);
        store.Set(new PaymentRegistration(b, version, state, AirwallexPaymentProvider.Describe(options)),
            () => new AirwallexConfiguration(b, version, options));
    }

    private static RecordedHttpMessageHandler Handler() => new((req, _, _) =>
    {
        var path = req.RequestUri!.AbsolutePath;
        if (path.EndsWith("/login"))
            return RecordedHttpMessageHandler.JsonResponse("{\"token\":\"" + req.Headers.GetValues("x-api-key").Single() + "\"}");
        if (path.EndsWith("/banks"))
            return RecordedHttpMessageHandler.JsonResponse("""{"has_more":false,"items":[{"bank_name":"test"}]}""");
        if (path.EndsWith("/refunds/create"))
            return RecordedHttpMessageHandler.JsonResponse("""{"id":"rf","payment_intent_id":"pi","amount":1,"currency":"USD","status":"ACCEPTED"}""");
        return RecordedHttpMessageHandler.JsonResponse(
            """{"id":"pi","merchant_order_id":"o","amount":10,"currency":"USD","status":"SUCCEEDED","request_id":"attempt"}""");
    });

    private static readonly CreatePaymentRequest Order = new()
    {
        MerchantOrderId = "o", ProviderRequestId = "attempt", Amount = Money.Usd(10)
    };

    [Fact]
    public async Task GatewayRequiresAStableRequestIdBeforeCallingAirwallex()
    {
        var binding = Binding("hk");
        var handler = Handler();
        using var http = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(binding, Options(binding, 1)).Build();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            gateway.CreatePaymentAsync(binding, Order with { ProviderRequestId = null }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MixedGatewayUsesOneFactoryAndIsolatesAuthenticationAcrossMerchantsAndRotations()
    {
        var hk = Binding("hk");
        var sg = Binding("sg");
        var third = Binding("third");
        var store = new TestMerchantStore();
        Update(store, sg, 1);
        Update(store, third, 1);
        var handler = Handler();
        using var http = new HttpClient(handler);
        var services = new ServiceCollection();
        services.AddSingleton<IPaymentHttpTransport>(new DefaultPaymentHttpTransport(http));
        services.AddScoped(_ => store);
        services.AddGlobalPay().AddAirwallex(hk, Options(hk, 1)).AddAirwallex()
            .UseConfigurationStore<TestMerchantStore>(new PaymentResolverOptions { PageSize = 1 });
        using var sp = services.BuildServiceProvider(validateScopes: true);
        var gateway = sp.GetRequiredService<IPaymentGateway>();
        var scope = new PaymentScope("t", true);
        await gateway.ValidateConfigurationAsync();
        Assert.Equal(3, (await gateway.ListRegistrationsAsync(scope)).Count);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria(), Order));
        var selected = await gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria { ProviderKey = sg.ProviderKey }, Order);
        Assert.Equal(sg, selected.Binding);
        Assert.Equal(0, store.Loads);
        Assert.Empty(handler.Requests);
        var sgOrder = await gateway.CreatePaymentAsync(sg, selected.Request);
        await gateway.CreatePaymentAsync(hk, Order);
        await gateway.CreatePaymentAsync(third, Order);
        Assert.Equal("test", Assert.Single(await gateway.GetAirwallexBanksAsync(sg, "bank")).BankName);
        Assert.Equal(2, store.Loads);
        Update(store, sg, 2);
        var query = new QueryPaymentRequest { MerchantOrderId = "o", Payment = sgOrder.Identifiers };
        await gateway.QueryPaymentAsync(sg, query);
        Assert.Equal(3, store.Loads);
        Assert.Equal(new[] { "client-sg1", "client-hk1", "client-third1", "client-sg2" },
            handler.Requests.Where(r => r.Headers.ContainsKey("x-api-key")).Select(r => r.Headers["x-api-key"]));
        var calls = handler.Requests.Where(r => r.Headers.ContainsKey("Authorization")).ToList();
        Assert.Equal(new[] { "Bearer client-sg1", "Bearer client-hk1", "Bearer client-third1", "Bearer client-sg1", "Bearer client-sg2" },
            calls.Select(r => r.Headers["Authorization"]));
        Assert.Equal(new[] { "acct-sg", "acct-hk", "acct-third", "acct-sg", "acct-sg" },
            calls.Select(r => r.Headers["x-on-behalf-of"]));
        var count = handler.Requests.Count;
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.QueryPaymentAsync(hk, query));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(sg, Order with
        {
            ProviderOptions = new AirwallexPaymentOptions { OnBehalfOfAccountId = "other" }
        }));
        Assert.Equal(count, handler.Requests.Count);
    }

    [Fact]
    public async Task SameAddressKeyAndRegistrationIdCannotMixTenantOrEnvironmentCredentials()
    {
        var store = new TestMerchantStore();
        var key = new PaymentProviderKey(" Shop ");
        var handler = Handler();
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex().UseConfigurationStore(store).Build();
        var merchants = (from tenant in new[] { "a", "b" } from sandbox in new[] { true, false }
                         let id = tenant + (sandbox ? "-demo" : "-live")
                         select new PaymentBinding(new PaymentAddress(tenant, sandbox, key), "shared-id",
                             PaymentProviders.Airwallex, "client-" + id, "acct-" + id)).ToArray();
        foreach (var merchant in merchants) Update(store, merchant, 1);
        PaymentIdentifiers? first = null;
        foreach (var merchant in merchants.Concat(Enumerable.Reverse(merchants)))
        {
            var scope = new PaymentScope(merchant.Address.TenantId, merchant.Address.UseSandbox, new[] { key });
            var choice = await gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria { ProviderKey = key }, Order);
            Assert.Equal(merchant, choice.Binding);
            if (first != null && first.Binding != merchant)
            {
                int before = handler.Requests.Count;
                await Assert.ThrowsAsync<GlobalPayException>(() => gateway.QueryPaymentAsync(merchant,
                    new QueryPaymentRequest { Payment = first, MerchantOrderId = Order.MerchantOrderId }));
                Assert.Equal(before, handler.Requests.Count);
            }
            var receipt = await gateway.CreatePaymentAsync(merchant, choice.Request);
            first ??= receipt.Identifiers!;
            Assert.Equal(merchant, receipt.Identifiers!.Binding);
            var sent = handler.Requests[^1];
            Assert.Equal(merchant.Address.UseSandbox ? "api.sandbox.airwallex.com" : "api.airwallex.com", sent.Uri.Host);
            var login = Assert.Single(handler.Requests, r => r.Headers.GetValueOrDefault("x-client-id") == merchant.MerchantId);
            Assert.Equal(sent.Uri.Host, login.Uri.Host);
            Assert.Equal("Bearer " + merchant.MerchantId + "1", sent.Headers["Authorization"]);
            Assert.Equal(merchant.AccountId, sent.Headers["x-on-behalf-of"]);
        }
        Assert.Equal(4, store.Loads);
        Assert.Equal(4, handler.Requests.Count(r => r.Headers.ContainsKey("x-api-key")));
    }

    [Fact]
    public async Task SharedPlatformSignatureCannotMovePaymentsOrRefundsBetweenMerchants()
    {
        var store = new TestMerchantStore();
        var original = Binding("hk");
        var other = Binding("sg");
        foreach (var binding in new[] { original, other })
        {
            var options = Options(binding, 1);
            options.WebhookAccountId = "platform";
            store.Set(new PaymentRegistration(binding, 1, MerchantState.Draining, AirwallexPaymentProvider.Describe(options)),
                () => new AirwallexConfiguration(binding, 1, options));
        }
        var gateway = new PaymentGatewayBuilder().AddAirwallex().UseConfigurationStore(store).Build();
        var raw = AirwallexWebhookTests.Sign("""
            {"id":"event","name":"refund.settled","accountId":"platform","data":{"object":{
              "connected_account_id":"acct-hk","id":"rf","payment_intent_id":"pi","status":"SETTLED","amount":1,"currency":"USD"}}}
            """, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "secret-1");

        var refund = Assert.IsType<RefundNotification>(await gateway.VerifyNotificationAsync(original, raw));
        Assert.Equal("platform", refund.AccountId);
        Assert.Equal(original.ProviderKey, refund.ProviderKey);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.VerifyNotificationAsync(other, raw));

        const string fullCapture = """
            {"id":"paid","name":"payment_intent.succeeded","account_id":"platform","data":{"object":{
              "id":"pi","merchant_order_id":"o","status":"SUCCEEDED","amount":1,"captured_amount":1,"currency":"USD"}}}
            """;
        var signed = AirwallexWebhookTests.Sign(fullCapture, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "secret-1");
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.VerifyNotificationAsync(original, signed));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.VerifyNotificationAsync(other, signed));
        var owned = AirwallexWebhookTests.Sign(fullCapture.Replace("\"id\":\"pi\"", "\"id\":\"pi\",\"connected_account_id\":\"acct-hk\""),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "secret-1");
        var payment = Assert.IsType<PaymentNotification>(await gateway.VerifyNotificationAsync(original, owned));
        Assert.Equal(PaymentStatus.Succeeded, payment.Payment.PaymentStatus);
        Assert.Equal(original, payment.Payment.Identifiers!.Binding);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.VerifyNotificationAsync(other, owned));
    }

    [Fact]
    public async Task ANewerDirectoryVersionInvalidatesAnOtherwiseFreshInstance()
    {
        var store = new TestMerchantStore();
        var hk = Binding("hk");
        Update(store, hk, 1);
        using var client = new HttpClient(Handler());
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex().UseConfigurationStore(store, new PaymentResolverOptions
            {
                MetadataLifetime = TimeSpan.FromMinutes(5)
            }).Build();
        await gateway.GetAirwallexBanksAsync(hk, "bank");
        Update(store, hk, 2, MerchantState.Revoked);
        Assert.Empty(await gateway.ListRegistrationsAsync(new PaymentScope("t", true)));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.GetAirwallexBanksAsync(hk, "bank"));
        Assert.Equal(1, store.Loads);
    }

    [Fact]
    public async Task OriginalBindingSurvivesMigrationAndDrainingButNotRevocation()
    {
        var hk = Binding("hk");
        var handler = Handler();
        using var http = new HttpClient(handler);
        var transport = new DefaultPaymentHttpTransport(http);
        var before = new PaymentGatewayBuilder().UseHttpTransport(transport).AddAirwallex(hk, Options(hk, 1)).Build();
        var paid = await before.CreatePaymentAsync(hk, Order);
        var store = new TestMerchantStore();
        Update(store, hk, 2, MerchantState.Draining);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(transport).AddAirwallex().UseConfigurationStore(store).Build();
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(hk, Order));
        var request = new RefundRequest { Payment = paid.Identifiers, MerchantOrderId = "o", MerchantRefundId = "r", RefundAmount = Money.Usd(1) };
        var refund = await gateway.RefundAsync(paid.Identifiers!.Binding!, request);
        Assert.Equal(hk, refund.Identifiers!.Binding);
        Assert.Equal(RefundStatus.Pending, refund.Status);
        var body = WebhookRawContext.FromUtf8(
            """{"id":"event","name":"refund.settled","accountId":"acct-hk","data":{"object":{"id":"rf","payment_intent_id":"pi","amount":1,"currency":"USD","status":"SETTLED"}}}""");
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        WebhookRawContext Signed(string secret) => body with { Headers = new Dictionary<string,string>
        {
            ["x-timestamp"] = time, ["x-signature"] = AirwallexPaymentProvider.ComputeWebhookSignature(secret, time, body.RawBody.Span)
        } };
        await Assert.ThrowsAsync<WebhookSignatureException>(() => gateway.VerifyNotificationAsync(hk, Signed("secret-1")));
        Assert.IsType<RefundNotification>(await gateway.VerifyNotificationAsync(hk, Signed("secret-2")));
        Update(store, hk, 3, MerchantState.Revoked);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.RefundAsync(hk, request));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.VerifyNotificationAsync(hk, Signed("secret-2")));
        Assert.Equal(1, store.Loads);
        Assert.Equal(4, handler.Requests.Count);
    }
}
