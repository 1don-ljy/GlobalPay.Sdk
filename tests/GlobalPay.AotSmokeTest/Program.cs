using GlobalPay;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;

// Verify full Trimming & Native AOT compatibility across all three providers, router, and webhook sniffer
var gateway = new PaymentGatewayBuilder()
    .AddAirwallex(o =>
    {
        o.ClientId = "aot_client";
        o.ApiKey = "aot_key";
        o.WebhookSecret = "aot_secret";
    })
    .AddMomo(o =>
    {
        o.PartnerCode = "MOMO_AOT";
        o.AccessKey = "aot_access";
        o.SecretKey = "aot_secret";
    })
    .AddZaloPay(o =>
    {
        o.AppId = 2553;
        o.Key1 = "key1_aot";
        o.Key2 = "key2_aot";
    })
    .Build();

var matchedKey = gateway.ResolveProviderKey(new PaymentRouteCriteria
{
    Currency = Currency.VND,
    CountryCode = "VN",
    WalletBrand = "momo"
});

const string innerZalo = "{\"app_id\":2553,\"app_trans_id\":\"261211_AOT\",\"app_time\":1700000000000,\"app_user\":\"u\",\"amount\":50000,\"zp_trans_id\":12345,\"server_time\":1700000001000}";
string mac = ZaloPayPaymentProvider.ComputeWebhookMac("key2_aot", innerZalo);
string webhookJson = $"{{\"data\":\"{innerZalo.Replace("\"", "\\\"")}\",\"mac\":\"{mac}\",\"type\":1}}";

var evt = await gateway.DetectAndVerifyWebhookAsync(WebhookRawContext.FromUtf8(webhookJson));
var momoMethods = await gateway.GetAvailablePaymentMethodsAsync(PaymentProviders.Momo);
var awxSpecific = gateway.GetProvider<IAirwallexPaymentProvider>(PaymentProviders.Airwallex);

Console.WriteLine($"[AOT Smoke Test Passed] Registered={gateway.RegisteredKeys.Count}, Routed={matchedKey}, MomoMethods={momoMethods.Count}, AirwallexProvider={awxSpecific.ProviderKey}, SniffedWebhookProvider={evt.ProviderKey}, Amount={evt.Amount}");
