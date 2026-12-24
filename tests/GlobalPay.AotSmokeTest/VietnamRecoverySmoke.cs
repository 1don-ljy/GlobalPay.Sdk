using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;

[JsonSerializable(typeof(PaymentIdentifiers))]
internal partial class SavedLookupJson : JsonSerializerContext { }

// Test fixture shared by the package and restart tests. Both orders cost 50,000 VND.
internal static class VietnamRecoverySmoke
{
    private static readonly Money Price = Money.Vnd(50000);
    private static readonly DateTimeOffset BeforeMidnight = new(2026, 12, 12, 16, 59, 0, TimeSpan.Zero);

    private static IPaymentGateway Start(HttpClient http, bool restarting) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddMomo(new MomoOptions { PartnerCode = "partner", AccessKey = "a", SecretKey = "s" })
            .AddZaloPay(new ZaloPayOptions
            {
                AppId = 42, Key1 = "k1", Key2 = "k2",
                UtcNow = () => restarting ? BeforeMidnight.AddMinutes(2) : BeforeMidnight
            }).Build();

    public static async Task Submit(string channel, Action<string> save)
    {
        var handler = new Channel(channel, submitting: true);
        using var http = new HttpClient(handler);
        var gateway = Start(http, false);
        var selection = await gateway.ResolveBindingAsync(new PaymentScope(PaymentScope.DefaultTenant, true),
            new PaymentProviderKey(channel), new CreatePaymentRequest
            {
                MerchantOrderId = "business", PaymentAttemptId = "attempt", Amount = Price
            });
        var request = selection.Request;
        save(JsonSerializer.Serialize(new PaymentIdentifiers
        {
            Binding = selection.Binding, ProviderKey = selection.Binding.ProviderKey,
            MerchantOrderId = request.MerchantOrderId, PaymentAttemptId = request.PaymentAttemptId,
            ProviderOrderId = request.ProviderOrderId, ProviderRequestId = request.ProviderRequestId,
            PaymentMethodCode = request.PaymentMethodCode
        }, SavedLookupJson.Default.PaymentIdentifiers));

        try
        {
            await gateway.CreatePaymentAsync(selection);
            throw new InvalidOperationException("Expected an interrupted submission.");
        }
        catch (PaymentApiException ex) when (ex.ProviderErrorCode == "TIMEOUT" && handler.Calls == 1) { }
    }

    public static async Task Recover(string channel, string saved)
    {
        var original = JsonSerializer.Deserialize(saved, SavedLookupJson.Default.PaymentIdentifiers)!;
        var handler = new Channel(channel, submitting: false);
        using var http = new HttpClient(handler);
        var result = await Start(http, true).FindPaymentAsync(original.Binding!, new QueryPaymentRequest
        {
            MerchantOrderId = original.MerchantOrderId!, Payment = original, ExpectedAmount = Price
        });
        if (handler.Calls != 1 || result?.Status != PaymentStatus.Succeeded || result.Amount != Price ||
            result.Identifiers != original with { ProviderTransactionId = "123" })
            throw new InvalidOperationException("The restored query did not confirm the original payment.");
    }

    private sealed class Channel : HttpMessageHandler
    {
        private readonly bool _momo;
        private readonly bool _submitting;
        internal int Calls;

        internal Channel(string channel, bool submitting)
        {
            _momo = channel == "momo";
            _submitting = submitting;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var expected = (_momo ? "/v2/gateway/api/" : "/v2/") + (_submitting ? "create" : "query");
            var body = await request.Content!.ReadAsStringAsync(ct);
            bool correct;
            if (_momo)
            {
                using var json = JsonDocument.Parse(body);
                correct = json.RootElement.GetProperty("orderId").GetString() == "attempt" &&
                    json.RootElement.GetProperty("partnerCode").GetString() == "partner";
            }
            else
                correct = body.Split('&').Contains("app_trans_id=261212_attempt") && body.Split('&').Contains("app_id=42");
            if (!correct || request.RequestUri!.AbsolutePath != expected)
                throw new InvalidOperationException("Unexpected recovery request.");
            if (_submitting) throw new TimeoutException();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_momo
                    ? """{"resultCode":0,"orderId":"attempt","amount":50000,"transId":123}"""
                    : """{"return_code":1,"amount":50000,"zp_trans_id":123}""")
            };
        }
    }
}
