using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using GlobalPay.Security;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MomoRefundQueryTests
{
    private static readonly QueryRefundRequest Query = new()
    {
        MerchantRefundId = "refund", ProviderRefundRequestId = "submit",
        ExpectedAmount = Money.Vnd(50000),
        Payment = new PaymentIdentifiers { ProviderKey = PaymentProviders.Momo, ProviderOrderId = "purchase" }
    };

    private static IPaymentGateway Build(HttpClient client) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddMomo(o => { o.PartnerCode = "p"; o.AccessKey = "a"; o.SecretKey = "s"; }).Build();

    private static RecordedHttpMessageHandler Respond(string json) => new((_, body, _) =>
    {
        using var data = JsonDocument.Parse(body);
        var root = data.RootElement;
        var id = root.GetProperty("requestId").GetString()!;
        Assert.NotEqual("submit", id);
        Assert.Equal("refund", root.GetProperty("orderId").GetString());
        var signature = CryptoHelper.ComputeHmacSha256Hex("s", $"accessKey=a&orderId=refund&partnerCode=p&requestId={id}");
        Assert.True(CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(signature, root.GetProperty("signature").GetString()!));
        return RecordedHttpMessageHandler.JsonResponse(json.Replace("QUERY", id));
    });

    [Theory]
    [InlineData(0, RefundStatus.Succeeded, 88)]
    [InlineData(1002, RefundStatus.Failed, 0)]
    [InlineData(7002, RefundStatus.Pending, 0)]
    [InlineData(43, RefundStatus.Pending, 0)]
    [InlineData(123456, RefundStatus.Pending, 0)]
    public async Task SelectsOnlyTheOriginalRefundAmongSeveral(int code, RefundStatus status, long transId)
    {
        var handler = Respond($$"""
            {"partnerCode":"p","requestId":"QUERY","orderId":"purchase","resultCode":0,"refundTrans":[
              {"orderId":"another","resultCode":0,"transId":90,"amount":30000},
              {"orderId":"refund","resultCode":{{code}},"transId":{{transId}},"amount":50000}]}
            """);
        using var client = new HttpClient(handler);
        var gateway = Build(client);
        var binding = await gateway.BindingAsync(PaymentProviders.Momo);
        var result = await gateway.QueryRefundAsync(binding, Query);
        Assert.Equal("/v2/gateway/api/refund/query", Assert.Single(handler.Requests).Uri.AbsolutePath);
        Assert.Equal(binding, result.Identifiers.Binding);
        Assert.Equal("submit", result.Identifiers.ProviderRefundRequestId);
        Assert.Equal(transId == 0 ? null : "88", result.Identifiers.ProviderRefundId);
        Assert.Equal(status, result.Status);
        Assert.Equal("0", result.RawStatusCode);
        Assert.Equal(code.ToString(), result.RawSubStatusCode);
        Assert.Equal(Query.ExpectedAmount, result.ConfirmedAmount);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(0, -1, false)]
    [InlineData(1002, 0, true)]
    [InlineData(1002, -1, false)]
    [InlineData(43, 0, false)]
    [InlineData(43, -1, true)]
    [InlineData(7002, 0, true)]
    [InlineData(123456, long.MinValue, false)]
    [InlineData(1002, 49999, true)]
    [InlineData(43, 50001, true)]
    public async Task ContradictoryMatchedAmountNeverBecomesMissing(int code, long amount, bool hasReservation)
    {
        var handler = Respond($$"""
            {"partnerCode":"p","requestId":"QUERY","orderId":"purchase","resultCode":0,"message":"private-details",
             "refundTrans":[{"orderId":"another","resultCode":0,"transId":11,"amount":50000},
                            {"orderId":"refund","resultCode":{{code}},"transId":88,"amount":{{amount}}}]}
            """);
        using var client = new HttpClient(handler);
        var gateway = Build(client);
        var binding = await gateway.BindingAsync(PaymentProviders.Momo);
        var error = await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryRefundAsync(binding,
            Query with { ExpectedAmount = hasReservation ? Query.ExpectedAmount : null }));
        Assert.Equal("INVALID_RESPONSE", error.ProviderErrorCode);
        IRefundConflictEvidence evidence = Assert.IsType<MomoRefundConflictException>(error.InnerException);
        Assert.Equal(Money.Vnd(amount), evidence.ObservedAmount);
        Assert.Equal("88", evidence.ObservedRefundId);
        Assert.Equal("0", evidence.RawStatusCode);
        Assert.Equal(code.ToString(), evidence.RawSubStatusCode);
        Assert.Equal(code switch { 0 => RefundStatus.Succeeded, 1002 => RefundStatus.Failed, _ => RefundStatus.Pending },
            evidence.ObservedStatus);
        Assert.Null(error.RawResponseBody);
        Assert.DoesNotContain("private-details", error.ToString());
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(1002, "", RefundStatus.Failed)]
    [InlineData(1002, ",\"amount\":null", RefundStatus.Failed)]
    [InlineData(43, "", RefundStatus.Pending)]
    [InlineData(43, ",\"amount\":null", RefundStatus.Pending)]
    public async Task MissingAmountOnNonSuccessDoesNotBorrowAnotherRefundsEvidence(
        int code, string amountField, RefundStatus status)
    {
        var handler = Respond($$"""
            {"partnerCode":"p","requestId":"QUERY","orderId":"purchase","resultCode":0,"refundTrans":[
              {"orderId":"other","resultCode":1002,"transId":0,"amount":-1},
              {"orderId":"refund","resultCode":{{code}},"transId":0{{amountField}}}]}
            """);
        using var client = new HttpClient(handler);
        var gateway = Build(client);
        var result = await gateway.QueryRefundAsync(await gateway.BindingAsync(PaymentProviders.Momo), Query);
        Assert.Equal(status, result.Status);
        Assert.Equal(code.ToString(), result.RawSubStatusCode);
        Assert.Null(result.ConfirmedAmount);
        Assert.Null(result.Identifiers.ProviderRefundId);
    }

    [Theory]
    [InlineData("""{"resultCode":43}""")]
    [InlineData("""{"partnerCode":"p","requestId":"QUERY","orderId":"refund","resultCode":0,"refundTrans":[]}""")]
    [InlineData("""{"partnerCode":"p","requestId":"QUERY","orderId":"refund","resultCode":0,"refundTrans":[{"orderId":"other","resultCode":0}]}""")]
    public async Task NoMatchingRefundRemainsUnresolved(string json)
    {
        using var client = new HttpClient(Respond(json));
        var gateway = Build(client);
        var result = await gateway.QueryRefundAsync(await gateway.BindingAsync(PaymentProviders.Momo), Query);
        Assert.Equal(RefundStatus.Pending, result.Status);
        Assert.Null(result.ConfirmedAmount);
        Assert.Null(result.Identifiers.ProviderRefundId);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"partnerCode":"other","requestId":"QUERY","orderId":"refund","resultCode":0,"refundTrans":[]}""")]
    [InlineData("""{"partnerCode":"p","requestId":"bad","orderId":"refund","resultCode":0,"refundTrans":[]}""")]
    [InlineData("""{"partnerCode":"p","requestId":"QUERY","orderId":"unrelated","resultCode":0,"refundTrans":[]}""")]
    [InlineData("""{"partnerCode":"p","requestId":"QUERY","orderId":"refund","resultCode":0}""")]
    public async Task RejectsMalformedOrMismatchedLookups(string json)
    {
        using var client = new HttpClient(Respond(json));
        var gateway = Build(client);
        var binding = await gateway.BindingAsync(PaymentProviders.Momo);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryRefundAsync(binding, Query));
    }

    [Theory]
    [InlineData("""{"orderId":"refund","resultCode":0,"transId":89,"amount":50000}""")]
    [InlineData("""{"orderId":"refund","resultCode":0,"transId":88,"amount":30000}""")]
    [InlineData("""{"orderId":"refund","resultCode":0,"amount":50000}""")]
    [InlineData("""{"orderId":"refund","transId":88,"amount":50000}""")]
    [InlineData("""{"orderId":"refund","resultCode":0},{"orderId":"refund","resultCode":1002}""")]
    [InlineData("""{"orderId":"refund","resultCode":0,"transId":88}""")]
    [InlineData("""{"orderId":"refund","resultCode":0,"transId":88,"amount":null}""")]
    public async Task UnknownOrConflictingDetailsCannotConfirmRefund(string details)
    {
        var handler = Respond($$"""{"partnerCode":"p","requestId":"QUERY","orderId":"refund","resultCode":0,"refundTrans":[{{details}}]}""");
        using var client = new HttpClient(handler);
        var gateway = Build(client);
        var binding = await gateway.BindingAsync(PaymentProviders.Momo);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.QueryRefundAsync(binding, Query with { ExpectedAmount = Money.Usd(1) }));
        Assert.Empty(handler.Requests);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryRefundAsync(binding, Query with { ProviderRefundId = "88" }));
    }
}
