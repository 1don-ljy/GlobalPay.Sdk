using System.Text.Json;

namespace GlobalPay;

/// <summary>
/// Marker interface for provider-specific request extensions (Escape Hatch pattern).
/// Fully AOT-safe without requiring dynamic or untyped reflection.
/// </summary>
public interface IProviderPaymentOptions
{
    PaymentProviderKey ProviderKey { get; }
}

/// <summary>
/// Unified request to create a payment order / intent.
/// </summary>
public sealed record CreatePaymentRequest
{
    /// <summary>
    /// Unique merchant order / transaction reference ID.
    /// </summary>
    public required string MerchantOrderId { get; init; }

    /// <summary>
    /// Payment amount and ISO-4217 currency.
    /// </summary>
    public required Money Amount { get; init; }

    /// <summary>
    /// Order description or title shown to the payer.
    /// </summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    /// Optional customer identifier in merchant system.
    /// </summary>
    public string? CustomerId { get; init; }

    /// <summary>
    /// Front-end return/redirect URL after payment completion.
    /// </summary>
    public string? ReturnUrl { get; init; }

    /// <summary>
    /// Asynchronous webhook / IPN callback URL.
    /// </summary>
    public string? NotifyUrl { get; init; }

    /// <summary>
    /// Optional idempotency key. If omitted, a deterministic or random key is generated.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Preferred payment method type (e.g., QrCode, Wallet, Card).
    /// </summary>
    public PaymentMethodType PreferredMethod { get; init; } = PaymentMethodType.Any;

    /// <summary>
    /// Custom key-value metadata passed to the payment provider.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>
    /// Strongly-typed provider-specific options when custom fields are needed.
    /// </summary>
    public IProviderPaymentOptions? ProviderOptions { get; init; }
}

/// <summary>
/// Unified result of creating or querying a payment.
/// </summary>
public sealed record PaymentResult
{
    public required PaymentProviderKey ProviderKey { get; init; }
    public required string MerchantOrderId { get; init; }
    public required string ProviderTransactionId { get; init; }
    public required PaymentStatus Status { get; init; }
    public required Money Amount { get; init; }
    public PaymentNextAction NextAction { get; init; } = PaymentNextAction.None;
    public string? RawStatusCode { get; init; }
    public string? StatusMessage { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyDictionary<string, string>? ExtraData { get; init; }
}

/// <summary>
/// Unified request to query an existing payment's status.
/// </summary>
public sealed record QueryPaymentRequest
{
    public required string MerchantOrderId { get; init; }
    public string? ProviderTransactionId { get; init; }
}

/// <summary>
/// Unified request to refund a payment (full or partial).
/// </summary>
public sealed record RefundRequest
{
    public required string MerchantOrderId { get; init; }
    public required string MerchantRefundId { get; init; }
    public string? ProviderTransactionId { get; init; }
    public required Money RefundAmount { get; init; }
    public string? Reason { get; init; }
    public string? IdempotencyKey { get; init; }
}

/// <summary>
/// Unified result of a refund operation.
/// </summary>
public sealed record RefundResult
{
    public required PaymentProviderKey ProviderKey { get; init; }
    public required string MerchantOrderId { get; init; }
    public required string MerchantRefundId { get; init; }
    public required string ProviderRefundId { get; init; }
    public required RefundStatus Status { get; init; }
    public required Money RefundAmount { get; init; }
    public string? RawStatusCode { get; init; }
    public string? StatusMessage { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Raw HTTP webhook request context used for signature verification and provider sniffing.
/// Preserves raw payload bytes so HMAC verification never suffers from re-serialization mismatch.
/// </summary>
public sealed record WebhookRawContext
{
    public required ReadOnlyMemory<byte> RawBody { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public IReadOnlyDictionary<string, string>? QueryParameters { get; init; }

    public static WebhookRawContext FromUtf8(
        string rawJsonBody,
        IReadOnlyDictionary<string, string>? headers = null,
        IReadOnlyDictionary<string, string>? queryParameters = null) =>
        new()
        {
            RawBody = System.Text.Encoding.UTF8.GetBytes(rawJsonBody),
            Headers = headers,
            QueryParameters = queryParameters
        };

    public string GetBodyAsUtf8String() =>
        System.Text.Encoding.UTF8.GetString(RawBody.Span.ToArray());

    public bool TryGetHeader(string headerName, out string value)
    {
        if (Headers is not null)
        {
            foreach (var kvp in Headers)
            {
                if (string.Equals(kvp.Key, headerName, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }
        }

        value = string.Empty;
        return false;
    }
}

/// <summary>
/// Normalized webhook event returned after successful cryptographic signature verification.
/// </summary>
public sealed record WebhookEvent
{
    public required PaymentProviderKey ProviderKey { get; init; }
    public required string EventId { get; init; }
    public required string EventType { get; init; }
    public required string MerchantOrderId { get; init; }
    public required string ProviderTransactionId { get; init; }
    public required PaymentStatus PaymentStatus { get; init; }
    public required Money Amount { get; init; }
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    public string? RawMessage { get; init; }

    /// <summary>
    /// Standard HTTP acknowledgement body expected by the provider (e.g. {"return_code":1} for ZaloPay, 204 for MoMo).
    /// </summary>
    public string? RecommendedAckBody { get; init; }
    public int RecommendedAckStatusCode { get; init; } = 200;
}
