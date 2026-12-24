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

/// <summary>Project a channel-specific product override into routing before ranking merchants.</summary>
public interface IPaymentProductOptions : IProviderPaymentOptions
{
    string? PaymentMethodCode { get; }
}

/// <summary>
/// Unified request to create a payment order / intent.
/// </summary>
public sealed record CreatePaymentRequest
{
    public override string ToString() => nameof(CreatePaymentRequest);

    /// <summary>Set during selection. Persist with the attempt to prevent rebinding at submission.</summary>
    public PaymentBinding? Binding { get; init; }
    public PaymentRouteCriteria? SelectedRoute { get; init; }
    /// <summary>
    /// Persist this opaque value with the prepared request, including channel-specific terms.
    /// A changed or outdated fingerprint requires reconciliation, never a retry without the fingerprint.
    /// </summary>
    public string? SelectionFingerprint { get; init; }

    /// <summary>Optional provider-native selection from AvailablePaymentMethod.MethodCode.</summary>
    public string? PaymentMethodCode { get; init; }
    public string? PaymentAttemptId { get; init; }
    public string? ProviderOrderId { get; init; }
    public string? ProviderRequestId { get; init; }

    public string? ResolveRequestId()
    {
        if (string.IsNullOrWhiteSpace(MerchantOrderId)) throw new ArgumentException("MerchantOrderId is required.");
        if (ProviderRequestId != null && IdempotencyKey != null && ProviderRequestId != IdempotencyKey)
            throw new ArgumentException("Conflicting provider request and idempotency keys.");
        var id = ProviderRequestId ?? IdempotencyKey ?? PaymentAttemptId;
        if (id != null && string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Request key cannot be blank.");
        return id;
    }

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
/// Provider-issued evidence for a payment hold. Only the issuing provider can validate it.
/// An authorization ID is distinct from both the creation request and the final settlement.
/// </summary>
public interface IPaymentAuthorization
{
    string ProviderAuthorizationId { get; }
}

internal static class PaymentMetadata
{
    internal static IReadOnlyDictionary<string, string>? Snapshot(IReadOnlyDictionary<string, string>? source)
    {
        if (source == null) return null;
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in source) copy.Add(entry.Key, entry.Value);
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(copy);
    }
}

/// <summary>
/// Unified result of creating or querying a payment.
/// </summary>
public sealed record PaymentResult
{
    private readonly IReadOnlyDictionary<string, string>? _metadata;
    /// <summary>Provider-reported metadata. Null if omitted. Project only approved keys into logs or responses.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, string>? Metadata
    {
        get => _metadata;
        init => _metadata = PaymentMetadata.Snapshot(value);
    }

    // Legacy transaction fields may also carry client tokens. Only format normalized values.
    public override string ToString() => $"PaymentResult({ProviderKey}, {Status})";

    /// <summary>Canonical typed identifiers. The legacy top-level transaction field may contain a checkout token or request ID.</summary>
    public PaymentIdentifiers? Identifiers { get; init; }
    /// <summary>In-memory evidence from a verified query. Query the original payment again after restart.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IPaymentAuthorization? Authorization { get; init; }
    public string? RawSubStatusCode { get; init; }
    public required PaymentProviderKey ProviderKey { get; init; }
    public required string MerchantOrderId { get; init; }
    /// <summary>Legacy creation value. A MoMo request ID or ZaloPay client token must never
    /// be copied into a refund even when it looks numeric.</summary>
    public required string ProviderTransactionId { get; init; }
    public required PaymentStatus Status { get; init; }
    public required Money Amount { get; init; }
    /// <summary>Amount actually captured when reported separately by the channel. Null means unknown.</summary>
    public Money? CapturedAmount { get; init; }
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
    public override string ToString() => nameof(QueryPaymentRequest);

    /// <summary>Use the original binding and provider order ID. Set Payment.ProviderTransactionId
    /// to a known settlement ID to validate successful MoMo and ZaloPay query results.</summary>
    public PaymentIdentifiers? Payment { get; init; }
    public string? ProviderOrderId { get; init; }
    public Money? ExpectedAmount { get; init; }
    public IProviderPaymentOptions? ProviderOptions { get; init; }

    public string? ResolveOrderId(PaymentProviderKey providerKey)
    {
        Payment?.ValidateFor(providerKey, MerchantOrderId);
        if (Payment?.ProviderOrderId != null && ProviderOrderId != null && Payment.ProviderOrderId != ProviderOrderId)
            throw new ArgumentException("Conflicting provider order IDs.");
        return Payment?.ProviderOrderId ?? ProviderOrderId;
    }

    public required string MerchantOrderId { get; init; }
    /// <summary>Legacy reference. Airwallex can use an intent ID. MoMo and ZaloPay query by order ID,
    /// so this field alone does not assert a settlement ID. A conflicting typed ID is rejected.</summary>
    public string? ProviderTransactionId { get; init; }
}

/// <summary>
/// Unified request to refund a payment (full or partial).
/// </summary>
public sealed record RefundRequest
{
    public override string ToString() => nameof(RefundRequest);

    /// <summary>The original registration for this reservation, checked again on submission.</summary>
    public PaymentBinding? Binding { get; init; }
    public PaymentIdentifiers? Payment { get; init; }
    public string? ProviderRefundRequestId { get; init; }
    public IProviderPaymentOptions? ProviderOptions { get; init; }

    public void ValidateFor(PaymentProviderKey providerKey)
    {
        Payment?.ValidateFor(providerKey, MerchantOrderId);
        if (string.IsNullOrWhiteSpace(MerchantRefundId) || string.IsNullOrWhiteSpace(MerchantOrderId))
            throw new ArgumentException("Merchant order and refund IDs are required.");
        if (ProviderRefundRequestId != null && IdempotencyKey != null && ProviderRefundRequestId != IdempotencyKey)
            throw new ArgumentException("Conflicting refund request and idempotency keys.");
        if (string.IsNullOrWhiteSpace(ProviderRefundRequestId ?? IdempotencyKey ?? MerchantRefundId))
            throw new ArgumentException("Refund key cannot be blank.");
    }

    public required string MerchantOrderId { get; init; }
    public required string MerchantRefundId { get; init; }
    /// <summary>Legacy only. Without Payment, MoMo and ZaloPay treat this as a confirmed settlement ID.
    /// Verify its source first. When Payment is present a missing typed ID is never filled from here.</summary>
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
    /// <summary>Canonical refund references. The provider refund ID can be unknown until reconciliation.</summary>
    public RefundIdentifiers? Identifiers { get; init; }
    public string? RawSubStatusCode { get; init; }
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
    public override string ToString() => nameof(WebhookRawContext);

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
    public override string ToString() => $"WebhookEvent({ProviderKey}, {PaymentStatus})";

    private readonly IReadOnlyDictionary<string, string>? _metadata;
    /// <summary>Provider-reported metadata. Null if omitted. Project only approved keys into logs or responses.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, string>? Metadata
    {
        get => _metadata;
        init => _metadata = PaymentMetadata.Snapshot(value);
    }

    /// <summary>Authenticated subscription identity. Never use it as a delegated API authorization header.</summary>
    public string? SubscriptionAccountId { get; init; }
    public PaymentIdentifiers? Identifiers { get; init; }
    public string? RawStatusCode { get; init; }
    public required PaymentProviderKey ProviderKey { get; init; }
    public required string EventId { get; init; }
    public required string EventType { get; init; }
    public required string MerchantOrderId { get; init; }
    public required string ProviderTransactionId { get; init; }
    public required PaymentStatus PaymentStatus { get; init; }
    public required Money Amount { get; init; }
    /// <summary>Amount actually captured when reported separately by the channel. Null means unknown.</summary>
    public Money? CapturedAmount { get; init; }
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    public string? RawMessage { get; init; }

    /// <summary>
    /// Standard HTTP acknowledgement body expected by the provider (e.g. {"return_code":1} for ZaloPay, 204 for MoMo).
    /// </summary>
    public string? RecommendedAckBody { get; init; }
    public int RecommendedAckStatusCode { get; init; } = 200;
}

/// <summary>
/// Query parameters for fetching available payment methods supported by a provider account.
/// </summary>
public sealed record AvailablePaymentMethodsQuery
{
    public Money? Amount { get; init; }
    public bool? UseSandbox { get; init; }

    /// <summary>
    /// Optional filter by transaction currency (e.g. Currency.VND, Currency.USD).
    /// </summary>
    public Currency? TransactionCurrency { get; init; }

    /// <summary>
    /// Optional 2-letter ISO-3166 country code (e.g. "VN", "US", "SG").
    /// </summary>
    public string? CountryCode { get; init; }

    /// <summary>
    /// Optional transaction mode (e.g. "oneoff" or "recurring"). Defaults to "oneoff".
    /// </summary>
    public string TransactionMode { get; init; } = "oneoff";

    /// <summary>
    /// Whether to return only active/enabled payment methods on the merchant account.
    /// </summary>
    public bool ActiveOnly { get; init; } = true;
}

/// <summary>
/// Normalized representation of an available payment method returned by a payment provider.
/// </summary>
public sealed record AvailablePaymentMethod
{
    public decimal? MinimumAmount { get; init; }
    public decimal? MaximumAmount { get; init; }
    public bool RequiresClientSelection { get; init; }
    public bool RequiresExplicitProvider { get; init; }

    public bool SupportsAmount(Money? value) => value is not { } money ||
        (money.Amount > 0 && !(money.Amount < MinimumAmount) && !(money.Amount > MaximumAmount) &&
         (SupportedCurrencies.Count == 0 || SupportedCurrencies.Contains(money.Currency)));

    public required PaymentProviderKey ProviderKey { get; init; }

    /// <summary>
    /// Provider-native payment method code (e.g. "card", "momo", "zalopay", "applepay", "captureWallet").
    /// </summary>
    public required string MethodCode { get; init; }

    /// <summary>
    /// Human-readable display name (e.g. "MoMo E-Wallet", "Visa / Mastercard").
    /// </summary>
    public required string DisplayName { get; init; }

    /// <summary>
    /// Normalized high-level method category.
    /// </summary>
    public PaymentMethodType Category { get; init; } = PaymentMethodType.Any;

    /// <summary>
    /// Transaction mode ("oneoff" or "recurring").
    /// </summary>
    public string TransactionMode { get; init; } = "oneoff";

    /// <summary>
    /// Supported client interaction flows (e.g. "qrcode", "redirect", "mobile_sdk", "deeplink").
    /// </summary>
    public IReadOnlyCollection<string> Flows { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Currencies supported by this specific payment method.
    /// </summary>
    public IReadOnlyCollection<Currency> SupportedCurrencies { get; init; } = Array.Empty<Currency>();

    /// <summary>
    /// Countries supported by this specific payment method.
    /// </summary>
    public IReadOnlyCollection<string> SupportedCountries { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Whether this payment method requires or supports fetching a secondary bank list (e.g. Airwallex /pa/config/banks).
    /// </summary>
    public bool HasBankList { get; init; }

    /// <summary>
    /// Optional URL to the payment method's logo/icon.
    /// </summary>
    public string? LogoUrl { get; init; }

    /// <summary>
    /// Whether the payment method is currently active on the merchant account.
    /// </summary>
    public bool IsActive { get; init; } = true;
}
