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
    /// <summary>Confirmed settlement (MoMo transId or ZaloPay zp_trans_id). Retain a known
    /// value when later observations omit it. Never use a creation token or request ID here.</summary>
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
    public override string ToString() => nameof(QueryRefundRequest);

    /// <summary>Original payment identity, including the bound account and channel order ID when available.</summary>
    public PaymentIdentifiers? Payment { get; init; }
    /// <summary>Reserved refund amount. Compare only when the channel returns an amount.</summary>
    public Money? ExpectedAmount { get; init; }
    public PaymentBinding? Binding { get; init; }
    public required string MerchantRefundId { get; init; }
    public required string ProviderRefundRequestId { get; init; }
    public string? ProviderRefundId { get; init; }
}

/// <summary>Optional observations on PaymentProtocolException.InnerException when a refund
/// contradicts the reservation. For reconciliation only. Never confirm or release funds from these fields.</summary>
public interface IRefundConflictEvidence
{
    RefundStatus ObservedStatus { get; }
    string? ObservedRefundId { get; }
    Money? ObservedAmount { get; }
    string RawStatusCode { get; }
    string? RawSubStatusCode { get; }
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
