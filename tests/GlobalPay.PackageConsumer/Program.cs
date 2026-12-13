using System.Net.Http;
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
        var scope = new PaymentScope(PaymentScope.DefaultTenant, true);
        await gateway.ValidateConfigurationAsync();
        if ((await gateway.ListRegistrationsAsync(scope)).Count != 3 || Money.Vnd(50000).ToMinorUnits() != 50000) return 1;
        const string raw = "{\"id\":\"evt_123\",\"name\":\"payment_intent.succeeded\"}";
        if (!GlobalPay.Security.CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(
            AirwallexPaymentProvider.ComputeWebhookSignature("whsec_test_airwallex_secret", "1702280000000", Encoding.UTF8.GetBytes(raw)),
            "425481f23db6f1503a3a7d74dc79bae9d6671c27d305f42a8ed03292699794a4")) return 2;
        var selected = await gateway.ResolveBindingAsync(scope, new PaymentRouteCriteria { WalletBrand = "momo" },
            new CreatePaymentRequest { MerchantOrderId = "o", Amount = Money.Vnd(50000) });
        var key = selected.Binding;
        if ((await gateway.GetAvailablePaymentMethodsAsync(key)).Count == 0) return 3;
        const string callback = """
            {"partnerCode":"p","orderId":"o","requestId":"id","amount":50000,"orderInfo":"info","orderType":"wallet",
            "transId":77,"resultCode":0,"message":"ok","payType":"qr","responseTime":123,"extraData":"",
            "signature":"398ecd21f290d12afbbbdee3bda60b6c166a3b04cd1dfd39adffb32538f739e5"}
            """;
        var evt = ((PaymentNotification)await gateway.VerifyNotificationAsync(key, WebhookRawContext.FromUtf8(callback))).Payment;
        if (evt.ProviderTransactionId != "77" || evt.PaymentStatus != PaymentStatus.Succeeded) return 4;
        if (evt.Identifiers?.ProviderTransactionId != "77" || evt.Identifiers.Binding != key) return 5;
        if (Money.FromMajorExact(1.234m, new Currency("KWD")).ToMinorUnits() != 1234) return 6;
        var zalo = await gateway.GetRegistrationAsync(scope, PaymentProviders.ZaloPay);
        if (string.IsNullOrEmpty(await gateway.GenerateZaloPayRefundRequestIdAsync(zalo.Binding, "r1"))) return 7;

        var dynamicServices = new ServiceCollection();
        dynamicServices.AddScoped(_ => new MerchantStore());
        dynamicServices.AddGlobalPay().AddMomo().UseConfigurationStore<MerchantStore>();
        using var external = dynamicServices.BuildServiceProvider(validateScopes: true);
        var payments = external.GetRequiredService<IPaymentGateway>();
        var tenant = new PaymentScope("vn-store", true, new[] { PaymentProviders.Momo });
        var merchant = await payments.GetRegistrationAsync(tenant, PaymentProviders.Momo);
        if ((await payments.GetAvailablePaymentMethodsAsync(merchant.Binding)).Count == 0) return 8;
        var ipn = await payments.VerifyNotificationAsync(merchant.Binding, WebhookRawContext.FromUtf8(callback));
        if (ipn is not PaymentNotification ok || ok.Payment.Identifiers?.Binding != merchant.Binding) return 9;
        using var client = new HttpClient(new ManagementResponses());
        var admin = new PaymentGatewayBuilder().UseHttpTransport(new GlobalPay.Http.DefaultPaymentHttpTransport(client))
            .AddAirwallex(o =>
            {
                o.ClientId = "pay"; o.ApiKey = "key";
                o.WebhookManagement = new AirwallexWebhookCredentials("admin", "management-key");
            }).AddAirwallexWebhookManagement().Build();
        var aw = await admin.GetRegistrationAsync(scope, PaymentProviders.Airwallex);
        var hook = await admin.CreateAirwallexWebhookAsync(aw.Binding, new AirwallexCreateWebhookRequest
        {
            RequestId = "r", Url = "https://merchant.example/callback", Version = "2022-11-11",
            Events = new[] { "payment_intent.succeeded" }
        });
        if (hook.Id != "wh_test" || hook.GetSigningSecret() != "key-for-signatures") return 10;
        Console.WriteLine($"PASS package consumer on CLR {Environment.Version}");
        return 0;
    }

    private sealed class ManagementResponses : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/authentication/login" => """{"token":"admin"}""",
                "/api/v1/webhooks/create" when request.Headers.Authorization?.Parameter == "admin" => """
                    {"id":"wh_test","url":"https://merchant.example/callback","secret":"key-for-signatures",
                     "events":["payment_intent.succeeded"],"request_id":"r","version":"2022-11-11"}
                    """,
                _ => throw new InvalidOperationException("Unexpected Airwallex request")
            };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class MerchantStore : IPaymentConfigurationStore
    {
        private readonly PaymentBinding _merchant = new(new PaymentAddress("vn-store", true, PaymentProviders.Momo),
            "reg-42", PaymentProviders.Momo, "p");
        private readonly MomoOptions _options = new() { PartnerCode = "p", AccessKey = "a", SecretKey = "s" };

        public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken ct) =>
            Task.FromResult<PaymentRegistration?>(address == _merchant.Address
                ? new PaymentRegistration(_merchant, 1, MerchantState.Active, MomoPaymentProvider.Describe(_options))
                : null);

        public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision, CancellationToken ct) =>
            Task.FromResult<PaymentConfiguration?>(binding == _merchant && expectedRevision == 1
                ? new MomoConfiguration(_merchant, 1, _options) : null);
    }
}
