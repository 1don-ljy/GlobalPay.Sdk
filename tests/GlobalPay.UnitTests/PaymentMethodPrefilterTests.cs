using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using GlobalPay.Routing;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class PaymentMethodPrefilterTests
{
    private static readonly PaymentScope Scope = GatewayScenarios.Sandbox;

    private static PaymentRegistration Add(TestMerchantStore store, string name, bool fixedCurrency = true, bool broken = false)
    {
        var key = new PaymentProviderKey(name);
        var binding = new PaymentBinding(Scope.Address(key), name, PaymentProviders.Momo, "p");
        var options = new MomoOptions { ProviderKey = key, PartnerCode = "p", AccessKey = "a", SecretKey = "s",
            DefaultIpnUrl = "https://test.example/ipn" };
        var descriptor = MomoPaymentProvider.Describe(options);
        if (!fixedCurrency) descriptor = descriptor with { HasFixedPaymentCurrencies = false, SupportedCurrencies = new[] { Currency.USD } };
        var row = new PaymentRegistration(binding, 1, MerchantState.Active, descriptor);
        store.Set(row, () => broken ? throw new Exception() : new MomoConfiguration(binding, 1, options));
        return row;
    }

    [Fact]
    public async Task ImpossibleCandidatesNeverReadOrLoadEvenAcrossPages()
    {
        var store = new TestMerchantStore();
        for (int i = 0; i < 120; i++) Add(store, "shop" + i);
        var gateway = new PaymentGatewayBuilder().AddMomo().UseConfigurationStore(store).Build();
        foreach (var query in new[]
        {
            new AvailablePaymentMethodsQuery { UseSandbox = false },
            new AvailablePaymentMethodsQuery { TransactionCurrency = Currency.USD },
            new AvailablePaymentMethodsQuery { Amount = Money.Usd(5) }
        })
        {
            var report = await gateway.GetPaymentMethodsReportAsync(Scope, query);
            Assert.True(report.IsComplete);
            Assert.Equal(120, report.PrefilteredCount);
            Assert.Empty(report.Methods);
            Assert.Empty(await gateway.GetAllAvailablePaymentMethodsAsync(Scope, query));
        }
        Assert.Equal((0, 0), (store.Reads, store.Loads));
        Assert.True(ZaloPayPaymentProvider.Describe(new ZaloPayOptions()).HasFixedPaymentCurrencies);
        var valid = await gateway.GetPaymentMethodsReportAsync(Scope, new AvailablePaymentMethodsQuery { TransactionCurrency = Currency.VND });
        Assert.Equal(0, valid.PrefilteredCount);
        Assert.Equal(360, valid.Methods.Count);
        Assert.Equal((120, 120), (store.Reads, store.Loads));
    }

    [Fact]
    public async Task IncompleteCatalogsAndErrorsStillUseTheLiveProviderAndOriginalBinding()
    {
        var store = new TestMerchantStore();
        var valid = Add(store, "one", fixedCurrency: false);
        var broken = Add(store, "two", fixedCurrency: false, broken: true);
        var gateway = new PaymentGatewayBuilder().AddMomo().UseConfigurationStore(store).Build();
        var query = new AvailablePaymentMethodsQuery { TransactionCurrency = Currency.VND };
        var report = await gateway.GetPaymentMethodsReportAsync(Scope, query);
        Assert.Equal(3, report.Methods.Count);
        Assert.All(report.Methods, method => Assert.Equal(valid.Binding.ProviderKey, method.ProviderKey));
        Assert.Equal(broken.Binding, Assert.Single(report.BindingFailures).Key);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.GetAllAvailablePaymentMethodsAsync(Scope, query));
    }

    [Fact]
    public async Task PartialFinalBatchRetainsDirectoryOrderAndFailureIdentity()
    {
        var store = new TestMerchantStore();
        var rows = Enumerable.Range(1, 7).Select(i => Add(store, "s" + i, broken: i == 4 || i == 7)).ToArray();
        var gateway = new PaymentGatewayBuilder().AddMomo().UseConfigurationStore(store, new PaymentResolverOptions
        {
            PageSize = 2, MaxConcurrentQueries = 3
        }).Build();
        var report = await gateway.GetPaymentMethodsReportAsync(Scope, new AvailablePaymentMethodsQuery { Amount = Money.Vnd(50000) });
        Assert.Equal(2, report.BindingFailures.Count);
        Assert.True(report.BindingFailures.ContainsKey(rows[3].Binding));
        Assert.True(report.BindingFailures.ContainsKey(rows[6].Binding));
        Assert.Equal(new[] { "s1", "s2", "s3", "s5", "s6" }, report.Methods.Select(m => m.ProviderKey.Value).Distinct());
        store.Reads = 0;
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.GetAllAvailablePaymentMethodsAsync(Scope));
        Assert.Equal(4, store.Reads);
    }

    [Fact]
    public async Task ConflictingCurrencyIsRejectedUniformlyBeforeStoreAccess()
    {
        var store = new TestMerchantStore();
        var first = Add(store, "one");
        var second = Add(store, "two");
        var gateway = new PaymentGatewayBuilder().AddMomo().UseConfigurationStore(store).Build();
        var conflict = new AvailablePaymentMethodsQuery { TransactionCurrency = Currency.USD, Amount = Money.Vnd(10000) };
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.GetPaymentMethodsReportAsync(Scope, conflict));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.GetAllAvailablePaymentMethodsAsync(Scope, conflict));
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.GetAvailablePaymentMethodsAsync(first.Binding, conflict));
        Assert.Equal((0, 0), (store.Reads, store.Loads));
        var candidates = new[] { first.Descriptor, second.Descriptor };
        var router = new DefaultPaymentRouter();
        Assert.Equal("PAYMENT_ROUTE_AMBIGUOUS", Assert.Throws<GlobalPayException>(() =>
            router.ResolveProviderKey(new PaymentRouteCriteria(), candidates)).ProviderErrorCode);
        Assert.Equal("PAYMENT_ROUTE_NOT_FOUND", Assert.Throws<GlobalPayException>(() =>
            router.ResolveProviderKey(new PaymentRouteCriteria { Currency = Currency.USD }, candidates)).ProviderErrorCode);
    }
}
