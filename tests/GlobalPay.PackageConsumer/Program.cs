using System.Text;
using GlobalPay;
using GlobalPay.DependencyInjection;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;

public static class Program
{
    public static async Task<int> Main()
    {
        var services = new ServiceCollection();
        services.AddGlobalPay()
            .AddMomo(o => { o.PartnerCode = "p"; o.AccessKey = "a"; o.SecretKey = "s"; })
            .AddZaloPay(o => { o.AppId = 42; o.Key1 = "k1"; o.Key2 = "k2"; })
            .AddAirwallex(o => { o.ClientId = "c"; o.ApiKey = "k"; });
        using var sp = services.BuildServiceProvider();
        var gateway = sp.GetRequiredService<IPaymentGateway>();
        if (gateway.RegisteredKeys.Count != 3 || Money.Vnd(50000).ToMinorUnits() != 50000) return 1;
        const string raw = "{\"id\":\"evt_123\",\"name\":\"payment_intent.succeeded\"}";
        if (!GlobalPay.Security.CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(
            AirwallexPaymentProvider.ComputeWebhookSignature("whsec_test_airwallex_secret", "1702280000000", Encoding.UTF8.GetBytes(raw)),
            "425481f23db6f1503a3a7d74dc79bae9d6671c27d305f42a8ed03292699794a4")) return 2;
        var key = gateway.ResolveProviderKey(new PaymentRouteCriteria { WalletBrand = "momo" });
        if ((await gateway.GetAvailablePaymentMethodsAsync(key)).Count == 0) return 3;
        const string callback = """
            {"partnerCode":"p","orderId":"o","requestId":"id","amount":50000,"orderInfo":"info","orderType":"wallet",
            "transId":77,"resultCode":0,"message":"ok","payType":"qr","responseTime":123,"extraData":"",
            "signature":"398ecd21f290d12afbbbdee3bda60b6c166a3b04cd1dfd39adffb32538f739e5"}
            """;
        var evt = await gateway.VerifyAndParseWebhookAsync(key, WebhookRawContext.FromUtf8(callback));
        if (evt.ProviderTransactionId != "77" || evt.PaymentStatus != PaymentStatus.Succeeded) return 4;
#if MODERN_CONTRACT
        if (evt.Identifiers?.ProviderTransactionId != "77") return 5;
        _ = gateway.GetProvider<IRefundQueryProvider>(PaymentProviders.ZaloPay);
        if (Money.FromMajorExact(1.234m, new Currency("KWD")).ToMinorUnits() != 1234) return 6;
#endif
        Console.WriteLine($"PASS package consumer on CLR {Environment.Version}");
        return 0;
    }
}
