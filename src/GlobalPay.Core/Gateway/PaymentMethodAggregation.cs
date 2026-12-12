namespace GlobalPay;

public sealed record PaymentMethodReport(
    IReadOnlyList<AvailablePaymentMethod> Methods,
    IReadOnlyDictionary<PaymentProviderKey, GlobalPayException> Failures)
{
    public bool IsComplete => Failures.Count == 0;
}
