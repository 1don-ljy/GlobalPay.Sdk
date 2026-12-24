using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;

internal sealed record SavedRefund(RefundIdentifiers Ids, long MinorUnits, string Currency);

[JsonSerializable(typeof(SavedRefund))]
internal partial class SavedRefundJson : JsonSerializerContext { }

// Shared by independent process, package, trimmed and native consumers.
internal static class RefundRecoverySmoke
{
    private const string AirRefund = """
        {"id":"rf","request_id":"refund","payment_intent_id":"intent","status":"SETTLED",
         "connected_account_id":"store","amount":50000,"currency":"VND","metadata":{"merchant_refund_id":"refund"}}
        """;

    private static IPaymentGateway Start(HttpClient http, bool restarted)
    {
        var now = new DateTimeOffset(2026, 12, 12, 16, 59, 0, TimeSpan.Zero);
        return new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddAirwallex(new AirwallexOptions
            {
                ClientId = "client", ApiKey = restarted ? "rotated" : "key", LoginAsAccountId = "login",
                OnBehalfOfAccountId = "store", WebhookSecret = "secret", WebhookTimestampTolerance = TimeSpan.FromMinutes(5)
            })
            .AddMomo(new MomoOptions { PartnerCode = "partner", AccessKey = "a", SecretKey = restarted ? "rotated" : "s" })
            .AddZaloPay(new ZaloPayOptions
            {
                AppId = 42, Key1 = restarted ? "rotated" : "k1", Key2 = "k2",
                UtcNow = () => restarted ? now.AddMinutes(2) : now
            }).Build();
    }

    public static async Task Submit(string channel, Action<string> save)
    {
        var handler = new Channel(channel, submitting: true);
        using var http = new HttpClient(handler);
        var gateway = Start(http, false);
        var binding = (await gateway.GetRegistrationAsync(new PaymentScope(PaymentScope.DefaultTenant, true),
            new PaymentProviderKey(channel))).Binding;
        var request = await gateway.PrepareRefundAsync(binding, new RefundRequest
        {
            MerchantOrderId = "order", MerchantRefundId = "refund", RefundAmount = Money.Vnd(50000),
            Payment = new PaymentIdentifiers
            {
                ProviderKey = binding.ProviderKey, Binding = binding, AccountId = binding.AccountId, MerchantOrderId = "order",
                ProviderOrderId = channel == "airwallex" ? "intent" : "261212_order",
                ProviderTransactionId = channel == "airwallex" ? null : "123"
            }
        });
        var ids = new RefundIdentifiers
        {
            ProviderKey = binding.ProviderKey, Binding = request.Binding, Payment = request.Payment,
            MerchantRefundId = request.MerchantRefundId, ProviderRefundRequestId = request.ProviderRefundRequestId!
        };
        Check(handler.Calls == 0 && ids.Binding == binding &&
            ids.ProviderRefundRequestId == (channel == "zalopay" ? "261212_42_refund" : "refund"));
        save(JsonSerializer.Serialize(new SavedRefund(ids, request.RefundAmount.ToMinorUnits(), request.RefundAmount.Currency.Code),
            SavedRefundJson.Default.SavedRefund));
        try
        {
            await gateway.RefundAsync(binding, request);
            throw new InvalidOperationException("Expected a lost refund response.");
        }
        catch (PaymentApiException ex) when (ex.ProviderErrorCode == "TIMEOUT" && handler.RefundCalls == 1) { }
    }

    public static async Task Recover(string channel, string saved)
    {
        var row = JsonSerializer.Deserialize(saved, SavedRefundJson.Default.SavedRefund)!;
        var ids = row.Ids;
        var binding = ids.Binding!;
        Check(binding == ids.Payment!.Binding && binding.ProviderKey == new PaymentProviderKey(channel));
        var handler = new Channel(channel, submitting: false);
        using var http = new HttpClient(handler);
        var gateway = Start(http, true);
        var query = new QueryRefundRequest
        {
            Binding = binding, Payment = ids.Payment, MerchantRefundId = ids.MerchantRefundId,
            ProviderRefundRequestId = ids.ProviderRefundRequestId, ExpectedAmount = Money.FromMinor(row.MinorUnits, new Currency(row.Currency))
        };
        if (channel == "airwallex")
        {
            try
            {
                await gateway.QueryRefundAsync(binding, query);
                throw new InvalidOperationException("Expected a missing refund ID.");
            }
            catch (ArgumentException) when (handler.Calls == 0) { }

            // The host links a verified notification before requesting a known Airwallex refund.
            string body = """{"id":"evt","name":"refund.settled","account_id":"store","data":{"object":""" + AirRefund + "}}";
            string time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            var raw = WebhookRawContext.FromUtf8(body, new Dictionary<string, string>
            {
                ["x-timestamp"] = time,
                ["x-signature"] = AirwallexPaymentProvider.ComputeWebhookSignature("secret", time, Encoding.UTF8.GetBytes(body))
            });
            var notice = (RefundNotification)await gateway.VerifyNotificationAsync(binding, raw);
            Check(notice.ProviderOrderId == ids.Payment.ProviderOrderId && notice.MerchantRefundId == ids.MerchantRefundId &&
                notice.ProviderRefundRequestId == ids.ProviderRefundRequestId && notice.Amount == query.ExpectedAmount);
            query = query with { ProviderRefundId = notice.ProviderRefundId };
        }

        var result = await gateway.QueryRefundAsync(binding, query);
        Check(result.Status == RefundStatus.Succeeded && result.ConfirmedAmount == query.ExpectedAmount &&
            result.Identifiers == (ids with { ProviderRefundId = channel == "airwallex" ? "rf" : "88" }) && handler.RefundCalls == 1);
    }

    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidOperationException("Unexpected refund, identity or recovery request.");
    }

    private sealed class Channel(string channel, bool submitting) : HttpMessageHandler
    {
        internal int Calls;
        internal int RefundCalls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var path = request.RequestUri!.AbsolutePath;
            if (channel == "airwallex" && path == "/api/v1/authentication/login")
            {
                Check(request.Headers.GetValues("x-login-as").Single() == "login");
                return Reply("""{"token":"token"}""");
            }

            RefundCalls++;
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            string reply;
            switch (channel)
            {
                case "airwallex":
                    Check(request.Headers.GetValues("x-on-behalf-of").Single() == "store");
                    Check(submitting
                        ? path == "/api/v1/pa/refunds/create" && body.Contains("\"request_id\":\"refund\"")
                        : path == "/api/v1/pa/refunds/rf" && request.Method == HttpMethod.Get);
                    reply = AirRefund;
                    break;
                case "momo":
                    using (var doc = JsonDocument.Parse(body))
                    {
                        string id = doc.RootElement.GetProperty("requestId").GetString()!;
                        Check(doc.RootElement.GetProperty("orderId").GetString() == "refund");
                        Check(submitting ? path == "/v2/gateway/api/refund" && id == "refund"
                            : path == "/v2/gateway/api/refund/query" && id != "refund");
                        reply = """
                            {"requestId":"QUERY","partnerCode":"partner","orderId":"refund","resultCode":0,
                             "refundTrans":[{"orderId":"refund","resultCode":0,"amount":50000,"transId":88}]}
                            """.Replace("QUERY", id);
                    }
                    break;
                default:
                    Check(path == (submitting ? "/v2/refund" : "/v2/query_refund") &&
                        body.Split('&').Contains("m_refund_id=261212_42_refund"));
                    reply = """{"return_code":1,"m_refund_id":"261212_42_refund","amount":50000,"refund_id":88}""";
                    break;
            }
            if (submitting) throw new TimeoutException();
            return Reply(reply);
        }

        private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }
}
