using GlobalPay.Http;
using GlobalPay.Routing;

namespace GlobalPay;

/// <summary>
/// Default thread-safe implementation of <see cref="IPaymentGateway"/>.
/// Supports explicit <see cref="PaymentProviderKey"/> dispatch, transparent rule-based routing, and webhook sniffing.
/// </summary>
public sealed class PaymentGateway : IPaymentGateway
{
    private readonly Dictionary<PaymentProviderKey, IPaymentProvider> _providers;
    private readonly IPaymentRouter _router;

    public PaymentGateway(
        IEnumerable<IPaymentProvider> providers,
        IPaymentRouter? router = null)
    {
        if (providers is null) throw new ArgumentNullException(nameof(providers));

        _providers = new Dictionary<PaymentProviderKey, IPaymentProvider>();

        foreach (var provider in providers)
        {
            if (provider == null || provider.ProviderKey.IsEmpty || provider.Descriptor.ProviderKey != provider.ProviderKey)
                throw new ArgumentException("A provider must have a nonempty, consistent registration key.", nameof(providers));
            if (_providers.ContainsKey(provider.ProviderKey))
                throw new ArgumentException($"Duplicate provider key '{provider.ProviderKey}'.", nameof(providers));
            _providers.Add(provider.ProviderKey, provider);
        }

        _router = router ?? new DefaultPaymentRouter();
    }

    public IReadOnlyCollection<PaymentProviderKey> RegisteredKeys => _providers.Keys;

    public bool TryGetProvider(PaymentProviderKey providerKey, out IPaymentProvider? provider) =>
        _providers.TryGetValue(providerKey, out provider);

    public IPaymentProvider GetRequiredProvider(PaymentProviderKey providerKey)
    {
        if (!_providers.TryGetValue(providerKey, out var provider))
        {
            throw new GlobalPayException(
                $"Payment provider '{providerKey}' is not registered in the gateway.",
                providerKey);
        }

        return provider;
    }

    public TProvider GetProvider<TProvider>(PaymentProviderKey providerKey)
        where TProvider : class, IPaymentProvider
    {
        var provider = GetRequiredProvider(providerKey);
        if (provider is not TProvider typedProvider)
        {
            throw new GlobalPayException(
                $"Payment provider '{providerKey}' ({provider.GetType().Name}) does not implement '{typeof(TProvider).Name}'.",
                providerKey);
        }

        return typedProvider;
    }

    public Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(
        PaymentProviderKey providerKey,
        AvailablePaymentMethodsQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        var provider = GetRequiredProvider(providerKey);
        if (provider is not IPaymentMethodQueryProvider queryProvider)
        {
            throw new GlobalPayException(
                $"Payment provider '{providerKey}' does not support querying available payment methods.",
                providerKey);
        }

        return queryProvider.GetAvailablePaymentMethodsAsync(query, cancellationToken);
    }

    public async Task<IReadOnlyList<AvailablePaymentMethod>> GetAllAvailablePaymentMethodsAsync(
        AvailablePaymentMethodsQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        var aggregated = new List<AvailablePaymentMethod>();
        foreach (var provider in _providers.Values)
        {
            if (provider is IPaymentMethodQueryProvider queryProvider)
            {
                var methods = await queryProvider.GetAvailablePaymentMethodsAsync(query, cancellationToken).ConfigureAwait(false);
                aggregated.AddRange(methods);
            }
        }

        return aggregated;
    }

    public PaymentProviderKey ResolveProviderKey(PaymentRouteCriteria criteria) =>
        _router.ResolveProviderKey(criteria, _providers.Values);

    public Task<PaymentResult> CreatePaymentAsync(
        PaymentProviderKey providerKey,
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var provider = GetRequiredProvider(providerKey);
        return provider.CreatePaymentAsync(request, cancellationToken);
    }

    public Task<PaymentResult> CreatePaymentByRouteAsync(
        PaymentRouteCriteria criteria,
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (criteria == null) throw new ArgumentNullException(nameof(criteria));
        if (request == null) throw new ArgumentNullException(nameof(request));
        request.Amount.EnsurePositive();
        if ((criteria.Currency.HasValue && criteria.Currency.Value != request.Amount.Currency) ||
            (criteria.Amount.HasValue && criteria.Amount.Value != request.Amount) ||
            (criteria.PaymentMethod != PaymentMethodType.Any && request.PreferredMethod != PaymentMethodType.Any &&
                criteria.PaymentMethod != request.PreferredMethod) ||
            (criteria.PaymentMethodCode != null && request.PaymentMethodCode != null && criteria.PaymentMethodCode != request.PaymentMethodCode) ||
            (criteria.ChannelKey.HasValue && request.ProviderOptions != null && criteria.ChannelKey != request.ProviderOptions.ProviderKey))
            throw new ArgumentException("Route criteria conflict with the payment request.");

        var effective = criteria with
        {
            Currency = request.Amount.Currency,
            Amount = request.Amount,
            ChannelKey = criteria.ChannelKey ?? request.ProviderOptions?.ProviderKey,
            PaymentMethod = criteria.PaymentMethod == PaymentMethodType.Any ? request.PreferredMethod : criteria.PaymentMethod,
            PaymentMethodCode = criteria.PaymentMethodCode ?? request.PaymentMethodCode
        };
        var key = ResolveProviderKey(effective);
        var provider = GetRequiredProvider(key);
        if (!DefaultPaymentRouter.Matches(effective, provider.Descriptor))
            throw new GlobalPayException("Selected provider does not satisfy the payment route.", key);
        var code = effective.PaymentMethodCode;
        if (!string.IsNullOrWhiteSpace(effective.WalletBrand))
        {
            var brand = provider.Descriptor.Methods.FirstOrDefault(m =>
                string.Equals(m.MethodCode, effective.WalletBrand, StringComparison.OrdinalIgnoreCase));
            if (brand != null)
            {
                if (code != null && code != brand.MethodCode) throw new ArgumentException("Wallet brand conflicts with product.");
                code = brand.MethodCode;
            }
        }
        return provider.CreatePaymentAsync(request with
        {
            PreferredMethod = DefaultPaymentRouter.EffectiveMethod(effective), PaymentMethodCode = code
        }, cancellationToken);
    }

    public Task<PaymentResult> QueryPaymentAsync(
        PaymentProviderKey providerKey,
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var provider = GetRequiredProvider(providerKey);
        return provider.QueryPaymentAsync(request, cancellationToken);
    }

    public Task<RefundResult> RefundAsync(
        PaymentProviderKey providerKey,
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        var provider = GetRequiredProvider(providerKey);
        if (provider is not IRefundablePaymentProvider refundable)
        {
            throw new GlobalPayException(
                $"Payment provider '{providerKey}' does not support refunds.",
                providerKey);
        }

        return refundable.RefundAsync(request, cancellationToken);
    }

    public Task<WebhookEvent> VerifyAndParseWebhookAsync(
        PaymentProviderKey providerKey,
        WebhookRawContext context,
        CancellationToken cancellationToken = default)
    {
        var provider = GetRequiredProvider(providerKey);
        if (provider is not IWebhookPaymentProvider webhookProvider)
        {
            throw new GlobalPayException(
                $"Payment provider '{providerKey}' does not support webhook verification.",
                providerKey);
        }

        return webhookProvider.VerifyAndParseWebhookAsync(context, cancellationToken);
    }

    public Task<WebhookEvent> DetectAndVerifyWebhookAsync(
        WebhookRawContext context,
        CancellationToken cancellationToken = default)
    {
        if (context is null) throw new ArgumentNullException(nameof(context));

        IWebhookPaymentProvider? candidate = null;
        foreach (var provider in _providers.Values)
        {
            if (provider is not IWebhookPaymentProvider webhook || !webhook.CanHandleWebhook(context)) continue;
            if (candidate != null)
                throw new WebhookSignatureException("Ambiguous webhook. Bind the endpoint to a server-selected provider key.");
            candidate = webhook;
        }
        if (candidate == null) throw new WebhookSignatureException("No matching provider for this webhook.");
        return candidate.VerifyAndParseWebhookAsync(context, cancellationToken);
    }
}

/// <summary>
/// Common contract for registering payment providers on both standalone <see cref="PaymentGatewayBuilder"/>
/// and dependency-injection <c>GlobalPayServiceBuilder</c>, so each provider's <c>AddXxx</c> extension works everywhere.
/// </summary>
public interface IPaymentGatewayBuilder
{
    IPaymentGatewayBuilder AddProvider(Func<IPaymentHttpTransport, IPaymentProvider> factory);
}

/// <summary>
/// Standalone builder for constructing <see cref="IPaymentGateway"/> in non-DI environments (such as .NET Framework 4.6.2)
/// while sharing a single unified <see cref="IPaymentHttpTransport"/> instance across all registered channels.
/// </summary>
public sealed class PaymentGatewayBuilder : IPaymentGatewayBuilder
{
    private readonly List<Func<IPaymentHttpTransport, IPaymentProvider>> _factories = new();
    private IPaymentHttpTransport? _transport;
    private IPaymentRouter? _router;
    private readonly PaymentHttpOptions _httpOptions = new();

    public PaymentGatewayBuilder ConfigureHttp(Action<PaymentHttpOptions> configure)
    {
        configure?.Invoke(_httpOptions);
        return this;
    }

    public PaymentGatewayBuilder UseHttpTransport(IPaymentHttpTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        return this;
    }

    public PaymentGatewayBuilder UseRouter(IPaymentRouter router)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        return this;
    }

    public PaymentGatewayBuilder AddProvider(Func<IPaymentHttpTransport, IPaymentProvider> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        _factories.Add(factory);
        return this;
    }

    IPaymentGatewayBuilder IPaymentGatewayBuilder.AddProvider(Func<IPaymentHttpTransport, IPaymentProvider> factory) =>
        AddProvider(factory);

    public PaymentGatewayBuilder AddProvider(IPaymentProvider provider)
    {
        if (provider is null) throw new ArgumentNullException(nameof(provider));
        _factories.Add(_ => provider);
        return this;
    }

    public IPaymentGateway Build()
    {
        var transport = _transport ?? new DefaultPaymentHttpTransport(options: _httpOptions);
        var providers = new List<IPaymentProvider>(_factories.Count);
        foreach (var factory in _factories)
        {
            providers.Add(factory(transport));
        }

        return new PaymentGateway(providers, _router);
    }
}
