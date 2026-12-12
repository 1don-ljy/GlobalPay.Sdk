using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class DynamicMomoTests
{
    [Fact]
    public async Task ExternalMomoPinsCallbackAndUsesOriginalProductAndSettlementForRefunds()
    {
        var binding = new PaymentBinding(new PaymentAddress("tenant", true, new PaymentProviderKey("shop")),
            "id", PaymentProviders.Momo, "p");
        var options = new MomoOptions
        {
            ProviderKey = binding.ProviderKey, PartnerCode = "p", AccessKey = "a", SecretKey = "s",
            DefaultIpnUrl = "https://merchant.example/ipn/1"
        };
        var store = new TestMerchantStore();
        var snapshot = new MomoConfiguration(binding, 1, options);
        store.Set(new PaymentRegistration(binding, 1, MerchantState.Active, MomoPaymentProvider.Describe(options)), () => snapshot);
        options.PartnerCode = "wrong";
        Assert.Throws<ArgumentException>(() => new MomoConfiguration(binding, 2, options));
        var handler = new RecordedHttpMessageHandler((req, json, _) =>
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal("p", root.GetProperty("partnerCode").GetString());
            string id = root.GetProperty("requestId").GetString()!;
            string order = root.GetProperty("orderId").GetString()!;
            if (order == "refund") Assert.Equal(777, root.GetProperty("transId").GetInt64());
            else Assert.Equal("attempt", order);
            var extra = "\"transId\":777";
            if (req.RequestUri!.AbsolutePath.EndsWith("/create"))
            {
                Assert.Equal("https://merchant.example/ipn/1", root.GetProperty("ipnUrl").GetString());
                extra = "\"payUrl\":\"https://pay.example\"";
            }
            return RecordedHttpMessageHandler.JsonResponse(
                $$"""{"partnerCode":"p","orderId":"{{order}}","requestId":"{{id}}","amount":50000,"resultCode":0,{{extra}}}""");
        });
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo().UseConfigurationStore(store).Build();
        var request = new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "attempt", Amount = Money.Vnd(50000) };
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreatePaymentAsync(binding, request with
        {
            NotifyUrl = "https://other.example/ipn"
        }));
        var selection = await gateway.ResolveBindingAsync(new PaymentScope("tenant", true),
            new PaymentRouteCriteria { WalletBrand = "momo" }, request);
        var created = await gateway.CreatePaymentAsync(selection.Binding, selection.Request);
        var paid = await gateway.QueryPaymentAsync(binding, new QueryPaymentRequest
        {
            MerchantOrderId = "o", Payment = created.Identifiers, ExpectedAmount = request.Amount
        });
        Assert.Equal("captureWallet", paid.Identifiers!.PaymentMethodCode);
        var refund = await gateway.RefundAsync(binding, new RefundRequest
        {
            Payment = paid.Identifiers, MerchantOrderId = "o", MerchantRefundId = "refund", RefundAmount = request.Amount
        });
        Assert.Equal(RefundStatus.Succeeded, refund.Status);
        Assert.IsType<PaymentNotification>(await gateway.VerifyNotificationAsync(binding, MomoProtocolTests.Ipn(0)));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => gateway.VerifyNotificationAsync(binding, MomoProtocolTests.Ipn(0, "q")));
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(1, store.Loads);
    }
}
