using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MerchantRegistrationTests
{
    private static MomoOptions Options(string key, string partner) => new()
    {
        ProviderKey = new PaymentProviderKey(key), PartnerCode = partner, AccessKey = "a", SecretKey = "s"
    };

    [Fact]
    public void RejectsEmptyAndDuplicateKeysInBothBuilders()
    {
        var empty = Options("key", "p");
        empty.ProviderKey = default;
        Assert.Throws<ArgumentException>(() => new PaymentGatewayBuilder().AddMomo(empty).Build());
        Assert.Throws<ArgumentException>(() => new PaymentGatewayBuilder()
            .AddMomo(Options("Brand", "p")).AddMomo(Options(" BRAND ", "q")).Build());
        var services = new ServiceCollection();
        services.AddGlobalPay().AddMomo(Options("Brand", "p")).AddMomo(Options("brand", "q"));
        using var sp = services.BuildServiceProvider();
        Assert.Throws<ArgumentException>(() => sp.GetRequiredService<IPaymentGateway>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmbiguousCallbacksRequireServerBindingRegardlessOfOrder(bool reverse)
    {
        var first = Options("shop-a", "p");
        var second = Options("shop-b", "q");
        var builder = new PaymentGatewayBuilder().AddMomo(reverse ? second : first).AddMomo(reverse ? first : second);
        var a = first.ProviderKey;
        var b = second.ProviderKey;
        first.ProviderKey = b;
        first.SecretKey = "changed";
        var gateway = builder.Build();
        second.PartnerCode = "changed";
        var ipn = MomoProtocolTests.Ipn(0);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.SelectKeyAsync(new PaymentRouteCriteria { ChannelKey = PaymentProviders.Momo }));
        Assert.Equal(a, (await gateway.VerifyPaymentAsync(a, ipn)).ProviderKey);
        Assert.Equal(b, (await gateway.VerifyPaymentAsync(b, MomoProtocolTests.Ipn(0, "q"))).ProviderKey);
        await Assert.ThrowsAsync<WebhookSignatureException>(() => gateway.VerifyPaymentAsync(b, ipn));
        Assert.Equal(2, (await gateway.ListRegistrationsAsync(GatewayScenarios.Sandbox)).Count);
    }

    [Fact]
    public void DirectConstructionAlsoFreezesOptionsAndDescriptors()
    {
        var original = Options("shop", "p");
        var provider = new MomoPaymentProvider(new DefaultPaymentHttpTransport(), original);
        original.ProviderKey = default;
        Assert.Equal("shop", provider.ProviderKey.Value);
        var methods = Assert.IsAssignableFrom<IList<PaymentMethodType>>(provider.Descriptor.SupportedMethods);
        Assert.Throws<NotSupportedException>(() => methods.Clear());
    }
}
