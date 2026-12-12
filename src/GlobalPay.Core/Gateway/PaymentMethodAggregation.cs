namespace GlobalPay;

public sealed record PaymentMethodReport(
    IReadOnlyList<AvailablePaymentMethod> Methods,
    IReadOnlyDictionary<PaymentProviderKey, GlobalPayException> Failures)
{
    public bool IsComplete => Failures.Count == 0;
    public IReadOnlyDictionary<PaymentBinding, GlobalPayException> BindingFailures { get; init; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<PaymentBinding, GlobalPayException>(
            new Dictionary<PaymentBinding, GlobalPayException>());
}
