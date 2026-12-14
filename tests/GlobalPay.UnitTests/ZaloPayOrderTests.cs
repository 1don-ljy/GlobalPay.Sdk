using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.ZaloPay;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ZaloPayOrderTests
{
    [Fact]
    public async Task LegacyAndExplicitOrderIdsResolveTheSameTransactionAcrossDays()
    {
        var now = new DateTimeOffset(2026, 12, 12, 16, 59, 0, TimeSpan.Zero);
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath switch
            {
                "/v2/create" => """{"return_code":1,"zp_trans_token":"123","order_url":"https://pay.example"}""",
                "/v2/query" => """{"return_code":1,"zp_trans_id":444,"amount":50000}""",
                "/v2/refund" => """{"return_code":1,"refund_id":555}""",
                _ => throw new InvalidOperationException()
            }));
        using var client = new HttpClient(handler);
        var provider = new ZaloPayPaymentProvider(new DefaultPaymentHttpTransport(client),
            new ZaloPayOptions { AppId = 42, Key1 = "k1", Key2 = "k2", UtcNow = () => now });
        var request = new CreatePaymentRequest { MerchantOrderId = "order", Amount = Money.Vnd(50000), PaymentAttemptId = "attempt" };
        var created = await provider.CreatePaymentAsync(request);
        Assert.Equal("123", created.NextAction.ClientSecret);
        Assert.Equal("123", created.ProviderTransactionId);
        Assert.Null(created.Identifiers!.ProviderTransactionId);
        Assert.Equal("261212_attempt", created.Identifiers.ProviderOrderId);
        Assert.Equal("order", created.Identifiers.MerchantOrderId);
        Assert.Contains("amount=50000", handler.Requests[0].Body);
        now = now.AddMinutes(2);
        var legacy = await provider.QueryPaymentAsync(new QueryPaymentRequest { MerchantOrderId = created.MerchantOrderId });
        var query = new QueryPaymentRequest { MerchantOrderId = "order", Payment = created.Identifiers, ExpectedAmount = request.Amount };
        var paid = await provider.QueryPaymentAsync(query);
        Assert.Equal(legacy.ProviderTransactionId, paid.Identifiers!.ProviderTransactionId);
        Assert.Equal("444", paid.Identifiers.ProviderTransactionId);
        Assert.All(handler.Requests, r => Assert.Contains("app_trans_id=261212_attempt", r.Body));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.QueryPaymentAsync(query with { ExpectedAmount = Money.Vnd(1) }));
        var refund = new RefundRequest
        {
            MerchantOrderId = "order", MerchantRefundId = "refund", RefundAmount = request.Amount,
            Payment = created.Identifiers, ProviderTransactionId = created.ProviderTransactionId
        };
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RefundAsync(refund));
        // Even a numeric checkout token must not silently disagree with the confirmed transaction.
        var before = handler.Requests.Count;
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RefundAsync(refund with { Payment = paid.Identifiers }));
        Assert.Equal(before, handler.Requests.Count);
        await provider.RefundAsync(refund with { Payment = paid.Identifiers, ProviderTransactionId = null });
        Assert.Contains("zp_trans_id=444", handler.Requests[^1].Body);

        WebhookRawContext Callback(int app, int type)
        {
            var data = $$"""{"app_id":{{app}},"app_trans_id":"261212_attempt","amount":50000,"zp_trans_id":444}""";
            var mac = ZaloPayPaymentProvider.ComputeWebhookMac("k2", data);
            return WebhookRawContext.FromUtf8($$"""{"data":{{JsonSerializer.Serialize(data, TestStringContext.Default.String)}},"mac":"{{mac}}","type":{{type}}}""");
        }
        var evt = await provider.VerifyAndParseWebhookAsync(Callback(42, 1));
        Assert.Equal(paid.Identifiers.ProviderOrderId, evt.Identifiers!.ProviderOrderId);
        Assert.Equal("444", evt.Identifiers.ProviderTransactionId);
        await Assert.ThrowsAsync<WebhookSignatureException>(() => provider.VerifyAndParseWebhookAsync(Callback(41, 1)));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.VerifyAndParseWebhookAsync(Callback(42, 2)));
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal partial class TestStringContext : System.Text.Json.Serialization.JsonSerializerContext { }
