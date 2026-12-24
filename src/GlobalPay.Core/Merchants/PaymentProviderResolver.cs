using GlobalPay.Http;

namespace GlobalPay;

internal sealed class FixedRegistration
{
    internal PaymentRegistration Registration { get; }
    internal IPaymentProvider Provider { get; }

    internal FixedRegistration(IPaymentProvider provider, PaymentBinding? binding = null,
        MerchantState state = MerchantState.Active, long revision = 1)
    {
        Provider = provider ?? throw new ArgumentNullException(nameof(provider));
        var d = provider.Descriptor;
        if (provider.ProviderKey.IsEmpty || provider.ProviderKey != d.ProviderKey)
            throw new ArgumentException("A provider must have a consistent registration key.", nameof(provider));
        if (binding == null)
        {
            var identity = provider as IPaymentMerchantIdentity;
            var address = new PaymentAddress(PaymentScope.DefaultTenant,
                d.UseSandbox ?? throw new ArgumentException("A provider must declare its environment."), d.ProviderKey);
            binding = new PaymentBinding(address, provider.ProviderKey.Value,
                d.ChannelKey ?? throw new ArgumentException("A provider must declare its channel."),
                identity?.MerchantId ?? provider.ProviderKey.Value, identity?.AccountId,
                (identity as IPaymentLoginIdentity)?.LoginAsAccountId);
        }
        MerchantIdentity.Validate(binding, provider, requireIdentity: false);
        Registration = new PaymentRegistration(binding, revision, state, d);
    }
}

/// <summary>One authoritative source for each address. Never use a cache as a directory.</summary>
internal sealed class PaymentProviderResolver : IMerchantCacheInvalidator
{
    private readonly Dictionary<PaymentAddress, FixedRegistration> _fixed = new();
    private readonly IPaymentConfigurationStore? _store;
    private readonly VersionedProviderCache? _cache;
    private readonly IReadOnlyDictionary<PaymentProviderKey, IPaymentProviderFactory> _factories;
    private readonly SemaphoreSlim _startup = new(1, 1);
    private volatile bool _validated;
    internal PaymentResolverOptions Options { get; }
    internal bool IsExternal(PaymentAddress address) => !_fixed.ContainsKey(address);

    internal PaymentProviderResolver(IEnumerable<FixedRegistration> registrations,
        IEnumerable<IPaymentProviderFactory> factories, IPaymentHttpTransport? transport,
        IPaymentConfigurationStore? store, PaymentResolverOptions options)
    {
        Options = options;
        Options.Validate();
        _store = store;
        var ids = new HashSet<(string, bool, string)>();
        foreach (var item in registrations)
        {
            var binding = item.Registration.Binding;
            var address = binding.Address;
            if (_fixed.ContainsKey(address) || !ids.Add((address.TenantId, address.UseSandbox, binding.RegistrationId)))
                throw new ArgumentException("Duplicate provider address or registration ID.", nameof(registrations));
            _fixed.Add(address, item);
        }
        var map = new Dictionary<PaymentProviderKey, IPaymentProviderFactory>();
        foreach (var factory in factories)
        {
            if (factory.ChannelKey.IsEmpty || (map.TryGetValue(factory.ChannelKey, out var other) &&
                !ReferenceEquals(factory, other)))
                throw new ArgumentException("Empty or conflicting channel factory.", nameof(factories));
            map[factory.ChannelKey] = factory;
        }
        _factories = map;
        if ((store == null) != (map.Count == 0))
            throw new InvalidOperationException("External merchants require a store and at least one channel factory.");
        if (store != null) _cache = new VersionedProviderCache(store,
            transport ?? throw new ArgumentNullException(nameof(transport)), map, options);
        _validated = store == null || _fixed.Count == 0;
    }

    public void Invalidate(PaymentAddress address, long minimumRevision)
    {
        if (address == null) throw new ArgumentNullException(nameof(address));
        if (minimumRevision <= 0) throw new ArgumentOutOfRangeException(nameof(minimumRevision));
        if (_fixed.ContainsKey(address))
            throw new InvalidOperationException("Fixed registration changes require rebuilding the gateway.");
        _cache?.Invalidate(address, minimumRevision);
    }

    // Validate only fixed addresses, never the whole external database. Hosts reserve these keys on writes.
    internal async Task ValidateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_validated) return;
        await _startup.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_validated) return;
            foreach (var address in _fixed.Keys)
            {
                var existing = await _cache!.Reads.RunAsync(token => _store!.GetRevisionAsync(address, token),
                    PaymentStoreReadKind.Metadata, address.ProviderKey, ct).ConfigureAwait(false);
                if (existing != null) throw MerchantErrors.Invalid(address.ProviderKey);
            }
            _validated = true;
        }
        finally { _startup.Release(); }
    }

    internal async Task<PaymentRegistration> ReadAsync(PaymentScope scope, PaymentProviderKey key, CancellationToken ct)
    {
        if (scope == null) throw new ArgumentNullException(nameof(scope));
        var address = scope.Address(key);
        await ValidateAsync(ct).ConfigureAwait(false);
        if (_fixed.TryGetValue(address, out var item))
        {
            if (item.Registration.State != MerchantState.Active) throw MerchantErrors.Disabled(key);
            return item.Registration;
        }
        if (_cache == null) throw MerchantErrors.NotFound(key);
        return await _cache.ReadAsync(address, ct).ConfigureAwait(false);
    }

    internal async Task<PaymentRegistration> ReadBoundAsync(PaymentBinding binding, CancellationToken ct)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        await ValidateAsync(ct).ConfigureAwait(false);
        if (_fixed.TryGetValue(binding.Address, out var item))
            return CheckBinding(item.Registration, binding, activeOnly: false);
        if (_cache == null) throw MerchantErrors.NotFound(binding.ProviderKey);
        return await _cache.ReadAsync(binding.Address, ct, binding).ConfigureAwait(false);
    }

    private static PaymentRegistration CheckBinding(PaymentRegistration registration, PaymentBinding binding, bool activeOnly)
    {
        if (registration.Binding != binding) throw MerchantErrors.Mismatch(binding.ProviderKey);
        if (registration.State == MerchantState.Revoked || (activeOnly && registration.State != MerchantState.Active))
            throw MerchantErrors.Disabled(binding.ProviderKey);
        return registration;
    }

    internal async Task<IPaymentProvider> GetAsync(PaymentBinding binding, bool activeOnly, CancellationToken ct,
        bool requireLegacyDescriptor = false)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        await ValidateAsync(ct).ConfigureAwait(false);
        if (_fixed.TryGetValue(binding.Address, out var item))
        {
            var fixedMetadata = CheckBinding(item.Registration, binding, activeOnly);
            if (requireLegacyDescriptor) RequireLegacyDescriptor(fixedMetadata);
            return item.Provider;
        }
        if (_cache == null) throw MerchantErrors.NotFound(binding.ProviderKey);
        return await _cache.GetAsync(binding, activeOnly, ct, requireLegacyDescriptor).ConfigureAwait(false);
    }

    // Only a legacy directory descriptor could have selected a route without issuing a fingerprint.
    // Check the registration used by this resolution, not the factory's richer provider descriptor.
    internal static void RequireLegacyDescriptor(PaymentRegistration registration)
    {
        if (registration.Descriptor.Preparation != null)
            throw new GlobalPayException("Missing reserved payment terms.", registration.Binding.ProviderKey, "PAYMENT_ROUTE_CHANGED");
    }

    internal async Task<IReadOnlyList<PaymentRegistration>> ListAsync(PaymentScope scope, CancellationToken ct)
    {
        if (scope == null) throw new ArgumentNullException(nameof(scope));
        await ValidateAsync(ct).ConfigureAwait(false);
        var items = new List<PaymentRegistration>();
        var keys = new HashSet<PaymentProviderKey>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void Add(PaymentRegistration item)
        {
            var binding = item.Binding;
            if (!scope.Allows(binding.Address) || !keys.Add(binding.ProviderKey) || !ids.Add(binding.RegistrationId))
                throw MerchantErrors.Invalid(binding.ProviderKey);
            if (keys.Count > Options.MaxCandidates)
                throw new GlobalPayException("Narrow the authorized merchant scope.", providerErrorCode: "MERCHANT_SCOPE_TOO_LARGE");
            if (item.State == MerchantState.Active) items.Add(item);
        }

        foreach (var item in _fixed.Values)
            if (scope.Allows(item.Registration.Binding.Address)) Add(item.Registration);
        if (_store == null) return items.AsReadOnly();
        if (_store is not IPaymentRegistrationDirectory directory)
            throw new GlobalPayException("This store only supports explicit keys.", providerErrorCode: "MERCHANT_DIRECTORY_REQUIRED");

        string? cursor = null, snapshot = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var page = await _cache!.Reads.RunAsync(token => directory.GetPageAsync(scope, cursor, Options.PageSize, token),
                PaymentStoreReadKind.Directory, null, ct).ConfigureAwait(false);
            if (page == null || page.Items.Count > Options.PageSize ||
                (snapshot != null && page.SnapshotId != snapshot) ||
                (page.NextCursor != null && (page.Items.Count == 0 || !seen.Add(page.NextCursor))))
                throw MerchantErrors.Unavailable();
            snapshot = page.SnapshotId;
            cursor = page.NextCursor;
            foreach (var item in page.Items)
            {
                if (item == null || !_factories.ContainsKey(item.Binding.ChannelKey)) throw MerchantErrors.Unavailable();
                Add(item);
                _cache!.ObserveDirectory(item);
            }
        } while (cursor != null);
        return items.AsReadOnly();
    }
}
