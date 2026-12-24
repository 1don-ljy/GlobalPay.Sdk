using GlobalPay.Http;
using GlobalPay.Providers.ZaloPay;
using Xunit;
using static GlobalPay.UnitTests.RecordedHttpMessageHandler;

namespace GlobalPay.UnitTests;

public sealed class ZaloPayLookupTests
{
    private static readonly PaymentBinding Shop = new(new PaymentAddress("tenant", true, new("shop")),
        "registration", PaymentProviders.ZaloPay, "42");
    private static readonly QueryPaymentRequest Saved = new()
    {
        MerchantOrderId = "business", ExpectedAmount = Money.Vnd(50000),
        Payment = new PaymentIdentifiers
        {
            Binding = Shop, ProviderKey = Shop.ProviderKey, MerchantOrderId = "business",
            PaymentAttemptId = "attempt", ProviderOrderId = "261212_attempt"
        }
    };

    private static IPaymentGateway Start(HttpClient http, MerchantState state = MerchantState.Draining) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddZaloPay(Shop, new ZaloPayOptions
            {
                ProviderKey = Shop.ProviderKey, AppId = 42, Key1 = "k1", Key2 = "k2",
                UtcNow = () => new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero)
            }, state).Build();

    private const string Paid = """{"return_code":1,"amount":50000,"zp_trans_id":123}""";
    private const string Absent = """{"return_code":2,"sub_return_code":-101}""";

    [Fact]
    public async Task PreviousDayOrderCanAppearAfterAnEmptyReadAndOldQueryKeepsItsReturnContract()
    {
        int reads = 0;
        var handler = new RecordedHttpMessageHandler((_, _, _) => JsonResponse(++reads <= 2 ? Absent : Paid));
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        var existing = await gateway.QueryPaymentAsync(Shop, Saved);
        Assert.Equal(PaymentStatus.Pending, existing.Status);
        Assert.Equal("-101", existing.RawSubStatusCode);
        Assert.Null(await gateway.FindPaymentAsync(Shop, Saved));
        var found = await Start(http).FindPaymentAsync(Shop, Saved);
        Assert.NotNull(found);
        Assert.Equal(PaymentStatus.Succeeded, found.Status);
        Assert.Equal(Saved.Payment! with { ProviderTransactionId = "123" }, found.Identifiers);
        var legacy = await gateway.FindPaymentAsync(Shop, new QueryPaymentRequest { MerchantOrderId = "261212_attempt" });
        Assert.Equal("261212_attempt", legacy!.Identifiers!.ProviderOrderId);
        Assert.Equal("261212_attempt", legacy.Identifiers.MerchantOrderId);
        Assert.Equal(4, handler.Requests.Count);
        Assert.All(handler.Requests, call =>
        {
            Assert.Equal("/v2/query", call.Uri.AbsolutePath);
            Assert.Contains("app_id=42", call.Body);
            Assert.Contains("app_trans_id=261212_attempt", call.Body);
        });
    }

    [Theory]
    [InlineData("business")]
    [InlineData("261231_")]
    [InlineData("260229_bad")]
    [InlineData("261230_a|b")]
    [InlineData("261230_a b")]
    [InlineData("261230_abcdefghijklmnopqrstuvwxyz12345678")]
    public async Task NeverGeneratesAnOrderFromTodayOrAnUntrustedIdentifier(string invalid)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => JsonResponse(Paid));
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            gateway.FindPaymentAsync(Shop, new QueryPaymentRequest { MerchantOrderId = invalid }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DoesNotGuessAnIdentifiedAttemptOrAcceptAnotherMerchantOrSettlement()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => JsonResponse(Paid));
        using var http = new HttpClient(handler);
        var gateway = Start(http);
        var ids = Saved.Payment!;
        foreach (var req in new[]
        {
            Saved with { Payment = ids with { ProviderOrderId = null } },
            Saved with { Payment = null, MerchantOrderId = "261212_attempt", ProviderTransactionId = "123" },
            Saved with { ExpectedAmount = Money.Usd(100) }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.FindPaymentAsync(Shop, req));
        var other = new PaymentBinding(Shop.Address, "registration", Shop.ChannelKey, "43");
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.FindPaymentAsync(other, Saved));
        await Assert.ThrowsAsync<GlobalPayException>(() => Start(http, MerchantState.Revoked).FindPaymentAsync(Shop, Saved));
        Assert.Empty(handler.Requests);
        await Assert.ThrowsAsync<PaymentProtocolException>(() =>
            gateway.FindPaymentAsync(Shop, Saved with { ExpectedAmount = Money.Vnd(1000) }));
        await Assert.ThrowsAsync<PaymentProtocolException>(() =>
            gateway.FindPaymentAsync(Shop, Saved with { Payment = ids with { ProviderTransactionId = "999" } }));
    }

    [Theory]
    [InlineData("""{"return_code":2,"sub_return_code":-101,"is_processing":true}""")]
    [InlineData("""{"return_code":2,"sub_return_code":-101,"zp_trans_id":123}""")]
    [InlineData("""{"return_code":2,"sub_return_code":-101,"amount":50000}""")]
    [InlineData("""{"return_code":3,"sub_return_code":-101}""")]
    [InlineData("""{"return_code":1,"sub_return_code":-101,"amount":50000,"zp_trans_id":123}""")]
    [InlineData("""{"sub_return_code":-101}""")]
    [InlineData("{}")]
    public async Task ContradictionsAndMalformedResponsesNeverBecomeAbsence(string json)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => JsonResponse(json));
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => Start(http).FindPaymentAsync(Shop, Saved));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(-92)]
    [InlineData(-401)]
    [InlineData(-402)]
    public async Task RejectedLookupIsAnErrorWithTheOriginalCode(int code)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            JsonResponse($$"""{"return_code":2,"sub_return_code":{{code}}}"""));
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => Start(http).FindPaymentAsync(Shop, Saved));
        Assert.Equal(code.ToString(), error.ProviderErrorCode);
    }

    [Theory]
    [InlineData(3, 0, PaymentStatus.Pending)]
    [InlineData(2, -54, PaymentStatus.Expired)]
    [InlineData(2, -332, PaymentStatus.Failed)]
    [InlineData(2, -63, PaymentStatus.Pending)]
    public async Task DoesNotTurnStatusesIntoAbsence(int code, int sub, PaymentStatus status)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            JsonResponse($$"""{"return_code":{{code}},"sub_return_code":{{sub}}}"""));
        using var http = new HttpClient(handler);
        var found = await Start(http).FindPaymentAsync(Shop, Saved);
        Assert.Equal(status, found!.Status);
        Assert.Equal(sub.ToString(), found.RawSubStatusCode);
        Assert.Equal(Shop, found.Identifiers!.Binding);
    }
}
