using GlobalPay.Http;
using GlobalPay.Providers.ZaloPay;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ZaloPayAmountTests
{
    [Fact]
    public async Task RejectsInvalidCreateAndRefundBeforeHttp()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var provider = new ZaloPayPaymentProvider(new DefaultPaymentHttpTransport(client),
            new ZaloPayOptions { AppId = 42, Key1 = "k1", Key2 = "k2" });
        Money[] invalid = { default, Money.Vnd(0), Money.Vnd(-1), Money.Usd(12),
            new Money((decimal)long.MaxValue + 1, Currency.VND) };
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
