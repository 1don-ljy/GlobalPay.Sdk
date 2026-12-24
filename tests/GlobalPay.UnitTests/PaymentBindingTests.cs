using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace GlobalPay.UnitTests;

[JsonSerializable(typeof(PaymentBinding))]
internal partial class BindingTestJson : JsonSerializerContext { }

public sealed class PaymentBindingTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("A")]
    public void RestoresBoundKeysAndLoginUsingSourceGeneratedJson(string? login)
    {
        var binding = new PaymentBinding(new PaymentAddress("tenant", true, new PaymentProviderKey("Shop")),
            "registration", PaymentProviders.Airwallex, "client", "connected", login);
        var type = BindingTestJson.Default.PaymentBinding;
        var json = JsonSerializer.Serialize(binding, type);
        Assert.Equal(binding, JsonSerializer.Deserialize(json, type));
        if (login == null)
        {
            var legacy = json.Replace("\"LoginAsAccountId\":null,", "");
            Assert.DoesNotContain("LoginAsAccountId", legacy);
            Assert.Equal(binding, JsonSerializer.Deserialize(legacy, type));
        }
    }

    [Fact]
    public void ScopeIsImmutableRejectsForeignKeysAndSeparatesTenantAndEnvironment()
    {
        var keys = new[] { new PaymentProviderKey(" HK ") };
        var scope = new PaymentScope("Store", false, keys);
        keys[0] = new PaymentProviderKey("sg");
        var address = scope.Address(new PaymentProviderKey("hk"));
        Assert.True(scope.Allows(address));
        Assert.False(scope.Allows(new PaymentAddress("store", false, address.ProviderKey)));
        Assert.False(scope.Allows(new PaymentAddress("Store", true, address.ProviderKey)));
        Assert.Equal("MERCHANT_NOT_FOUND", Assert.Throws<GlobalPayException>(() => scope.Address(keys[0])).ProviderErrorCode);
        Assert.False(new PaymentScope("Store", false, Array.Empty<PaymentProviderKey>()).Allows(address));
        Assert.Throws<ArgumentException>(() => new PaymentScope(" Store", false));
        Assert.Throws<ArgumentException>(() => new PaymentAddress("Store", false, default));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("owner ")]
    [InlineData("owner\r\n")]
    public void LoginScopeMustBeCanonical(string login)
    {
        var address = new PaymentAddress("tenant", true, PaymentProviders.Airwallex);
        Assert.Throws<ArgumentException>(() => new PaymentBinding(address, "reg", address.ProviderKey, "client", null, login));
    }

    [Fact]
    public void LoginIdentityIsDistinctFromDelegationAndPartOfReservedTerms()
    {
        var address = new PaymentAddress("tenant", true, PaymentProviders.Airwallex);
        PaymentBinding Bound(string? login) => new(address, "reg", address.ProviderKey, "client", "merchant", login);
        var legacy = new PaymentBinding(address, "reg", address.ProviderKey, "client", "merchant");
        Assert.Equal(legacy, Bound(null));
        var a = Bound("A");
        Assert.Equal("merchant", a.AccountId);
        Assert.Equal("A", a.LoginAsAccountId);
        Assert.NotEqual(a, legacy);
        Assert.NotEqual(a, Bound("B"));
        Assert.NotEqual(a, Bound("a"));

        var order = new CreatePaymentRequest { Amount = Money.Hkd(100), MerchantOrderId = "order" };
        string Stamp(PaymentBinding binding, CreatePaymentRequest request) => SelectedPayment.Fingerprint(binding, request, null);
        Assert.Equal(32, Convert.FromBase64String(Stamp(legacy, order)).Length);
        var detailed = order with { Description = "plan", Metadata = new Dictionary<string, string> { ["tier"] = "one" } };
        Assert.Equal(4, Convert.FromBase64String(Stamp(legacy, detailed))[0]);
        Assert.Equal(5, Convert.FromBase64String(Stamp(a, order))[0]);
        Assert.Equal(5, Convert.FromBase64String(Stamp(a, detailed))[0]);
        Assert.Equal(44, Stamp(a, detailed).Length);
        Assert.NotEqual(Stamp(a, detailed), Stamp(Bound("B"), detailed));
        Assert.NotEqual(Stamp(a, detailed), Stamp(a, detailed with { Description = "another" }));
        Assert.NotEqual(Stamp(a, detailed), Stamp(a, detailed with { Metadata = null }));
    }

    [Fact]
    public void MerchantIdentitySurvivesRotationButRejectsRetargeting()
    {
        var address = new PaymentAddress("tenant", true, new PaymentProviderKey("hk"));
        var binding = new PaymentBinding(address, "r", PaymentProviders.Airwallex, "client", "account");
        var descriptor = new PaymentProviderDescriptor
        {
            ProviderKey = address.ProviderKey, ChannelKey = binding.ChannelKey, UseSandbox = true, DisplayName = "HK"
        };
        var a = new PaymentRegistration(binding, 1, MerchantState.Active, descriptor);
        var b = new PaymentRegistration(binding, 2, MerchantState.Draining, descriptor);
        Assert.Equal(a.Binding, b.Binding);
        Assert.NotEqual(binding, new PaymentBinding(address, "r", binding.ChannelKey, "client", "another"));
        Assert.NotEqual(binding, new PaymentBinding(address, "r2", binding.ChannelKey, "client", "account"));
        Assert.Throws<ArgumentException>(() => new PaymentRegistration(binding, 1, MerchantState.Active,
            descriptor with { UseSandbox = false }));
        Assert.Throws<ArgumentException>(() => new PaymentRegistration(binding, 1, MerchantState.Active,
            descriptor with { ChannelKey = PaymentProviders.Momo }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentRegistration(binding, 0, MerchantState.Active, descriptor));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentRegistration(binding, 1, default, descriptor));
    }
}
