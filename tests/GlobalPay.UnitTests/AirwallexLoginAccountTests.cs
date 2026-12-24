using System.Collections.Concurrent;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;
using static GlobalPay.UnitTests.RecordedHttpMessageHandler;

namespace GlobalPay.UnitTests;

public sealed class AirwallexLoginAccountTests
{
    private static readonly PaymentScope Scope = GatewayScenarios.Sandbox;
    private static readonly QueryPaymentRequest Query = new() { MerchantOrderId = "order", ProviderOrderId = "pi" };
    private const string Intent = """{"id":"pi","merchant_order_id":"order","status":"SUCCEEDED","amount":100,"captured_amount":100,"currency":"HKD"}""";
    private static AirwallexOptions Options(string? login) => new()
    {
        ClientId = "shared-client", ApiKey = "shared-key", LoginAsAccountId = login
    };

    [Theory]
    [InlineData(true, "api.sandbox.airwallex.com")]
    [InlineData(false, "api.airwallex.com")]
    public async Task BothLoginsAndBothApisShareTheConfiguredEnvironment(bool sandbox, string host)
    {
        var handler = new RecordedHttpMessageHandler((request, _, _) => request.RequestUri!.AbsolutePath.EndsWith("/login")
            ? JsonResponse("""{"token":"test"}""") : JsonResponse("""{"items":[],"has_more":false}"""));
        using var http = new HttpClient(handler);
        var options = Options("A");
        options.UseSandbox = sandbox;
        options.WebhookManagement = new AirwallexWebhookCredentials("admin", "admin-key", "admin-account");
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(options).AddAirwallexWebhookManagement().Build();
        var binding = (await gateway.GetRegistrationAsync(new PaymentScope(PaymentScope.DefaultTenant, sandbox), options.ProviderKey)).Binding;
        Assert.Null(await gateway.FindAirwallexPaymentByMerchantOrderIdAsync(binding, new QueryPaymentRequest { MerchantOrderId = "order" }));
        await gateway.ListAirwallexWebhooksAsync(binding);
        Assert.Equal(4, handler.Requests.Count);
        Assert.All(handler.Requests, call => Assert.Equal("https://" + host, call.Uri.GetLeftPart(UriPartial.Authority)));

        options.CustomBaseUrl = "https://private.example/";
        Assert.Throws<ArgumentException>(options.Validate);
        options.WebhookManagement = null;
        options.Validate();
        Assert.Equal("https://private.example", options.GetEffectiveBaseUrl());
    }

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("a,b")]
    [InlineData("owner\r\nother")]
    [InlineData("账户")]
    public void RefusesInvalidPaymentLoginHeaders(string login) =>
        Assert.Throws<ArgumentException>(() => Options(login).Validate());

    [Theory]
    [InlineData("A", "B")]
    [InlineData("A", null)]
    [InlineData(null, "A")]
    public void FixedAndExternalRegistrationMustMatchTheFullBinding(string? expected, string? actual)
    {
        var options = Options(actual);
        var binding = new PaymentBinding(Scope.Address(options.ProviderKey), "r", PaymentProviders.Airwallex,
            options.ClientId, null, expected);
        var error = Assert.Throws<GlobalPayException>(() => new PaymentGatewayBuilder().AddAirwallex(binding, options).Build());
        Assert.Equal("MERCHANT_BINDING_MISMATCH", error.ProviderErrorCode);
        Assert.Throws<ArgumentException>(() => new AirwallexConfiguration(binding, 1, options));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("payer-A")]
    public async Task PaymentAndAdministrationUseSeparateLoginAndDelegationHeaders(string? login)
    {
        var handler = new RecordedHttpMessageHandler((request, _, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/authentication/login" => JsonResponse("{\"token\":\"" + request.Headers.GetValues("x-client-id").Single() + "\"}"),
            "/api/v1/webhooks" => JsonResponse("""{"items":[]}"""),
            _ => JsonResponse(Intent)
        });
        using var http = new HttpClient(handler);
        var options = Options(login);
        options.OnBehalfOfAccountId = "connected";
        options.WebhookAccountId = "event-owner";
        options.WebhookManagement = new AirwallexWebhookCredentials("admin", "admin-key", "admin-account");
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(options).AddAirwallexWebhookManagement().Build();
        options.LoginAsAccountId = "after-registration";
        var binding = (await gateway.GetRegistrationAsync(Scope, options.ProviderKey)).Binding;
        Assert.Equal(login, binding.LoginAsAccountId);
        Assert.Equal("connected", binding.AccountId);
        await gateway.QueryPaymentAsync(binding, Query);
        await gateway.ListAirwallexWebhooksAsync(binding);
        await gateway.QueryPaymentAsync(binding, Query);

        var calls = handler.Requests;
        Assert.Equal(5, calls.Count);
        Assert.Equal(login, calls[0].Headers.GetValueOrDefault("x-login-as"));
        Assert.Equal("admin-account", calls[2].Headers["x-login-as"]);
        foreach (int i in new[] { 0, 2 }) Assert.False(calls[i].Headers.ContainsKey("x-on-behalf-of"));
        foreach (int i in new[] { 1, 3, 4 })
        {
            Assert.False(calls[i].Headers.ContainsKey("x-login-as"));
            Assert.Equal("connected", calls[i].Headers["x-on-behalf-of"]);
            Assert.Equal(i == 3 ? "Bearer admin" : "Bearer shared-client", calls[i].Headers["Authorization"]);
        }
    }

    [Theory]
    [InlineData("query")]
    [InlineData("merchant")]
    [InlineData("unified")]
    public async Task SharedKeyConcurrentColdLoginsAndRefreshStaySeparatedEvenWhenAWaiterCancels(string operation)
    {
        var handler = new ConcurrentLogins();
        using var http = new HttpClient(handler);
        var now = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        var builder = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http));
        foreach (var account in new[] { "A", "B" })
        {
            var options = Options(account);
            options.ProviderKey = new PaymentProviderKey("merchant-" + account);
            options.UtcNow = () => now;
            builder.AddAirwallex(options);
        }
        var gateway = builder.Build();
        var bindings = (await gateway.ListRegistrationsAsync(Scope)).Select(r => r.Binding).ToArray();
        async Task Read(PaymentBinding b, CancellationToken ct = default)
        {
            var missing = Query with { ProviderOrderId = null };
            var result = operation switch
            {
                "unified" => await gateway.FindPaymentAsync(b, missing, ct),
                "merchant" => await gateway.FindAirwallexPaymentByMerchantOrderIdAsync(b, missing, ct),
                _ => await gateway.QueryPaymentAsync(b, Query with { ProviderOrderId = b.LoginAsAccountId }, ct)
            };
            Assert.NotNull(result);
            Assert.Equal(b.LoginAsAccountId, result.Identifiers!.ProviderOrderId);
            Assert.Equal(b, result.Identifiers!.Binding);
        }
        Task Batch() => Task.WhenAll(Enumerable.Range(0, 64).Select(i => Read(bindings[i % 2])));
        var cold = Batch();
        try
        {
            await handler.BothAccounts.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cancel = new CancellationTokenSource();
            var waiting = Read(bindings[0], cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally { handler.Release.TrySetResult(); }
        await cold.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, handler.Logins["A"]);
        Assert.Equal(1, handler.Logins["B"]);
        now = now.AddMinutes(5);
        await Batch();
        Assert.Equal(2, handler.Logins["A"]);
        Assert.Equal(2, handler.Logins["B"]);
        Assert.Equal(128, handler.SuccessfulReads);
    }

    private sealed class ConcurrentLogins : HttpMessageHandler
    {
        internal readonly TaskCompletionSource BothAccounts = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentDictionary<string, int> Logins = new();
        internal int SuccessfulReads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
            {
                string id = request.Headers.GetValues("x-login-as").Single();
                int counter = Logins.AddOrUpdate(id, 1, (_, n) => n + 1);
                if (Logins.Count == 2) BothAccounts.TrySetResult();
                await Release.Task.WaitAsync(ct);
                string expiry = counter == 1 ? "2030-01-01T00:03:00Z" : "2030-01-01T00:12:00Z";
                return JsonResponse($$"""{"token":"{{id}}-{{counter}}","expires_at":"{{expiry}}"}""");
            }
            bool lookup = request.RequestUri.AbsolutePath == "/api/v1/pa/payment_intents";
            // Both accounts have the same merchant order. Only the authenticated bearer scopes this lookup.
            if (lookup) Assert.Equal("?merchant_order_id=order&page_size=2", request.RequestUri.Query);
            string account = lookup ? request.Headers.Authorization!.Parameter!.Split('-')[0] : request.RequestUri.Segments.Last();
            Assert.Equal($"{account}-{Logins[account]}", request.Headers.Authorization!.Parameter);
            Assert.False(request.Headers.Contains("x-login-as"));
            Interlocked.Increment(ref SuccessfulReads);
            var item = Intent.Replace("\"pi\"", "\"" + account + "\"");
            return JsonResponse(lookup ? """{"has_more":false,"items":[""" + item + "]}" : item);
        }
    }

    [Fact]
    public async Task ScopedWebhookOnlyRestartsVerifyOneAccountEvenWithTheSameClientKeyAndSecret()
    {
        static PaymentBinding Binding(string login) => new(Scope.Address(PaymentProviders.Airwallex),
            "reg", PaymentProviders.Airwallex, "shared-client", null, login);
        static IPaymentGateway Restart(PaymentBinding b) => new PaymentGatewayBuilder()
            .AddAirwallex(b, new AirwallexOptions
            {
                WebhookSecret = "shared", WebhookTimestampTolerance = TimeSpan.FromMinutes(5),
                WebhookAccountId = b.LoginAsAccountId
            }, MerchantState.Draining).Build();
        var a = Binding("A");
        var b = Binding("B");
        var raw = AirwallexWebhookTests.Sign(
            """{"id":"evt","name":"payment_intent.succeeded","account_id":"A","data":{"object":""" + Intent + "}}",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "shared");
        var payment = Assert.IsType<PaymentNotification>(await Restart(a).VerifyNotificationAsync(a, raw)).Payment;
        Assert.Equal(a, payment.Identifiers!.Binding);
        await Assert.ThrowsAsync<WebhookSignatureException>(() => Restart(b).VerifyNotificationAsync(b, raw));
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => Restart(b).VerifyNotificationAsync(a, raw));
        Assert.Equal("MERCHANT_BINDING_MISMATCH", error.ProviderErrorCode);
    }

    [Fact]
    public async Task RotationKeepsScopeAndRetargetingBlocksOldPaymentsEvenAfterRestart()
    {
        var store = new TestMerchantStore();
        var handler = new RecordedHttpMessageHandler((req, _, _) => req.RequestUri!.AbsolutePath.EndsWith("/login")
            ? JsonResponse("""{"token":"offline"}""") : JsonResponse(Intent));
        using var http = new HttpClient(handler);
        IPaymentGateway Start() => new PaymentGatewayBuilder()
            .UseHttpTransport(new DefaultPaymentHttpTransport(http)).AddAirwallex().UseConfigurationStore(store).Build();
        PaymentBinding Publish(string login, int revision)
        {
            var options = Options(login);
            options.ApiKey = "rotated-" + revision;
            var binding = new PaymentBinding(Scope.Address(options.ProviderKey), "reg", PaymentProviders.Airwallex,
                options.ClientId, null, login);
            store.Set(new PaymentRegistration(binding, revision, MerchantState.Active, AirwallexPaymentProvider.Describe(options)),
                () => new AirwallexConfiguration(binding, revision, options));
            return binding;
        }

        var a = Publish("A", 1);
        var gateway = Start();
        var choice = await gateway.ResolveBindingAsync(Scope, a.ProviderKey,
            new CreatePaymentRequest { MerchantOrderId = "order", PaymentAttemptId = "attempt", Amount = Money.Hkd(100) });
        await gateway.QueryPaymentAsync(a, Query);
        Assert.Equal(a, Publish("A", 2));
        await gateway.CreatePaymentAsync(choice);
        Assert.Equal("rotated-2", handler.Requests[2].Headers["x-api-key"]);
        Assert.Equal("A", handler.Requests[2].Headers["x-login-as"]);

        var b = Publish("B", 3);
        var restarted = Start();
        foreach (var instance in new[] { gateway, restarted })
        {
            var mismatch = await Assert.ThrowsAsync<GlobalPayException>(() => instance.QueryPaymentAsync(a, Query));
            Assert.Equal("MERCHANT_BINDING_MISMATCH", mismatch.ProviderErrorCode);
            var retargeted = choice with { Binding = b, Request = choice.Request with { Binding = b } };
            var changed = await Assert.ThrowsAsync<GlobalPayException>(() => instance.CreatePaymentAsync(retargeted));
            // A warm resolver pins the old identity. After restart the reservation itself still protects the old order.
            Assert.Equal(instance == gateway ? "MERCHANT_BINDING_MISMATCH" : "PAYMENT_ROUTE_CHANGED", changed.ProviderErrorCode);
        }
        Assert.Equal(4, handler.Requests.Count);
        await restarted.QueryPaymentAsync(b, Query);
        Assert.Equal("B", handler.Requests[4].Headers["x-login-as"]);
    }
}
