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
        public TaskCompletionSource<PaymentRegistration?>? Refreshing;
        public IPaymentProvider? Provider;
        public TaskCompletionSource<IPaymentProvider?>? Loading;
        public bool CanEvict => Users == 0 && Refreshing == null && Loading == null;

        public void Advance(long revision)
        {
            MinimumRevision = revision;
            Registration = null;
            Refreshing = null;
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
    internal StoreRead Reads { get; }
    private long _lastSweep;

    public VersionedProviderCache(IPaymentConfigurationStore store, IPaymentHttpTransport transport,
        IReadOnlyDictionary<PaymentProviderKey, IPaymentProviderFactory> factories, PaymentResolverOptions options)
    {
        options.Validate();
        _store = store;
        _transport = transport;
        _factories = factories;
        _options = options;
        Reads = new StoreRead(options);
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

    // A shared read can start before or after the caller reaches the cache.
    private bool ValidFor(Slot slot, long requestedAt) =>
        slot.ValidatedAt >= requestedAt || Fresh(requestedAt, slot.ValidatedAt, _options.MetadataLifetime);

    private Slot Acquire(PaymentAddress address)
    {
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();
            if (!Fresh(now, _lastSweep, _options.IdleLifetime))
            {
                _lastSweep = now;
                foreach (var key in _slots.Where(p => p.Value.CanEvict &&
                    !Fresh(now, p.Value.LastUse, _options.IdleLifetime)).Select(p => p.Key).ToArray())
                    _slots.Remove(key);
            }

            if (!_slots.TryGetValue(address, out var slot))
            {
                if (_slots.Count >= _options.MaxEntries)
                {
                    var oldest = _slots.Where(p => p.Value.CanEvict)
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

    // Called under _gate. Only the actual read can set the freshness timestamp.
    private static bool TryPublish(Slot slot, PaymentRegistration metadata, long started)
    {
        if (metadata.Revision < slot.MinimumRevision) return false;
        if (slot.Registration is { } prior && (prior.Binding != metadata.Binding ||
            (prior.Revision == metadata.Revision && prior.State != metadata.State)))
            throw MerchantErrors.Mismatch(metadata.Binding.ProviderKey);
        if (metadata.Revision > slot.MinimumRevision) slot.Advance(metadata.Revision);
        slot.Registration = metadata;
        slot.ValidatedAt = started;
        return true;
    }

    private async Task<PaymentRegistration?> ReadCachedAsync(Slot slot, PaymentAddress address, long requestedAt,
        CancellationToken ct)
    {
        TaskCompletionSource<PaymentRegistration?> refresh;
        bool owner;
        lock (_gate)
        {
            if (slot.Registration is { } current && ValidFor(slot, requestedAt))
                return current;
            owner = slot.Refreshing == null;
            refresh = slot.Refreshing ??= new TaskCompletionSource<PaymentRegistration?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }
        if (owner)
        {
            StoreRead.ObserveFailure(refresh.Task);
            _ = RefreshAsync(slot, address, refresh);
        }
        return await StoreRead.WaitAsync(refresh.Task, ct).ConfigureAwait(false);
    }

    private async Task RefreshAsync(Slot slot, PaymentAddress address, TaskCompletionSource<PaymentRegistration?> refresh)
    {
        var started = Stopwatch.GetTimestamp();
        PaymentRegistration? metadata = null;
        GlobalPayException? failure = null;
        try
        {
            metadata = await Reads.RunAsync(token => _store.GetRevisionAsync(address, token),
                PaymentStoreReadKind.Metadata, address.ProviderKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch (GlobalPayException ex) { failure = ex; }
        catch (Exception) { failure = MerchantErrors.Unavailable(address.ProviderKey); }

        lock (_gate)
        {
            // Invalidation detached this read. Its waiters must use the newer revision.
            if (slot.Refreshing != refresh)
            {
                refresh.TrySetResult(null);
                return;
            }
            slot.Refreshing = null;
            if (failure != null) refresh.TrySetException(failure);
            else if (metadata == null) refresh.TrySetException(MerchantErrors.NotFound(address.ProviderKey));
            else if (metadata.Binding.Address != address) refresh.TrySetException(MerchantErrors.Mismatch(address.ProviderKey));
            else
            {
                try { refresh.TrySetResult(TryPublish(slot, metadata, started) ? metadata : null); }
                catch (GlobalPayException ex) { refresh.TrySetException(ex); }
            }
        }
    }

    private async Task<(PaymentRegistration Registration, IPaymentProvider? Provider)> ResolveAsync(
        PaymentAddress address, PaymentBinding? expected, bool activeOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = address.ProviderKey;
        bool cacheMetadata = _options.MetadataLifetime > TimeSpan.Zero;
        var slot = Acquire(address);
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                // Strict mode must never join a read started before this caller arrived.
                var requestedAt = cacheMetadata ? Stopwatch.GetTimestamp() : 0;
                var metadata = cacheMetadata
                    ? await ReadCachedAsync(slot, address, requestedAt, ct).ConfigureAwait(false)
                    : await Reads.RunAsync(token => _store.GetRevisionAsync(address, token),
                        PaymentStoreReadKind.Metadata, key, ct).ConfigureAwait(false) ?? throw MerchantErrors.NotFound(key);
                if (metadata == null) continue;
                var binding = metadata.Binding;
                if (binding.Address != address || (expected != null && expected != binding))
                    throw MerchantErrors.Mismatch(key);

                TaskCompletionSource<IPaymentProvider?> load;
                bool owner;
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (cacheMetadata)
                    {
                        // A slow shared read may already have been too old when this caller joined.
                        if (!ReferenceEquals(slot.Registration, metadata) || !ValidFor(slot, requestedAt)) continue;
                    }
                    else if (!TryPublish(slot, metadata, 0)) continue;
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
            var snapshot = await Reads.RunAsync(
                token => _store.LoadAsync(binding, registration.Revision, token), PaymentStoreReadKind.Configuration,
                binding.ProviderKey, CancellationToken.None).ConfigureAwait(false);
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
            }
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
