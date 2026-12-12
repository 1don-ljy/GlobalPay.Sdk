using System.Diagnostics;
using GlobalPay.Http;

namespace GlobalPay;

/// <summary>Only external registrations use this bounded cache. Slots are never shared between addresses.</summary>
internal sealed class VersionedProviderCache : IMerchantCacheInvalidator
{
    private sealed class Slot
    {
        public int Users;
        public long LastUse;
        public long MinimumRevision;
        public long ValidatedAt;
        public PaymentRegistration? Registration;
        public IPaymentProvider? Provider;
        public TaskCompletionSource<IPaymentProvider?>? Loading;

        public void Advance(long revision)
        {
            MinimumRevision = revision;
            Registration = null;
            Provider = null;
            Loading = null;
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<PaymentAddress, Slot> _slots = new();
    private readonly IPaymentConfigurationStore _store;
    private readonly IPaymentHttpTransport _transport;
    private readonly IReadOnlyDictionary<PaymentProviderKey, IPaymentProviderFactory> _factories;
    private readonly PaymentResolverOptions _options;
    private readonly SemaphoreSlim _loads;
    private long _lastSweep;

    public VersionedProviderCache(IPaymentConfigurationStore store, IPaymentHttpTransport transport,
        IReadOnlyDictionary<PaymentProviderKey, IPaymentProviderFactory> factories, PaymentResolverOptions options)
    {
        options.Validate();
        _store = store;
        _transport = transport;
        _factories = factories;
        _options = options;
        _loads = new SemaphoreSlim(options.MaxConcurrentLoads);
    }

    public void Invalidate(PaymentAddress address, long minimumRevision)
    {
        if (address == null) throw new ArgumentNullException(nameof(address));
        if (minimumRevision <= 0) throw new ArgumentOutOfRangeException(nameof(minimumRevision));
        lock (_gate)
        {
            // Cold reads always hit the authoritative store. Only a live slot can serve stale data.
            if (_slots.TryGetValue(address, out var slot) && minimumRevision > slot.MinimumRevision)
                slot.Advance(minimumRevision);
        }
    }

    private static bool Fresh(long now, long since, TimeSpan limit) =>
        limit > TimeSpan.Zero && since != 0 && now >= since && now - since < limit.TotalSeconds * Stopwatch.Frequency;

    private Slot Acquire(PaymentAddress address)
    {
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();
            if (!Fresh(now, _lastSweep, _options.IdleLifetime))
            {
                _lastSweep = now;
                foreach (var key in _slots.Where(p => p.Value.Users == 0 && p.Value.Loading == null &&
                    !Fresh(now, p.Value.LastUse, _options.IdleLifetime)).Select(p => p.Key).ToArray())
                    _slots.Remove(key);
            }

            if (!_slots.TryGetValue(address, out var slot))
            {
                if (_slots.Count >= _options.MaxEntries)
                {
                    var oldest = _slots.Where(p => p.Value.Users == 0 && p.Value.Loading == null)
                        .OrderBy(p => p.Value.LastUse).FirstOrDefault();
                    if (oldest.Key == null) throw MerchantErrors.Unavailable(address.ProviderKey);
                    _slots.Remove(oldest.Key);
                }
                _slots.Add(address, slot = new Slot());
            }
            slot.Users++;
            return slot;
        }
    }

    internal async Task<PaymentRegistration> ReadAsync(PaymentAddress address, CancellationToken ct)
    {
        var result = await ResolveAsync(address, null, true, ct).ConfigureAwait(false);
        return result.Registration;
    }

    internal async Task<IPaymentProvider> GetAsync(PaymentBinding binding, bool activeOnly, CancellationToken ct)
    {
        var result = await ResolveAsync(binding.Address, binding, activeOnly, ct).ConfigureAwait(false);
        return result.Provider!;
    }

    private async Task<(PaymentRegistration Registration, IPaymentProvider? Provider)> ResolveAsync(
        PaymentAddress address, PaymentBinding? expected, bool activeOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = address.ProviderKey;
        var slot = Acquire(address);
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var started = Stopwatch.GetTimestamp();
                PaymentRegistration? metadata;
                lock (_gate)
                    metadata = Fresh(started, slot.ValidatedAt, _options.MetadataLifetime) ? slot.Registration : null;

                bool cached = metadata != null;
                metadata ??= await StoreRead.RunAsync(token => _store.GetRevisionAsync(address, token),
                    _options.LoadTimeout, key, ct).ConfigureAwait(false);
                if (metadata == null) throw MerchantErrors.NotFound(key);
                var binding = metadata.Binding;
                if (binding.Address != address || (expected != null && expected != binding))
                    throw MerchantErrors.Mismatch(key);

                TaskCompletionSource<IPaymentProvider?> load;
                bool owner;
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (metadata.Revision < slot.MinimumRevision) continue;
                    if (slot.Registration is { } prior && (prior.Binding != binding ||
                        (prior.Revision == metadata.Revision && prior.State != metadata.State)))
                        throw MerchantErrors.Mismatch(key);
                    if (metadata.Revision > slot.MinimumRevision) slot.Advance(metadata.Revision);
                    slot.Registration = metadata;
                    if (!cached) slot.ValidatedAt = started;
                    if (metadata.State == MerchantState.Revoked || (activeOnly && metadata.State != MerchantState.Active))
                        throw MerchantErrors.Disabled(key);
                    if (!_factories.ContainsKey(binding.ChannelKey)) throw MerchantErrors.Invalid(key);
                    if (expected == null || slot.Provider != null) return (metadata, slot.Provider);

                    owner = slot.Loading == null;
                    load = slot.Loading ??= new TaskCompletionSource<IPaymentProvider?>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                }

                if (owner)
                {
                    StoreRead.ObserveFailure(load.Task);
                    _ = LoadAsync(slot, metadata, load);
                }
                var provider = await StoreRead.WaitAsync(load.Task, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (provider != null && ReferenceEquals(slot.Provider, provider) &&
                        slot.MinimumRevision == metadata.Revision && (_options.MetadataLifetime == TimeSpan.Zero ||
                            Fresh(Stopwatch.GetTimestamp(), slot.ValidatedAt, _options.MetadataLifetime)))
                        return (metadata, provider);
                }
            }
            throw MerchantErrors.Unavailable(key);
        }
        finally
        {
            lock (_gate)
            {
                slot.Users--;
                slot.LastUse = Stopwatch.GetTimestamp();
            }
        }
    }

    private async Task LoadAsync(Slot slot, PaymentRegistration registration,
        TaskCompletionSource<IPaymentProvider?> completion)
    {
        var binding = registration.Binding;
        IPaymentProvider? result = null;
        GlobalPayException? failure = null;
        try
        {
            using var lifetime = new CancellationTokenSource(_options.LoadTimeout);
            await _loads.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                var snapshot = await StoreRead.RunAsync(
                    token => _store.LoadAsync(binding, registration.Revision, token), _options.LoadTimeout,
                    binding.ProviderKey, lifetime.Token).ConfigureAwait(false);
                if (snapshot != null)
                {
                    if (snapshot.Binding != binding || snapshot.Revision != registration.Revision)
                        throw MerchantErrors.Mismatch(binding.ProviderKey);
                    try
                    {
                        result = _factories[binding.ChannelKey].Create(snapshot, _transport);
                        MerchantIdentity.Validate(binding, result, requireIdentity: true);
                    }
                    catch (Exception)
                    {
                        throw MerchantErrors.Invalid(binding.ProviderKey);
                    }
                    lifetime.Token.ThrowIfCancellationRequested();
                }
            }
            finally { _loads.Release(); }
        }
        catch (GlobalPayException ex) { failure = ex; }
        catch (Exception) { failure = MerchantErrors.Unavailable(binding.ProviderKey); }

        lock (_gate)
        {
            // Invalidation severs the old flight. A late completion must never overwrite its successor.
            if (slot.Loading != completion)
            {
                completion.TrySetResult(null);
                return;
            }
            slot.Loading = null;
            if (failure != null || result == null) slot.ValidatedAt = 0;
            if (failure != null) completion.TrySetException(failure);
            else
            {
                slot.Provider = result;
                completion.TrySetResult(result);
            }
        }
    }
}

internal static class MerchantIdentity
{
    internal static void Validate(PaymentBinding binding, IPaymentProvider provider, bool requireIdentity)
    {
        var d = provider.Descriptor;
        if (binding.ProviderKey != provider.ProviderKey || d.ProviderKey != provider.ProviderKey ||
            d.ChannelKey != binding.ChannelKey || d.UseSandbox != binding.Address.UseSandbox)
            throw MerchantErrors.Mismatch(binding.ProviderKey);
        if (provider is IPaymentMerchantIdentity identity)
        {
            if (identity.MerchantId != binding.MerchantId || identity.AccountId != binding.AccountId)
                throw MerchantErrors.Mismatch(binding.ProviderKey);
        }
        else if (requireIdentity) throw MerchantErrors.Invalid(binding.ProviderKey);
    }
}
