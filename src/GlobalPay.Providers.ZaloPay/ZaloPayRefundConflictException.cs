namespace GlobalPay.Providers.ZaloPay;

/// <summary>
/// Inner exception of a <see cref="PaymentProtocolException"/> for a contradictory refund response.
/// These observations are for reconciliation only. Never apply them as a confirmed refund.
/// </summary>
public sealed class ZaloPayRefundConflictException : GlobalPayException, IRefundConflictEvidence
{
    public RefundStatus ObservedStatus { get; }
    public string? ObservedRefundId { get; }
    public Money? ObservedAmount { get; }
    public string RawStatusCode { get; }
    public string? RawSubStatusCode { get; }

    internal ZaloPayRefundConflictException(PaymentProviderKey key, RefundStatus status,
        string? refundId, Money? amount, string code, string? subCode)
        : base("Refund evidence conflicts with the original reservation.", key)
    {
        ObservedStatus = status;
        ObservedRefundId = refundId;
        ObservedAmount = amount;
        RawStatusCode = code;
        RawSubStatusCode = subCode;
    }
}
