using System.Text;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexWebhookTests
{
    private const long Now = 1702290000000;
    private const string Payment = """
        { "id":"p", "name":"payment_intent.succeeded","accountId":"merchant",
          "data":{"object":{"id":"pi","merchant_order_id":"o","status":"SUCCEEDED","amount":12.50,"currency":"USD"}} }
        """;
    private const string Refund = """
        {"id":"r","name":"refund.settled","account_id":"merchant",
         "data":{"object":{"id":"rf","payment_intent_id":"pi","status":"SETTLED","amount":1,"currency":"USD","metadata":{"merchant_refund_id":"r1"}}}}
        """;

    private static AirwallexOptions Options() => new()
    {
        ClientId = "c", ApiKey = "k", WebhookSecret = "secret", EnableWebhooks = true,
        WebhookTimestampTolerance = TimeSpan.FromMinutes(5), UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(Now),
        WebhookAccountId = "merchant"
    };
    private static AirwallexPaymentProvider Provider(AirwallexOptions? options = null) =>
        new(new DefaultPaymentHttpTransport(), options ?? Options());

    internal static WebhookRawContext Sign(string body, long time = Now, string key = "secret")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        return new WebhookRawContext
        {
            RawBody = bytes, Headers = new Dictionary<string, string>
            {
                ["X-Timestamp"] = time.ToString(),
                ["X-Signature"] = AirwallexPaymentProvider.ComputeWebhookSignature(key, time.ToString(), bytes)
            }
        };
    }

    [Fact]
    public async Task PaymentOnlyConfigurationNeverVerifiesEvenWithAnEmptyKeySignature()
    {
        var options = Options();
        options.WebhookSecret = "";
        Assert.Throws<ArgumentException>(() => Provider(options));
        options.EnableWebhooks = null;
        var apiOnly = Provider(options);
        var raw = Sign(Payment, key: "");
        Assert.False(apiOnly.CanHandleWebhook(raw));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => apiOnly.VerifyAndParseWebhookAsync(raw));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => Provider().VerifyAndParseWebhookAsync(WebhookRawContext.FromUtf8(Payment)));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => Provider().VerifyAndParseWebhookAsync(Sign(Payment, key: "wrong")));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => Provider().VerifyAndParseWebhookAsync(Sign(Payment) with
        {
            RawBody = Encoding.UTF8.GetBytes(Payment.Trim() + " ")
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void FixedAndImplicitVerifiersRequireBothAccountAndPositiveTolerance(bool? enabled)
    {
        var options = Options();
        options.EnableWebhooks = enabled;
        options.WebhookTimestampTolerance = null;
        Assert.Throws<ArgumentException>(() => Provider(options));
        options.WebhookTimestampTolerance = TimeSpan.Zero;
        Assert.Throws<ArgumentException>(() => Provider(options));
        options.WebhookTimestampTolerance = TimeSpan.FromMinutes(3);
        options.WebhookAccountId = null;
        Assert.Throws<ArgumentException>(() => Provider(options));
        options.OnBehalfOfAccountId = "merchant";
        Assert.True(Provider(options).CanHandleWebhook(Sign(Payment)));
        options.OnBehalfOfAccountId = null;
        options.WebhookTimestampTolerance = null;
        options.EnableWebhooks = false;
        Assert.False(Provider(options).CanHandleWebhook(Sign(Payment)));
    }

    [Theory]
    [InlineData(-300001)]
    [InlineData(300001)]
    [InlineData(-1702290000000)]
    public async Task RejectsExpiredOrFutureOrInvalidTimestamp(long delta) =>
        await Assert.ThrowsAsync<WebhookSignatureException>(() => Provider().VerifyAndParseWebhookAsync(Sign(Payment, Now + delta)));

    [Fact]
    public async Task ChecksDeliveryTimeAndAccountAndKeepsStableEventIdOnRedelivery()
    {
        var provider = Provider();
        var first = await provider.VerifyAndParseWebhookAsync(Sign(Payment, Now - 300000));
        var redelivery = await provider.VerifyAndParseWebhookAsync(Sign(Payment, Now + 300000));
        Assert.Equal(first.EventId, redelivery.EventId);
        Assert.Equal(Money.Usd(12.5m), first.Amount);
        await Assert.ThrowsAsync<WebhookSignatureException>(() => provider.VerifyAndParseWebhookAsync(
            Sign(Payment.Replace("\"merchant\"", "\"someone\""))));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.VerifyAndParseWebhookAsync(
            Sign(Payment.Replace("SUCCEEDED", "PENDING"))));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.VerifyAndParseWebhookAsync(
            Sign(Payment.Replace("12.50", "12.501"))));
    }

    [Fact]
    public async Task SignedSubscriptionIdIsNeverUsedAsDelegatedAccountAuthority()
    {
        var direct = Assert.IsType<PaymentNotification>(await Provider().VerifyNotificationAsync(Sign(Payment)));
        Assert.Equal("merchant", direct.AccountId);
        Assert.Null(direct.Payment.Identifiers!.AccountId);

        var options = Options();
        options.OnBehalfOfAccountId = "connected";
        await Assert.ThrowsAsync<PaymentProtocolException>(() => Provider(options).VerifyNotificationAsync(Sign(Payment)));
        var verified = Sign(WithAccounts(Payment, "\"connected_account_id\":\"connected\""));
        var platform = Assert.IsType<PaymentNotification>(await Provider(options).VerifyNotificationAsync(verified));
        Assert.Equal("merchant", platform.AccountId);
        Assert.Equal("connected", platform.Payment.Identifiers!.AccountId);
    }

    private static string WithAccounts(string body, string fields) =>
        body.Replace("\"object\":{", "\"object\":{" + fields + ",");

    [Theory]
    [InlineData("\"connected_account_id\":\"other\"")]
    [InlineData("\"connected_account_id\":\"merchant\"")]
    [InlineData("\"connected_account_id\":\"\"")]
    [InlineData("\"account_id\":\"other\"")]
    [InlineData("\"account_id\":\"connected\",\"connected_account_id\":\"other\"")]
    [InlineData("\"connected_account_id\":\"connected\",\"account_id\":\"other\"")]
    public async Task SignedRefundCannotSwitchTheBoundConnectedAccount(string fields)
    {
        var options = Options();
        options.OnBehalfOfAccountId = "connected";
        var gateway = new PaymentGatewayBuilder().AddAirwallex(options).Build();
        var binding = await gateway.BindingAsync(PaymentProviders.Airwallex);
        var body = WithAccounts(Refund, fields);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.VerifyNotificationAsync(binding, Sign(body)));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => gateway.VerifyNotificationAsync(binding, Sign(body, key: "bad")));
    }

    [Theory]
    [InlineData("\"connected_account_id\":\"connected\"")]
    [InlineData("\"account_id\":\"connected\"")]
    [InlineData("\"account_id\":\"connected\",\"connected_account_id\":\"connected\"")]
    public async Task RefundKeepsEventAndConnectedAccountsSeparate(string fields)
    {
        var options = Options();
        options.OnBehalfOfAccountId = "connected";
        var provider = Provider(options);
        var body = WithAccounts(Refund, fields);
        var refund = Assert.IsType<RefundNotification>(await provider.VerifyNotificationAsync(Sign(body)));
        Assert.Equal("merchant", refund.AccountId);
        Assert.Equal(RefundStatus.Succeeded, refund.RefundStatus);
        await Assert.ThrowsAsync<WebhookSignatureException>(() =>
            provider.VerifyNotificationAsync(Sign(body.Replace("\"merchant\"", "\"connected\""))));
        await Assert.ThrowsAsync<WebhookSignatureException>(() =>
            provider.VerifyNotificationAsync(Sign(body.Replace("\"merchant\"", "\"merchant\",\"accountId\":\"other\""))));
    }

    [Theory]
    [InlineData("refund.settled", "SETTLED")]
    [InlineData("refund.failed", "FAILED")]
    [InlineData("refund.received", "RECEIVED")]
    public async Task PlatformEventAloneCannotIdentifyTheSeparateRefundAccount(string name, string status)
    {
        var options = Options();
        options.OnBehalfOfAccountId = "connected";
        var provider = Provider(options);
        var body = Refund.Replace("refund.settled", name).Replace("SETTLED", status);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.VerifyNotificationAsync(Sign(body)));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.VerifyNotificationAsync(
            Sign(WithAccounts(body, "\"connected_account_id\":null,\"account_id\":null"))));
    }

    [Fact]
    public async Task EventCanOmitOptionalFieldsWhenItIdentifiesTheAccount()
    {
        var options = Options();
        options.WebhookAccountId = null;
        options.OnBehalfOfAccountId = "merchant";
        var refund = Assert.IsType<RefundNotification>(await Provider(options).VerifyNotificationAsync(Sign(Refund)));
        Assert.Equal("merchant", refund.AccountId);
        Assert.Equal(RefundStatus.Succeeded, refund.RefundStatus);
        var payment = await Provider(options).VerifyAndParseWebhookAsync(Sign(Payment));
        Assert.Equal("merchant", payment.Identifiers!.AccountId);
    }

    [Fact]
    public async Task DirectMerchantRejectsUnboundDelegationAndConflictingRefundOwner()
    {
        var provider = Provider();
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.VerifyNotificationAsync(
            Sign(WithAccounts(Refund, "\"account_id\":\"other\""))));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.VerifyNotificationAsync(
            Sign(WithAccounts(Refund, "\"connected_account_id\":\"other\""))));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.VerifyNotificationAsync(
            Sign(WithAccounts(Payment, "\"connected_account_id\":\"other\""))));
    }

    [Fact]
    public async Task PaymentIntentChecksAnyConnectedAccountBeforeStampingIdentifiers()
    {
        var options = Options();
        options.OnBehalfOfAccountId = "connected";
        var provider = Provider(options);
        var body = WithAccounts(Payment, "\"connected_account_id\":\"connected\",\"captured_amount\":12.50");
        var verified = await provider.VerifyAndParseWebhookAsync(Sign(body));
        Assert.Equal("connected", verified.Identifiers!.AccountId);
        Assert.Equal(PaymentStatus.Succeeded, verified.PaymentStatus);
        await Assert.ThrowsAsync<PaymentProtocolException>(() =>
            provider.VerifyAndParseWebhookAsync(Sign(body.Replace("\"connected\"", "\"other\""))));
    }

    [Fact]
    public async Task ValidRefundAndUnknownEventsNeverBecomePaymentEvents()
    {
        var provider = Provider();
        var refund = Assert.IsType<RefundNotification>(await provider.VerifyNotificationAsync(Sign(Refund)));
        Assert.Equal("rf", refund.ProviderRefundId);
        Assert.Equal("pi", refund.ProviderOrderId);
        Assert.Equal("r1", refund.MerchantRefundId);
        Assert.Equal(RefundStatus.Succeeded, refund.RefundStatus);
        await Assert.ThrowsAsync<NonPaymentWebhookException>(() => provider.VerifyAndParseWebhookAsync(Sign(Refund)));
        var unknown = Sign("""{"name":"account.updated","id":"u","accountId":"merchant"}""");
        Assert.IsType<UnsupportedNotification>(await provider.VerifyNotificationAsync(unknown));
        await Assert.ThrowsAsync<NonPaymentWebhookException>(() => provider.VerifyAndParseWebhookAsync(unknown));
    }
}
