namespace GlobalPay;

/// <summary>Server-authorized search boundary. Null keys allow the whole tenant/environment, empty keys allow none.</summary>
public sealed class PaymentScope
{
    public const string DefaultTenant = "default";
    public string TenantId { get; }
    public bool UseSandbox { get; }
    public IReadOnlyList<PaymentProviderKey>? AllowedKeys { get; }

    public PaymentScope(string tenantId, bool useSandbox, IEnumerable<PaymentProviderKey>? allowedKeys = null)
    {
        TenantId = PaymentAddress.Identity(tenantId, nameof(tenantId));
        UseSandbox = useSandbox;
        if (allowedKeys != null)
        {
            var keys = allowedKeys.Distinct().ToArray();
            if (keys.Any(k => k.IsEmpty)) throw new ArgumentException("An allowed key cannot be empty.", nameof(allowedKeys));
            AllowedKeys = Array.AsReadOnly(keys);
        }
    }

    public bool Allows(PaymentAddress address) =>
        address != null && address.TenantId == TenantId && address.UseSandbox == UseSandbox &&
        (AllowedKeys == null || AllowedKeys.Contains(address.ProviderKey));

    public PaymentAddress Address(PaymentProviderKey key)
    {
        var address = new PaymentAddress(TenantId, UseSandbox, key);
        if (!Allows(address)) throw MerchantErrors.NotFound(key);
        return address;
    }
}

/// <summary>Tenant IDs are opaque and case-sensitive. Provider keys use PaymentProviderKey normalization.</summary>
public sealed record PaymentAddress
{
    public string TenantId { get; }
    public bool UseSandbox { get; }
    public PaymentProviderKey ProviderKey { get; }

    public PaymentAddress(string tenantId, bool useSandbox, PaymentProviderKey providerKey)
    {
        TenantId = Identity(tenantId, nameof(tenantId));
        UseSandbox = useSandbox;
        if (providerKey.IsEmpty) throw new ArgumentException("Missing provider key.", nameof(providerKey));
        ProviderKey = providerKey;
    }

    internal static string Identity(string value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim() != value || value.Any(char.IsControl))
            throw new ArgumentException("Identity must be nonempty and canonical.", parameter);
        return value;
    }
}

/// <summary>Persist with the attempt before dispatch. Contains neither credentials nor a configuration version.</summary>
public sealed record PaymentBinding
{
    public PaymentAddress Address { get; }
    public string RegistrationId { get; }
    public PaymentProviderKey ChannelKey { get; }
    public string MerchantId { get; }
    public string? AccountId { get; }
    /// <summary>Optional account used to obtain a payment token, distinct from the delegated account.</summary>
    public string? LoginAsAccountId { get; }
    public PaymentProviderKey ProviderKey => Address.ProviderKey;

    public PaymentBinding(PaymentAddress address, string registrationId, PaymentProviderKey channelKey,
        string merchantId, string? accountId = null)
        : this(address, registrationId, channelKey, merchantId, accountId, null) { }

    [System.Text.Json.Serialization.JsonConstructor]
    public PaymentBinding(PaymentAddress address, string registrationId, PaymentProviderKey channelKey,
        string merchantId, string? accountId, string? loginAsAccountId)
    {
        Address = address ?? throw new ArgumentNullException(nameof(address));
        RegistrationId = PaymentAddress.Identity(registrationId, nameof(registrationId));
        if (channelKey.IsEmpty) throw new ArgumentException("Missing channel key.", nameof(channelKey));
        ChannelKey = channelKey;
        MerchantId = PaymentAddress.Identity(merchantId, nameof(merchantId));
        AccountId = accountId == null ? null : PaymentAddress.Identity(accountId, nameof(accountId));
        LoginAsAccountId = loginAsAccountId == null ? null : PaymentAddress.Identity(loginAsAccountId, nameof(loginAsAccountId));
    }
}

public enum MerchantState
{
    Active = 1,
    Draining = 2,
    Revoked = 3
}

/// <summary>Secret-free metadata for exactly one immutable revision. Never reuse a revision number.</summary>
public sealed record PaymentRegistration
{
    public PaymentBinding Binding { get; }
    public long Revision { get; }
    public MerchantState State { get; }
    public PaymentProviderDescriptor Descriptor { get; }

    public PaymentRegistration(PaymentBinding binding, long revision, MerchantState state,
        PaymentProviderDescriptor descriptor)
    {
        Binding = binding ?? throw new ArgumentNullException(nameof(binding));
        if (revision <= 0) throw new ArgumentOutOfRangeException(nameof(revision));
        if (state is not (MerchantState.Active or MerchantState.Draining or MerchantState.Revoked))
            throw new ArgumentOutOfRangeException(nameof(state));
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        if (descriptor.ProviderKey != binding.ProviderKey || descriptor.ChannelKey != binding.ChannelKey ||
            descriptor.UseSandbox != binding.Address.UseSandbox)
            throw new ArgumentException("Descriptor does not match the registration.", nameof(descriptor));
        Revision = revision;
        State = state;
    }
}

public sealed record PaymentSelection(PaymentBinding Binding, long Revision, CreatePaymentRequest Request)
{
    public override string ToString() => $"PaymentSelection(Revision={Revision})";
}

internal static class MerchantErrors
{
    internal static GlobalPayException NotFound(PaymentProviderKey key) =>
        new("Merchant not available in this scope.", key, "MERCHANT_NOT_FOUND");
    internal static GlobalPayException Disabled(PaymentProviderKey key) =>
        new("Merchant does not permit this operation.", key, "MERCHANT_DISABLED");
    internal static GlobalPayException Mismatch(PaymentProviderKey key) =>
        new("Merchant identity mismatch.", key, "MERCHANT_BINDING_MISMATCH");
    internal static GlobalPayException Invalid(PaymentProviderKey key) =>
        new("Invalid merchant configuration.", key, "MERCHANT_CONFIG_INVALID");
    internal static GlobalPayException Unavailable(PaymentProviderKey? key = null) =>
        new("Merchant configuration unavailable.", key, "MERCHANT_STORE_UNAVAILABLE");
}
