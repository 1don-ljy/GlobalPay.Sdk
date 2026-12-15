using GlobalPay.Http;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MomoQuickstartTests
{
    private static IPaymentGateway Gateway(HttpClient http, string partner) =>
        Examples.SingleMomo(key => key == "partner-code" ? partner : "sample",
            "https://example.invalid/ipn", "https://example.invalid/return", new DefaultPaymentHttpTransport(http));

    [Fact]
    public async Task LosingReservationDoesNotDispatchAndWinnerCanBeQueriedAfterRestart()
    {
        var handler = new RecordedHttpMessageHandler((message, _, _) =>
        {
            Assert.Equal("/v2/gateway/api/query", message.RequestUri!.AbsolutePath);
            return RecordedHttpMessageHandler.JsonResponse("""{"resultCode":0,"orderId":"PAY","amount":50000,"transId":77}""");
        });
        using var http = new HttpClient(handler);
        SavedPayment? winner = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Examples.CheckoutAsync(Gateway(http, "one"), "ORDER", "PAY", Money.Vnd(50000), null,
                (choice, row, _) =>
                {
                    Assert.NotNull(choice.Request.SelectionFingerprint);
                    winner = row;
                    return Task.FromResult(false);
                }, default));
        Assert.Empty(handler.Requests);
        Assert.NotNull(winner);

        var result = await Examples.CheckoutAsync(Gateway(http, "one"), "ORDER", "PAY", Money.Vnd(50000),
            winner, (_, _, _) => throw new InvalidOperationException("Unexpected reservation."), default);
        Assert.Equal(PaymentStatus.Succeeded, result.Status);
        Assert.Equal("77", result.Identifiers!.ProviderTransactionId);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RejectsForeignOrIncompleteOrdersBeforeHttp()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException("Unexpected HTTP."));
        using var http = new HttpClient(handler);
        var gateway = Gateway(http, "one");
        var saved = new SavedPayment("default", true, "momo", "momo", "momo", "one", null,
            "ORDER", "PAY", "captureWallet", "PAY", "PAY", null, 50000, "VND", 0);
        Task<PaymentResult> Recover(SavedPayment row) => Examples.CheckoutAsync(gateway, "ORDER", "PAY",
            Money.Vnd(50000), row, (_, _, _) => throw new Exception("Unexpected reservation."), default);

        var mismatch = await Assert.ThrowsAsync<GlobalPayException>(() => Recover(saved with { Merchant = "two" }));
        Assert.Equal("MERCHANT_BINDING_MISMATCH", mismatch.ProviderErrorCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Recover(saved with { Order = "OTHER" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Recover(saved with { Attempt = "OTHER" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Recover(saved with { Amount = 50001 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Recover(saved with { OrderId = null }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Recover(saved with { OrderId = "OTHER" }));
        Assert.Empty(handler.Requests);
    }
}
