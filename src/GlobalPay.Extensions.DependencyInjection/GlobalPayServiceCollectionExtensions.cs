using System.Net.Http;
using GlobalPay.Http;
using GlobalPay.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GlobalPay.DependencyInjection;

/// <summary>
/// Builder for configuring GlobalPay providers in <see cref="IServiceCollection"/>.
/// Independent provider packages can hook into this builder via <see cref="AddProvider"/> without
/// forcing <c>GlobalPay.Extensions.DependencyInjection</c> to reference any specific provider package.
/// </summary>
public sealed class GlobalPayServiceBuilder : IPaymentGatewayBuilder
{
    public IServiceCollection Services { get; }

    public GlobalPayServiceBuilder(IServiceCollection services)
    {
        Services = services ?? throw new ArgumentNullException(nameof(services));
    }

    /// <summary>
    /// Registers a payment provider implementation that resolves the shared <see cref="IPaymentHttpTransport"/> from DI.
    /// </summary>
    public GlobalPayServiceBuilder AddProvider(Func<IServiceProvider, IPaymentHttpTransport, IPaymentProvider> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));

        Services.AddSingleton<IPaymentProvider>(sp =>
        {
            var transport = sp.GetRequiredService<IPaymentHttpTransport>();
            return factory(sp, transport);
        });

        return this;
    }

    /// <summary>
    /// Registers a payment provider using the shared <see cref="IPaymentHttpTransport"/>.
    /// </summary>
    public GlobalPayServiceBuilder AddProvider(Func<IPaymentHttpTransport, IPaymentProvider> factory)
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));
        return AddProvider((_, transport) => factory(transport));
    }

    IPaymentGatewayBuilder IPaymentGatewayBuilder.AddProvider(Func<IPaymentHttpTransport, IPaymentProvider> factory) =>
        AddProvider(factory);

    /// <summary>
    /// Overrides the default <see cref="IPaymentRouter"/> implementation (zero-reflection AOT-safe registration).
    /// </summary>
    public GlobalPayServiceBuilder UseRouter<TRouter>() where TRouter : class, IPaymentRouter, new()
    {
        Services.Replace(ServiceDescriptor.Singleton<IPaymentRouter>(_ => new TRouter()));
        return this;
    }

    /// <summary>
    /// Overrides the default <see cref="IPaymentRouter"/> with an explicit instance.
    /// </summary>
    public GlobalPayServiceBuilder UseRouter(IPaymentRouter router)
    {
        if (router is null) throw new ArgumentNullException(nameof(router));
        Services.Replace(ServiceDescriptor.Singleton(router));
        return this;
    }
}

/// <summary>
/// Extension methods for setting up GlobalPay in an <see cref="IServiceCollection"/> with unified <see cref="IHttpClientFactory"/> transport.
/// </summary>
public static class GlobalPayServiceCollectionExtensions
{
    public const string HttpClientName = "GlobalPay.UnifiedHttpTransport";

    public static GlobalPayServiceBuilder AddGlobalPay(
        this IServiceCollection services,
        Action<PaymentHttpOptions>? configureHttp = null)
    {
        if (services is null) throw new ArgumentNullException(nameof(services));

        var httpOptions = new PaymentHttpOptions();
        configureHttp?.Invoke(httpOptions);

        services.TryAddSingleton(httpOptions);
        services.AddHttpClient(HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan; // Managed per-call by DefaultPaymentHttpTransport
        });

        services.TryAddSingleton<IPaymentHttpTransport>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var client = factory.CreateClient(HttpClientName);
            var options = sp.GetRequiredService<PaymentHttpOptions>();
            return new DefaultPaymentHttpTransport(client, options);
        });

        services.TryAddSingleton<IPaymentRouter, DefaultPaymentRouter>();
        services.TryAddSingleton<IPaymentGateway>(sp =>
        {
            var providers = sp.GetServices<IPaymentProvider>();
            var router = sp.GetRequiredService<IPaymentRouter>();
            return new PaymentGateway(providers, router);
        });

        return new GlobalPayServiceBuilder(services);
    }
}
