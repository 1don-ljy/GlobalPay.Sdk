using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexAmountTests
{
    [Fact]
    public async Task RejectsInvalidCreateAndRefundBeforeHttp()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var provider = new AirwallexPaymentProvider(new DefaultPaymentHttpTransport(client),
            new AirwallexOptions { ClientId = "c", ApiKey = "k" });
        Money[] invalid = { default, Money.Vnd(0), Money.Vnd(-1) };
        foreach (var value in invalid)
        {
            var create = new CreatePaymentRequest { MerchantOrderId = "o", Amount = value };
            var refund = new RefundRequest
            {
                MerchantOrderId = "o", MerchantRefundId = "r", ProviderTransactionId = "12", RefundAmount = value
            };
            Assert.True(await Record.ExceptionAsync(() => provider.CreatePaymentAsync(create))
                is ArgumentException or GlobalPayException or OverflowException);
            Assert.True(await Record.ExceptionAsync(() => provider.RefundAsync(refund))
                is ArgumentException or GlobalPayException or OverflowException);
        }
        Assert.Empty(handler.Requests);
    }
}
