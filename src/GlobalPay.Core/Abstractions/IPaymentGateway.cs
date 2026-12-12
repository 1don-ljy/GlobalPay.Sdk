namespace GlobalPay;

/// <summary>
/// Rule-based router that resolves an explicit <see cref="PaymentProviderKey"/> from business criteria.
/// </summary>
public interface IPaymentRouter
{
    PaymentProviderKey ResolveProviderKey(
        PaymentRouteCriteria criteria,
        IReadOnlyCollection<PaymentProviderDescriptor> registeredProviders);
}

/// <summary>
/// Unified payment gateway orchestrating multiple providers with explicit <see cref="PaymentProviderKey"/>,
/// transparent rule-based routing, and dual-mode webhook verification (explicit + auto-sniffing).
/// </summary>
public partial interface IPaymentGateway
{
    IReadOnlyCollection<PaymentProviderKey> RegisteredKeys { get; }

    bool TryGetProvider(PaymentProviderKey providerKey, out IPaymentProvider? provider);

    IPaymentProvider GetRequiredProvider(PaymentProviderKey providerKey);

    /// <summary>
    /// Strongly-typed, zero-reflection downcast to a provider-specific capability interface
    /// (e.g. <c>IAirwallexPaymentProvider</c>, <c>IPaymentMethodQueryProvider</c>, or custom channel interfaces).
    /// Throws <see cref="GlobalPayException"/> if the provider is not registered or does not implement <typeparamref name="TProvider"/>.
    /// </summary>
    TProvider GetProvider<TProvider>(PaymentProviderKey providerKey) where TProvider : class, IPaymentProvider;

    /// <summary>
    /// Queries available payment methods for a specific registered provider (e.g. Airwallex dynamic checkout methods).
    /// </summary>
    Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(
        PaymentProviderKey providerKey,
        AvailablePaymentMethodsQuery? query = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Aggregates available payment methods across all registered providers matching the optional query filter.
    /// Ideal for rendering a unified multi-channel checkout page.
    /// </summary>
    Task<IReadOnlyList<AvailablePaymentMethod>> GetAllAvailablePaymentMethodsAsync(
        AvailablePaymentMethodsQuery? query = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the best <see cref="PaymentProviderKey"/> matching the given routing criteria.
    /// </summary>
    PaymentProviderKey ResolveProviderKey(PaymentRouteCriteria criteria);

    /// <summary>
    /// Explicitly creates a payment using the specified <see cref="PaymentProviderKey"/>.
    /// </summary>
    Task<PaymentResult> CreatePaymentAsync(
        PaymentProviderKey providerKey,
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves a provider via <see cref="PaymentRouteCriteria"/> and creates a payment.
    /// The resolved <see cref="PaymentProviderKey"/> is returned on <see cref="PaymentResult.ProviderKey"/>.
    /// </summary>
    Task<PaymentResult> CreatePaymentByRouteAsync(
        PaymentRouteCriteria criteria,
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries a payment status on the specified provider.
    /// </summary>
    Task<PaymentResult> QueryPaymentAsync(
        PaymentProviderKey providerKey,
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a refund on the specified provider.
    /// </summary>
    Task<RefundResult> RefundAsync(
        PaymentProviderKey providerKey,
        RefundRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly verifies and parses a webhook using the specified provider.
    /// </summary>
    Task<WebhookEvent> VerifyAndParseWebhookAsync(
        PaymentProviderKey providerKey,
        WebhookRawContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Automatically detects which registered provider sent the webhook via <see cref="IWebhookPaymentProvider.CanHandleWebhook"/>,
    /// then verifies its cryptographic signature and returns the normalized <see cref="WebhookEvent"/>.
    /// </summary>
    Task<WebhookEvent> DetectAndVerifyWebhookAsync(
        WebhookRawContext context,
        CancellationToken cancellationToken = default);
}
