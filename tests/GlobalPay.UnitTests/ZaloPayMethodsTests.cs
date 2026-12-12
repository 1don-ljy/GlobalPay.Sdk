using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.ZaloPay;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ZaloPayMethodsTests
{
    [Fact]
    public async Task GatewayPreservesMetadataAndReturnUrlAndSignsFinalProductSelection()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"return_code":1,"order_url":"https://pay","qr_code":"qr","zp_trans_token":"token"}"""));
        using var client = new HttpClient(handler);
        var transport = new DefaultPaymentHttpTransport(client);
        var options = new ZaloPayOptions { AppId = 42, Key1 = "k1", Key2 = "k2", MinimumPaymentVnd = 1000 };
        var initial = new ZaloPayPaymentProvider(transport, options);
        Assert.DoesNotContain(await initial.GetAvailablePaymentMethodsAsync(), x => x.Category == PaymentMethodType.Card);
        options.EnableInternationalCard = options.EnableDomesticCard = true;
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(transport).AddZaloPay(options).Build();
        var methods = await gateway.GetAllAvailablePaymentMethodsAsync(GatewayScenarios.Sandbox);
        Assert.Equal(5, methods.Count);
        Assert.Empty(await gateway.GetAllAvailablePaymentMethodsAsync(GatewayScenarios.Sandbox, new AvailablePaymentMethodsQuery { Amount = Money.Vnd(999) }));
        var binding = await gateway.BindingAsync(PaymentProviders.ZaloPay);
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = "o", ProviderOrderId = await gateway.GenerateZaloPayOrderIdAsync(binding, "attempt"), Amount = Money.Vnd(50000), ReturnUrl = "https://return?a=b&c=1",
            ProviderOptions = new ZaloPayPaymentOptions { EmbedDataJson = """{"custom":{"name":"abc"}}""" }
        };
        foreach (var m in methods)
        {
            var result = await gateway.SubmitRoutedAsync(
                new PaymentRouteCriteria { PaymentMethod = m.Category, PaymentMethodCode = m.MethodCode }, request);
            var fields = System.Web.HttpUtility.ParseQueryString(handler.Requests[^1].Body);
            string embed = fields["embed_data"]!;
            using var doc = JsonDocument.Parse(embed);
            Assert.Equal("abc", doc.RootElement.GetProperty("custom").GetProperty("name").GetString());
            Assert.Equal(request.ReturnUrl, doc.RootElement.GetProperty("redirecturl").GetString());
            Assert.Equal(m.MethodCode == "zalopayapp" ? "zalopayapp" : "", fields["bank_code"]);
            Assert.Equal(ZaloPayPaymentProvider.ComputeCreateOrderMac("k1", 42, fields["app_trans_id"]!, fields["app_user"]!,
                50000, long.Parse(fields["app_time"]!), embed, "[]"), fields["mac"]);
            if (m.MethodCode == "international_card") Assert.Contains("[\"international_card\"]", embed);
            if (m.MethodCode == "domestic_card") Assert.Contains("[\"domestic_card\",\"account\"]", embed);
            if (m.MethodCode == "vietqr") Assert.Equal(NextActionType.QrCode, result.NextAction.ActionType);
        }
        foreach (var extra in new[]
        {
            new ZaloPayPaymentOptions { BankCode = "CC" },
            new ZaloPayPaymentOptions { BankCode = "zalopayapp" },
            new ZaloPayPaymentOptions { EmbedDataJson = """{"preferred_payment_method":["vietqr"]}""" },
            new ZaloPayPaymentOptions { EmbedDataJson = """{"redirecturl":"https://other"}""" }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.CreatePaymentAsync(binding,
                request with { PreferredMethod = PaymentMethodType.Card, ProviderOptions = extra }));
        Assert.Equal(5, handler.Requests.Count);
    }
}
