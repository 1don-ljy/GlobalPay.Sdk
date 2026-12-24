using Xunit;

namespace GlobalPay.UnitTests;

public sealed class RefundPreparationTests
{
    private static readonly PaymentProviderKey Key = new("shop");
    private static readonly PaymentProviderKey Channel = new("test");
    private static readonly PaymentBinding Shop = new(new PaymentAddress("tenant", true, Key), "reg", Channel, "client", "acct", "A");
    private static readonly PaymentBinding Other = new(Shop.Address, "reg", Channel, "client", "acct", "B");
    private static readonly RefundRequest Input = new()
    {
        MerchantOrderId = "order", MerchantRefundId = "refund", RefundAmount = Money.Hkd(10), Reason = "item",
        Payment = new PaymentIdentifiers { Binding = Shop, AccountId = "acct", ProviderKey = Key, MerchantOrderId = "order" }
    };

    private class SubmitOnly : IRefundablePaymentProvider, IPaymentLoginIdentity
    {
        public string MerchantId => Shop.MerchantId;
        public string? AccountId => Shop.AccountId;
        public string? LoginAsAccountId => Shop.LoginAsAccountId;
        public PaymentProviderKey ProviderKey => Key;
        public PaymentProviderDescriptor Descriptor => new()
        {
            ProviderKey = Key, ChannelKey = Channel, DisplayName = "test", UseSandbox = true
        };
        public Task<PaymentResult> CreatePaymentAsync(CreatePaymentRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected create");
        public Task<PaymentResult> QueryPaymentAsync(QueryPaymentRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected query");
        public int Submissions;
        public Task<RefundResult> RefundAsync(RefundRequest request, CancellationToken ct)
        {
            Assert.Equal(Shop, request.Binding);
            Submissions++;
            return Task.FromResult(new RefundResult
            {
                ProviderKey = Key, MerchantOrderId = request.MerchantOrderId, MerchantRefundId = request.MerchantRefundId,
                RefundAmount = request.RefundAmount, ProviderRefundId = "rf", Status = RefundStatus.Pending
            });
        }
    }

    private sealed class Preparing : SubmitOnly, IRefundPreparationProvider
    {
        public string Id = "stable";
        public Action? OnPrepare;
        public int Calls;
        public string PrepareRefundRequestId(RefundRequest request)
        {
            Assert.Equal(Shop, request.Binding);
            Calls++;
            OnPrepare?.Invoke();
            return Id;
        }
    }

    private static IPaymentGateway Gateway(IPaymentProvider provider, MerchantState state = MerchantState.Draining)
    {
        var builder = new PaymentGatewayBuilder();
        builder.AddFixedProvider(Shop, _ => provider, state);
        return builder.Build();
    }

    [Fact]
    public async Task ExistingProviderStillSubmitsButCannotSilentlyPrepare()
    {
        var provider = new SubmitOnly();
        var gateway = Gateway(provider);
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.PrepareRefundAsync(Shop, Input));
        Assert.Equal("UNSUPPORTED_OPERATION", error.ProviderErrorCode);
        Assert.Equal(0, provider.Submissions);
        Assert.Equal(RefundStatus.Pending, (await gateway.RefundAsync(Shop, Input)).Status);
        Assert.Equal(1, provider.Submissions);
    }

    [Fact]
    public async Task OnlyBindingAndRequestIdAreFilledAndRevocationStopsBothOperations()
    {
        var provider = new Preparing();
        var gateway = Gateway(provider);
        var saved = await gateway.PrepareRefundAsync(Shop, Input);
        Assert.Equal(Input with { Binding = Shop, ProviderRefundRequestId = "stable" }, saved);
        Assert.Equal(saved, await gateway.PrepareRefundAsync(Shop, saved));
        Assert.Null(Input.Binding);
        Assert.Null(Input.ProviderRefundRequestId);
        var revoked = Gateway(provider, MerchantState.Revoked);
        Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(() =>
            revoked.PrepareRefundAsync(Shop, saved))).ProviderErrorCode);
        await Assert.ThrowsAsync<GlobalPayException>(() => revoked.RefundAsync(Shop, saved));
        Assert.Equal(2, provider.Calls);
        Assert.Equal(0, provider.Submissions);
    }

    [Fact]
    public async Task RejectsBlankOrReplacedIdsEvenFromACustomProvider()
    {
        var provider = new Preparing();
        var gateway = Gateway(provider);
        foreach (var request in new[] { Input with { ProviderRefundRequestId = "saved" }, Input with { IdempotencyKey = "saved" } })
            await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.PrepareRefundAsync(Shop, request));
        provider.Id = " ";
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.PrepareRefundAsync(Shop, Input));
        Assert.Equal(0, provider.Submissions);
    }

    [Fact]
    public async Task ConflictingInputsAndCancellationDoNotProduceAReservation()
    {
        var provider = new Preparing();
        var gateway = Gateway(provider);
        foreach (var request in new[]
        {
            Input with { Binding = Other }, Input with { Payment = Input.Payment! with { Binding = Other } },
            Input with { Payment = Input.Payment! with { AccountId = "other" } },
            Input with { Payment = Input.Payment! with { ProviderKey = Channel } }
        })
            Assert.Equal("MERCHANT_BINDING_MISMATCH", (await Assert.ThrowsAsync<GlobalPayException>(() =>
                gateway.PrepareRefundAsync(Shop, request))).ProviderErrorCode);
        foreach (var request in new[]
        {
            Input with { MerchantOrderId = "other" }, Input with { MerchantRefundId = " " },
            Input with { ProviderRefundRequestId = "x", IdempotencyKey = "y" },
            Input with { ProviderRefundRequestId = " " }, Input with { RefundAmount = Money.Hkd(0) }
        })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => gateway.PrepareRefundAsync(Shop, request));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gateway.PrepareRefundAsync(Shop, Input, new CancellationToken(true)));
        Assert.Equal(0, provider.Calls);
        using var cts = new CancellationTokenSource();
        provider.OnPrepare = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gateway.PrepareRefundAsync(Shop, Input, cts.Token));
        Assert.Equal(1, provider.Calls);
        Assert.Equal(0, provider.Submissions);
    }
}
