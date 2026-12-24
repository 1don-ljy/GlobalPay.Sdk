using System.Net;
using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static GlobalPay.UnitTests.RecordedHttpMessageHandler;

namespace GlobalPay.UnitTests;

public sealed class AirwallexLookupTests
{
    private const string Login = """{"token":"scoped"}""";
    private const string Item = """
        {"id":"int_a","request_id":"stable","merchant_order_id":"LC_57001","connected_account_id":"connected",
         "amount":100,"currency":"HKD","captured_amount":100,"status":"SUCCEEDED","metadata":{"order_type":"low_consume"}}
        """;
    private const string Empty = """{"items":[],"has_more":false}""";
    private static string Page(string value) => $$"""{"items":[{{value}}],"has_more":false}""";
    private static readonly PaymentBinding Shop = new(new PaymentAddress("tenant", true, new PaymentProviderKey("shop")),
        "reg", PaymentProviders.Airwallex, "client", "connected", "A");
    private static readonly QueryPaymentRequest Query = new()
    {
        MerchantOrderId = "LC_57001", ExpectedAmount = Money.Hkd(100),
        Payment = new PaymentIdentifiers
        {
            Binding = Shop, ProviderKey = Shop.ProviderKey, AccountId = Shop.AccountId, MerchantOrderId = "LC_57001",
            ProviderRequestId = "stable", PaymentAttemptId = "local", PaymentMethodCode = "card"
        }
    };
    private static AirwallexOptions Options() => new()
    {
        ClientId = "client", ApiKey = "key", ProviderKey = Shop.ProviderKey,
        OnBehalfOfAccountId = "connected", LoginAsAccountId = "A"
    };
    private static RecordedHttpMessageHandler Respond(string page) =>
        new((r, _, _) => JsonResponse(r.RequestUri!.AbsolutePath.EndsWith("/login") ? Login : page));
    private static IPaymentGateway Start(HttpClient http, MerchantState state = MerchantState.Active) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(Shop, Options(), state).Build();

    [Fact]
    public async Task BoundRecoveryWorksWithoutRegisteringAnyChannelOperations()
    {
        var handler = Respond(Page(Item));
        using var http = new HttpClient(handler);
        var provider = new AirwallexPaymentProvider(new DefaultPaymentHttpTransport(http), Options());
        IPaymentGateway gateway = new PaymentGateway(new[] { provider });
        var scope = new PaymentScope(PaymentScope.DefaultTenant, true);
        var binding = (await gateway.GetRegistrationAsync(scope, provider.ProviderKey)).Binding;
        var saved = Query.Payment! with { Binding = binding };

        var found = await gateway.FindPaymentAsync(binding, Query with { Payment = saved });

        Assert.Equal(saved with { ProviderOrderId = "int_a" }, found!.Identifiers);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/api/v1/pa/payment_intents", handler.Requests.Last().Uri.AbsolutePath);
    }

    [Fact]
    public async Task UnifiedLookupUsesListOnlyUntilTheIntentIsKnown()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => JsonResponse(req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/authentication/login" => Login,
            "/api/v1/pa/payment_intents" => Page(Item),
            "/api/v1/pa/payment_intents/int_a" => Item,
            _ => throw new InvalidOperationException()
        }));
        using var http = new HttpClient(handler);
        var gateway = Start(http, MerchantState.Draining);
        var found = await gateway.FindPaymentAsync(Shop, Query);
        Assert.NotNull(found);
        Assert.Equal(Query.Payment! with { ProviderOrderId = "int_a" }, found.Identifiers);
        Assert.Equal("low_consume", found.Metadata!["order_type"]);
        foreach (var request in new[]
        {
            Query with { Payment = found.Identifiers },
            Query with { ProviderOrderId = "int_a" }, Query with { ProviderTransactionId = "int_a" }
        })
            Assert.Equal(found.Identifiers, (await gateway.FindPaymentAsync(Shop, request))!.Identifiers);
        Assert.Equal(5, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(2), call => Assert.Equal("/api/v1/pa/payment_intents/int_a", call.Uri.AbsolutePath));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(401)]
    [InlineData(0)]
    public async Task IdFailureNeverFallsBackToAnotherIntent(int status)
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => req.RequestUri!.AbsolutePath.EndsWith("/login")
            ? JsonResponse(Login) : status == 0 ? throw new TimeoutException() : JsonResponse("{}", (HttpStatusCode)status));
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<PaymentApiException>(() =>
            Start(http).FindPaymentAsync(Shop, Query with { ProviderOrderId = "int_a" }));
        if (status == 0) Assert.Equal("TIMEOUT", error.ProviderErrorCode);
        else Assert.Equal(status, error.HttpStatusCode);
        Assert.Equal(2, handler.Requests.Count);
        Assert.EndsWith("/int_a", handler.Requests.Last().Uri.AbsolutePath);
    }

    [Fact]
    public async Task UnifiedLookupPreservesAmbiguityAndRequiresEvidenceForTheSavedAttempt()
    {
        var handler = Respond(Page(Item + "," + Item));
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        foreach (var ids in new[]
        {
            Query.Payment! with { ProviderRequestId = null }, Query.Payment! with { ProviderTransactionId = "stable" }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.FindPaymentAsync(Shop, Query with { Payment = ids }));
        Assert.Empty(handler.Requests);
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.FindPaymentAsync(Shop, Query));
        Assert.Equal("AIRWALLEX_PAYMENT_AMBIGUOUS", error.ProviderErrorCode);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ReadmeFieldsKeepTheOriginalLoginAccountAcrossLostResponseAndLaterIdQuery()
    {
        var handler = Respond(Page(Item));
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        var selection = await gateway.ResolveBindingAsync(new PaymentScope(Shop.Address.TenantId, true), Shop.ProviderKey,
            new CreatePaymentRequest
            {
                MerchantOrderId = Query.MerchantOrderId, PaymentAttemptId = "local", ProviderRequestId = "stable",
                Amount = Money.Hkd(100), PaymentMethodCode = "card"
            });
        var before = SavedPayment.BeforeDispatch(selection);
        Assert.Equal(Query, before.Restore());
        var found = await Start(http).FindPaymentAsync(Shop, before.Restore());
        var after = SavedPayment.Save(found!.Identifiers!, Money.Hkd(100));
        Assert.Equal(before with { OrderId = "int_a" }, after);
        Assert.Equal(found.Identifiers, after.Restore().Payment);
    }

    [Fact]
    public async Task EncodesOneFilterPreservesBindingAndAllowsIdQueryOnDrainingMerchant()
    {
        const string order = "x &page_size=9+?/#香%";
        var item = Item.Replace(Query.MerchantOrderId, order);
        var handler = new RecordedHttpMessageHandler((r, _, _) => JsonResponse(r.RequestUri!.AbsolutePath switch
        {
            "/api/v1/authentication/login" => Login,
            "/api/v1/pa/payment_intents" => Page(item),
            "/api/v1/pa/payment_intents/int_a" => item,
            _ => throw new InvalidOperationException()
        }));
        using var http = new HttpClient(handler);
        var gateway = Start(http, MerchantState.Draining);
        var req = Query with { MerchantOrderId = order, Payment = Query.Payment! with { MerchantOrderId = order } };
        var result = await gateway.FindPaymentAsync(Shop, req);
        Assert.NotNull(result);
        Assert.Equal(Shop.ProviderKey, result.ProviderKey);
        Assert.Equal(PaymentStatus.Succeeded, result.Status);
        Assert.Equal(req.Payment! with { ProviderOrderId = "int_a" }, result.Identifiers);
        Assert.Equal("low_consume", result.Metadata!["order_type"]);
        var confirmed = await gateway.QueryPaymentAsync(Shop, req with { Payment = result.Identifiers });
        Assert.Equal(result.Identifiers, confirmed.Identifiers);
        var login = handler.Requests[0];
        Assert.Equal("A", login.Headers["x-login-as"]);
        var list = handler.Requests[1];
        Assert.Equal("/api/v1/pa/payment_intents?merchant_order_id=x%20%26page_size%3D9%2B%3F%2F%23%E9%A6%99%25&page_size=2",
            list.Uri.PathAndQuery);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(1), call =>
        {
            Assert.Equal(HttpMethod.Get, call.Method);
            Assert.Equal("Bearer scoped", call.Headers["Authorization"]);
            Assert.Equal("connected", call.Headers["x-on-behalf-of"]);
            Assert.False(call.Headers.ContainsKey("x-login-as"));
            Assert.Empty(call.Body);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoryRegistrationSupportsEmptyThenVisibleThenRevokedWithoutRecreating(bool hasSavedAttempt)
    {
        var store = new TestMerchantStore();
        void Set(int revision, MerchantState state) => store.Set(
            new PaymentRegistration(Shop, revision, state, AirwallexPaymentProvider.Describe(Options())),
            () => new AirwallexConfiguration(Shop, revision, Options()));
        Set(1, MerchantState.Draining);
        int reads = 0;
        var handler = new RecordedHttpMessageHandler((r, _, _) => JsonResponse(
            r.RequestUri!.AbsolutePath.EndsWith("/login") ? Login : ++reads == 1 ? Empty : Page(Item)));
        using var http = new HttpClient(handler);
        var services = new ServiceCollection();
        services.AddSingleton<IPaymentHttpTransport>(new DefaultPaymentHttpTransport(http));
        services.AddScoped(_ => store);
        services.AddGlobalPay().AddAirwallex().UseConfigurationStore<TestMerchantStore>();
        using var sp = services.BuildServiceProvider(validateScopes: true);
        var gateway = sp.GetRequiredService<IPaymentGateway>();
        var request = hasSavedAttempt ? Query : Query with { Payment = null };
        Task<PaymentResult?> Find() => gateway.FindPaymentAsync(Shop, request);
        Assert.Null(await Find());
        var found = (await Find())!.Identifiers!;
        Assert.Equal("int_a", found.ProviderOrderId);
        Assert.Equal(Shop, found.Binding);
        Assert.Equal(request.Payment?.ProviderRequestId, found.ProviderRequestId);
        Assert.Equal(request.Payment?.PaymentAttemptId, found.PaymentAttemptId);
        Set(2, MerchantState.Revoked);
        Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(Find)).ProviderErrorCode);
        Assert.Equal(2, reads);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task MerchantOrderAloneDoesNotManufactureRequestOrSettlementEvidence()
    {
        var handler = Respond(Page(Item.Replace("stable", "later-operation").Replace("100,\"status\"", "80,\"status\"")
            .Replace(",\"metadata\":{\"order_type\":\"low_consume\"}", "")));
        using var http = new HttpClient(handler);
        var result = await Start(http).FindPaymentAsync(Shop,
            new QueryPaymentRequest { MerchantOrderId = Query.MerchantOrderId });
        Assert.NotNull(result);
        Assert.Equal(Shop, result.Identifiers!.Binding);
        Assert.Null(result.Identifiers.ProviderRequestId);
        Assert.Null(result.Identifiers.ProviderTransactionId);
        Assert.Null(result.Metadata);
        Assert.Equal(PaymentStatus.Pending, result.Status);
        Assert.Equal(Money.Hkd(80), result.CapturedAmount);
        Assert.Equal(NextActionType.None, result.NextAction.ActionType);
    }

    [Theory]
    [InlineData("""{"has_more":true,"items":[]}""")]
    [InlineData("""{"has_more":true,"items":[{}]}""")]
    [InlineData("""{"has_more":false,"items":[{},{}]}""")]
    [InlineData("two-matches")]
    public async Task NeverSelectsTheFirstOfMultiplePossibleAttempts(string page)
    {
        var handler = Respond(page == "two-matches" ? Page(Item + "," + Item.Replace("int_a", "int_b")) : page);
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<GlobalPayException>(() =>
            Start(http).FindPaymentAsync(Shop, Query));
        Assert.Equal("AIRWALLEX_PAYMENT_AMBIGUOUS", ex.ProviderErrorCode);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"has_more":false}""")]
    [InlineData("""{"has_more":false,"items":null}""")]
    [InlineData("""{"has_more":false,"items":[null]}""")]
    [InlineData("""{"has_more":false,"items":{},"items":[]}""")]
    [InlineData("""{"has_more":false,"items":[{}],"items":[]}""")]
    [InlineData("""{"has_more":null,"items":[]}""")]
    [InlineData("""{"has_more":true,"HAS_MORE":false,"items":[]}""")]
    [InlineData("""{"has_more":"false","items":[]}""")]
    public async Task MalformedOrIncompleteIsNeverAnEmptyPage(string page)
    {
        var handler = Respond(page);
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<PaymentProtocolException>(() =>
            Start(http).FindPaymentAsync(Shop, Query));
        Assert.Equal("INVALID_RESPONSE", ex.ProviderErrorCode);
    }

    [Theory]
    [InlineData("LC_57001", "LC_57002")]
    [InlineData("int_a", " ")]
    [InlineData("stable", "later")]
    [InlineData("request_id", "omitted")]
    [InlineData("\"connected\"", "\"other\"")]
    [InlineData("amount\":100", "amount\":90")]
    [InlineData("HKD", "USD")]
    [InlineData("SUCCEEDED", "")]
    [InlineData("\"metadata\":", "\"metadata\":null,\"metadata\":")]
    [InlineData("\"low_consume\"", "null")]
    public async Task RejectsWrongOrInsufficientEvidence(string before, string after)
    {
        var handler = Respond(Page(Item.Replace(before, after)));
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<PaymentProtocolException>(() =>
            Start(http).FindPaymentAsync(Shop, Query));
    }

    [Fact]
    public async Task ConflictsAreRejectedBeforeLoginAndIdQueryKeepsItsContract()
    {
        var handler = Respond(Empty);
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        var ids = Query.Payment!;
        var other = new PaymentBinding(Shop.Address, Shop.RegistrationId, Shop.ChannelKey, Shop.MerchantId, Shop.AccountId, "B");
        Task<PaymentResult?> Find(QueryPaymentRequest req) => gateway.FindPaymentAsync(Shop, req);
        foreach (var req in new[]
        {
            Query with { Payment = ids with { Binding = other } },
            Query with { Payment = ids with { AccountId = null } },
            Query with { Payment = ids with { ProviderKey = PaymentProviders.Momo } },
            Query with { ProviderOptions = new AirwallexPaymentOptions { OnBehalfOfAccountId = "B" } }
        })
            Assert.Equal("MERCHANT_BINDING_MISMATCH", (await Assert.ThrowsAsync<GlobalPayException>(() => Find(req))).ProviderErrorCode);
        foreach (var req in new[]
        {
            Query with { MerchantOrderId = " " }, Query with { ProviderOrderId = " " },
            Query with { ProviderOrderId = "int_a", ProviderTransactionId = "int_b" },
            Query with { ProviderOrderId = "int_a", Payment = ids with { ProviderOrderId = "int_b" } },
            Query with { Payment = ids with { MerchantOrderId = "other" } },
            Query with { Payment = ids with { ProviderRequestId = null } }, Query with { Payment = ids with { ProviderRequestId = "" } }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => Find(req));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.QueryPaymentAsync(Shop, Query));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gateway.FindPaymentAsync(Shop, Query, new CancellationToken(true)));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(401, 2)]
    [InlineData(403, 1)]
    [InlineData(0, 1)]
    public async Task FailuresAreDistinctNoReplayAndOnlyRejectedBearerIsEvicted(int status, int expectedLogins)
    {
        int reads = 0;
        var handler = new RecordedHttpMessageHandler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/login")) return JsonResponse(Login);
            if (++reads > 1) return JsonResponse(Page(Item));
            if (status == 0) throw new TimeoutException();
            return JsonResponse("{}", (HttpStatusCode)status);
        });
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        Task<PaymentResult?> Find() => gateway.FindPaymentAsync(Shop, Query);
        var ex = await Assert.ThrowsAsync<PaymentApiException>(Find);
        if (status == 0) Assert.Equal("TIMEOUT", ex.ProviderErrorCode);
        else Assert.Equal(status, ex.HttpStatusCode);
        Assert.Equal(1, reads);
        Assert.Equal("int_a", (await Find())!.Identifiers!.ProviderOrderId);
        Assert.Equal(expectedLogins, handler.Requests.Count(r => r.Headers.ContainsKey("x-api-key")));
        Assert.Equal(2, reads);
    }
}
