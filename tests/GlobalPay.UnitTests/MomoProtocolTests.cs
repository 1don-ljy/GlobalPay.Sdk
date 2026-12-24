using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MomoProtocolTests
{
    private static MomoPaymentProvider Create(HttpClient client) => new(new DefaultPaymentHttpTransport(client),
        new MomoOptions { PartnerCode = "p", AccessKey = "a", SecretKey = "s" });
    private static readonly CreatePaymentRequest Order = new() { MerchantOrderId = "o", Amount = Money.Vnd(50000) };
    private static readonly RefundRequest Refund = new()
    {
        MerchantOrderId = "o", MerchantRefundId = "r", ProviderTransactionId = "777", RefundAmount = Money.Vnd(50000)
    };

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"message\":\"ok\"}")]
    [InlineData("{\"resultCode\":\"0\"}")]
    [InlineData("{\"resultCode\":null}")]
    [InlineData("{\"resultCode\":0}")]
    [InlineData("{\"resultCode\":0,\"orderId\":\"o\",\"requestId\":\"o\",\"amount\":50000}")]
    [InlineData("{\"resultCode\":0,\"orderId\":\"x\",\"requestId\":\"bad\",\"amount\":50000,\"transId\":5,\"payUrl\":\"url\"}")]
    [InlineData("{\"resultCode\":0,\"orderId\":\"o\",\"amount\":50001,\"transId\":5}")]
    [InlineData("{\"resultCode\":0,\"orderId\":\"r\",\"requestId\":\"r\",\"amount\":50001,\"transId\":5}")]
    public async Task MissingOrMismatchedSuccessIsNeverConfirmed(string json)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(json));
        using var client = new HttpClient(handler);
        var provider = Create(client);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.CreatePaymentAsync(Order));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.QueryPaymentAsync(
            new QueryPaymentRequest { MerchantOrderId = "o", ExpectedAmount = Order.Amount }));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.RefundAsync(Refund));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(null, null, "r")]
    [InlineData(null, "legacy", "legacy")]
    [InlineData("reserved", null, "reserved")]
    public async Task PreparationPinsTheRequestSentToMomoWithoutCallingIt(string? reserved, string? legacy, string expected)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            $$"""{"partnerCode":"p","orderId":"r","requestId":"{{expected}}","resultCode":0,"amount":50000,"transId":88}"""));
        using var client = new HttpClient(handler);
        IPaymentGateway gateway = new PaymentGateway(new[] { Create(client) });
        var binding = await gateway.BindingAsync(PaymentProviders.Momo);
        var input = Refund with { ProviderRefundRequestId = reserved, IdempotencyKey = legacy };
        var prepared = await gateway.PrepareRefundAsync(binding, input);
        Assert.Equal(input with { Binding = binding, ProviderRefundRequestId = expected }, prepared);
        Assert.Empty(handler.Requests);
        var result = await gateway.RefundAsync(binding, prepared);
        Assert.Equal(expected, result.Identifiers!.ProviderRefundRequestId);
        using var payload = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.Equal(expected, payload.RootElement.GetProperty("requestId").GetString());
        Assert.Equal(777L, payload.RootElement.GetProperty("transId").GetInt64());
    }

    [Fact]
    public async Task PreparationRequiresTheSameSettlementProductAndLimitsAsSubmission()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException("Unexpected I/O"));
        using var client = new HttpClient(handler);
        var gateway = new PaymentGateway(new[] { Create(client) });
        var binding = await gateway.BindingAsync(PaymentProviders.Momo);
        var ids = new PaymentIdentifiers
        {
            ProviderKey = binding.ProviderKey, Binding = binding, MerchantOrderId = "o",
            ProviderOrderId = "purchase", ProviderRequestId = "777", PaymentMethodCode = "payWithATM"
        };
        var valid = Refund with { Payment = ids with { ProviderTransactionId = "777" } };
        foreach (var invalid in new[]
        {
            valid with { Payment = ids }, valid with { MerchantRefundId = "purchase" },
            valid with { ProviderTransactionId = "778" }, valid with { RefundAmount = Money.Vnd(9999) },
            valid with { ProviderOptions = new MomoPaymentOptions { RequestType = "captureWallet" } }
        })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => gateway.PrepareRefundAsync(binding, invalid));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => gateway.RefundAsync(binding, invalid));
        }
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.PrepareRefundAsync(binding, valid with { RefundAmount = Money.Hkd(10000) }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MerchantOrderAttemptAndRequestStayDistinctOnTheWire()
    {
        var handler = new RecordedHttpMessageHandler((req, json, _) =>
        {
            using var doc = JsonDocument.Parse(json);
            var body = doc.RootElement;
            Assert.Equal("attempt-2", body.GetProperty("orderId").GetString());
            string requestId = body.GetProperty("requestId").GetString()!;
            if (req.RequestUri!.AbsolutePath.EndsWith("/create", StringComparison.Ordinal))
            {
                Assert.Equal("request-2", requestId);
                return RecordedHttpMessageHandler.JsonResponse(
                    """{"orderId":"attempt-2","requestId":"request-2","amount":50000,"resultCode":0,"payUrl":"https://pay"}""");
            }
            string expected = MomoPaymentProvider.ComputeQuerySignature("a", "s", "attempt-2", "p", requestId);
            Assert.True(Security.CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expected, body.GetProperty("signature").GetString()));
            return RecordedHttpMessageHandler.JsonResponse(
                $$"""{"orderId":"attempt-2","requestId":"{{requestId}}","amount":50000,"resultCode":0,"transId":999}""");
        });
        using var client = new HttpClient(handler);
        var provider = Create(client);
        var create = await provider.CreatePaymentAsync(Order with { PaymentAttemptId = "attempt-2", ProviderRequestId = "request-2" });
        Assert.Equal("o", create.Identifiers!.MerchantOrderId);
        var paid = await provider.QueryPaymentAsync(new QueryPaymentRequest { MerchantOrderId = "o", Payment = create.Identifiers });
        Assert.Equal("999", paid.Identifiers!.ProviderTransactionId);
        Assert.Equal("request-2", paid.Identifiers.ProviderRequestId);
        Assert.Equal("o", paid.Identifiers.MerchantOrderId);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task NumericCreateIdCannotBecomeARefundTransactionInNewContract()
    {
        var handler = new RecordedHttpMessageHandler((req, json, _) =>
        {
            using var doc = JsonDocument.Parse(json);
            var body = doc.RootElement;
            string id = body.GetProperty("requestId").GetString()!;
            string order = body.GetProperty("orderId").GetString()!;
            long amount = body.TryGetProperty("amount", out var v) ? v.GetInt64() : 50000;
            if (order == "r") Assert.Equal(777, body.GetProperty("transId").GetInt64());
            else Assert.Equal("o", order);
            string extra = req.RequestUri!.AbsolutePath.EndsWith("/create", StringComparison.Ordinal)
                ? "\"payUrl\":\"https://pay.example\"" : "\"transId\":777";
            return RecordedHttpMessageHandler.JsonResponse(
                $$"""{"partnerCode":"p","orderId":"{{order}}","requestId":"{{id}}","amount":{{amount}},"resultCode":0,{{extra}}}""");
        });
        using var client = new HttpClient(handler);
        var provider = Create(client);
        var created = await provider.CreatePaymentAsync(Order with { IdempotencyKey = "123" });
        Assert.Equal(PaymentStatus.RequiresAction, created.Status);
        Assert.Equal("123", created.ProviderTransactionId);
        Assert.Null(created.Identifiers!.ProviderTransactionId);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RefundAsync(Refund with
        {
            Payment = created.Identifiers, ProviderTransactionId = created.ProviderTransactionId
        }));
        var paid = await provider.QueryPaymentAsync(new QueryPaymentRequest
        {
            MerchantOrderId = "o", Payment = created.Identifiers, ExpectedAmount = Order.Amount
        });
        Assert.Equal(PaymentStatus.Succeeded, paid.Status);
        Assert.Equal("777", paid.Identifiers!.ProviderTransactionId);
        var partial = await provider.RefundAsync(Refund with { Payment = paid.Identifiers, RefundAmount = Money.Vnd(10000) });
        Assert.Equal(RefundStatus.Succeeded, partial.Status);
        Assert.Equal(Money.Vnd(10000), partial.RefundAmount);
        Assert.Equal(RefundStatus.Succeeded, (await provider.RefundAsync(Refund)).Status);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Contains("\"amount\":50000", handler.Requests[0].Body);
        Assert.Contains("\"amount\":10000", handler.Requests[2].Body);
        Assert.Contains("\"amount\":50000", handler.Requests[3].Body);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1002, 0)]
    [InlineData(1002, -1)]
    [InlineData(43, 0)]
    [InlineData(43, -1)]
    [InlineData(7002, 49999)]
    public async Task RefundSubmissionRejectsExplicitInvalidOrDifferentAmounts(int code, long amount)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            $$"""{"partnerCode":"p","orderId":"r","requestId":"r","resultCode":{{code}},"amount":{{amount}},"transId":88}"""));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<PaymentProtocolException>(() => Create(client).RefundAsync(Refund));
        Assert.Equal("INVALID_RESPONSE", error.ProviderErrorCode);
        IRefundConflictEvidence evidence = Assert.IsType<MomoRefundConflictException>(error.InnerException);
        Assert.Equal(Money.Vnd(amount), evidence.ObservedAmount);
        Assert.Equal(code.ToString(), evidence.RawStatusCode);
        Assert.Null(evidence.RawSubStatusCode);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(1002, "null", RefundStatus.Failed)]
    [InlineData(1002, "50000", RefundStatus.Failed)]
    [InlineData(43, "null", RefundStatus.Pending)]
    [InlineData(43, "50000", RefundStatus.Pending)]
    public async Task NonSuccessfulSubmissionAllowsUnknownOrMatchingAmounts(int code, string amount, RefundStatus status)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            $$"""{"partnerCode":"p","orderId":"r","requestId":"r","resultCode":{{code}},"amount":{{amount}},"transId":0}"""));
        using var client = new HttpClient(handler);
        var result = await Create(client).RefundAsync(Refund);
        Assert.Equal(status, result.Status);
        Assert.Null(result.Identifiers!.ProviderRefundId);
        Assert.Equal(Refund.RefundAmount, result.RefundAmount);
    }

    [Theory]
    [InlineData(1001, PaymentStatus.Failed, RefundStatus.Failed)]
    [InlineData(7002, PaymentStatus.Pending, RefundStatus.Pending)]
    [InlineData(9000, PaymentStatus.Authorized, RefundStatus.Pending)]
    public async Task ExplicitBusinessResultsArePreserved(int code, PaymentStatus payment, RefundStatus refund)
    {
        using var client = new HttpClient(new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            code == 9000 ? """{"resultCode":9000,"orderId":"o","amount":50000,"transId":777}""" : $$"""{"resultCode":{{code}}}""")));
        var provider = Create(client);
        var result = await provider.QueryPaymentAsync(new QueryPaymentRequest { MerchantOrderId = "o" });
        Assert.Equal(payment, result.Status);
        Assert.Equal(code.ToString(), result.RawStatusCode);
        if (code != 9000) Assert.Equal(refund, (await provider.RefundAsync(Refund)).Status);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(40)]
    [InlineData(41)]
    [InlineData(42)]
    [InlineData(43)]
    [InlineData(887766)]
    public async Task InconclusiveResponseNeverClosesAnExistingOrderOrRefund(int code)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            RecordedHttpMessageHandler.JsonResponse($$"""{"resultCode":{{code}}}"""));
        using var client = new HttpClient(handler);
        var provider = Create(client);
        var query = new QueryPaymentRequest { MerchantOrderId = "o" };
        if (code is 10 or 42)
        {
            var error = await Assert.ThrowsAsync<GlobalPayException>(() => provider.QueryPaymentAsync(query));
            Assert.Equal(code.ToString(), error.ProviderErrorCode);
            await Assert.ThrowsAsync<GlobalPayException>(() => provider.CreatePaymentAsync(Order));
            await Assert.ThrowsAsync<GlobalPayException>(() => provider.RefundAsync(Refund));
        }
        else
        {
            var result = await provider.QueryPaymentAsync(query);
            Assert.Equal(PaymentStatus.Pending, result.Status);
            Assert.Equal(code.ToString(), result.RawStatusCode);
            Assert.Equal(PaymentStatus.Pending, (await provider.CreatePaymentAsync(Order)).Status);
            Assert.Equal(RefundStatus.Pending, (await provider.RefundAsync(Refund)).Status);
        }
        Assert.Equal(PaymentStatus.Pending, (await provider.VerifyAndParseWebhookAsync(Ipn(code))).PaymentStatus);
        Assert.Equal(3, handler.Requests.Count);
    }

    internal static WebhookRawContext Ipn(int code, string partner = "p")
    {
        string sig = MomoPaymentProvider.ComputeIpnSignature("a", "s", 50000, "", "ok", "o", "info", "wallet", partner, "qr", "id", 123, code, 77);
        return WebhookRawContext.FromUtf8($$"""
            {"partnerCode":"{{partner}}","orderId":"o","requestId":"id","amount":50000,"orderInfo":"info","orderType":"wallet",
            "transId":77,"resultCode":{{code}},"message":"ok","payType":"qr","responseTime":123,"extraData":"","signature":"{{sig}}"}
            """);
    }

    [Fact]
    public async Task SignedStatusChangesAreDistinctAndBoundToPartner()
    {
        using var client = new HttpClient();
        var provider = Create(client);
        var ids = new HashSet<string>();
        foreach (int code in new[] { 1000, 7000, 9000, 0 })
        {
            var evt = await provider.VerifyAndParseWebhookAsync(Ipn(code));
            Assert.True(ids.Add(evt.EventId));
            Assert.Equal("momo.payment." + evt.PaymentStatus.ToString().ToLowerInvariant(), evt.EventType);
        }
        await Assert.ThrowsAsync<WebhookSignatureException>(() => provider.VerifyAndParseWebhookAsync(Ipn(0, "other")));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => provider.VerifyAndParseWebhookAsync(
            WebhookRawContext.FromUtf8(Ipn(0).GetBodyAsUtf8String().Replace("\"resultCode\":0,", ""))));
    }
}
