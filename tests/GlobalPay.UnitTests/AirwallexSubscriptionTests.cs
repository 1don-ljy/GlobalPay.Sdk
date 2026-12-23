using System.Net;
using System.Text.Json;
using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static GlobalPay.UnitTests.RecordedHttpMessageHandler;

namespace GlobalPay.UnitTests;

public sealed class AirwallexSubscriptionTests
{
    private const string Id = "wh_a-B1";
    private const string Url = "https://merchant.example/hooks/a";
    private const string Subscription = """
        {"id":"wh_a-B1","request_id":"r1","version":"2022-11-11","url":"https://merchant.example/hooks/a",
         "secret":"test-signing-material","events":["refund.settled","payment_intent.succeeded"],
         "created_at":"2022-12-23T02:57:29+0000","updated_at":"2022-12-23T02:57:29+0000"}
        """;
    private static readonly PaymentBinding Shop = Binding("one", true);
    private static PaymentBinding Binding(string tenant, bool sandbox) =>
        new(new PaymentAddress(tenant, sandbox, new PaymentProviderKey("shop")), "reg",
            PaymentProviders.Airwallex, "checkout", "connected-" + tenant);

    private static AirwallexOptions Options(PaymentBinding b, int revision = 1) => new()
    {
        ClientId = b.MerchantId, ApiKey = "checkout-key", ProviderKey = b.ProviderKey,
        UseSandbox = b.Address.UseSandbox, OnBehalfOfAccountId = b.AccountId,
        WebhookManagement = new AirwallexWebhookCredentials("admin-" + b.Address.TenantId,
            $"admin-key-{b.Address.TenantId}-{revision}", "owner-" + b.Address.TenantId)
    };

    private static AirwallexCreateWebhookRequest Create(string url = Url, string requestId = "r1",
        string version = "2022-11-11", string[]? events = null) => new()
    {
        Url = url, Version = version, RequestId = requestId,
        Events = events ?? new[] { "payment_intent.succeeded", "refund.settled" }
    };

    private static IPaymentGateway Gateway(HttpClient http, AirwallexOptions? options = null,
        bool register = true, MerchantState state = MerchantState.Active)
    {
        var builder = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(Shop, options ?? Options(Shop), state);
        if (register) builder.AddAirwallexWebhookManagement();
        return builder.Build();
    }

    private static HttpResponseMessage Login(HttpRequestMessage req) =>
        JsonResponse("{\"token\":\"token-" + req.Headers.GetValues("x-api-key").Single() + "\"}");

    [Fact]
    public async Task ExplicitOperationsUseExactPayloadsOnePageAtATimeAndDoNotProvisionAtStartup()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/authentication/login" => Login(req),
            "/api/v1/webhooks/create" => JsonResponse(Subscription, HttpStatusCode.Created),
            "/api/v1/webhooks/" + Id => JsonResponse(Subscription),
            "/api/v1/webhooks" => JsonResponse("{\"items\":[" + Subscription +
                "],\"page_after\":\"a+/&=\",\"page_before\":\"prev\"}"),
            "/api/v1/webhooks/" + Id + "/update" => JsonResponse(Subscription.Replace(Url, Url + "2")),
            "/api/v1/webhooks/" + Id + "/delete" => JsonResponse("""{"id":"wh_a-B1","deleted":true}"""),
            _ => throw new InvalidOperationException()
        });
        using var http = new HttpClient(handler);
        var options = Options(Shop);
        var gateway = Gateway(http, options);
        options.WebhookManagement = null;
        await gateway.ValidateConfigurationAsync();
        Assert.Empty(handler.Requests);

        var created = await gateway.CreateAirwallexWebhookAsync(Shop, Create());
        Assert.Equal(Id, created.Id);
        Assert.Equal("test-signing-material", created.GetSigningSecret());
        Assert.DoesNotContain("test-signing-material", created.ToString());
        Assert.DoesNotContain("test-signing-material", JsonSerializer.Serialize(created, SubscriptionTestJson.Default.AirwallexWebhook));
        Assert.Equal("r1", created.RequestId);
        Assert.Equal("2022-12-23T02:57:29+0000", created.CreatedAt);
        Assert.Equal(2, created.Events.Count);
        Assert.Equal(Url, (await gateway.GetAirwallexWebhookAsync(Shop, Id)).Url);
        var page = await gateway.ListAirwallexWebhooksAsync(Shop);
        Assert.Equal(Id, Assert.Single(page.Items).Id);
        Assert.Equal("prev", page.PageBefore);
        await gateway.ListAirwallexWebhooksAsync(Shop, page.PageAfter, 7);
        Assert.Equal(Url + "2", (await gateway.UpdateAirwallexWebhookUrlAsync(Shop, Id, Url + "2")).Url);
        Assert.True(await gateway.DeleteAirwallexWebhookAsync(Shop, Id));

        var calls = handler.Requests;
        Assert.Equal(7, calls.Count);
        Assert.All(calls, c => Assert.Equal("api.sandbox.airwallex.com", c.Uri.Host));
        Assert.Equal("admin-one", calls[0].Headers["x-client-id"]);
        Assert.Equal("owner-one", calls[0].Headers["x-login-as"]);
        Assert.False(calls[0].Headers.ContainsKey("x-on-behalf-of"));
        Assert.All(calls.Skip(1), c =>
        {
            Assert.Equal("Bearer token-admin-key-one-1", c.Headers["Authorization"]);
            Assert.Equal(Shop.AccountId, c.Headers["x-on-behalf-of"]);
            Assert.False(c.Headers.ContainsKey("x-login-as"));
            Assert.False(c.Headers.ContainsKey("x-api-key"));
        });
        Assert.Equal(new[] { "POST", "POST", "GET", "GET", "GET", "POST", "POST" },
            calls.Select(c => c.Method.Method));
        using var write = JsonDocument.Parse(calls[1].Body);
        Assert.Equal(4, write.RootElement.EnumerateObject().Count());
        Assert.Equal("r1", write.RootElement.GetProperty("request_id").GetString());
        Assert.Equal(Url, write.RootElement.GetProperty("url").GetString());
        Assert.Equal("2022-11-11", write.RootElement.GetProperty("version").GetString());
        Assert.Equal("payment_intent.succeeded", write.RootElement.GetProperty("events")[0].GetString());
        Assert.Empty(calls[3].Uri.Query);
        Assert.Equal("?page=a%2B%2F%26%3D&page_size=7", calls[4].Uri.Query);
        using var patch = JsonDocument.Parse(calls[5].Body);
        Assert.Equal("url", Assert.Single(patch.RootElement.EnumerateObject()).Name);
        Assert.Equal(Url + "2", patch.RootElement.GetProperty("url").GetString());
        Assert.Empty(calls[6].Body);
    }

    [Fact]
    public async Task ManagementAndInboundHostsRunWithoutCheckoutKeysAndCannotPay()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/login") ? Login(req) : JsonResponse(Subscription));
        using var http = new HttpClient(handler);
        var options = Options(Shop);
        options.ClientId = options.ApiKey = string.Empty;
        var admin = Gateway(http, options);
        var scope = new PaymentScope(Shop.Address.TenantId, true);
        Assert.Equal(Id, (await admin.GetAirwallexWebhookAsync(Shop, Id)).Id);
        Assert.Equal("admin-key-one-1", handler.Requests[0].Headers["x-api-key"]);
        Assert.Empty(await admin.GetAllAvailablePaymentMethodsAsync(scope));
        await Assert.ThrowsAsync<GlobalPayException>(() => admin.ResolveBindingAsync(scope, Shop.ProviderKey,
            new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "a", Amount = Money.Usd(10) }));
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => admin.QueryPaymentAsync(Shop,
            new QueryPaymentRequest { MerchantOrderId = "o", ProviderOrderId = "pi" }));
        Assert.Equal("PAYMENT_API_DISABLED", error.ProviderErrorCode);

        options.WebhookManagement = null;
        options.WebhookSecret = "test";
        options.WebhookTimestampTolerance = TimeSpan.FromMinutes(2);
        var store = new TestMerchantStore();
        store.Set(new PaymentRegistration(Shop, 1, MerchantState.Active, AirwallexPaymentProvider.Describe(options)),
            () => new AirwallexConfiguration(Shop, 1, options));
        var inbound = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .UseConfigurationStore(store).AddAirwallex().Build();
        const string body = """{"id":"e","name":"account.updated","account_id":"connected-one"}""";
        var raw = AirwallexWebhookTests.Sign(body, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "test");
        Assert.IsType<UnsupportedNotification>(await inbound.VerifyNotificationAsync(Shop, raw));
        Assert.Equal(2, handler.Requests.Count);
        options.WebhookTimestampTolerance = null;
        Assert.Throws<ArgumentException>(() => Gateway(http, options));
    }

    [Fact]
    public async Task BothHostOptInAndIndependentCredentialsAreRequired()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var ordinary = Gateway(http, register: false);
        var denied = await Assert.ThrowsAsync<GlobalPayException>(() => ordinary.DeleteAirwallexWebhookAsync(Shop, Id));
        Assert.Equal("UNSUPPORTED_OPERATION", denied.ProviderErrorCode);
        var options = Options(Shop);
        options.WebhookManagement = null;
        var gateway = Gateway(http, options);
        denied = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreateAirwallexWebhookAsync(Shop, Create()));
        Assert.Equal("WEBHOOK_MANAGEMENT_DISABLED", denied.ProviderErrorCode);
        options.WebhookManagement = new AirwallexWebhookCredentials(options.ClientId, options.ApiKey);
        Assert.Throws<ArgumentException>(() => Gateway(http, options));
        Assert.Throws<ArgumentException>(() => new AirwallexWebhookCredentials("admin", "key\r\nother"));
        options = Options(Shop);
        options.CustomBaseUrl = "https://other.example";
        Assert.Throws<ArgumentException>(() => Gateway(http, options));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(MerchantState.Draining)]
    [InlineData(MerchantState.Revoked)]
    public async Task InactiveRegistrationsCannotManageSubscriptions(MerchantState state)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var gateway = Gateway(http, state: state);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.GetAirwallexWebhookAsync(Shop, Id));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.DeleteAirwallexWebhookAsync(Shop, Id));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task InvalidInputsNeverSendCredentialsOrChangeRemoteState()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var gateway = Gateway(http);
        foreach (var url in new[] { "relative", "http://shop.example", "https://shop.example/#x", "https://key@shop.example" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreateAirwallexWebhookAsync(Shop, Create(url)));
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.UpdateAirwallexWebhookUrlAsync(Shop, Id, url));
        }
        foreach (var id in new[] { "", "..", "wh_x/delete", "a%2Fb", "a?query=1" })
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.DeleteAirwallexWebhookAsync(Shop, id));
        foreach (var invalid in new[] { Create(requestId: " "), Create(requestId: new string('r', 51)),
                     Create(version: "2024-02-30"), Create(events: Array.Empty<string>()),
                     Create(events: new[] { "" }), Create(events: new[] { "x", "x" }) })
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreateAirwallexWebhookAsync(Shop, invalid));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => gateway.ListAirwallexWebhooksAsync(Shop, pageSize: 0));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gateway.GetAirwallexWebhookAsync(Shop, Id, new CancellationToken(true)));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DiStoreIsolatesManagementByTenantEnvironmentRevisionAndTransactionRole()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/authentication/login" => Login(req),
            "/api/v1/pa/config/banks" => JsonResponse("""{"items":[],"has_more":false}"""),
            "/api/v1/webhooks/" + Id => JsonResponse(Subscription),
            _ => throw new InvalidOperationException()
        });
        using var http = new HttpClient(handler);
        var store = new TestMerchantStore();
        void Set(PaymentBinding b, int rev)
        {
            var options = Options(b, rev);
            store.Set(new PaymentRegistration(b, rev, MerchantState.Active, AirwallexPaymentProvider.Describe(options)),
                () => new AirwallexConfiguration(b, rev, options));
        }
        var other = Binding("two", true);
        var live = Binding("one", false);
        Set(Shop, 1);
        Set(other, 2);
        Set(live, 3);
        var services = new ServiceCollection();
        services.AddScoped(_ => store);
        services.AddSingleton<IPaymentHttpTransport>(new DefaultPaymentHttpTransport(http));
        services.AddGlobalPay().AddAirwallex().AddAirwallexWebhookManagement().UseConfigurationStore<TestMerchantStore>();
        using var sp = services.BuildServiceProvider(validateScopes: true);
        var gateway = sp.GetRequiredService<IPaymentGateway>();
        await gateway.ValidateConfigurationAsync();
        Assert.Empty(handler.Requests);
        Assert.Equal(0, store.Loads);
        await gateway.GetAirwallexBanksAsync(Shop, "bank");
        foreach (var b in new[] { Shop, other, live, Shop })
            await gateway.GetAirwallexWebhookAsync(b, Id);
        await gateway.GetAirwallexBanksAsync(Shop, "bank");
        Set(Shop, 4);
        await gateway.GetAirwallexWebhookAsync(Shop, Id);
        var requests = handler.Requests.Where(c => c.Headers.ContainsKey("Authorization")).ToArray();
        Assert.Equal(new[] { "checkout-key", "admin-key-one-1", "admin-key-two-2", "admin-key-one-3",
                "admin-key-one-1", "checkout-key", "admin-key-one-4" },
            requests.Select(r => r.Headers["Authorization"].Substring("Bearer token-".Length)));
        Assert.Equal("api.airwallex.com", requests[3].Uri.Host);
        Assert.Equal("connected-two", requests[2].Headers["x-on-behalf-of"]);
        Assert.Equal(5, handler.Requests.Count(c => c.Headers.ContainsKey("x-api-key")));
        Assert.False(handler.Requests[0].Headers.ContainsKey("x-login-as"));
        var wrong = new PaymentBinding(Shop.Address, "wrong", Shop.ChannelKey, Shop.MerchantId, Shop.AccountId);
        var before = handler.Requests.Count;
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.GetAirwallexWebhookAsync(wrong, Id));
        Assert.Equal(before, handler.Requests.Count);
    }

    [Theory]
    [InlineData(401, "unauthorized")]
    [InlineData(403, "HTTP_ERROR")]
    [InlineData(409, "already_exists")]
    [InlineData(429, "HTTP_ERROR")]
    [InlineData(500, "HTTP_ERROR")]
    [InlineData(0, "TIMEOUT")]
    public async Task FailedCreatesPreserveStatusWithoutSecretBodiesOrImplicitRetries(int status, string expected)
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/login")) return Login(req);
            if (status == 0) throw new TimeoutException("sensitive");
            var code = expected == "HTTP_ERROR" ? "sensitive" : expected;
            return JsonResponse("{\"code\":\"" + code + "\",\"secret\":\"sensitive\"}", (HttpStatusCode)status);
        });
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<PaymentApiException>(() => Gateway(http).CreateAirwallexWebhookAsync(Shop, Create()));
        Assert.Equal(status, error.HttpStatusCode);
        Assert.Equal(expected, error.ProviderErrorCode);
        Assert.Null(error.RawResponseBody);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("sensitive", error.ToString());
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task IssuedSecretDoesNotReplaceTheCurrentVerifierOrTriggerAnyOtherRequests()
    {
        var direct = new PaymentBinding(Shop.Address, "direct", Shop.ChannelKey, Shop.MerchantId);
        var options = Options(direct);
        options.WebhookManagement = new AirwallexWebhookCredentials("admin", "admin-only");
        options.WebhookAccountId = "merchant";
        options.WebhookSecret = "original";
        options.WebhookTimestampTolerance = TimeSpan.FromMinutes(3);
        options.UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(1702290000000);
        var handler = new RecordedHttpMessageHandler((req, _, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/login") ? Login(req) : JsonResponse(Subscription));
        using var http = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(direct, options).AddAirwallexWebhookManagement().Build();
        var created = await gateway.CreateAirwallexWebhookAsync(direct, Create());
        const string body = """{"name":"account.updated","id":"e","account_id":"merchant"}""";
        var raw = AirwallexWebhookTests.Sign(body, key: "original");
        Assert.IsType<UnsupportedNotification>(await gateway.VerifyNotificationAsync(direct, raw));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => gateway.VerifyNotificationAsync(direct,
            AirwallexWebhookTests.Sign(body, key: created.GetSigningSecret()!)));
        Assert.Equal(2, handler.Requests.Count);
        Assert.False(handler.Requests[0].Headers.ContainsKey("x-login-as"));
        Assert.False(handler.Requests[1].Headers.ContainsKey("x-on-behalf-of"));
    }

    [Fact]
    public async Task FailedManagementLoginNeverFallsBackToCheckoutOrDisclosesTheBody()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            JsonResponse("""{"code":"credentials_invalid","token":"sensitive"}""", HttpStatusCode.Unauthorized));
        using var http = new HttpClient(handler);
        var gateway = Gateway(http);
        var error = await Assert.ThrowsAsync<PaymentApiException>(() => gateway.ListAirwallexWebhooksAsync(Shop));
        Assert.Null(error.RawResponseBody);
        Assert.Equal("credentials_invalid", error.ProviderErrorCode);
        Assert.Equal("admin-one", Assert.Single(handler.Requests).Headers["x-client-id"]);
    }

    [Fact]
    public async Task MalformedResponsesOrDifferentSubscriptionAreRejectedAndFalseDeleteIsPreserved()
    {
        string reply = Subscription.Replace(Id, "wh_other");
        var handler = new RecordedHttpMessageHandler((req, _, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("/login") ? Login(req) : JsonResponse(reply));
        using var http = new HttpClient(handler);
        var gateway = Gateway(http);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.GetAirwallexWebhookAsync(Shop, Id));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.UpdateAirwallexWebhookUrlAsync(Shop, Id, Url));
        reply = Subscription.Replace("r1", "wrong");
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.CreateAirwallexWebhookAsync(Shop, Create()));
        reply = Subscription.Replace(Url, Url + "2");
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.UpdateAirwallexWebhookUrlAsync(Shop, Id, Url));
        reply = """{"items":[null]}""";
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.ListAirwallexWebhooksAsync(Shop));
        reply = """{"id":"wh_a-B1"}""";
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.DeleteAirwallexWebhookAsync(Shop, Id));
        reply = """{"id":"wh_other","deleted":true}""";
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.DeleteAirwallexWebhookAsync(Shop, Id));
        reply = """{"id":"wh_a-B1","deleted":false}""";
        Assert.False(await gateway.DeleteAirwallexWebhookAsync(Shop, Id));
        reply = "{\"secret\":\"sensitive\",";
        var malformed = await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.GetAirwallexWebhookAsync(Shop, Id));
        Assert.Null(malformed.RawResponseBody);
        Assert.Null(malformed.InnerException);
        Assert.DoesNotContain("sensitive", malformed.ToString());
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(AirwallexWebhook))]
internal partial class SubscriptionTestJson : System.Text.Json.Serialization.JsonSerializerContext { }
