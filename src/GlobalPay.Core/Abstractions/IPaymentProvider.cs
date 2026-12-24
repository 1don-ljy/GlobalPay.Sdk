namespace GlobalPay;

/// <summary>
/// Describes a provider's supported currencies, countries, payment methods, wallet brands, and routing priority.
/// Used by <see cref="IPaymentRouter"/> to transparently resolve a <see cref="PaymentProviderKey"/>.
/// </summary>
public sealed partial record PaymentProviderDescriptor
{
    /// <summary>Optional immutable checkout rules supplied by the channel's Describe method.</summary>
    public PaymentPreparation? Preparation { get; init; }
    /// <summary>False for registrations used solely for notifications or administration.</summary>
    public bool SupportsPayments { get; init; } = true;
    public required PaymentProviderKey ProviderKey { get; init; }
    public PaymentProviderKey? ChannelKey { get; init; }
    public bool? UseSandbox { get; init; }
    private IReadOnlyList<AvailablePaymentMethod> _methods = Array.Empty<AvailablePaymentMethod>();
    public IReadOnlyList<AvailablePaymentMethod> Methods
    {
        get => _methods;
        init => _methods = Array.AsReadOnly(value.ToArray());
    }

    public IReadOnlyList<AvailablePaymentMethod> FilterMethods(AvailablePaymentMethodsQuery? query)
    {
        if (query == null) return Methods;
        if ((query.UseSandbox.HasValue && query.UseSandbox != UseSandbox) ||
            (query.Amount.HasValue && query.TransactionCurrency.HasValue && query.Amount.Value.Currency != query.TransactionCurrency))
            return Array.Empty<AvailablePaymentMethod>();
        return Methods.Where(m => (!query.ActiveOnly || m.IsActive) && m.SupportsAmount(query.Amount) &&
            (string.IsNullOrWhiteSpace(query.TransactionMode) || m.TransactionMode == query.TransactionMode) &&
            (!query.TransactionCurrency.HasValue || m.SupportedCurrencies.Contains(query.TransactionCurrency.Value)) &&
            (string.IsNullOrWhiteSpace(query.CountryCode) || m.SupportedCountries.Contains(query.CountryCode!, StringComparer.OrdinalIgnoreCase)))
            .ToArray();
    }

    public required string DisplayName { get; init; }
    public int Priority { get; init; } = 100;
    private IReadOnlyCollection<string> _supportedCountries = Array.Empty<string>();
    public IReadOnlyCollection<string> SupportedCountries
    {
        get => _supportedCountries;
        init => _supportedCountries = Array.AsReadOnly(value.ToArray());
    }
    /// <summary>Opt in only when SupportedCurrencies is an exhaustive channel limit across
    /// products and configuration revisions. Dynamic or incomplete catalogs must leave this false.</summary>
    public bool HasFixedPaymentCurrencies { get; init; }

    private IReadOnlyCollection<Currency> _supportedCurrencies = Array.Empty<Currency>();
    public IReadOnlyCollection<Currency> SupportedCurrencies
    {
        get => _supportedCurrencies;
        init => _supportedCurrencies = Array.AsReadOnly(value.ToArray());
    }
    private IReadOnlyCollection<PaymentMethodType> _supportedMethods = Array.Empty<PaymentMethodType>();
    public IReadOnlyCollection<PaymentMethodType> SupportedMethods
    {
        get => Methods.Count == 0 ? _supportedMethods : Array.AsReadOnly(Methods.Select(m => m.Category).Distinct().ToArray());
        init => _supportedMethods = Array.AsReadOnly(value.ToArray());
    }
    private IReadOnlyCollection<string> _supportedWalletBrands = Array.Empty<string>();
    public IReadOnlyCollection<string> SupportedWalletBrands
    {
        get => _supportedWalletBrands;
        init => _supportedWalletBrands = Array.AsReadOnly(value.ToArray());
    }
}

/// <summary>
/// Routing criteria supplied when the caller wants the SDK to resolve the best provider automatically.
/// </summary>
public sealed record PaymentRouteCriteria
{
    public PaymentProviderKey? ProviderKey { get; init; }
    public PaymentProviderKey? ChannelKey { get; init; }
    public bool? UseSandbox { get; init; }
    public Money? Amount { get; init; }
    public string? PaymentMethodCode { get; init; }
    public Currency? Currency { get; init; }
    public string? CountryCode { get; init; }
    public PaymentMethodType PaymentMethod { get; init; } = PaymentMethodType.Any;
    public string? WalletBrand { get; init; }
}

/// <summary>
/// Core interface implemented by every payment channel provider (Airwallex, MoMo, ZaloPay, etc.).
/// </summary>
public interface IPaymentProvider
{
    PaymentProviderKey ProviderKey { get; }
    PaymentProviderDescriptor Descriptor { get; }

    Task<PaymentResult> CreatePaymentAsync(
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default);

    Task<PaymentResult> QueryPaymentAsync(
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Capability interface for providers that support full or partial refunds.
/// </summary>
public interface IRefundablePaymentProvider : IPaymentProvider
{
    Task<RefundResult> RefundAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Optional final refund reconciliation by the previously persisted provider request ID.</summary>
public interface IRefundQueryProvider : IPaymentProvider
{
    Task<RefundQueryResult> QueryRefundAsync(
        QueryRefundRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Capability interface for providers that support webhook sniffing and cryptographic verification.
/// </summary>
public interface IWebhookPaymentProvider : IPaymentProvider
{
    /// <summary>
    /// Fast, non-throwing inspection of headers and raw JSON payload to determine whether this provider
    /// originated the webhook callback.
    /// </summary>
    bool CanHandleWebhook(WebhookRawContext context);

    /// <summary>
    /// Verifies cryptographic signature (HMAC/RSA) and parses the payload into a unified <see cref="WebhookEvent"/>.
    /// Throws <see cref="WebhookSignatureException"/> if signature verification fails.
    /// </summary>
    Task<WebhookEvent> VerifyAndParseWebhookAsync(
        WebhookRawContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Capability interface for providers that support querying available payment methods
/// (either dynamically from the remote gateway API such as Airwallex, or from configured channel capabilities).
/// </summary>
public interface IPaymentMethodQueryProvider : IPaymentProvider
{
    Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(
        AvailablePaymentMethodsQuery? query = null,
        CancellationToken cancellationToken = default);
}
