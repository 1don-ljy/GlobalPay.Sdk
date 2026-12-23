using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ClientLifetimeTests
{
    [Theory]
    [InlineData("http://merchant.example")]
    [InlineData("https://user@merchant.example")]
    [InlineData("https://merchant.example/?tenant=one")]
    [InlineData("https://merchant.example/#path")]
    [InlineData("/relative")]
    [InlineData("")]
    public void FixedRegistrationsRequireSafeHttpsApiEndpoints(string url)
    {
        var momo = new Providers.Momo.MomoOptions { PartnerCode = "p", AccessKey = "a", SecretKey = "s", CustomBaseUrl = url };
        var zalo = new Providers.ZaloPay.ZaloPayOptions { AppId = 42, Key1 = "a", Key2 = "b", CustomBaseUrl = url };
        var aw = new Providers.Airwallex.AirwallexOptions { ClientId = "c", ApiKey = "k", CustomBaseUrl = url };
        Assert.Throws<ArgumentException>(momo.Validate);
        Assert.Throws<ArgumentException>(zalo.Validate);
        Assert.Throws<ArgumentException>(aw.Validate);
        momo.CustomBaseUrl = zalo.CustomBaseUrl = aw.CustomBaseUrl = "https://proxy.example:8443/checkout/";
        momo.Validate();
        zalo.Validate();
        aw.Validate();
    }

    [Fact]
    public void DefaultHandlersNeverFollowRedirectsOrShareCookies()
    {
        using var pooled = Assert.IsType<SocketsHttpHandler>(DefaultPaymentHttpTransport.CreatePooledHandler());
        Assert.False(pooled.AllowAutoRedirect);
        Assert.False(pooled.UseCookies);

        var services = new ServiceCollection();
        services.AddGlobalPay();
        using var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<IHttpMessageHandlerFactory>();
        using var pipeline = factory.CreateHandler(GlobalPayServiceCollectionExtensions.HttpClientName);
        HttpMessageHandler primary = pipeline;
        while (primary is DelegatingHandler wrapper) primary = wrapper.InnerHandler!;
        if (primary is SocketsHttpHandler sockets)
        {
            Assert.False(sockets.AllowAutoRedirect);
            Assert.False(sockets.UseCookies);
        }
        else
        {
            var http = Assert.IsType<HttpClientHandler>(primary);
            Assert.False(http.AllowAutoRedirect);
            Assert.False(http.UseCookies);
        }
    }

    [Fact]
    public async Task SingletonTransportReleasesFactoryClientsAndSharesHandler()
    {
        var services = new ServiceCollection();
        using var handler = new SharedHandler();
        var factory = new ClientFactory(handler);
        services.AddSingleton<IHttpClientFactory>(factory);
        services.AddGlobalPay();
        using var sp = services.BuildServiceProvider();
        var transport = sp.GetRequiredService<IPaymentHttpTransport>();
        Assert.Same(transport, sp.GetRequiredService<IPaymentHttpTransport>());
        Assert.Empty(factory.Clients);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => HttpFailureTests.Send(transport)));
        Assert.Equal(10, factory.Clients.Count);
        foreach (var client in factory.Clients)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetAsync("https://example.org"));
        using var external = new HttpClient(handler, disposeHandler: false);
        await HttpFailureTests.Send(new DefaultPaymentHttpTransport(external));
        using var response = await external.GetAsync("https://example.org");
        Assert.Equal(12, handler.Calls);
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public List<HttpClient> Clients { get; } = new();
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(GlobalPayServiceCollectionExtensions.HttpClientName, name);
            var client = new HttpClient(handler, disposeHandler: false);
            Clients.Add(client);
            return client;
        }
    }

    private sealed class SharedHandler : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Task.Yield();
            return RecordedHttpMessageHandler.JsonResponse("{}");
        }
    }
}
