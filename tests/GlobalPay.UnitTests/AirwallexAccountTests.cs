using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexAccountTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReuseAccountAndRequestAfterTimeoutThenQueryAndRefund(bool configured)
    {
        int creates = 0;
        var handler = new RecordedHttpMessageHandler((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/login", StringComparison.Ordinal)) return RecordedHttpMessageHandler.JsonResponse("""{"token":"one"}""");
            if (path.EndsWith("/payment_intents/create", StringComparison.Ordinal) && ++creates == 1)
                throw new TaskCanceledException();
            if (path.EndsWith("/refunds/create", StringComparison.Ordinal))
                return RecordedHttpMessageHandler.JsonResponse("""{"id":"rf","payment_intent_id":"pi","amount":1,"currency":"USD","status":"ACCEPTED"}""");
            return RecordedHttpMessageHandler.JsonResponse(
                """{"id":"pi","connected_account_id":"acct","merchant_order_id":"order","amount":50,"captured_amount":50,"currency":"USD","status":"SUCCEEDED","request_id":"stable"}""");
        });
        using var client = new HttpClient(handler);
        var options = new AirwallexOptions { ClientId = "id", ApiKey = "original", OnBehalfOfAccountId = configured ? "acct" : null };
        var provider = new AirwallexPaymentProvider(new DefaultPaymentHttpTransport(client), options);
        options.ApiKey = "changed";
        options.OnBehalfOfAccountId = "other";
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = "order", Amount = Money.Usd(50), ProviderRequestId = "stable",
            ProviderOptions = configured ? null : new AirwallexPaymentOptions { OnBehalfOfAccountId = "acct" }
        };
        await Assert.ThrowsAsync<PaymentApiException>(() => provider.CreatePaymentAsync(request));
        var result = await provider.CreatePaymentAsync(request);
        Assert.Equal("acct", result.Identifiers!.AccountId);
        Assert.Equal("pi", result.Identifiers.ProviderOrderId);
        Assert.Null(result.Identifiers.ProviderTransactionId);
        var query = new QueryPaymentRequest { MerchantOrderId = "order", Payment = result.Identifiers, ExpectedAmount = request.Amount };
        var paid = await provider.QueryPaymentAsync(query);
        var refund = await provider.RefundAsync(new RefundRequest
        {
            Payment = paid.Identifiers, MerchantOrderId = "order", MerchantRefundId = "r", RefundAmount = Money.Usd(1)
        });
        Assert.Equal(RefundStatus.Pending, refund.Status);
        Assert.Equal("acct", refund.Identifiers!.Payment!.AccountId);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.QueryPaymentAsync(query with
        {
            ProviderOptions = new AirwallexPaymentOptions { OnBehalfOfAccountId = "other" }
        }));
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal("original", handler.Requests[0].Headers["x-api-key"]);
        Assert.All(handler.Requests.Skip(1), r => Assert.Equal("acct", r.Headers["x-on-behalf-of"]));
        Assert.All(handler.Requests.Skip(1).Take(2), r => Assert.Contains("\"request_id\":\"stable\"", r.Body));
        Assert.Contains("\"amount\":50", handler.Requests[1].Body);
        Assert.Contains("\"currency\":\"USD\"", handler.Requests[1].Body);
        Assert.Contains("\"payment_intent_id\":\"pi\"", handler.Requests[^1].Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("acct")]
    public async Task CreateAndQueryRejectUnrequestedConnectedAccounts(string? account)
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal) ? """{"token":"abc"}""" :
                """{"id":"pi","merchant_order_id":"o","amount":50,"currency":"USD","captured_amount":50,"status":"SUCCEEDED","connected_account_id":"other"}"""));
        using var client = new HttpClient(handler);
        var provider = new AirwallexPaymentProvider(new DefaultPaymentHttpTransport(client),
            new AirwallexOptions { ClientId = "c", ApiKey = "k", OnBehalfOfAccountId = account });
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.CreatePaymentAsync(
            new CreatePaymentRequest { MerchantOrderId = "o", Amount = Money.Usd(50) }));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.QueryPaymentAsync(
            new QueryPaymentRequest { MerchantOrderId = "o", ProviderTransactionId = "pi" }));
    }

    [Fact]
    public async Task OriginalScaleIsRetainedForCustomCurrencyResponses()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal) ? """{"token":"abc"}""" :
                """{"id":"pi","merchant_order_id":"o","amount":1.23456,"currency":"ABC","status":"SUCCEEDED"}"""));
        using var client = new HttpClient(handler);
        var provider = new AirwallexPaymentProvider(new DefaultPaymentHttpTransport(client),
            new AirwallexOptions { ClientId = "c", ApiKey = "k" });
        var original = Money.FromMajorExact(1.23456m, new Currency("ABC", 5));
        var result = await provider.CreatePaymentAsync(new CreatePaymentRequest { MerchantOrderId = "o", Amount = original });
        Assert.Equal(original, result.Amount);
        Assert.Equal(123456L, result.Amount.ToMinorUnits());
    }

    [Fact]
    public async Task ConflictRejectedBeforeAuthenticationAndMismatchedResponseCannotConfirm()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal) ? """{"token":"abc"}""" :
                """{"id":"other","merchant_order_id":"o","amount":50,"currency":"USD","status":"SUCCEEDED"}"""));
        using var client = new HttpClient(handler);
        var provider = new AirwallexPaymentProvider(new DefaultPaymentHttpTransport(client),
            new AirwallexOptions { ClientId = "c", ApiKey = "k", OnBehalfOfAccountId = "a" });
        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreatePaymentAsync(new CreatePaymentRequest
        {
            MerchantOrderId = "o", Amount = Money.Usd(50), ProviderOptions = new AirwallexPaymentOptions { OnBehalfOfAccountId = "b" }
        }));
        Assert.Empty(handler.Requests);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.QueryPaymentAsync(
            new QueryPaymentRequest { MerchantOrderId = "o", ProviderTransactionId = "pi" }));
    }
}
