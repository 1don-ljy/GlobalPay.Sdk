namespace GlobalPay.UnitTests;

/// <summary>In-memory test store with conditional material reads and stable page IDs.</summary>
internal sealed class TestMerchantStore : IPaymentConfigurationStore, IPaymentRegistrationDirectory
{
    private readonly Dictionary<PaymentAddress, (PaymentRegistration Metadata, Func<PaymentConfiguration> Load)> _rows = new();
    private long _version;
    public int Loads;
    public int Reads;

    public void Set(PaymentRegistration registration, Func<PaymentConfiguration> load)
    {
        lock (_rows)
        {
            _rows[registration.Binding.Address] = (registration, load);
            _version++;
        }
    }

    public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Reads);
        lock (_rows) return Task.FromResult(_rows.TryGetValue(address, out var row) ? row.Metadata : null);
    }

    public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision,
        CancellationToken cancellationToken)
    {
        lock (_rows)
        {
            Loads++;
            var row = _rows[binding.Address];
            return Task.FromResult(row.Metadata.Binding == binding && row.Metadata.Revision == expectedRevision
                ? row.Load() : null);
        }
    }

    public Task<PaymentRegistrationPage> GetPageAsync(PaymentScope scope, string? cursor, int pageSize,
        CancellationToken cancellationToken)
    {
        lock (_rows)
        {
            int offset = cursor == null ? 0 : int.Parse(cursor);
            var rows = _rows.Values.Select(v => v.Metadata).Where(m => scope.Allows(m.Binding.Address))
                .OrderBy(m => m.Binding.ProviderKey).ToArray();
            return Task.FromResult(new PaymentRegistrationPage(rows.Skip(offset).Take(pageSize), _version.ToString(),
                offset + pageSize < rows.Length ? (offset + pageSize).ToString() : null));
        }
    }
}
