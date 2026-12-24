using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;

// Offline consumer fixture, also exercised through the released package shape on .NET 6 and 10.
// Business types, reservation storage and fulfillment decisions belong to the test host.
internal sealed record RecoveryOrder(PaymentBinding Binding, string Order, string Type, string Number,
    string Attempt, string Request, decimal Amount, string Currency);

[JsonSerializable(typeof(RecoveryOrder))]
internal partial class RecoveryJson : JsonSerializerContext { }

internal static class AirwallexRecoverySmoke
{
    private static AirwallexOptions Options() => new()
    {
        ClientId = "shared", ApiKey = "key", LoginAsAccountId = "A",
        WebhookAccountId = "A", WebhookSecret = "test-secret", WebhookTimestampTolerance = TimeSpan.FromMinutes(5)
    };

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Unexpected Airwallex recovery evidence.");
    }

    public static async Task Run()
    {
        foreach (var (type, prefix) in new[] { ("dye", "DYE"), ("recharge", "RCH"), ("low_consume", "LC") })
        {
            string saved = "", item = "";
            await Create(prefix + "_57001", type, value => saved = value, value => item = value);
            foreach (bool callback in new[] { false, true })
            {
                Require(await Observe(saved, item, callback) == "int_a");
                Require(await Observe(saved, item.Replace(type, "unknown"), callback) == null);
                Require(await Observe(saved, item.Replace("\"order_no\"", "\"missing\""), callback) == null);
                Require(await Observe(saved, item.Replace("\"captured_amount\":100", "\"captured_amount\":80"), callback) == null);
            }
        }
    }

    public static async Task Create(string order, string type, Action<string> reserve, Action<string> accept,
        bool waitForDeadline = false)
    {
        var channel = new Channel
        {
            Accept = accept, WaitForDeadline = waitForDeadline, Order = order, Type = type
        };
        using var http = new HttpClient(channel);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http,
            new PaymentHttpOptions { Timeout = TimeSpan.FromSeconds(1) })).AddAirwallex(Options()).Build();
        var selection = await gateway.ResolveBindingAsync(new PaymentScope(PaymentScope.DefaultTenant, true),
            PaymentProviders.Airwallex, new CreatePaymentRequest
            {
                MerchantOrderId = order, Amount = Money.Hkd(100), PaymentAttemptId = "local", ProviderRequestId = "stable",
                Metadata = new Dictionary<string, string> { ["order_type"] = type, ["order_no"] = "57001" }
            });
        var request = selection.Request;
        var row = new RecoveryOrder(selection.Binding, order, type, "57001", request.PaymentAttemptId!,
            request.ProviderRequestId!, request.Amount.Amount, request.Amount.Currency.Code);
        reserve(JsonSerializer.Serialize(row, RecoveryJson.Default.RecoveryOrder));
        try
        {
            await gateway.CreatePaymentAsync(selection);
            throw new InvalidOperationException("Expected lost creation response.");
        }
        catch (PaymentApiException ex) when (ex.ProviderErrorCode == "TIMEOUT") { }
        Require(channel.Creates == 1 && channel.Logins == 1);
    }

    // A fresh gateway has no access to the submitting process's provider cache, token or selection.
    public static async Task<string?> Observe(string saved, string item, bool callback)
    {
        var row = JsonSerializer.Deserialize(saved, RecoveryJson.Default.RecoveryOrder)!;
        var binding = row.Binding;
        Require(binding.LoginAsAccountId == "A");
        var expected = Money.FromMajorExact(row.Amount, new Currency(row.Currency));
        var channel = new Channel { Item = item, Order = row.Order };
        using var http = new HttpClient(channel);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(binding, Options(), MerchantState.Draining).Build();

        string? Match(PaymentIdentifiers? ids, PaymentStatus status, Money amount, Money? captured,
            IReadOnlyDictionary<string, string>? metadata) =>
            ids?.Binding == binding && ids.MerchantOrderId == row.Order && ids.ProviderRequestId == row.Request &&
            status == PaymentStatus.Succeeded && amount == expected && captured == expected &&
            metadata != null && metadata.TryGetValue("order_type", out var type) && type == row.Type &&
            metadata.TryGetValue("order_no", out var number) && number == row.Number ? ids.ProviderOrderId : null;

        if (callback)
        {
            string body = """{"id":"event","account_id":"A","name":"payment_intent.succeeded","data":{"object":""" + item + "}}";
            string time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            var raw = WebhookRawContext.FromUtf8(body, new Dictionary<string, string>
            {
                ["x-timestamp"] = time,
                ["x-signature"] = AirwallexPaymentProvider.ComputeWebhookSignature("test-secret", time, Encoding.UTF8.GetBytes(body))
            });
            var payment = ((PaymentNotification)await gateway.VerifyNotificationAsync(binding, raw)).Payment;
            Require(channel.Logins == 0 && channel.Creates == 0);
            return Match(payment.Identifiers, payment.PaymentStatus, payment.Amount, payment.CapturedAmount, payment.Metadata);
        }

        var query = new QueryPaymentRequest
        {
            MerchantOrderId = row.Order, ExpectedAmount = expected,
            Payment = new PaymentIdentifiers
            {
                Binding = binding, ProviderKey = binding.ProviderKey, AccountId = binding.AccountId,
                MerchantOrderId = row.Order, PaymentAttemptId = row.Attempt, ProviderRequestId = row.Request
            }
        };
        var result = await gateway.FindAirwallexPaymentByMerchantOrderIdAsync(binding, query);
        Require(channel.Logins == 1 && channel.Creates == 0 && channel.Lists == 1 && result?.Identifiers?.PaymentAttemptId == row.Attempt);
        return result == null ? null : Match(result.Identifiers, result.Status, result.Amount, result.CapturedAmount, result.Metadata);
    }

    private sealed class Channel : HttpMessageHandler
    {
        internal string Order = "";
        internal string Type = "";
        internal string? Item;
        internal Action<string>? Accept;
        internal bool WaitForDeadline;
        internal int Creates, Logins, Lists;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Require(uri.Host == "api.sandbox.airwallex.com");
            if (uri.AbsolutePath == "/api/v1/authentication/login")
            {
                Require(request.Headers.GetValues("x-login-as").Single() == "A");
                Logins++;
                return Json("""{"token":"token-A"}""");
            }
            Require(request.Headers.Authorization?.Parameter == "token-A" && !request.Headers.Contains("x-login-as"));
            if (uri.AbsolutePath == "/api/v1/pa/payment_intents/create" && request.Method == HttpMethod.Post)
            {
                Creates++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var root = body.RootElement;
                var metadata = root.GetProperty("metadata");
                Require(root.GetProperty("request_id").GetString() == "stable" &&
                    root.GetProperty("merchant_order_id").GetString() == Order && metadata.GetProperty("order_type").GetString() == Type &&
                    metadata.GetProperty("order_no").GetString() == "57001" && root.GetProperty("amount").GetDecimal() == 100 &&
                    root.GetProperty("currency").GetString() == "HKD");
                Accept!($$"""
                    {"id":"int_a","request_id":"stable","status":"SUCCEEDED","merchant_order_id":"{{Order}}",
                     "amount":100,"captured_amount":100,"currency":"HKD","metadata":{{metadata.GetRawText()}} }
                    """);
                if (WaitForDeadline) await Task.Delay(Timeout.Infinite, ct);
                throw new TimeoutException();
            }
            Require(request.Method == HttpMethod.Get && uri.PathAndQuery ==
                "/api/v1/pa/payment_intents?merchant_order_id=" + Order + "&page_size=2");
            Lists++;
            return Json("""{"has_more":false,"items":[""" + Item + "]}");
        }

        private static HttpResponseMessage Json(string value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(value) };
    }
}
