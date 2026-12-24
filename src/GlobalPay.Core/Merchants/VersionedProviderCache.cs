using System.Collections.Concurrent;
using System.Diagnostics;
using GlobalPay.Http;

namespace GlobalPay;

/// <summary>Only external registrations use this bounded cache. Slots are never shared between addresses.</summary>
internal sealed class VersionedProviderCache : IMerchantCacheInvalidator
{
    private sealed class Slot
    {
        public Slot(PaymentAddress address) => Address = address;
        public readonly PaymentAddress Address;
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
    private readonly List<Slot> _members = new();
    private readonly Random _random = new();
    private int _count;
    private volatile bool _evicting;
    private readonly ConcurrentDictionary<PaymentAddress, Slot> _slots = new();
    // Only explicit committed notifications use this separate bounded history. Directory scans and
    // ordinary cache misses must not displace a revocation. All writers hold _maintenance.
    private readonly ConcurrentDictionary<PaymentAddress, long> _notified = new();
    private readonly Queue<PaymentAddress> _notificationOrder = new();
    internal int NotificationCount => _notified.Count;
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
        lock (_maintenance)
        {
            // Serialize the handoff with admission and retirement. The warm read path still locks only its slot.
            if (_slots.TryGetValue(address, out var slot))
            {
                lock (slot)
                {
                    if (minimumRevision > slot.MinimumRevision) slot.Advance(minimumRevision);
                    minimumRevision = slot.MinimumRevision;
                }
            }
            if (_notified.TryGetValue(address, out var previous))
            {
                if (previous >= minimumRevision) return;
            }
            else
            {
                if (_notificationOrder.Count == _options.MaxEntries)
                    _notified.TryRemove(_notificationOrder.Dequeue(), out _);
                _notificationOrder.Enqueue(address);
            }
            _notified[address] = minimumRevision;
        }
    }

    internal void ObserveDirectory(PaymentRegistration registration)
    {
        var address = registration.Binding.Address;
        if (_notified.TryGetValue(address, out var floor) && registration.Revision < floor)
            throw MerchantErrors.Unavailable(address.ProviderKey);
        while (_slots.TryGetValue(address, out var slot))
        {
            lock (slot)
            {
                if (slot.Retired) continue;
                if (registration.Revision < slot.MinimumRevision) throw MerchantErrors.Unavailable(address.ProviderKey);
                if (registration.Revision > slot.MinimumRevision) slot.Advance(registration.Revision);
                return;
            }
        }
    }

    private static bool Fresh(long now, long since, TimeSpan limit) =>
        limit > TimeSpan.Zero && since != 0 && now >= since && now - since < limit.TotalSeconds * Stopwatch.Frequency;

    // A caller can release a slot after a sweep starts but before that sweep locks it.
    internal static bool IdleAt(long sweepStarted, long lastUse, TimeSpan lifetime) =>
        lastUse <= sweepStarted && !Fresh(sweepStarted, lastUse, lifetime);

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
                for (int i = _count - 1; i >= 0; i--)
                {
                    var idle = _members[i];
                    lock (idle)
                    {
                        if (idle.CanEvict && IdleAt(now, idle.LastUse, _options.IdleLifetime))
                        {
                            RemoveAt(i);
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
            _notified.TryGetValue(address, out long floor);
            var slot = new Slot(address) { Users = 1, MinimumRevision = floor };
            _members.Add(slot);
            _slots[address] = slot;
            _count++;
            return slot;
        }
    }

    // Only _maintenance mutates this dense index. Swap removal keeps sampling O(1) without
    // adding a global recency list or requiring the hot path to take a second lock.
    private void RemoveAt(int index)
    {
        var slot = _members[index];
        slot.Retired = true;
        _slots.TryRemove(slot.Address, out _);
        _count--;
        _members[index] = _members[_count];
        _members.RemoveAt(_count);
    }

    private bool TryEvict()
    {
        // Sample one address per region. Exact LRU also evicts the next request on every
        // miss of a cyclic capacity+1 scan. Sampling avoids that deterministic pattern.
        const int sampleSize = 8;
        int samples = Math.Min(_count, sampleSize);
        long oldest = long.MaxValue;
        int victim = -1;
        for (int i = 0; i < samples; i++)
        {
            int index = _count <= sampleSize ? i :
                _random.Next((int)((long)i * _count / samples), (int)((long)(i + 1) * _count / samples));
            var candidate = _members[index];
            if (Volatile.Read(ref candidate.LastUse) >= oldest) continue;
            lock (candidate)
            {
                if (!candidate.CanEvict || candidate.LastUse >= oldest) continue;
                oldest = candidate.LastUse;
                victim = index;
            }
        }

        // Hits can still pin or refresh a sampled slot. Recheck before retiring it.
        if (victim >= 0)
        {
            var slot = _members[victim];
            lock (slot)
            {
                if (slot.CanEvict && slot.LastUse == oldest)
                {
                    RemoveAt(victim);
                    return true;
                }
            }
        }

        // A busy sample is not evidence of saturation. Only on this slow path temporarily
        // defer new pins, checking every slot before rejecting admission.
        _evicting = true;
        try
        {
            for (int i = 0; i < _count; i++)
            {
                var slot = _members[i];
                lock (slot)
                {
                    if (!slot.CanEvict) continue;
                    RemoveAt(i);
                    return true;
                }
            }
            return false;
        }
        finally { _evicting = false; }
    }

    internal async Task<PaymentRegistration> ReadAsync(PaymentAddress address, CancellationToken ct,
        PaymentBinding? expected = null)
    {
        var result = await ResolveAsync(address, expected, activeOnly: expected == null, ct, loadProvider: false).ConfigureAwait(false);
        return result.Registration;
    }

    internal async Task<IPaymentProvider> GetAsync(PaymentBinding binding, bool activeOnly, CancellationToken ct,
        bool requireLegacyDescriptor = false)
    {
        var result = await ResolveAsync(binding.Address, binding, activeOnly, ct, loadProvider: true, requireLegacyDescriptor).ConfigureAwait(false);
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
        PaymentAddress address, PaymentBinding? expected, bool activeOnly, CancellationToken ct,
        bool loadProvider, bool requireLegacyDescriptor = false)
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
                    if (!loadProvider) return (metadata, null);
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
            d.ChannelKey != binding.ChannelKey || d.UseSandbox != binding.Address.UseSandbox ||
            (provider as IPaymentLoginIdentity)?.LoginAsAccountId != binding.LoginAsAccountId)
            throw MerchantErrors.Mismatch(binding.ProviderKey);
        if (provider is IPaymentMerchantIdentity identity)
        {
            if (identity.MerchantId != binding.MerchantId || identity.AccountId != binding.AccountId)
                throw MerchantErrors.Mismatch(binding.ProviderKey);
        }
        else if (requireIdentity) throw MerchantErrors.Invalid(binding.ProviderKey);
    }
}
