using System.Collections.ObjectModel;

namespace GlobalPay;

public sealed partial class PaymentGateway
{
    public async Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(PaymentBinding binding,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default)
    {
        var source = await RequireAsync<IPaymentMethodQueryProvider>(binding, true, cancellationToken).ConfigureAwait(false);
        return await ReadMethodsAsync(source, binding, query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AvailablePaymentMethod>> GetAllAvailablePaymentMethodsAsync(PaymentScope scope,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default) =>
        (await AggregateAsync(scope, query, false, cancellationToken).ConfigureAwait(false)).Methods;

    public Task<PaymentMethodReport> GetPaymentMethodsReportAsync(PaymentScope scope,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default) =>
        AggregateAsync(scope, query, true, cancellationToken);

    private static async Task<IReadOnlyList<AvailablePaymentMethod>> ReadMethodsAsync(
        IPaymentMethodQueryProvider source, PaymentBinding binding, AvailablePaymentMethodsQuery? query, CancellationToken ct)
    {
        if (query?.UseSandbox is { } sandbox && sandbox != binding.Address.UseSandbox)
            return Array.Empty<AvailablePaymentMethod>();
        var methods = await source.GetAvailablePaymentMethodsAsync(query, ct).ConfigureAwait(false);
        foreach (var method in methods) CheckKey(binding, method.ProviderKey);
        return methods;
    }

    private async Task<PaymentMethodReport> AggregateAsync(PaymentScope scope,
        AvailablePaymentMethodsQuery? query, bool partial, CancellationToken ct)
    {
        var registrations = await _resolver.ListAsync(scope, ct).ConfigureAwait(false);
        var results = new List<AvailablePaymentMethod>();
        var errors = new Dictionary<PaymentBinding, GlobalPayException>();
        // The strict operation preserves fail-fast semantics. Partial batches maintain directory order.
        int batch = partial ? _resolver.Options.MaxConcurrentQueries : 1;
        async Task<(IReadOnlyList<AvailablePaymentMethod> Methods, GlobalPayException? Error)> Read(PaymentBinding binding)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var provider = await _resolver.GetAsync(binding, true, ct).ConfigureAwait(false);
                if (provider is IPaymentMethodQueryProvider source)
                    return (await ReadMethodsAsync(source, binding, query, ct).ConfigureAwait(false), null);
                return (Array.Empty<AvailablePaymentMethod>(), null);
            }
            catch (GlobalPayException ex) when (partial) { return (Array.Empty<AvailablePaymentMethod>(), ex); }
        }
        for (int i = 0; i < registrations.Count; i += batch)
        {
            var rows = await Task.WhenAll(registrations.Skip(i).Take(batch).Select(r => Read(r.Binding))).ConfigureAwait(false);
            for (int j = 0; j < rows.Length; j++)
            {
                var row = rows[j];
                var binding = registrations[i + j].Binding;
                if (row.Error != null) errors.Add(binding, row.Error);
                else if (row.Methods.Count > _resolver.Options.MaxAggregatedMethods - results.Count)
                {
                    var overflow = new GlobalPayException("Narrow the checkout scope.", binding.ProviderKey, "PAYMENT_METHOD_LIMIT");
                    if (!partial) throw overflow;
                    errors.Add(binding, overflow);
                }
                else results.AddRange(row.Methods);
            }
        }
        return new PaymentMethodReport(results.AsReadOnly(),
            new ReadOnlyDictionary<PaymentProviderKey, GlobalPayException>(
                errors.ToDictionary(e => e.Key.ProviderKey, e => e.Value)))
        {
            BindingFailures = new ReadOnlyDictionary<PaymentBinding, GlobalPayException>(errors)
        };
    }
}
