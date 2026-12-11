namespace GlobalPay;

/// <summary>
/// Base exception for all GlobalPay SDK errors.
/// </summary>
public class GlobalPayException : Exception
{
    public PaymentProviderKey? ProviderKey { get; }
    public string? ProviderErrorCode { get; }

    public GlobalPayException(
        string message,
        PaymentProviderKey? providerKey = null,
        string? providerErrorCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderKey = providerKey;
        ProviderErrorCode = providerErrorCode;
    }
}

/// <summary>
/// Thrown when an HTTP call to a payment provider returns an error status or fails transport.
/// </summary>
public sealed class PaymentApiException : GlobalPayException
{
    public int HttpStatusCode { get; }
    public string? RawResponseBody { get; }

    public PaymentApiException(
        string message,
        PaymentProviderKey providerKey,
        int httpStatusCode,
        string? providerErrorCode = null,
        string? rawResponseBody = null,
        Exception? innerException = null)
        : base(message, providerKey, providerErrorCode, innerException)
    {
        HttpStatusCode = httpStatusCode;
        RawResponseBody = rawResponseBody;
    }
}

/// <summary>
/// Thrown when a webhook signature verification fails or payload is tampered.
/// </summary>
public sealed class WebhookSignatureException : GlobalPayException
{
    public WebhookSignatureException(string message, PaymentProviderKey? providerKey = null)
        : base(message, providerKey, "INVALID_WEBHOOK_SIGNATURE")
    {
    }
}
