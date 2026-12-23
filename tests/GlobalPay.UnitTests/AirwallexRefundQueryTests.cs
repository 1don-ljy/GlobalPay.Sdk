using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexRefundQueryTests
{
    private const string Response = """
        {"id":"rf","request_id":"rr","payment_intent_id":"pi","status":"SETTLED","currency":"USD","amount":5,
         "metadata":{"merchant_order_id":"order","merchant_refund_id":"refund"}}
        """;
    private static readonly PaymentBinding Binding = new(new PaymentAddress("tenant", true, new("shop")),
        "reg", PaymentProviders.Airwallex, "client", "account");
    private static readonly QueryRefundRequest Query = new()
    {
        Binding = Binding, MerchantRefundId = "refund", ProviderRefundRequestId = "rr", ProviderRefundId = "rf",
        ExpectedAmount = Money.Usd(5), Payment = new PaymentIdentifiers
        {
            Binding = Binding, ProviderKey = Binding.ProviderKey, ProviderOrderId = "pi",
            MerchantOrderId = "order", AccountId = "account"
        }
    };

    private static readonly RefundRequest Create = new()
    {
        Binding = Binding, MerchantOrderId = "order", MerchantRefundId = Query.MerchantRefundId,
        ProviderRefundRequestId = Query.ProviderRefundRequestId, Payment = Query.Payment, RefundAmount = Money.Usd(5)
    };

    private static IPaymentGateway Gateway(HttpClient client, MerchantState state = MerchantState.Draining) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(Binding, new AirwallexOptions
            {
                ClientId = "client", ApiKey = "key", OnBehalfOfAccountId = "account", ProviderKey = Binding.ProviderKey
            }, state).Build();

    private static RecordedHttpMessageHandler Respond(string json) => new((req, _, _) =>
        RecordedHttpMessageHandler.JsonResponse(req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
            ? """{"token":"test"}""" : json));

    [Theory]
    [InlineData("SETTLED", RefundStatus.Succeeded)]
    [InlineData("FAILED", RefundStatus.Failed)]
    [InlineData("ACCEPTED", RefundStatus.Pending)]
    [InlineData("RECEIVED", RefundStatus.Pending)]
    [InlineData("UNKNOWN", RefundStatus.Pending)]
    public async Task ReadsOriginalRefundOnDrainingAccount(string status, RefundStatus expected)
    {
        var handler = Respond(Response.Replace("SETTLED", status));
        using var client = new HttpClient(handler);
        var result = await Gateway(client).QueryRefundAsync(Binding, Query);
        var read = handler.Requests[1];
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, read.Method);
        Assert.Equal("/api/v1/pa/refunds/rf", read.Uri.AbsolutePath);
        Assert.Equal("account", read.Headers["x-on-behalf-of"]);
        Assert.Equal(Binding, result.Identifiers.Binding);
        Assert.Equal(Query.Payment, result.Identifiers.Payment);
        Assert.Equal(expected, result.Status);
        Assert.Equal(status, result.RawStatusCode);
        Assert.Equal(Query.ExpectedAmount, result.ConfirmedAmount);
    }

    [Fact]
    public async Task QueryRejectsAnotherProviderRefundId()
    {
        using var client = new HttpClient(Respond(Response.Replace("\"rf\"", "\"other\"")));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => Gateway(client).QueryRefundAsync(Binding, Query));
    }

    [Theory]
    [InlineData("\"rr\"", "\"other\"")]
    [InlineData("\"pi\"", "\"other\"")]
    [InlineData("\"order\"", "\"other\"")]
    [InlineData("\"refund\"", "\"other\"")]
    [InlineData("\"refund\"", "\"\"")]
    [InlineData("\"order\"", "null")]
    [InlineData("\"USD\"", "\"EUR\"")]
    [InlineData("5", "6")]
    [InlineData("\"rf\"", "\"rf\",\"account_id\":\"other\"")]
    [InlineData("\"rf\"", "\"rf\",\"connected_account_id\":\"other\"")]
    [InlineData("\"rf\"", "\"rf\",\"connected_account_id\":\"\"")]
    [InlineData("\"rf\"", "\"rf\",\"connected_account_id\":\"account\",\"account_id\":\"other\"")]
    public async Task CreateAndQueryRejectTheSameContradictoryEvidence(string field, string replacement)
    {
        var handler = Respond(Response.Replace(field, replacement));
        using var client = new HttpClient(handler);
        var gateway = Gateway(client, MerchantState.Active);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.RefundAsync(Binding, Create));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryRefundAsync(Binding, Query));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task OptionalMetadataIsNotRequiredWhenTheRefundIsOtherwiseIdentified(bool hasMetadata, bool hasRequestId)
    {
        var json = """{"id":"rf","connected_account_id":"account","account_id":"account","payment_intent_id":"pi","status":"SETTLED","currency":"USD","amount":5""";
        if (hasRequestId) json += ",\"request_id\":\"rr\"";
        if (hasMetadata) json += ""","metadata":{"merchant_order_id":"order","merchant_refund_id":"refund"}""";
        var handler = Respond(json + "}");
        using var client = new HttpClient(handler);
        var gateway = Gateway(client, MerchantState.Active);
        var created = await gateway.RefundAsync(Binding, Create);
        Assert.Equal(RefundStatus.Succeeded, created.Status);
        Assert.Equal(Query.Payment, created.Identifiers!.Payment);
        Assert.Equal("account", handler.Requests[1].Headers["x-on-behalf-of"]);
        if (hasRequestId || hasMetadata)
            Assert.Equal(RefundStatus.Succeeded, (await gateway.QueryRefundAsync(Binding, Query)).Status);
        else
            await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryRefundAsync(Binding, Query));
    }

    [Fact]
    public async Task MissingIdWrongAccountAndRevocationStopBeforeLogin()
    {
        var handler = Respond(Response);
        using var client = new HttpClient(handler);
        var gateway = Gateway(client);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.QueryRefundAsync(Binding, Query with { ProviderRefundId = null }));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.QueryRefundAsync(Binding,
            Query with { Payment = Query.Payment! with { AccountId = "other" } }));
        await Assert.ThrowsAsync<GlobalPayException>(() => Gateway(client, MerchantState.Revoked).QueryRefundAsync(Binding, Query));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.RefundAsync(Binding,
            Create with { Payment = Create.Payment! with { AccountId = "other" } }));
        Assert.Empty(handler.Requests);
    }
}
