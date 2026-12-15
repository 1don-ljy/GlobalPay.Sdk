using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexResultTests
{
    [Theory]
    [InlineData("SUCCEEDED", PaymentStatus.Succeeded)]
    [InlineData("CANCELLED", PaymentStatus.Cancelled)]
    [InlineData("FAILED", PaymentStatus.Failed)]
    public async Task ClosedIntentsNeverOfferAnotherPayment(string raw, PaymentStatus status)
    {
        foreach (string action in new[] { "null", """{"url":"https://pay.test"}""", """{"qrcode":"scan"}""" })
        {
            var handler = new RecordedHttpMessageHandler((http, _, _) => RecordedHttpMessageHandler.JsonResponse(
                http.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
                    ? """{"token":"t"}"""
                    : $$"""{"id":"pi","merchant_order_id":"o","currency":"USD","amount":10,"status":"{{raw}}","client_secret":"secret","next_action":{{action}}}"""));
            using var client = new HttpClient(handler);
            var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
                .AddAirwallex(new AirwallexOptions { ClientId = "test", ApiKey = "test" }).Build();
            var choice = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.Airwallex,
                new CreatePaymentRequest { MerchantOrderId = "o", PaymentAttemptId = "a", Amount = Money.Usd(10) });
            var created = await gateway.CreatePaymentAsync(choice);
            var queried = await gateway.QueryPaymentAsync(choice.Binding, new QueryPaymentRequest
                { MerchantOrderId = "o", Payment = created.Identifiers, ExpectedAmount = Money.Usd(10) });
            Assert.All(new[] { created, queried }, result =>
            {
                Assert.Equal(status, result.Status);
                Assert.Equal(raw, result.RawStatusCode);
                Assert.Equal("pi", result.Identifiers!.ProviderOrderId);
                Assert.Equal(PaymentNextAction.None, result.NextAction);
            });
        }
    }
}
