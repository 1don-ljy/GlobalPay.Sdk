using System.Security.Cryptography;
using System.Text;

namespace GlobalPay;

/// <summary>
/// Channel-local rules projected by Describe. Keep only non-secret settings here.
/// Selection cannot access the transport, credential snapshot or a live provider.
/// </summary>
public abstract class PaymentPreparation
{
    internal string? NotificationVersion { get; }
    internal string? ReturnVersion { get; }
    private readonly bool _trustedEndpoint;
    protected bool RequiresExternalCallback { get; init; }

    internal bool HasExternalCallback => !RequiresExternalCallback || _trustedEndpoint;

    internal void CheckExternalCallback(string? supplied)
    {
        if (RequiresExternalCallback && (!_trustedEndpoint ||
            (supplied != null && EndpointVersion(supplied) != NotificationVersion)))
            throw new ArgumentException("External registrations require their configured HTTPS notification endpoint.");
    }

    protected PaymentPreparation(string? defaultNotifyUrl = null, string? defaultReturnUrl = null)
    {
        NotificationVersion = EndpointVersion(defaultNotifyUrl);
        _trustedEndpoint = Uri.TryCreate(defaultNotifyUrl, UriKind.Absolute, out var endpoint) &&
            endpoint.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(endpoint.UserInfo);
        ReturnVersion = EndpointVersion(defaultReturnUrl);
    }

    protected static string? EndpointVersion(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        using var hash = SHA256.Create();
        return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(url)));
    }

    /// <summary>Resolve provider defaults and IDs without any I/O. Never substitute another binding.</summary>
    public abstract CreatePaymentRequest Prepare(PaymentProviderDescriptor descriptor, CreatePaymentRequest request);

    /// <summary>
    /// Additional non-secret terms for a prepared request. Use the same effective values as
    /// dispatch. Null preserves the original encoding for channels without additional terms.
    /// </summary>
    protected internal virtual string? GetChannelTerms(CreatePaymentRequest request) => null;

    /// <summary>Check implicit product selection before ranking unnamed merchants. No I/O or ID generation.</summary>
    protected internal virtual bool CanAutoSelect(PaymentRouteCriteria criteria, PaymentProviderDescriptor descriptor) => true;

    /// <summary>Effective customer or signed correlation data. Null preserves the earlier fingerprint.</summary>
    protected internal virtual string? GetCorrelationTerm(CreatePaymentRequest request) => null;

    /// <summary>Additional ordered fields sent with this order. Return null when all are implicit defaults.</summary>
    protected internal virtual IReadOnlyList<string?>? GetOrderDetails(CreatePaymentRequest request) => null;

    /// <summary>Only consulted for a named merchant and product after the scope and currency checks.</summary>
    public virtual bool SupportsExplicitProduct(PaymentRouteCriteria criteria) => false;
}

internal static class SelectedPayment
{
    // Deserialized requests can contain caller-owned dictionaries. Hash and dispatch the same snapshot
    // even when a provider awaits another operation (for example a live product lookup) before sending.
    internal static CreatePaymentRequest SnapshotMetadata(CreatePaymentRequest request)
    {
        if (request.Metadata == null) return request;
        var copy = PaymentMetadata.Snapshot(request.Metadata);
        return request with { Metadata = copy is { Count: > 0 } ? copy : null };
    }

    // A stable comparison of terms, not an authentication token. Use length-delimited fields
    // so embedded separators cannot alias different IDs. Never persist a configured URL here.
    internal static string Fingerprint(PaymentBinding binding, CreatePaymentRequest request, PaymentPreparation? rules)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        void Field(string? value)
        {
            writer.Write(value != null);
            if (value != null) writer.Write(value);
        }

        var channelTerms = rules?.GetChannelTerms(request);
        var correlation = rules?.GetCorrelationTerm(request);
        var description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description;
        var details = rules?.GetOrderDetails(request);
        // Only scoped payment logins need the new layout. Keep all older reservations byte-for-byte stable.
        byte version = binding.LoginAsAccountId != null ? (byte)5 :
            description != null || request.Metadata is { Count: > 0 } || details is { Count: > 0 }
            ? (byte)4 : correlation != null ? (byte)3 : channelTerms != null ? (byte)2 : (byte)1;
        writer.Write((int)version);
        Field(binding.Address.TenantId);
        writer.Write(binding.Address.UseSandbox);
        Field(binding.ProviderKey.Value);
        Field(binding.ChannelKey.Value);
        Field(binding.RegistrationId);
        Field(binding.MerchantId);
        Field(binding.AccountId);
        if (version == 5) Field(binding.LoginAsAccountId);
        Field(request.MerchantOrderId);
        Field(request.PaymentAttemptId);
        Field(request.ProviderOrderId);
        Field(request.ResolveRequestId());
        Field(request.Amount.ToMajorString());
        Field(request.Amount.Currency.Code);
        writer.Write(request.Amount.Currency.DecimalDigits);
        writer.Write((int)request.PreferredMethod);
        Field(request.PaymentMethodCode);
        Field(request.SelectedRoute?.CountryCode);
        Field(request.SelectedRoute?.WalletBrand);
        Field(request.NotifyUrl);
        Field(request.ReturnUrl);
        writer.Write(rules != null);
        Field(rules?.NotificationVersion);
        if (string.IsNullOrWhiteSpace(request.ReturnUrl)) Field(rules?.ReturnVersion);
        if (version >= 4)
        {
            Field(channelTerms);
            Field(correlation);
            Field(description);
            writer.Write(request.Metadata?.Count ?? 0);
            if (request.Metadata != null)
                foreach (var pair in request.Metadata.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    Field(pair.Key);
                    Field(pair.Value);
                }
            writer.Write(details?.Count ?? 0);
            if (details != null)
                foreach (var detail in details) Field(detail);
        }
        else
        {
            if (channelTerms != null) Field(channelTerms);
            if (correlation != null) Field(correlation);
        }
        writer.Flush();
        using var hash = SHA256.Create();
        var digest = hash.ComputeHash(bytes.ToArray());
        if (version == 1) return Convert.ToBase64String(digest);

        // v1 has 32 bytes. A version byte + the full digest still occupies 44 Base64
        // characters. Never retry a mismatch with v1, which cannot attest to these terms.
        var versioned = new byte[1 + digest.Length];
        versioned[0] = version;
        digest.CopyTo(versioned, 1);
        return Convert.ToBase64String(versioned);
    }
}

/// <summary>Convenience calls on the existing gateway. The application owns the durable reservation.</summary>
public static class PaymentSelectionExtensions
{
    public static async Task<PaymentSelection> ResolveBindingAsync(this IPaymentGateway gateway,
        PaymentScope scope, PaymentProviderKey merchantKey, CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (gateway == null) throw new ArgumentNullException(nameof(gateway));
        var selection = await gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria { ProviderKey = merchantKey },
            request, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(selection.Request.SelectionFingerprint))
            throw new GlobalPayException("Use the channel's Describe method to supply checkout rules before reservation.",
                merchantKey, "MERCHANT_CONFIG_INVALID");
        return selection;
    }

    public static Task<PaymentResult> CreatePaymentAsync(this IPaymentGateway gateway,
        PaymentSelection selection, CancellationToken cancellationToken = default)
    {
        if (gateway == null) throw new ArgumentNullException(nameof(gateway));
        if (selection == null) throw new ArgumentNullException(nameof(selection));
        if (selection.Request.Binding != selection.Binding)
            throw MerchantErrors.Mismatch(selection.Binding.ProviderKey);
        if (string.IsNullOrEmpty(selection.Request.SelectionFingerprint) || selection.Request.SelectedRoute == null)
            throw new GlobalPayException("Missing reserved payment terms.", selection.Binding.ProviderKey, "PAYMENT_ROUTE_CHANGED");
        return gateway.CreatePaymentAsync(selection.Binding, selection.Request, cancellationToken);
    }
}
