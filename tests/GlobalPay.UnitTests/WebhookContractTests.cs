using Xunit;

namespace GlobalPay.UnitTests;

public sealed class WebhookContractTests
{
    [Fact]
    public void PaymentOnlyEntryCanSurfaceVerifiedRefundWithoutPaymentStatus()
    {
        WebhookNotification refund = new RefundNotification(PaymentProviders.Airwallex, "event", "refund.accepted",
            "account", "intent", "refund", RefundStatus.Pending, Money.Usd(5), "ACCEPTED");
        var error = new NonPaymentWebhookException(refund);
        Assert.Equal(refund.ProviderKey, error.ProviderKey);
        Assert.Same(refund, error.Notification);
        Assert.IsNotType<PaymentNotification>(error.Notification);
    }
}
