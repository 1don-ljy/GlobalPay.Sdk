using Xunit;

namespace GlobalPay.UnitTests;

public sealed class PaymentLookupTests
{
    private static readonly PaymentProviderKey Key = new("shop");
    private static readonly PaymentProviderKey Channel = new("test-channel");
    private static readonly PaymentBinding Shop = new(new PaymentAddress("t", true, Key), "reg", Channel, "client", "store", "A");
    private static readonly PaymentBinding Other = new(Shop.Address, "reg", Channel, "client", "store", "B");
    private static readonly PaymentIdentifiers Ids = new()
    {
        ProviderKey = Key, AccountId = "store", MerchantOrderId = "order", PaymentAttemptId = "attempt",
        ProviderOrderId = "channel-order", ProviderRequestId = "request", ProviderTransactionId = "txn"
    };
    private static readonly QueryPaymentRequest Query = new()
    {
        Payment = Ids with { Binding = Shop }, MerchantOrderId = "order", ExpectedAmount = Money.Hkd(100)
    };
    private static readonly PaymentResult Result = new()
    {
        Identifiers = Ids, ProviderKey = Key, MerchantOrderId = "channel-order", ProviderTransactionId = "txn",
        Status = PaymentStatus.Succeeded, Amount = Money.Hkd(100)
    };

    private class QueryOnly : IPaymentProvider, IPaymentLoginIdentity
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
        public Task<PaymentResult> QueryPaymentAsync(QueryPaymentRequest request, CancellationToken ct) => Task.FromResult(Result);
    }

    private sealed class Lookup : QueryOnly, IPaymentLookupProvider
    {
        public int Calls;
        public PaymentResult? Response = Result;
        public Task<PaymentResult?> FindPaymentAsync(QueryPaymentRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Response);
        }
    }

    private static IPaymentGateway Gateway(IPaymentProvider provider, MerchantState state = MerchantState.Active)
    {
        var builder = new PaymentGatewayBuilder();
        builder.AddFixedProvider(Shop, _ => provider, state);
        return builder.Build();
    }

    [Fact]
    public async Task ExistingProviderStillQueriesAndMissingCapabilityFailsExplicitly()
    {
        var gateway = Gateway(new QueryOnly());
        Assert.Equal(Shop, (await gateway.QueryPaymentAsync(Shop, Query)).Identifiers!.Binding);
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.FindPaymentAsync(Shop, Query));
        Assert.Equal("UNSUPPORTED_OPERATION", error.ProviderErrorCode);
    }

    [Fact]
    public async Task OneReadUnderOriginalDrainingBindingAndNoReadAfterRevocation()
    {
        var provider = new Lookup();
        var gateway = Gateway(provider, MerchantState.Draining);
        Assert.Equal(Query.Payment, (await gateway.FindPaymentAsync(Shop, Query))!.Identifiers);
        provider.Response = null;
        Assert.Null(await gateway.FindPaymentAsync(Shop, Query));
        var revoked = Gateway(provider, MerchantState.Revoked);
        Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(() =>
            revoked.FindPaymentAsync(Shop, Query))).ProviderErrorCode);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task RejectsConflictingOrIncompleteInputsBeforeRead()
    {
        var provider = new Lookup();
        var gateway = Gateway(provider);
        foreach (var ids in new[] { Ids with { Binding = Other }, Ids with { AccountId = null }, Ids with { ProviderKey = Channel } })
            Assert.Equal("MERCHANT_BINDING_MISMATCH", (await Assert.ThrowsAsync<GlobalPayException>(() =>
                gateway.FindPaymentAsync(Shop, Query with { Payment = ids }))).ProviderErrorCode);
        foreach (var request in new[]
        {
            Query with { ProviderOrderId = "other" }, Query with { MerchantOrderId = "wrong" },
            Query with { MerchantOrderId = " ", Payment = null }, Query with { Payment = Ids with { ProviderOrderId = " " } },
            Query with { Payment = Ids with { ProviderRequestId = "" } }, Query with { ExpectedAmount = Money.Hkd(0) }
        })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => gateway.FindPaymentAsync(Shop, request));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gateway.FindPaymentAsync(Shop, Query, new CancellationToken(true)));
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task NeverOverwritesForeignOrConflictingResultEvidence()
    {
        var provider = new Lookup();
        var gateway = Gateway(provider);
        foreach (var ids in new PaymentIdentifiers?[]
        {
            null, Ids with { ProviderKey = Channel }, Ids with { Binding = Other }, Ids with { AccountId = "different" },
            Ids with { MerchantOrderId = "other" }, Ids with { ProviderOrderId = null }, Ids with { ProviderOrderId = "other" },
            Ids with { ProviderRequestId = "other" }, Ids with { PaymentAttemptId = "other" },
            Ids with { ProviderTransactionId = "other" }
        })
        {
            provider.Response = Result with { Identifiers = ids };
            await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.FindPaymentAsync(Shop, Query));
        }
        foreach (var result in new[] { Result with { ProviderKey = Channel }, Result with { Amount = Money.Hkd(0) },
            Result with { Amount = Money.Usd(100) } })
        {
            provider.Response = result;
            await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.FindPaymentAsync(Shop, Query));
        }
    }
}
