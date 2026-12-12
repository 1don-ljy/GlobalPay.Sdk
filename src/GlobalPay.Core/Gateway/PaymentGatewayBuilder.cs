using GlobalPay.Http;

namespace GlobalPay;

public interface IPaymentGatewayBuilder
{
    IPaymentGatewayBuilder AddProvider(Func<IPaymentHttpTransport, IPaymentProvider> factory);
}

/// <summary>Standalone and DI composition both use this builder. No database I/O occurs during Build.</summary>
public sealed class PaymentGatewayBuilder : IPaymentRegistrationBuilder
{
    private readonly List<Func<IPaymentHttpTransport, FixedRegistration>> _fixed = new();
    private readonly List<IPaymentProviderFactory> _factories = new();
    private readonly List<PaymentOperation> _operations = new();
    private readonly PaymentHttpOptions _httpOptions = new();
    private IPaymentHttpTransport? _transport;
    private IPaymentRouter? _router;
    private IPaymentConfigurationStore? _store;
    private PaymentResolverOptions _options = new();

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

    public PaymentGatewayBuilder ConfigureResolver(PaymentResolverOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    public PaymentGatewayBuilder UseConfigurationStore(IPaymentConfigurationStore store,
        PaymentResolverOptions? options = null)
    {
        if (_store != null) throw new InvalidOperationException("Only one configuration store is allowed.");
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (options != null) ConfigureResolver(options);
        return this;
    }

    public PaymentGatewayBuilder AddProvider(Func<IPaymentHttpTransport, IPaymentProvider> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        _fixed.Add(transport => new FixedRegistration(factory(transport)));
        return this;
    }

    IPaymentGatewayBuilder IPaymentGatewayBuilder.AddProvider(Func<IPaymentHttpTransport, IPaymentProvider> factory) =>
        AddProvider(factory);

    public PaymentGatewayBuilder AddProvider(IPaymentProvider provider)
    {
        if (provider is null) throw new ArgumentNullException(nameof(provider));
        return AddProvider(_ => provider);
    }

    public void AddFixedProvider(PaymentBinding binding, Func<IPaymentHttpTransport, IPaymentProvider> factory,
        MerchantState state = MerchantState.Active, long revision = 1)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (factory == null) throw new ArgumentNullException(nameof(factory));
        _fixed.Add(transport => new FixedRegistration(factory(transport), binding, state, revision));
    }

    public void AddProviderFactory(IPaymentProviderFactory factory) =>
        _factories.Add(factory ?? throw new ArgumentNullException(nameof(factory)));

    public void AddOperation(PaymentOperation operation) =>
        _operations.Add(operation ?? throw new ArgumentNullException(nameof(operation)));

    public IPaymentGateway Build()
    {
        var transport = _transport ?? new DefaultPaymentHttpTransport(options: _httpOptions);
        return new PaymentGateway(_fixed.Select(create => create(transport)).ToArray(), _router, _factories,
            transport, _store, _options, _operations);
    }
}
