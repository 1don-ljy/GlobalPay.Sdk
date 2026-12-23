using System.Collections.ObjectModel;

namespace GlobalPay;

public sealed partial class PaymentGateway
{
    public async Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(PaymentBinding binding,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default)
    {
        ValidateQuery(query);
        var source = await RequireAsync<IPaymentMethodQueryProvider>(binding, true, cancellationToken).ConfigureAwait(false);
        return await ReadMethodsAsync(source, binding, query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AvailablePaymentMethod>> GetAllAvailablePaymentMethodsAsync(PaymentScope scope,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default) =>
        (await AggregateAsync(scope, query, false, cancellationToken).ConfigureAwait(false)).Methods;

    public Task<PaymentMethodReport> GetPaymentMethodsReportAsync(PaymentScope scope,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default) =>
        AggregateAsync(scope, query, true, cancellationToken);

    private static void ValidateQuery(AvailablePaymentMethodsQuery? query)
    {
        if (query?.Amount is not { } amount) return;
        amount.EnsurePositive();
        if (query.TransactionCurrency.HasValue && query.TransactionCurrency != amount.Currency)
            throw new ArgumentException("Payment method currency conflicts with the amount.", nameof(query));
    }

    private static bool MaySupport(PaymentRegistration registration, AvailablePaymentMethodsQuery query)
    {
        if (query.UseSandbox is { } sandbox && sandbox != registration.Binding.Address.UseSandbox) return false;
        var descriptor = registration.Descriptor;
        var currency = query.TransactionCurrency ?? query.Amount?.Currency;
        return !currency.HasValue || !descriptor.HasFixedPaymentCurrencies || descriptor.SupportedCurrencies.Count == 0 ||
            descriptor.SupportedCurrencies.Contains(currency.Value);
    }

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
        ValidateQuery(query);
        // Validate the full authorized snapshot (including revocations and page limits) first.
        // Never answer a positive match from a directory descriptor.
        var registrations = await _resolver.ListAsync(scope, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        int candidates = registrations.Count;
        if (query != null) registrations = registrations.Where(r => MaySupport(r, query)).ToArray();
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
            // Index the validated snapshot once. Older targets enumerate every skipped prefix again.
            int count = Math.Min(batch, registrations.Count - i);
            var tasks = new Task<(IReadOnlyList<AvailablePaymentMethod> Methods, GlobalPayException? Error)>[count];
            for (int j = 0; j < count; j++) tasks[j] = Read(registrations[i + j].Binding);
            var rows = await Task.WhenAll(tasks).ConfigureAwait(false);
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
            PrefilteredCount = candidates - registrations.Count,
            BindingFailures = new ReadOnlyDictionary<PaymentBinding, GlobalPayException>(errors)
        };
    }
}
