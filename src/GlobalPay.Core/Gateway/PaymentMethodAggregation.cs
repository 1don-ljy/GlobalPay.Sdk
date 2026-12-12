namespace GlobalPay;

public sealed record PaymentMethodReport(
    IReadOnlyList<AvailablePaymentMethod> Methods,
    IReadOnlyDictionary<PaymentProviderKey, GlobalPayException> Failures)
{
    public bool IsComplete => Failures.Count == 0;
}

public static class PaymentMethodAggregation
{
    /// <summary>Opt in to partial results. The original aggregate operation remains fail-fast.</summary>
    public static async Task<PaymentMethodReport> GetPaymentMethodsReportAsync(this IPaymentGateway gateway,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default)
    {
        if (gateway == null) throw new ArgumentNullException(nameof(gateway));
        var methods = new List<AvailablePaymentMethod>();
        var failures = new Dictionary<PaymentProviderKey, GlobalPayException>();
        foreach (var key in gateway.RegisteredKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (gateway.GetRequiredProvider(key) is not IPaymentMethodQueryProvider source) continue;
            try
            {
                methods.AddRange(await source.GetAvailablePaymentMethodsAsync(query, cancellationToken).ConfigureAwait(false));
            }
            catch (GlobalPayException e)
            {
                failures.Add(key, e);
            }
        }
        return new PaymentMethodReport(methods.AsReadOnly(),
            new System.Collections.ObjectModel.ReadOnlyDictionary<PaymentProviderKey, GlobalPayException>(failures));
    }
}
