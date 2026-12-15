namespace GlobalPay;

public sealed record PaymentMethodReport(
    IReadOnlyList<AvailablePaymentMethod> Methods,
    IReadOnlyDictionary<PaymentProviderKey, GlobalPayException> Failures)
{
    /// <summary>Active registrations excluded by invariant filters before provider resolution.</summary>
    public int PrefilteredCount { get; init; }
    public bool IsComplete => Failures.Count == 0;
    public IReadOnlyDictionary<PaymentBinding, GlobalPayException> BindingFailures { get; init; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<PaymentBinding, GlobalPayException>(
            new Dictionary<PaymentBinding, GlobalPayException>());
}
