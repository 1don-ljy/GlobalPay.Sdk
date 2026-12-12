using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ScopedConfigurationTests
{
    private sealed class Store : IPaymentConfigurationStore, IAsyncDisposable
    {
        public bool Disposed;
        public ValueTask DisposeAsync() { Disposed = true; return default; }
        public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken cancellationToken) =>
            Task.FromResult<PaymentRegistration?>(null);
        public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    private sealed class Factory : IPaymentProviderFactory
    {
        public PaymentProviderKey ChannelKey => PaymentProviders.Airwallex;
        public IPaymentProvider Create(PaymentConfiguration configuration, IPaymentHttpTransport transport) =>
            throw new InvalidOperationException();
    }

    [Fact]
    public async Task SingletonGatewayNeverCapturesRequestScopedStore()
    {
        var instances = new List<Store>();
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var store = new Store();
            instances.Add(store);
            return store;
        });
        var builder = services.AddGlobalPay().UseConfigurationStore<Store>();
        builder.AddProviderFactory(new Factory());
        await using var root = services.BuildServiceProvider(validateScopes: true);
        var gateway = root.GetRequiredService<IPaymentGateway>();
        Assert.Empty(instances);
        Assert.Same(gateway, root.GetRequiredService<IMerchantCacheInvalidator>());
        var scope = new PaymentScope("t", true);
        for (var i = 0; i < 2; i++)
        {
            var missing = await Assert.ThrowsAsync<GlobalPayException>(() =>
                gateway.GetRegistrationAsync(scope, PaymentProviders.Airwallex));
            Assert.Equal("MERCHANT_NOT_FOUND", missing.ProviderErrorCode);
        }
        Assert.Equal("MERCHANT_DIRECTORY_REQUIRED", (await Assert.ThrowsAsync<GlobalPayException>(() =>
            gateway.ListRegistrationsAsync(scope))).ProviderErrorCode);
        Assert.Equal(3, instances.Count);
        Assert.All(instances, s => Assert.True(s.Disposed));
    }

    [Fact]
    public void MissingStoreIsRejectedByStartupResolution()
    {
        var services = new ServiceCollection();
        services.AddGlobalPay().UseConfigurationStore<Store>().AddProviderFactory(new Factory());
        using var root = services.BuildServiceProvider(validateScopes: true);
        Assert.Throws<InvalidOperationException>(() => root.GetRequiredService<IPaymentGateway>());
    }
}
