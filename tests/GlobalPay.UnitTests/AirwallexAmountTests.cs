using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexAmountTests
{
    [Theory]
    [InlineData("100", PaymentStatus.Succeeded)]
    [InlineData("80", PaymentStatus.Pending)]
    [InlineData("0", PaymentStatus.Pending)]
    [InlineData("101", PaymentStatus.Pending)]
    [InlineData(null, PaymentStatus.Pending)]
    [InlineData("null", PaymentStatus.Pending)]
    [InlineData("0", PaymentStatus.Authorized, "REQUIRES_CAPTURE")]
    [InlineData("-1", null)]
    [InlineData("80.001", null)]
    public async Task IntentAndSignedEventRequireFullCaptureForSuccess(
        string? value, PaymentStatus? expected, string raw = "SUCCEEDED")
    {
        var field = value == null ? "" : ",\"captured_amount\":" + value;
        var intent = $$"""{"id":"pi","merchant_order_id":"o","amount":100,"currency":"EUR","status":"{{raw}}"{{field}}}""";
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal) ? """{"token":"test"}""" : intent));
        using var client = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(new AirwallexOptions
            {
                ClientId = "c", ApiKey = "k", WebhookSecret = "secret", EnableWebhooks = true,
                WebhookAccountId = "acct", WebhookTimestampTolerance = TimeSpan.FromMinutes(5)
            }).Build();
        var binding = (await gateway.GetRegistrationAsync(GatewayScenarios.Sandbox, PaymentProviders.Airwallex)).Binding;
        var choice = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, binding.ProviderKey,
            new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "a", Amount = Money.Eur(100) });
        var query = new QueryPaymentRequest { MerchantOrderId = "o", ProviderOrderId = "pi", ExpectedAmount = Money.Eur(100) };
        var body = $$"""{"id":"e","name":"payment_intent.{{raw.ToLowerInvariant()}}","account_id":"acct","data":{"object":{{intent}}""" + "}}";
        var signed = AirwallexWebhookTests.Sign(body, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (expected == null)
        {
            await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.CreatePaymentAsync(choice));
            await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryPaymentAsync(binding, query));
            await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.VerifyNotificationAsync(binding, signed));
            return;
        }

        Money? captured = value is null or "null" ? null : Money.Eur(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
        var evt = Assert.IsType<PaymentNotification>(await gateway.VerifyNotificationAsync(binding, signed)).Payment;
        Assert.Equal(expected, evt.PaymentStatus);
        Assert.Equal(Money.Eur(100), evt.Amount);
        Assert.Equal(captured, evt.CapturedAmount);
        Assert.Equal(raw, evt.RawStatusCode);
        var created = await gateway.CreatePaymentAsync(choice);
        var queried = await gateway.QueryPaymentAsync(binding, query);
        foreach (var result in new[] { created, queried })
        {
            Assert.Equal(expected, result.Status);
            Assert.Equal(evt.Amount, result.Amount);
            Assert.Equal(captured, result.CapturedAmount);
            Assert.Equal(raw, result.RawStatusCode);
        }
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryPaymentAsync(binding,
            query with { ExpectedAmount = Money.Eur(99) }));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryPaymentAsync(binding,
            query with { ExpectedAmount = Money.Usd(100) }));
    }

    [Fact]
    public async Task RejectsInvalidCreateAndRefundBeforeHttp()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var provider = new AirwallexPaymentProvider(new DefaultPaymentHttpTransport(client),
            new AirwallexOptions { ClientId = "c", ApiKey = "k" });
        Money[] invalid = { default, Money.Vnd(0), Money.Vnd(-1) };
        foreach (var value in invalid)
        {
            var create = new CreatePaymentRequest { MerchantOrderId = "o", Amount = value };
            var refund = new RefundRequest
            {
                MerchantOrderId = "o", MerchantRefundId = "r", ProviderTransactionId = "12", RefundAmount = value
            };
            Assert.True(await Record.ExceptionAsync(() => provider.CreatePaymentAsync(create))
                is ArgumentException or GlobalPayException or OverflowException);
            Assert.True(await Record.ExceptionAsync(() => provider.RefundAsync(refund))
                is ArgumentException or GlobalPayException or OverflowException);
        }
        Assert.Empty(handler.Requests);
    }
}
