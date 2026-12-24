using Xunit;
using static GlobalPay.PaymentCapability;

namespace GlobalPay.UnitTests;

public sealed class PaymentCapabilityTests
{
    private static readonly PaymentProviderKey Channel = new("test");
    private static readonly PaymentBinding Binding = new(new PaymentAddress("tenant", true, new("shop")),
        "reg", Channel, "merchant");
    private static readonly PaymentProviderDescriptor Descriptor = new()
    {
        ProviderKey = Binding.ProviderKey, UseSandbox = true, ChannelKey = Channel, DisplayName = "test"
    };

    private sealed class Provider(PaymentProviderDescriptor descriptor) : IPaymentProvider
    {
        public PaymentProviderKey ProviderKey => Binding.ProviderKey;
        public PaymentProviderDescriptor Descriptor => descriptor;
        public Task<PaymentResult> CreatePaymentAsync(CreatePaymentRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("Discovery must not dispatch");
        public Task<PaymentResult> QueryPaymentAsync(QueryPaymentRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("Discovery must not dispatch");
    }

    private static IPaymentGateway Build(PaymentProviderDescriptor descriptor, MerchantState state,
        params PaymentOperation[] operations)
    {
        var builder = new PaymentGatewayBuilder();
        builder.AddFixedProvider(Binding, _ => new Provider(descriptor), state, 53);
        foreach (var operation in operations) builder.AddOperation(operation);
        return builder.Build();
    }

    [Fact]
    public async Task LegacyDescriptorsAndUnknownOrUnregisteredFlagsNeverImplySupport()
    {
        var legacy = await Build(Descriptor, MerchantState.Active).GetCapabilitiesAsync(Binding);
        Assert.Equal(new PaymentCapabilities(Binding, 53, MerchantState.Active, None), legacy);
        Assert.False(legacy.Supports(None));
        var configured = Descriptor with { Capabilities = CreatePayment | QueryPayment | ConfirmPayment | (PaymentCapability)(1 << 26) };
        var current = await Build(configured, MerchantState.Active).GetCapabilitiesAsync(Binding);
        Assert.Equal(CreatePayment | QueryPayment, current.Available);
        Assert.True(current.Supports(CreatePayment | QueryPayment));
        Assert.False(current.Supports(QueryPayment | FindPayment));
        Assert.DoesNotContain(Binding.MerchantId, current.ToString());
        Assert.DoesNotContain(Binding.Address.TenantId, current.ToString());
    }

    private static PaymentOperation<int, int> Operation(bool activeOnly) =>
        new(Channel, activeOnly, (_, _, _) => throw new InvalidOperationException("Discovery must not execute"));

    [Fact]
    public async Task RequiresEveryExactOperationAndRespectsActiveOnlyWithoutRetainingTheInputArray()
    {
        var first = Operation(false);
        var second = Operation(true);
        var group = new PaymentOperation[] { first, second };
        var configured = (Descriptor with { Capabilities = CreatePayment | QueryPayment | QueryPaymentMethods })
            .WithOperation(ManageWebhooks, group).WithOperation(ConfirmPayment, first);
        group[1] = Operation(true);
        var partial = await Build(configured, MerchantState.Active, group).GetCapabilitiesAsync(Binding);
        Assert.Equal(CreatePayment | QueryPayment | QueryPaymentMethods | ConfirmPayment, partial.Available);
        var active = await Build(configured, MerchantState.Active, first, second).GetCapabilitiesAsync(Binding);
        Assert.Equal(partial.Available | ManageWebhooks, active.Available);
        var draining = await Build(configured, MerchantState.Draining, first, second).GetCapabilitiesAsync(Binding);
        Assert.Equal(QueryPayment | ConfirmPayment, draining.Available);
        Assert.Equal(MerchantState.Draining, draining.State);
        Assert.Throws<ArgumentOutOfRangeException>(() => Descriptor.WithOperation(QueryPayment, first));
        Assert.Throws<ArgumentOutOfRangeException>(() => Descriptor.WithOperation(ConfirmPayment | QueryBanks, first));
        Assert.Throws<ArgumentException>(() => Descriptor.WithOperation(QueryBanks));
        Assert.Throws<ArgumentException>(() => (Descriptor with { ChannelKey = new PaymentProviderKey("other") })
            .WithOperation(QueryBanks, first));
    }

    [Fact]
    public async Task NonPaymentRegistrationRejectsEvenExplicitPaymentFlags()
    {
        var descriptor = Descriptor with
        {
            SupportsPayments = false, Capabilities = QueryPayment | FindPayment | PrepareRefund | Refund |
                QueryRefund | QueryPaymentMethods | CreatePayment | VerifyPaymentNotification
        };
        var registration = await Build(descriptor, MerchantState.Active).GetCapabilitiesAsync(Binding);
        Assert.Equal(VerifyPaymentNotification, registration.Available);
    }

    [Fact]
    public async Task FixedRegistrationRejectsMissingMismatchedRevokedOrCancelledReads()
    {
        var gateway = Build(Descriptor, MerchantState.Active);
        var wrong = new PaymentBinding(Binding.Address, "old", Channel, "merchant");
        var missing = new PaymentBinding(new PaymentAddress("other", true, Binding.ProviderKey), "reg", Channel, "merchant");
        Assert.Equal("MERCHANT_BINDING_MISMATCH", (await Assert.ThrowsAsync<GlobalPayException>(
            () => gateway.GetCapabilitiesAsync(wrong))).ProviderErrorCode);
        Assert.Equal("MERCHANT_NOT_FOUND", (await Assert.ThrowsAsync<GlobalPayException>(
            () => gateway.GetCapabilitiesAsync(missing))).ProviderErrorCode);
        Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(
            () => Build(Descriptor, MerchantState.Revoked).GetCapabilitiesAsync(Binding))).ProviderErrorCode);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gateway.GetCapabilitiesAsync(Binding, new CancellationToken(true)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => gateway.GetCapabilitiesAsync(null!));
    }
}
