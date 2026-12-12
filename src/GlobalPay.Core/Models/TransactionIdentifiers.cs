namespace GlobalPay;

/// <summary>Explicit payment identity. A request ID, action token or intent ID is never a settlement transaction ID.</summary>
public sealed record PaymentIdentifiers
{
    public PaymentBinding? Binding { get; init; }
    public required PaymentProviderKey ProviderKey { get; init; }
    public string? MerchantOrderId { get; init; }
    public string? PaymentAttemptId { get; init; }
    public string? ProviderOrderId { get; init; }
    public string? ProviderRequestId { get; init; }
    public string? ProviderTransactionId { get; init; }
    public string? AccountId { get; init; }
    public string? PaymentMethodCode { get; init; }

    public void ValidateFor(PaymentProviderKey providerKey, string merchantOrderId)
    {
        if (ProviderKey.IsEmpty || ProviderKey != providerKey ||
            (MerchantOrderId != null && MerchantOrderId != merchantOrderId))
            throw new ArgumentException("Payment belongs to another registration or merchant order.");
    }
}

public sealed record RefundIdentifiers
{
    public PaymentBinding? Binding { get; init; }
    public required PaymentProviderKey ProviderKey { get; init; }
    public required string MerchantRefundId { get; init; }
    public required string ProviderRefundRequestId { get; init; }
    public string? ProviderRefundId { get; init; }
    public PaymentIdentifiers? Payment { get; init; }
}

public sealed record QueryRefundRequest
{
    public PaymentBinding? Binding { get; init; }
    public required string MerchantRefundId { get; init; }
    public required string ProviderRefundRequestId { get; init; }
    public string? ProviderRefundId { get; init; }
}

public sealed record RefundQueryResult
{
    public required RefundIdentifiers Identifiers { get; init; }
    public required RefundStatus Status { get; init; }
    public required string RawStatusCode { get; init; }
    public string? RawSubStatusCode { get; init; }
    public string? StatusMessage { get; init; }
    /// <summary>Only populated if the provider actually confirms an amount.</summary>
    public Money? ConfirmedAmount { get; init; }
}
