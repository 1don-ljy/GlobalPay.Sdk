using System.Collections.Concurrent;
using System.Diagnostics;
using GlobalPay.Http;

namespace GlobalPay;

/// <summary>Only external registrations use this bounded cache. Slots are never shared between addresses.</summary>
internal sealed class VersionedProviderCache : IMerchantCacheInvalidator
{
    private sealed class Slot
    {
        public bool Retired;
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

    private readonly object _maintenance = new();
    private int _count;
    private volatile bool _evicting;
    private readonly ConcurrentDictionary<PaymentAddress, Slot> _slots = new();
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
        while (_slots.TryGetValue(address, out var slot))
        {
            lock (slot)
            {
                if (slot.Retired) continue;
                if (minimumRevision > slot.MinimumRevision) slot.Advance(minimumRevision);
                return;
            }
        }
    }

    private static bool Fresh(long now, long since, TimeSpan limit) =>
        limit > TimeSpan.Zero && since != 0 && now >= since && now - since < limit.TotalSeconds * Stopwatch.Frequency;

    // A shared read can start before or after the caller reaches the cache.
    private bool ValidFor(Slot slot, long requestedAt) =>
        slot.ValidatedAt >= requestedAt || Fresh(requestedAt, slot.ValidatedAt, _options.MetadataLifetime);

    private Slot? TryAcquire(PaymentAddress address)
    {
        if (!_slots.TryGetValue(address, out var slot)) return null;
        lock (slot)
        {
            // A lookup may have raced a removal before we pinned the slot.
            if (slot.Retired || _evicting) return null;
            slot.Users++;
            return slot;
        }
    }

    private Slot Acquire(PaymentAddress address, PaymentCacheTrace? trace)
    {
        if (Fresh(Stopwatch.GetTimestamp(), Volatile.Read(ref _lastSweep), _options.IdleLifetime)
            && TryAcquire(address) is { } hit) return hit;

        // Only membership changes and periodic sweeps share this lock. Lock order:
        // maintenance, then one private slot. No slot owner waits for maintenance.
        lock (_maintenance)
        {
            var now = Stopwatch.GetTimestamp();
            if (!Fresh(now, _lastSweep, _options.IdleLifetime))
            {
                Volatile.Write(ref _lastSweep, now);
                foreach (var pair in _slots)
                {
                    lock (pair.Value)
                    {
                        if (pair.Value.CanEvict && !Fresh(now, pair.Value.LastUse, _options.IdleLifetime))
                        {
                            Remove(pair.Key, pair.Value);
                            if (trace != null) trace.IdleEvictions++;
                        }
                    }
                }
            }

            if (TryAcquire(address) is { } current) return current;
            if (_count >= _options.MaxEntries)
            {
                if (!TryEvict())
                {
                    if (trace != null) trace.CapacityRejected = true;
                    throw MerchantErrors.Unavailable(address.ProviderKey);
                }
                if (trace != null) trace.CapacityEvictions++;
            }
            var slot = new Slot { Users = 1 };
            _slots[address] = slot;
            _count++;
            return slot;
        }
    }

    private void Remove(PaymentAddress address, Slot slot)
    {
        slot.Retired = true;
        _slots.TryRemove(address, out _);
        _count--;
    }

    // _maintenance serializes admissions. While choosing a victim, hits that would
    // pin it must wait outside the slot lock. Already pinned calls can still finish.
    private bool TryEvict()
    {
        _evicting = true;
        try
        {
            long oldest = long.MaxValue;
            PaymentAddress? victim = null;
            foreach (var pair in _slots)
            {
                if (Volatile.Read(ref pair.Value.LastUse) >= oldest) continue;
                lock (pair.Value)
                {
                    if (!pair.Value.CanEvict || pair.Value.LastUse >= oldest) continue;
                    victim = pair.Key;
                    oldest = pair.Value.LastUse;
                }
            }
            if (victim == null) return false;
            var slot = _slots[victim];
            lock (slot) Remove(victim, slot);
            return true;
        }
        finally { _evicting = false; }
    }

    internal async Task<PaymentRegistration> ReadAsync(PaymentAddress address, CancellationToken ct)
    {
        var result = await ResolveAsync(address, null, true, ct).ConfigureAwait(false);
        return result.Registration;
    }

    internal async Task<IPaymentProvider> GetAsync(PaymentBinding binding, bool activeOnly, CancellationToken ct,
        bool requireLegacyDescriptor = false)
    {
        var result = await ResolveAsync(binding.Address, binding, activeOnly, ct, requireLegacyDescriptor).ConfigureAwait(false);
        return result.Provider!;
    }

    // Called under the slot lock. Only the actual read can set the freshness timestamp.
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
        PaymentCacheTrace? trace, CancellationToken ct)
    {
        TaskCompletionSource<PaymentRegistration?> refresh;
        bool owner;
        lock (slot)
        {
            if (slot.Registration is { } current && ValidFor(slot, requestedAt))
            {
                if (trace != null) trace.MetadataHit = true;
                return current;
            }
            owner = slot.Refreshing == null;
            if (!owner && trace != null) trace.MetadataJoined = true;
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

        lock (slot)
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
        PaymentAddress address, PaymentBinding? expected, bool activeOnly, CancellationToken ct, bool requireLegacyDescriptor = false)
    {
        ct.ThrowIfCancellationRequested();
        var key = address.ProviderKey;
        bool cacheMetadata = _options.MetadataLifetime > TimeSpan.Zero;
        var trace = _options.OnCacheResolved == null ? null : new PaymentCacheTrace();
        var started = trace == null ? 0 : Stopwatch.GetTimestamp();
        Slot? slot = null;
        try
        {
            slot = Acquire(address, trace);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (trace != null) trace.Attempts++;
                // Strict mode must never join a read started before this caller arrived.
                var requestedAt = cacheMetadata ? Stopwatch.GetTimestamp() : 0;
                var metadata = cacheMetadata
                    ? await ReadCachedAsync(slot, address, requestedAt, trace, ct).ConfigureAwait(false)
                    : await Reads.RunAsync(token => _store.GetRevisionAsync(address, token),
                        PaymentStoreReadKind.Metadata, key, ct).ConfigureAwait(false) ?? throw MerchantErrors.NotFound(key);
                if (metadata == null) continue;
                var binding = metadata.Binding;
                if (binding.Address != address || (expected != null && expected != binding))
                    throw MerchantErrors.Mismatch(key);

                TaskCompletionSource<IPaymentProvider?> load;
                bool owner;
                lock (slot)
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
                    if (requireLegacyDescriptor) PaymentProviderResolver.RequireLegacyDescriptor(metadata);
                    if (expected == null) return (metadata, null);
                    if (slot.Provider != null)
                    {
                        if (trace != null) trace.ProviderHit = true;
                        return (metadata, slot.Provider);
                    }

                    owner = slot.Loading == null;
                    if (trace != null)
                    {
                        if (owner) trace.LoadStarted = true;
                        else trace.LoadJoined = true;
                    }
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
                lock (slot)
                {
                    if (provider != null && ReferenceEquals(slot.Provider, provider) &&
                        slot.MinimumRevision == metadata.Revision && (_options.MetadataLifetime == TimeSpan.Zero ||
                            Fresh(Stopwatch.GetTimestamp(), slot.ValidatedAt, _options.MetadataLifetime)))
                        return (metadata, provider);
                }
            }
            throw MerchantErrors.Unavailable(key);
        }
        catch (GlobalPayException ex) when (trace != null)
        {
            trace.ErrorCode = ex.ProviderErrorCode;
            throw;
        }
        catch (OperationCanceledException) when (trace != null)
        {
            trace.ErrorCode = "CANCELLED";
            throw;
        }
        finally
        {
            if (slot != null)
            {
                lock (slot)
                {
                    slot.Users--;
                    slot.LastUse = Stopwatch.GetTimestamp();
                }
            }
            if (trace != null)
            {
                trace.Entries = Volatile.Read(ref _count);
                trace.Elapsed = TimeSpan.FromTicks((long)((Stopwatch.GetTimestamp() - started) *
                    ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
                try { _options.OnCacheResolved!(trace); }
                catch (Exception) { /* Diagnostics are best effort and cannot change the outcome. */ }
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

        lock (slot)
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
