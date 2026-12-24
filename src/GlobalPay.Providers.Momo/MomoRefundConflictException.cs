using System.Globalization;

namespace GlobalPay.Providers.Momo;

/// <summary>
/// Inner exception of a <see cref="PaymentProtocolException"/> for inconsistent MoMo refund evidence.
/// Use these observations only for reconciliation. They cannot confirm or release a refund reservation.
/// </summary>
public sealed class MomoRefundConflictException : GlobalPayException, IRefundConflictEvidence
{
    public RefundStatus ObservedStatus { get; }
    public string? ObservedRefundId { get; }
    public Money? ObservedAmount { get; }
    public string RawStatusCode { get; }
    public string? RawSubStatusCode { get; }

    internal MomoRefundConflictException(PaymentProviderKey key, RefundStatus status,
        string? refundId, Money? amount, int resultCode, int? detailCode)
        : base("MoMo refund evidence conflicts with the original reservation.", key)
    {
        ObservedStatus = status;
        ObservedRefundId = refundId;
        ObservedAmount = amount;
        RawStatusCode = resultCode.ToString(CultureInfo.InvariantCulture);
        RawSubStatusCode = detailCode?.ToString(CultureInfo.InvariantCulture);
    }
}
