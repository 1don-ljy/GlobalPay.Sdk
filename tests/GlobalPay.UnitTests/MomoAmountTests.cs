using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MomoAmountTests
{
    [Fact]
    public async Task RejectsInvalidCreateAndRefundBeforeHttp()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var provider = new MomoPaymentProvider(new DefaultPaymentHttpTransport(client),
            new MomoOptions { PartnerCode = "p", AccessKey = "a", SecretKey = "s" });
        Money[] invalid = { default, Money.Vnd(0), Money.Vnd(-1), Money.Usd(12),
            new Money((decimal)long.MaxValue + 1, Currency.VND), Money.Vnd(999), Money.Vnd(50_000_001) };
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
