using System.Net;
using System.Text;
using GlobalPay;
using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;

try
{
#if NET6_0
    Check(Environment.Version.Major == 6, "expected .NET 6 runtime");
#elif NET10_0
    Check(Environment.Version.Major == 10, "expected .NET 10 runtime");
#endif
    Console.WriteLine($"Running on .NET {Environment.Version}");
    using var client = new HttpClient(new RecordedChannel());
    var limited = new MomoPaymentProvider(new DefaultPaymentHttpTransport(client, new PaymentHttpOptions
    {
        MaxResponseBytes = 8
    }), new MomoOptions { PartnerCode = "p", AccessKey = "a", SecretKey = "s" });
    try
    {
        await limited.QueryPaymentAsync(new QueryPaymentRequest { MerchantOrderId = "order" });
        throw new InvalidOperationException("Oversized response accepted.");
    }
    catch (PaymentApiException error) when (error.ProviderErrorCode == "RESPONSE_TOO_LARGE" && error.RawResponseBody == null) { }

    var builder = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client));
    Configure(builder);
    await Exercise(builder.Build());

    var services = new ServiceCollection();
    Configure(services.AddGlobalPay());
    services.AddHttpClient(GlobalPayServiceCollectionExtensions.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => new RecordedChannel());
    using var sp = services.BuildServiceProvider();
    await Exercise(sp.GetRequiredService<IPaymentGateway>());
    await ExerciseCache(client);
    var standalone = new SmokeStore();
    var external = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
        .AddAirwallex().AddAirwallexWebhookManagement().AddMomo().AddZaloPay().UseConfigurationStore(standalone).Build();
    await ExerciseExternal(external, standalone);

    var store = new SmokeStore();
    var dynamicServices = new ServiceCollection();
    dynamicServices.AddScoped(_ => store);
    dynamicServices.AddGlobalPay().AddAirwallex().AddAirwallexWebhookManagement()
        .AddMomo().AddZaloPay().UseConfigurationStore<SmokeStore>();
    dynamicServices.AddHttpClient(GlobalPayServiceCollectionExtensions.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => new RecordedChannel());
    using var dynamicRoot = dynamicServices.BuildServiceProvider(validateScopes: true);
    await ExerciseExternal(dynamicRoot.GetRequiredService<IPaymentGateway>(), store);
    await CapabilitySmoke.Run();
    await AirwallexRecoverySmoke.Run();
    foreach (var channel in new[] { "airwallex", "momo", "zalopay" })
    {
        string saved = "";
        await RefundRecoverySmoke.Submit(channel, value => saved = value);
        await RefundRecoverySmoke.Recover(channel, saved);
    }
    Console.WriteLine("PASS PrepareRefundAsync, lost responses and refund recovery on all three channels");
    foreach (var channel in new[] { "momo", "zalopay" })
    {
        string saved = "";
        await VietnamRecoverySmoke.Submit(channel, value => saved = value);
        await VietnamRecoverySmoke.Recover(channel, saved);
    }
    Console.WriteLine("PASS FindPaymentAsync on all three channels, lost responses, restored identifiers and Vietnam midnight");
    Console.WriteLine("PASS Airwallex scoped login, lost response, restored binding, merchant lookup, signed metadata and capture checks");
    Console.WriteLine("PASS standalone + DI, cache diagnostics, prefilter, eviction, fixed + dynamic, three channels, capabilities, rotation, capture and redirect recovery, payments, queries, refunds, signatures, configuration pages, subscriptions");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

static void Configure(IPaymentRegistrationBuilder builder) => builder
    .AddAirwallex(o =>
    {
        o.ClientId = "client"; o.ApiKey = "key"; o.WebhookSecret = "secret"; o.OnBehalfOfAccountId = "acct";
        o.WebhookTimestampTolerance = TimeSpan.FromMinutes(3);
        o.WebhookManagement = new AirwallexWebhookCredentials("admin", "admin-key");
    })
    .AddAirwallexWebhookManagement()
    .AddMomo(o => { o.PartnerCode = "p"; o.AccessKey = "a"; o.SecretKey = "s"; })
    .AddZaloPay(o => { o.AppId = 42; o.Key1 = "k1"; o.Key2 = "k2"; o.EnableInternationalCard = true; });

static void Check(bool pass, string step)
{
    if (!pass) throw new InvalidOperationException($"Smoke assertion failed at {step}");
}

static async Task RejectChange(IPaymentGateway gateway, PaymentSelection original, CreatePaymentRequest modified)
{
    try
    {
        await gateway.CreatePaymentAsync(original with { Request = modified });
        throw new InvalidOperationException("Modified payment terms were accepted.");
    }
    catch (GlobalPayException error) when (error.ProviderErrorCode == "PAYMENT_ROUTE_CHANGED") { }
}

static async Task ExerciseCache(HttpClient client)
{
    var store = new SmokeStore();
    var traces = new List<PaymentCacheTrace>();
    var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
        .AddAirwallex().AddMomo().AddZaloPay().UseConfigurationStore(store, new PaymentResolverOptions
        {
            MaxEntries = 1, MetadataLifetime = TimeSpan.FromMinutes(5), OnCacheResolved = traces.Add
        }).Build();
    var scope = new PaymentScope(PaymentScope.DefaultTenant, true, new[] { PaymentProviders.Momo, PaymentProviders.ZaloPay });
    var report = await gateway.GetPaymentMethodsReportAsync(scope, new AvailablePaymentMethodsQuery { TransactionCurrency = Currency.USD });
    Check(report.IsComplete && report.PrefilteredCount == 2 && report.Methods.Count == 0 && traces.Count == 0,
        "static currency prefilter");
    var row = await gateway.GetRegistrationAsync(scope, PaymentProviders.Momo);
    await gateway.GetAvailablePaymentMethodsAsync(row.Binding);
    await gateway.GetAvailablePaymentMethodsAsync(row.Binding);
    Check(traces.Last().MetadataHit && traces.Last().ProviderHit && store.Loads == 1, "cache diagnostics");
    await gateway.GetRegistrationAsync(scope, PaymentProviders.ZaloPay);
    Check(traces.Last().CapacityEvictions == 1, "bounded eviction");
}

static async Task ExerciseExternal(IPaymentGateway gateway, SmokeStore store)
{
    await gateway.ValidateConfigurationAsync();
    await Exercise(gateway);
    Check(store.Loads == 3, "one load per channel");
    var scope = new PaymentScope(PaymentScope.DefaultTenant, true);
    var merchant = await gateway.GetRegistrationAsync(scope, PaymentProviders.Airwallex);
    store.Revision++;
    ((IMerchantCacheInvalidator)gateway).Invalidate(merchant.Binding.Address, store.Revision);
    var rotated = await gateway.GetCapabilitiesAsync(merchant.Binding);
    Check(rotated.Revision == store.Revision && rotated.Supports(PaymentCapability.QueryBanks) && store.Loads == 3,
        "metadata-only discovery after rotation");
    await gateway.GetAirwallexBanksAsync(merchant.Binding, "bank");
    Check(store.Loads == 4, "merchant rotation");
}

static async Task Exercise(IPaymentGateway gateway)
{
    var scope = new PaymentScope(PaymentScope.DefaultTenant, true);
    var registrations = await gateway.ListRegistrationsAsync(scope);
    Check(registrations.Count == 3, "registration");
    var selected = await gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria { WalletBrand = "momo" },
        new CreatePaymentRequest { MerchantOrderId = "o", Amount = Money.Vnd(50000) });
    Check(selected.Binding.ProviderKey == PaymentProviders.Momo, "routing");
    Check((await gateway.GetPaymentMethodsReportAsync(scope)).IsComplete, "methods");
    var aw = (await gateway.GetRegistrationAsync(scope, PaymentProviders.Airwallex)).Binding;
    var zalo = (await gateway.GetRegistrationAsync(scope, PaymentProviders.ZaloPay)).Binding;
    Check((await gateway.GetAirwallexBanksAsync(aw, "bank")).Single().BankName == "test", "banks");

    foreach (var registration in registrations)
    {
        var binding = registration.Binding;
        var key = binding.ProviderKey;
        var capabilities = await gateway.GetCapabilitiesAsync(binding);
        Check(capabilities.Binding == binding && capabilities.Revision == registration.Revision &&
            capabilities.Supports(PaymentCapability.CreatePayment | PaymentCapability.QueryPayment |
                PaymentCapability.FindPayment | PaymentCapability.PrepareRefund | PaymentCapability.Refund |
                PaymentCapability.QueryRefund | PaymentCapability.VerifyPaymentNotification | PaymentCapability.QueryPaymentMethods) &&
            capabilities.Supports(PaymentCapability.ManageWebhooks | PaymentCapability.QueryBanks |
                PaymentCapability.VerifyRefundNotification) == (key == PaymentProviders.Airwallex) &&
            capabilities.Supports(PaymentCapability.ConfirmPayment) == (key == PaymentProviders.Momo) &&
            capabilities.Supports(PaymentCapability.GenerateOrderId | PaymentCapability.GenerateRefundRequestId |
                PaymentCapability.ValidateRefund) == (key == PaymentProviders.ZaloPay), "bound capability discovery");
        var value = key == PaymentProviders.Airwallex ? Money.Usd(50) : Money.Vnd(50000);
        var choice = await gateway.ResolveBindingAsync(scope, key, new CreatePaymentRequest
        {
            MerchantOrderId = "order", PaymentAttemptId = "order", Amount = value,
            ReturnUrl = key == PaymentProviders.ZaloPay ? null : "https://merchant.example/return",
            ProviderOptions = key == PaymentProviders.Momo
                ? new MomoPaymentOptions { AutoCapture = false }
                : key == PaymentProviders.ZaloPay
                    ? new ZaloPayPaymentOptions { EmbedDataJson = """{"redirecturl":"https://merchant.example/return"}""" }
                    : null,
            PreferredMethod = key == PaymentProviders.ZaloPay ? PaymentMethodType.Card : PaymentMethodType.Any
        });
        Check(choice.Binding == binding && !string.IsNullOrEmpty(choice.Request.SelectionFingerprint), "prepared terms");
        await RejectChange(gateway, choice, choice.Request with { Description = "changed" });
        await RejectChange(gateway, choice, choice.Request with { Metadata = new Dictionary<string, string> { ["k"] = "v" } });
        if (key == PaymentProviders.Airwallex || key == PaymentProviders.ZaloPay)
            await RejectChange(gateway, choice, choice.Request with { CustomerId = "other" });
        if (key == PaymentProviders.ZaloPay)
        {
            Check(!string.IsNullOrEmpty(choice.Request.ProviderOrderId), "app_trans_id");
            Check(choice.Request.ReturnUrl == "https://merchant.example/return", "prepared redirect");
            await RejectChange(gateway, choice, choice.Request with
            {
                ProviderOptions = new ZaloPayPaymentOptions { EmbedDataJson = """{"redirecturl":"https://other.example/"}""" }
            });
            choice = choice with { Request = choice.Request with { ProviderOptions = null } };
        }
        if (key == PaymentProviders.Momo)
            await RejectChange(gateway, choice, choice.Request with { ProviderOptions = null });
        var order = await gateway.CreatePaymentAsync(choice);
        Check(order.Identifiers?.Binding == binding, "bound identifiers");
        Check(order.Status == PaymentStatus.RequiresAction && order.NextAction.ActionType != NextActionType.None, "action");
        var query = new QueryPaymentRequest { MerchantOrderId = "order", Payment = order.Identifiers, ExpectedAmount = value };
        var paid = await gateway.QueryPaymentAsync(binding, query);
        var found = await gateway.FindPaymentAsync(binding, query);
        Check(found?.Identifiers == paid.Identifiers && found?.Status == paid.Status && found.Amount == value,
            "bound lookup matches ID query");
        if (key == PaymentProviders.Momo)
        {
            Check(order.Authorization == null && paid.Authorization?.ProviderAuthorizationId == "77" &&
                paid.Status == PaymentStatus.Authorized && paid.Identifiers!.ProviderTransactionId == null, "hold");
            var command = new MomoConfirmationRequest
            {
                Authorization = paid, Action = MomoConfirmationAction.Capture, RequestId = "capture-1"
            };
            paid = await gateway.ConfirmMomoPaymentAsync(binding, command);
            try
            {
                await gateway.ConfirmMomoPaymentAsync(binding, command with
                {
                    Action = MomoConfirmationAction.Cancel, RequestId = "cancel-1"
                });
                throw new InvalidOperationException("Conflicting MoMo decision was accepted.");
            }
            catch (GlobalPayException ex) when (ex.ProviderErrorCode == "MOMO_CONFIRMATION_RESERVED") { }
            Check(paid.Authorization == null && paid.Identifiers!.ProviderTransactionId == "77", "capture");
        }
        Check(paid.Status == PaymentStatus.Succeeded && paid.Amount == value, "payment");
        if (key == PaymentProviders.Airwallex) Check(paid.CapturedAmount == value, "captured amount");
        var reserved = new RefundRequest
        {
            Binding = binding, Payment = paid.Identifiers, MerchantOrderId = "order",
            MerchantRefundId = "r", RefundAmount = value
        };
        reserved = await gateway.PrepareRefundAsync(binding, reserved);
        var saved = reserved.ProviderRefundRequestId ?? throw new InvalidOperationException("Missing refund request ID.");
        Check(reserved.Binding == binding, "original refund binding");
        if (key == PaymentProviders.ZaloPay)
            Check(reserved == await gateway.PrepareZaloPayRefundAsync(binding, reserved), "legacy refund preparation");
        var refund = await gateway.RefundAsync(binding, reserved);
        Check(saved == refund.Identifiers!.ProviderRefundRequestId, "reserved refund request ID");
        if (key == PaymentProviders.ZaloPay)
        {
            Check(refund.Status == RefundStatus.Pending, "refund acceptance");
            var status = await gateway.QueryRefundAsync(binding,
                new QueryRefundRequest
                {
                    Binding = binding, MerchantRefundId = "r", ProviderRefundRequestId = saved,
                    Payment = paid.Identifiers, ExpectedAmount = value
                });
            Check(status.Status == RefundStatus.Succeeded && status.ConfirmedAmount == null &&
                status.Identifiers.Payment == paid.Identifiers, "refund query retains original payment");
        }
        else
        {
            Check(refund.Status == RefundStatus.Succeeded, "refund");
            var queried = await gateway.QueryRefundAsync(binding, new QueryRefundRequest
            {
                MerchantRefundId = "r", ProviderRefundRequestId = refund.Identifiers!.ProviderRefundRequestId,
                ProviderRefundId = refund.Identifiers.ProviderRefundId, ExpectedAmount = value, Payment = paid.Identifiers
            });
            Check(queried.Status == RefundStatus.Succeeded && queried.ConfirmedAmount == value, "refund retrieval");
        }
    }

    try
    {
        await gateway.QueryRefundAsync(selected.Binding, new QueryRefundRequest
        {
            MerchantRefundId = "invalid-amount", ProviderRefundRequestId = "saved", ExpectedAmount = Money.Vnd(50000)
        });
        throw new InvalidOperationException("MoMo accepted a failed refund with a zero amount.");
    }
    catch (PaymentProtocolException ex) when (ex.InnerException is IRefundConflictEvidence evidence)
    {
        Check(evidence.ObservedAmount == Money.Vnd(0) && evidence.RawSubStatusCode == "1002" &&
            evidence.ObservedRefundId == null, "MoMo refund conflict");
    }

    const string momo = """
        {"partnerCode":"p","orderId":"o","requestId":"id","amount":50000,"orderInfo":"info","orderType":"wallet",
        "transId":77,"resultCode":0,"message":"ok","payType":"qr","responseTime":123,"extraData":"",
        "signature":"398ecd21f290d12afbbbdee3bda60b6c166a3b04cd1dfd39adffb32538f739e5"}
        """;
    var m = ((PaymentNotification)await gateway.VerifyNotificationAsync(selected.Binding, WebhookRawContext.FromUtf8(momo))).Payment;
    Check(m.PaymentStatus == PaymentStatus.Succeeded && m.ProviderKey == PaymentProviders.Momo, "MoMo IPN");

    const string data = """{"app_id":42,"app_trans_id":"261212_o","amount":50000,"zp_trans_id":77}""";
    var mac = ZaloPayPaymentProvider.ComputeWebhookMac("k2", data);
    var envelope = $"{{\"data\":\"{data.Replace("\"", "\\\"")}\",\"mac\":\"{mac}\",\"type\":1}}";
    var z = ((PaymentNotification)await gateway.VerifyNotificationAsync(zalo, WebhookRawContext.FromUtf8(envelope))).Payment;
    Check(z.ProviderKey == PaymentProviders.ZaloPay && z.Amount == Money.Vnd(50000), "ZaloPay callback");

    const string intent = """
        {"id":"e","name":"payment_intent.succeeded","accountId":"acct","data":{"object":{"id":"pi","connected_account_id":"acct","merchant_order_id":"order","status":"SUCCEEDED","currency":"USD","amount":50,"captured_amount":50}}}
        """;
    var payment = ((PaymentNotification)await gateway.VerifyNotificationAsync(aw, Signed(intent))).Payment;
    Check(payment.PaymentStatus == PaymentStatus.Succeeded && payment.Amount == Money.Usd(50), "Airwallex payment");
    var partial = ((PaymentNotification)await gateway.VerifyNotificationAsync(aw,
        Signed(intent.Replace("\"captured_amount\":50", "\"captured_amount\":40")))).Payment;
    Check(partial.PaymentStatus == PaymentStatus.Pending && partial.Amount == Money.Usd(50) &&
        partial.CapturedAmount == Money.Usd(40), "partial capture");
    const string settled = """
        {"id":"rf","name":"refund.settled","accountId":"acct","data":{"object":{"id":"r","connected_account_id":"acct","payment_intent_id":"pi","status":"SETTLED","currency":"USD","amount":50}}}
        """;
    var notification = await gateway.VerifyNotificationAsync(aw, Signed(settled));
    Check(notification is RefundNotification { RefundStatus: RefundStatus.Succeeded }, "Airwallex refund");
    try
    {
        await gateway.VerifyNotificationAsync(aw, Signed(settled.Replace("\"connected_account_id\":\"acct\"", "\"connected_account_id\":\"other\"")));
        throw new InvalidOperationException("Airwallex refund accepted a different connected account.");
    }
    catch (PaymentProtocolException) { }
    Check(await gateway.VerifyNotificationAsync(aw, Signed("""{"id":"u","name":"account.updated","account_id":"acct"}"""))
        is UnsupportedNotification, "unsupported webhook");
    Check(m.RecommendedAckStatusCode == 204 && m.RecommendedAckBody == "" &&
        z.RecommendedAckStatusCode == 200 && payment.RecommendedAckStatusCode == 200, "channel acknowledgements");

    var created = await gateway.CreateAirwallexWebhookAsync(aw, new AirwallexCreateWebhookRequest
    {
        RequestId = "setup", Version = "2022-11-11", Events = new[] { "payment_intent.succeeded" },
        Url = "https://merchant.example/hooks/one"
    });
    Check(created.GetSigningSecret() == "test-signing-key", "subscription secret");
    var read = await gateway.GetAirwallexWebhookAsync(aw, created.Id);
    Check(read.Url == created.Url, "read subscription");
    var list = await gateway.ListAirwallexWebhooksAsync(aw, pageSize: 1);
    Check(list.Items.Single().Id == created.Id && list.PageAfter == "next", "subscription page");
    var moved = await gateway.UpdateAirwallexWebhookUrlAsync(aw, created.Id, created.Url + "2");
    Check(moved.Url == created.Url + "2", "update subscription");
    Check(await gateway.DeleteAirwallexWebhookAsync(aw, created.Id), "delete subscription");
}

static WebhookRawContext Signed(string json)
{
    var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
    return WebhookRawContext.FromUtf8(json, new Dictionary<string, string>
    {
        ["x-timestamp"] = time,
        ["x-signature"] = AirwallexPaymentProvider.ComputeWebhookSignature("secret", time, Encoding.UTF8.GetBytes(json))
    });
}

internal sealed class RecordedChannel : HttpMessageHandler
{
    private static string RefundLookup(string body)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var query = doc.RootElement.GetProperty("requestId").GetString();
        if (doc.RootElement.GetProperty("orderId").GetString() == "invalid-amount")
            return $$"""{"partnerCode":"p","requestId":"{{query}}","orderId":"invalid-amount","resultCode":0,"refundTrans":[{"orderId":"invalid-amount","resultCode":1002,"amount":0,"transId":0}]}""";
        return $$"""{"partnerCode":"p","requestId":"{{query}}","orderId":"r","resultCode":0,"refundTrans":[{"orderId":"r","resultCode":0,"amount":50000,"transId":88}]}""";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
        var path = request.RequestUri!.AbsolutePath;
        if (path.StartsWith("/api/v1/pa/", StringComparison.Ordinal) && request.Headers.GetValues("x-on-behalf-of").Single() != "acct")
            throw new InvalidOperationException("Missing account binding.");

        const string hook = """
            {"id":"wh_a","url":"https://merchant.example/hooks/one","secret":"test-signing-key",
             "events":["payment_intent.succeeded"],"request_id":"setup","version":"2022-11-11"}
            """;
        if (path.StartsWith("/api/v1/webhooks", StringComparison.Ordinal) &&
            request.Headers.Authorization?.Parameter != "admin-bearer")
            throw new InvalidOperationException("Missing management authorization.");
        string json = path switch
        {
            "/api/v1/authentication/login" when request.Headers.GetValues("x-client-id").Single() == "admin"
                => """{"token":"admin-bearer"}""",
            "/api/v1/authentication/login" => """{"token":"bearer"}""",
            "/api/v1/webhooks/create" or "/api/v1/webhooks/wh_a" => hook,
            "/api/v1/webhooks" => "{\"items\":[" + hook + "],\"page_after\":\"next\"}",
            "/api/v1/webhooks/wh_a/update" => hook.Replace("hooks/one", "hooks/one2"),
            "/api/v1/webhooks/wh_a/delete" => """{"id":"wh_a","deleted":true}""",
            "/api/v1/pa/config/payment_method_types" => """{"has_more":false,"items":[{"name":"card"}]}""",
            "/api/v1/pa/config/banks" => """{"has_more":false,"items":[{"bank_name":"test"}]}""",
            "/api/v1/pa/payment_intents/create" => """{"id":"pi","merchant_order_id":"order","status":"REQUIRES_PAYMENT_METHOD","client_secret":"sdk","currency":"USD","amount":50}""",
            "/api/v1/pa/payment_intents/pi" => """{"id":"pi","merchant_order_id":"order","status":"SUCCEEDED","currency":"USD","amount":50,"captured_amount":50}""",
            "/api/v1/pa/refunds/create" or "/api/v1/pa/refunds/rf" => """{"id":"rf","request_id":"r","payment_intent_id":"pi","status":"SETTLED","currency":"USD","amount":50}""",
            "/v2/gateway/api/create" when body.Contains("\"autoCapture\":false") => """{"resultCode":0,"orderId":"order","requestId":"order","amount":50000,"payUrl":"https://pay"}""",
            "/v2/gateway/api/query" => """{"resultCode":9000,"orderId":"order","transId":77,"amount":50000}""",
            "/v2/gateway/api/confirm" when body.Contains("\"requestType\":\"capture\"") =>
                """{"partnerCode":"p","requestId":"capture-1","requestType":"capture","resultCode":0,"orderId":"order","transId":77,"amount":50000}""",
            "/v2/gateway/api/refund/query" => RefundLookup(body),
            "/v2/gateway/api/refund" => """{"resultCode":0,"orderId":"r","requestId":"r","transId":88,"amount":50000}""",
            "/v2/create" when body.Contains("international_card") &&
                Uri.UnescapeDataString(body).Contains("\"redirecturl\":\"https://merchant.example/return\"") => """{"return_code":1,"order_url":"https://pay","zp_trans_token":"token"}""",
            "/v2/query" => """{"return_code":1,"zp_trans_id":777,"amount":50000}""",
            "/v2/refund" => """{"return_code":1,"refund_id":888}""",
            "/v2/query_refund" => """{"return_code":1}""",
            _ => throw new InvalidOperationException($"Unexpected channel request {path}")
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
