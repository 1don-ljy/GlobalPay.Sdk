using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class SettlementCompatibilityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTypedSettlementIdsAssertTheQueryResult(bool momo)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(momo
            ? """{"orderId":"attempt","transId":222,"amount":50000,"resultCode":0}"""
            : """{"return_code":1,"amount":50000,"zp_trans_id":222}"""));
        using var client = new HttpClient(handler);
        var gateway = Gateway(client);
        var binding = await gateway.BindingAsync(momo ? PaymentProviders.Momo : PaymentProviders.ZaloPay);
        string order = momo ? "attempt" : "261215_attempt";
        var legacy = new QueryPaymentRequest
        {
            MerchantOrderId = order, ProviderTransactionId = "111", ExpectedAmount = Money.Vnd(50000)
        };
        var paid = await gateway.QueryPaymentAsync(binding, legacy);
        Assert.Equal(PaymentStatus.Succeeded, paid.Status);
        Assert.Equal("222", paid.Identifiers!.ProviderTransactionId);
        Assert.Equal(order, paid.Identifiers.ProviderOrderId);
        var typed = new QueryPaymentRequest
        {
            MerchantOrderId = "business", ExpectedAmount = legacy.ExpectedAmount,
            Payment = paid.Identifiers with { MerchantOrderId = "business" }
        };
        var again = await gateway.QueryPaymentAsync(binding, typed);
        Assert.Equal("222", again.Identifiers!.ProviderTransactionId);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryPaymentAsync(binding, typed with
        {
            Payment = typed.Payment with { ProviderTransactionId = "111" }
        }));
        Assert.Equal(3, handler.Requests.Count);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            gateway.QueryPaymentAsync(binding, typed with { ProviderTransactionId = "111" }));
        Assert.Equal(3, handler.Requests.Count);
        foreach (var request in handler.Requests)
        {
            if (momo)
            {
                using var body = JsonDocument.Parse(request.Body);
                Assert.Equal(order, body.RootElement.GetProperty("orderId").GetString());
                Assert.False(body.RootElement.TryGetProperty("transId", out _));
            }
            else Assert.Equal(order, System.Web.HttpUtility.ParseQueryString(request.Body)["app_trans_id"]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentifiedAttemptCannotFallBackToEarlierOrderWithTheSameAmount(bool momo)
    {
        string first = momo ? "business" : "261215_business";
        string second = momo ? "attempt2" : "261215_attempt2";
        var handler = new RecordedHttpMessageHandler((_, body, _) =>
        {
            var id = body.Contains(second) ? second : first;
            long transaction = id == first ? 111 : 222;
            return RecordedHttpMessageHandler.JsonResponse(momo
                ? $$"""{"orderId":"{{id}}","transId":{{transaction}},"amount":50000,"resultCode":0}"""
                : $$"""{"return_code":1,"amount":50000,"zp_trans_id":{{transaction}}}""");
        });
        using var client = new HttpClient(handler);
        var gateway = Gateway(client);
        var binding = await gateway.BindingAsync(momo ? PaymentProviders.Momo : PaymentProviders.ZaloPay);
        var attempt = new PaymentIdentifiers
        {
            Binding = binding, ProviderKey = binding.ProviderKey, MerchantOrderId = first, PaymentAttemptId = "attempt2"
        };
        var request = new QueryPaymentRequest { MerchantOrderId = first, Payment = attempt, ExpectedAmount = Money.Vnd(50000) };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => gateway.QueryPaymentAsync(binding, request));
        Assert.Equal(nameof(request.ProviderOrderId), error.ParamName);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.QueryPaymentAsync(binding, request with
        {
            Payment = attempt with { ProviderOrderId = second }, ProviderOrderId = first
        }));
        Assert.Empty(handler.Requests);
        foreach (var valid in new[] { request with { ProviderOrderId = second },
            request with { Payment = attempt with { ProviderOrderId = second } } })
        {
            var result = await gateway.QueryPaymentAsync(binding, valid);
            Assert.Equal("222", result.Identifiers!.ProviderTransactionId);
            Assert.Equal("attempt2", result.Identifiers.PaymentAttemptId);
        }
        var legacy = await gateway.QueryPaymentAsync(binding, request with { Payment = null });
        Assert.Equal("111", legacy.Identifiers!.ProviderTransactionId);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RefundNeverFallsBackToLegacyWhenPaymentIsPresent(bool momo, bool useTypedId)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(momo
            ? """{"orderId":"r","requestId":"r","amount":50000,"resultCode":0,"transId":333}"""
            : """{"return_code":1,"refund_id":333}"""));
        using var client = new HttpClient(handler);
        var gateway = Gateway(client);
        var binding = await gateway.BindingAsync(momo ? PaymentProviders.Momo : PaymentProviders.ZaloPay);
        var creation = new PaymentIdentifiers
        {
            ProviderKey = binding.ProviderKey, Binding = binding, MerchantOrderId = "order",
            ProviderOrderId = momo ? "attempt" : "261215_attempt", ProviderRequestId = "111"
        };
        var request = new RefundRequest
        {
            MerchantOrderId = "order", MerchantRefundId = "r", Payment = creation,
            ProviderTransactionId = "111", RefundAmount = Money.Vnd(50000),
            ProviderRefundRequestId = momo ? "r" : "261215_42_r"
        };
        var confirmed = creation with { ProviderTransactionId = "222" };
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.RefundAsync(binding, request));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.RefundAsync(binding, request with { Payment = confirmed }));
        Assert.Empty(handler.Requests);
        // Old clients can still send a verified settlement ID when there is no typed Payment.
        await gateway.RefundAsync(binding, request with
        {
            Payment = useTypedId ? confirmed : null, ProviderTransactionId = useTypedId ? null : "222"
        });
        Assert.Contains(momo ? "\"transId\":222" : "zp_trans_id=222", Assert.Single(handler.Requests).Body);
    }

    private static IPaymentGateway Gateway(HttpClient client) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo(new MomoOptions { PartnerCode = "p", AccessKey = "a", SecretKey = "s" })
            .AddZaloPay(new ZaloPayOptions
            {
                AppId = 42, Key1 = "k1", Key2 = "k2",
                UtcNow = () => new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero)
            }).Build();
}
