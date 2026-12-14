using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class BoundGatewayTests
{
    private static readonly PaymentProviderKey Shop = new("shop");
    private static PaymentBinding Binding(string tenant = "a") =>
        new(new PaymentAddress(tenant, true, Shop), "registration", PaymentProviders.Momo, "partner");
    private static MomoPaymentProvider Momo(IPaymentHttpTransport transport) => new(transport,
        new MomoOptions { ProviderKey = Shop, PartnerCode = "partner", AccessKey = "a", SecretKey = "s" });
    private static readonly CreatePaymentRequest Request = new()
    {
        MerchantOrderId = "order", PaymentAttemptId = "attempt", Amount = Money.Vnd(50000)
    };

    [Fact]
    public async Task SelectedPaymentPreservesTheExactReservationWithBothOverloads()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"attempt","requestId":"attempt","amount":50000,"resultCode":0,"payUrl":"https://pay.example"}"""));
        using var client = new HttpClient(handler);
        var builder = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client));
        builder.AddFixedProvider(Binding(), Momo);
        var gateway = builder.Build();
        var selected = await gateway.ResolveBindingAsync(new PaymentScope("a", true), Shop, Request);
        Assert.NotNull(selected.Request.SelectionFingerprint);
        foreach (var changed in new[]
        {
            selected.Request with { MerchantOrderId = "other" }, selected.Request with { ProviderOrderId = "other" },
            selected.Request with { ProviderRequestId = "other" }, selected.Request with { PaymentAttemptId = "other" },
            selected.Request with { NotifyUrl = "https://example.test/changed" },
            selected.Request with { SelectionFingerprint = null }, selected.Request with { SelectedRoute = null }
        })
        {
            var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(selected with { Request = changed }));
            Assert.Equal("PAYMENT_ROUTE_CHANGED", error.ProviderErrorCode);
        }
        Assert.Empty(handler.Requests);
        Assert.Equal(Binding(), (await gateway.CreatePaymentAsync(selected)).Identifiers!.Binding);
    }

    [Fact]
    public async Task SameKeyAcrossTenantsUsesTheOriginalBoundRegistration()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"orderId":"attempt","requestId":"attempt","amount":50000,"resultCode":0,"payUrl":"https://pay.example"}"""));
        using var client = new HttpClient(handler);
        var builder = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client));
        builder.AddFixedProvider(Binding(), Momo);
        builder.AddFixedProvider(Binding("b"), Momo);
        var gateway = builder.Build();
        var scope = new PaymentScope("a", true);
        var selection = await gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria { WalletBrand = "momo" }, Request);
        Assert.Equal(Binding(), selection.Binding);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(Binding("b"), selection.Request));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(selection.Binding,
            selection.Request with { Amount = Money.Vnd(60000) }));
        var result = await gateway.CreatePaymentAsync(selection.Binding, selection.Request);
        Assert.Equal(Binding(), result.Identifiers!.Binding);
        Assert.Single(await gateway.ListRegistrationsAsync(scope));
        Assert.True((await gateway.GetPaymentMethodsReportAsync(scope)).IsComplete);
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.GetRegistrationAsync(new PaymentScope("a", false), Shop));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.QueryPaymentAsync(Binding("b"), new QueryPaymentRequest
        {
            Payment = result.Identifiers, MerchantOrderId = "order"
        }));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RefundReservationsCannotBeSubmittedOrQueriedUsingAnotherTenant()
    {
        var gateway = new PaymentGatewayBuilder().Build();
        var refund = new RefundRequest
        {
            Binding = Binding(), MerchantOrderId = "o", MerchantRefundId = "r", RefundAmount = Money.Vnd(5000)
        };
        var query = new QueryRefundRequest
        {
            Binding = Binding(), MerchantRefundId = "r", ProviderRefundRequestId = "rr"
        };
        var send = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.RefundAsync(Binding("b"), refund));
        var read = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.QueryRefundAsync(Binding("b"), query));
        Assert.Equal("MERCHANT_BINDING_MISMATCH", send.ProviderErrorCode);
        Assert.Equal("MERCHANT_BINDING_MISMATCH", read.ProviderErrorCode);
        await Assert.ThrowsAsync<ArgumentNullException>(() => gateway.QueryRefundAsync(null!, query));
    }

    [Fact]
    public async Task AggregationLimitsRejectSilentTruncationAndReportTheWholeFailedBinding()
    {
        var builder = new PaymentGatewayBuilder().ConfigureResolver(new PaymentResolverOptions { MaxAggregatedMethods = 2 });
        builder.AddFixedProvider(Binding(), Momo);
        var gateway = builder.Build();
        var scope = new PaymentScope("a", true);
        var failure = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.GetAllAvailablePaymentMethodsAsync(scope));
        Assert.Equal("PAYMENT_METHOD_LIMIT", failure.ProviderErrorCode);
        var partial = await gateway.GetPaymentMethodsReportAsync(scope);
        Assert.False(partial.IsComplete);
        Assert.Empty(partial.Methods);
        Assert.Same(partial.Failures[Shop], partial.BindingFailures[Binding()]);
    }

    private sealed class OtherRouter : IPaymentRouter
    {
        public PaymentProviderKey ResolveProviderKey(PaymentRouteCriteria criteria,
            IReadOnlyCollection<PaymentProviderDescriptor> registeredProviders) => new("foreign");
    }

    [Fact]
    public async Task CustomRouterAndUnregisteredOperationsCannotBypassTheAuthorizedScope()
    {
        var builder = new PaymentGatewayBuilder().UseRouter(new OtherRouter());
        builder.AddFixedProvider(Binding(), Momo);
        var gateway = builder.Build();
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.ResolveBindingAsync(new PaymentScope("a", true),
            new PaymentRouteCriteria(), Request));
        var unsafeOperation = new PaymentOperation<int, IPaymentProvider>(PaymentProviders.Momo, false,
            (instance, _, _) => Task.FromResult(instance));
        var ex = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.ExecuteAsync(Binding(), unsafeOperation, 0));
        Assert.Equal("UNSUPPORTED_OPERATION", ex.ProviderErrorCode);
    }

    [Fact]
    public async Task DrainingAcceptsBoundCallbacksButRejectsNewPayments()
    {
        var binding = new PaymentBinding(Binding().Address, "registration", PaymentProviders.Momo, "p");
        var builder = new PaymentGatewayBuilder();
        builder.AddFixedProvider(binding, t => new MomoPaymentProvider(t,
            new MomoOptions { ProviderKey = Shop, PartnerCode = "p", AccessKey = "a", SecretKey = "s" }), MerchantState.Draining);
        var gateway = builder.Build();
        Assert.Empty(await gateway.ListRegistrationsAsync(new PaymentScope("a", true)));
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.CreatePaymentAsync(binding, Request));
        var notification = await gateway.VerifyNotificationAsync(binding, MomoProtocolTests.Ipn(0));
        Assert.Equal(binding, Assert.IsType<PaymentNotification>(notification).Payment.Identifiers!.Binding);
    }
}
