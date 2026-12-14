using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ContractTests
{
    [Fact]
    public void FormattingAResultNeverPrintsCheckoutSecretsOrUntrustedFields()
    {
        var action = new PaymentNextAction
        {
            ActionType = NextActionType.ClientSdk, ClientSecret = "private-secret",
            RedirectUrl = "https://pay.example/private-token", QrCodeContent = "private-qr", DeepLinkUrl = "private-link"
        };
        var payment = new PaymentResult
        {
            ProviderKey = PaymentProviders.Airwallex, MerchantOrderId = "private-order",
            ProviderTransactionId = "private-legacy-token", NextAction = action,
            Amount = Money.Usd(10), Status = PaymentStatus.RequiresAction, StatusMessage = "private-message"
        };
        Assert.DoesNotContain("private", action.ToString());
        Assert.DoesNotContain("private", $"{payment}");
        Assert.Contains("RequiresAction", payment.ToString());
        Assert.Equal("private-secret", payment.NextAction.ClientSecret);
    }

    [Fact]
    public void CannotReuseAnotherRegistrationOrOrderOrOverrideThePersistedId()
    {
        var payment = new PaymentIdentifiers
        {
            ProviderKey = PaymentProviders.Momo, MerchantOrderId = "order", ProviderOrderId = "channel"
        };
        var query = new QueryPaymentRequest { MerchantOrderId = "order", Payment = payment };
        Assert.Equal("channel", query.ResolveOrderId(PaymentProviders.Momo));
        Assert.Throws<ArgumentException>(() => query.ResolveOrderId(PaymentProviders.ZaloPay));
        Assert.Throws<ArgumentException>(() => (query with { MerchantOrderId = "x" }).ResolveOrderId(PaymentProviders.Momo));
        Assert.Throws<ArgumentException>(() => (query with { ProviderOrderId = "x" }).ResolveOrderId(PaymentProviders.Momo));
        var request = new CreatePaymentRequest { MerchantOrderId = "order", PaymentAttemptId = "attempt", Amount = Money.Usd(1) };
        Assert.Equal("attempt", request.ResolveRequestId());
        Assert.Throws<ArgumentException>(() => (request with { ProviderRequestId = "x", IdempotencyKey = "y" }).ResolveRequestId());
    }

    [Fact]
    public void RefundQueryDoesNotInventAnAmountOrTransactionId()
    {
        var result = new RefundQueryResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = PaymentProviders.ZaloPay, MerchantRefundId = "r", ProviderRefundRequestId = "channel-r"
            },
            Status = RefundStatus.Pending, RawStatusCode = "3"
        };
        Assert.Null(result.ConfirmedAmount);
        Assert.Null(result.Identifiers.ProviderRefundId);
    }
}
