using GlobalPay.Http;
using GlobalPay.Providers.ZaloPay;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class DynamicZaloPayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundIdentifiersSupportReservationsAndRefundReconciliationAcrossRotation(bool external)
    {
        var binding = new PaymentBinding(new PaymentAddress("t", true, new PaymentProviderKey("shop")),
            "id1", PaymentProviders.ZaloPay, "42");
        var now = new DateTimeOffset(2026, 12, 12, 16, 59, 0, TimeSpan.Zero);
        var options = new ZaloPayOptions
        {
            ProviderKey = binding.ProviderKey, AppId = 42, Key1 = "k1", Key2 = "k2",
            DefaultCallbackUrl = "https://merchant.example/notify/1", UtcNow = () => now
        };
        var handler = new RecordedHttpMessageHandler((request, _, _) => RecordedHttpMessageHandler.JsonResponse(
            request.RequestUri!.AbsolutePath switch
            {
                "/v2/create" => """{"return_code":1,"zp_trans_token":"token","order_url":"https://pay.example"}""",
                "/v2/query" => """{"return_code":1,"zp_trans_id":444,"amount":50000}""",
                "/v2/refund" => """{"return_code":1,"refund_id":555}""",
                "/v2/query_refund" => """{"return_code":1,"refund_id":555}""",
                _ => throw new InvalidOperationException()
            }));
        using var client = new HttpClient(handler);
        var store = new TestMerchantStore();
        var builder = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client));
        if (external)
        {
            store.Set(new PaymentRegistration(binding, 1, MerchantState.Active, ZaloPayPaymentProvider.Describe(options)),
                () => new ZaloPayConfiguration(binding, 1, options));
            builder.AddZaloPay().UseConfigurationStore(store);
        }
        else builder.AddZaloPay(binding, options);
        var gateway = builder.Build();
        var id = await gateway.GenerateZaloPayOrderIdAsync(binding, "attempt");
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = "o", PaymentAttemptId = "attempt", ProviderOrderId = id, Amount = Money.Vnd(50000)
        };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            gateway.CreatePaymentAsync(binding, request with { ProviderOrderId = null }));
        Assert.Empty(handler.Requests);
        var created = await gateway.CreatePaymentAsync(binding, request);
        var paid = await gateway.QueryPaymentAsync(binding, new QueryPaymentRequest
        {
            MerchantOrderId = "o", Payment = created.Identifiers, ExpectedAmount = request.Amount
        });
        var refundId = await gateway.GenerateZaloPayRefundRequestIdAsync(binding, "r");
        var refund = new RefundRequest
        {
            MerchantOrderId = "o", MerchantRefundId = "r", ProviderRefundRequestId = refundId,
            RefundAmount = request.Amount, Payment = paid.Identifiers
        };
        var missing = refund with { ProviderRefundRequestId = null };
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ValidateZaloPayRefundAsync(binding, missing));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.RefundAsync(binding, missing));
        Assert.Equal(2, handler.Requests.Count);
        await gateway.ValidateZaloPayRefundAsync(binding, refund);
        var result = await gateway.RefundAsync(binding, refund);
        Assert.Equal(RefundStatus.Pending, result.Status);
        Assert.Equal(binding, result.Identifiers!.Binding);
        if (external)
        {
            options.Key1 = "rotated";
            store.Set(new PaymentRegistration(binding, 2, MerchantState.Draining, ZaloPayPaymentProvider.Describe(options)),
                () => new ZaloPayConfiguration(binding, 2, options));
            await Assert.ThrowsAsync<GlobalPayException>(() => gateway.GenerateZaloPayOrderIdAsync(binding, "new"));
        }
        else
        {
            now = now.AddMinutes(2);
            Assert.Equal("261212_42_r", refundId);
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.ValidateZaloPayRefundAsync(binding, refund));
        }
        var final = await gateway.QueryRefundAsync(binding, new QueryRefundRequest
        {
            Binding = binding, MerchantRefundId = "r", ProviderRefundRequestId = refundId, ProviderRefundId = "555"
        });
        Assert.Equal(RefundStatus.Succeeded, final.Status);
        Assert.Equal(binding, final.Identifiers.Binding);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Contains("m_refund_id=" + refundId, handler.Requests[3].Body);
        Assert.Equal(external ? 2 : 0, store.Loads);
    }
}
