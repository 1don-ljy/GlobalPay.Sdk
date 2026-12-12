namespace GlobalPay;

/// <summary>Optional verification entry point that keeps payment, refund and unsupported events distinct.</summary>
public interface IWebhookNotificationProvider : IWebhookPaymentProvider
{
    Task<WebhookNotification> VerifyNotificationAsync(
        WebhookRawContext context, CancellationToken cancellationToken = default);
}

public abstract record WebhookNotification(
    PaymentProviderKey ProviderKey, string EventId, string EventType, string? AccountId);

public sealed record PaymentNotification(WebhookEvent Payment)
    : WebhookNotification(Payment.ProviderKey, Payment.EventId, Payment.EventType, Payment.Identifiers?.AccountId);

public sealed record RefundNotification(
    PaymentProviderKey ProviderKey, string EventId, string EventType, string? AccountId,
    string ProviderOrderId, string ProviderRefundId, RefundStatus RefundStatus, Money Amount, string RawStatusCode)
    : WebhookNotification(ProviderKey, EventId, EventType, AccountId)
{
    public string? MerchantRefundId { get; init; }
    public string? ProviderRefundRequestId { get; init; }
}

public sealed record UnsupportedNotification(
    PaymentProviderKey ProviderKey, string EventId, string EventType, string? AccountId)
    : WebhookNotification(ProviderKey, EventId, EventType, AccountId);

/// <summary>The payment-only entry point received a valid, non-payment event.</summary>
public sealed class NonPaymentWebhookException : GlobalPayException
{
    public WebhookNotification Notification { get; }

    public NonPaymentWebhookException(WebhookNotification notification)
        : base("Verified webhook is not a supported payment event.", notification.ProviderKey, "NON_PAYMENT_EVENT")
        => Notification = notification;
}
