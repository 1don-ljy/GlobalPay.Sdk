using System.Net.Http;
using GlobalPay.Http;
using GlobalPay.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GlobalPay.DependencyInjection;

internal delegate void ConfigureGateway(IServiceProvider services, PaymentGatewayBuilder builder);

/// <summary>
/// Builder for configuring GlobalPay providers in <see cref="IServiceCollection"/>.
/// Independent provider packages can hook into this builder via <see cref="AddProvider"/> without
/// forcing <c>GlobalPay.Extensions.DependencyInjection</c> to reference any specific provider package.
/// </summary>
public sealed class GlobalPayServiceBuilder : IPaymentRegistrationBuilder
{
    public IServiceCollection Services { get; }

    public GlobalPayServiceBuilder ConfigureResolver(PaymentResolverOptions options)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        Services.AddSingleton<ConfigureGateway>((_, builder) => builder.ConfigureResolver(options));
        return this;
    }

    /// <summary>Resolve an explicitly registered store in an independent scope for every external read.</summary>
    public GlobalPayServiceBuilder UseConfigurationStore<TStore>(PaymentResolverOptions? options = null)
        where TStore : class, IPaymentConfigurationStore
    {
        Services.AddSingleton<ConfigureGateway>((sp, builder) =>
        {
            if (sp.GetService<IServiceProviderIsService>()?.IsService(typeof(TStore)) == false)
                throw new InvalidOperationException("Register the configuration store before resolving the payment gateway.");
            builder.UseConfigurationStore(new ScopedConfigurationStore<TStore>(
                sp.GetRequiredService<IServiceScopeFactory>()), options);
        });
        return this;
    }

    public void AddFixedProvider(PaymentBinding binding, Func<IPaymentHttpTransport, IPaymentProvider> factory,
        MerchantState state = MerchantState.Active, long revision = 1) =>
        Services.AddSingleton<ConfigureGateway>((_, builder) => builder.AddFixedProvider(binding, factory, state, revision));

    public void AddProviderFactory(IPaymentProviderFactory factory) =>
        Services.AddSingleton<ConfigureGateway>((_, builder) => builder.AddProviderFactory(factory));

    public void AddOperation(PaymentOperation operation) =>
        Services.AddSingleton<ConfigureGateway>((_, builder) => builder.AddOperation(operation));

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
        }).ConfigurePrimaryHttpMessageHandler((handler, _) =>
        {
            // Keep the factory's handler pool and any host-supplied transport.
            if (handler is HttpClientHandler http)
            {
                http.AllowAutoRedirect = false;
                http.UseCookies = false;
            }
#if NET8_0_OR_GREATER
            else if (handler is SocketsHttpHandler sockets)
            {
                sockets.AllowAutoRedirect = false;
                sockets.UseCookies = false;
            }
#endif
        });

        services.TryAddSingleton<IPaymentHttpTransport>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var options = sp.GetRequiredService<PaymentHttpOptions>();
            return DefaultPaymentHttpTransport.FromClientFactory(() => factory.CreateClient(HttpClientName), options);
        });

        services.TryAddSingleton<IPaymentRouter>(_ => new DefaultPaymentRouter());
        services.TryAddSingleton<IPaymentGateway>(sp =>
        {
            var builder = new PaymentGatewayBuilder()
                .UseRouter(sp.GetRequiredService<IPaymentRouter>())
                .UseHttpTransport(sp.GetRequiredService<IPaymentHttpTransport>());
            foreach (var provider in sp.GetServices<IPaymentProvider>()) builder.AddProvider(provider);
            foreach (var configure in sp.GetServices<ConfigureGateway>()) configure(sp, builder);
            return builder.Build();
        });
        services.TryAddSingleton<IMerchantCacheInvalidator>(sp =>
            sp.GetRequiredService<IPaymentGateway>() as IMerchantCacheInvalidator ??
                throw new InvalidOperationException("The custom gateway does not expose cache invalidation."));

        return new GlobalPayServiceBuilder(services);
    }
}
