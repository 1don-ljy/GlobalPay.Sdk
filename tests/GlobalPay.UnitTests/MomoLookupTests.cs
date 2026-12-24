using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Xunit;
using static GlobalPay.UnitTests.RecordedHttpMessageHandler;

namespace GlobalPay.UnitTests;

public sealed class MomoLookupTests
{
    private static readonly PaymentBinding Shop = new(new PaymentAddress("tenant", true, new("shop")),
        "registration", PaymentProviders.Momo, "partner");
    private static readonly QueryPaymentRequest Saved = new()
    {
        MerchantOrderId = "business", ExpectedAmount = Money.Vnd(50000),
        Payment = new PaymentIdentifiers
        {
            Binding = Shop, ProviderKey = Shop.ProviderKey, MerchantOrderId = "business",
            PaymentAttemptId = "attempt", ProviderOrderId = "original", ProviderRequestId = "777"
        }
    };

    private static IPaymentGateway Start(HttpClient http, MerchantState state = MerchantState.Draining) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddMomo(Shop, new MomoOptions
            {
                ProviderKey = Shop.ProviderKey, PartnerCode = "partner", AccessKey = "a", SecretKey = "s"
            }, state).Build();

    private const string Paid = """{"orderId":"original","partnerCode":"partner","resultCode":0,"transId":123,"amount":50000}""";

    [Fact]
    public async Task OriginalOrderSurvivesRestartAndBareOrderIsSupportedWithoutGuessingAnAttempt()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => JsonResponse(Paid));
        using var http = new HttpClient(handler);
        var found = await Start(http).FindPaymentAsync(Shop, Saved);
        Assert.NotNull(found);
        Assert.Equal(PaymentStatus.Succeeded, found.Status);
        Assert.Equal(Saved.Payment! with { ProviderTransactionId = "123" }, found.Identifiers);
        var legacy = await Start(http).FindPaymentAsync(Shop, new QueryPaymentRequest { MerchantOrderId = "original" });
        Assert.Equal("original", legacy!.Identifiers!.ProviderOrderId);
        Assert.Null(legacy.Identifiers.PaymentAttemptId);
        Assert.Equal(Shop, legacy.Identifiers.Binding);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, call =>
        {
            Assert.Equal("/v2/gateway/api/query", call.Uri.AbsolutePath);
            using var json = JsonDocument.Parse(call.Body);
            Assert.Equal("original", json.RootElement.GetProperty("orderId").GetString());
            Assert.NotEqual("777", json.RootElement.GetProperty("requestId").GetString());
        });
    }

    [Fact]
    public async Task AuthorizationStillRequiresExplicitOrderBoundPaymentAndExpectedAmount()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => JsonResponse(Paid.Replace("Code\":0", "Code\":9000")));
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        var verified = await gateway.FindPaymentAsync(Shop, Saved);
        Assert.Equal(PaymentStatus.Authorized, verified!.Status);
        Assert.Equal("123", verified.Authorization!.ProviderAuthorizationId);
        Assert.Null(verified.Identifiers!.ProviderTransactionId);
        foreach (var req in new[]
        {
            Saved with { Payment = null, MerchantOrderId = "original" },
            Saved with { Payment = Saved.Payment! with { Binding = null } },
            Saved with { ExpectedAmount = null }
        })
        {
            var unverified = await gateway.FindPaymentAsync(Shop, req);
            Assert.Equal(PaymentStatus.Authorized, unverified!.Status);
            Assert.Null(unverified.Authorization);
        }
    }

    [Theory]
    [InlineData(42)]
    [InlineData(10)]
    [InlineData(43)]
    [InlineData(7000)]
    public async Task ErrorsAndInconclusiveStatusesNeverBecomeAbsence(int code)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => JsonResponse($$"""{"resultCode":{{code}}}"""));
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        if (code is 42 or 10)
        {
            var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.FindPaymentAsync(Shop, Saved));
            Assert.Equal(code.ToString(), error.ProviderErrorCode);
        }
        else
            Assert.Equal(PaymentStatus.Pending, (await gateway.FindPaymentAsync(Shop, Saved))!.Status);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RefusesLostOrderAndForeignBindingsBeforeIoAndChecksSuccessfulEvidence()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => JsonResponse(Paid));
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        var ids = Saved.Payment!;
        foreach (var req in new[]
        {
            Saved with { Payment = ids with { ProviderOrderId = null } },
            Saved with { Payment = ids with { PaymentAttemptId = null, ProviderOrderId = null } },
            Saved with { Payment = null, ProviderTransactionId = "777" }, Saved with { ExpectedAmount = Money.Hkd(100) }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.FindPaymentAsync(Shop, req));
        var other = new PaymentBinding(Shop.Address, "registration", Shop.ChannelKey, "other");
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.FindPaymentAsync(other, Saved));
        await Assert.ThrowsAsync<GlobalPayException>(() => Start(http, MerchantState.Revoked).FindPaymentAsync(Shop, Saved));
        Assert.Empty(handler.Requests);
        await Assert.ThrowsAsync<PaymentProtocolException>(() =>
            gateway.FindPaymentAsync(Shop, Saved with { ExpectedAmount = Money.Vnd(1000) }));
        await Assert.ThrowsAsync<PaymentProtocolException>(() =>
            gateway.FindPaymentAsync(Shop, Saved with { Payment = ids with { ProviderTransactionId = "999" } }));
    }
}
