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
            .AddMomo(o => { o.PartnerCode = "p"; o.AccessKey = "a"; o.SecretKey = "s"; o.DefaultIpnUrl = Endpoint; })
            .AddZaloPay(o => { o.AppId = 42; o.Key1 = "k1"; o.Key2 = "k2"; })
            .AddAirwallex(o => { o.ClientId = "c"; o.ApiKey = "k"; });
        services.AddHttpClient(GlobalPayServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new RecordedResponses());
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

        foreach (var registration in await gateway.ListRegistrationsAsync(scope))
        {
            var owner = registration.Binding;
            bool air = owner.ChannelKey == PaymentProviders.Airwallex;
            var support = await gateway.GetCapabilitiesAsync(owner);
            if (support.Binding != owner || support.Revision != registration.Revision ||
                !support.Supports(PaymentCapability.FindPayment | PaymentCapability.PrepareRefund | PaymentCapability.QueryRefund) ||
                support.Supports(PaymentCapability.QueryBanks) != air ||
                support.Supports(PaymentCapability.ConfirmPayment) != (owner.ChannelKey == PaymentProviders.Momo) ||
                support.Supports(PaymentCapability.GenerateOrderId) != (owner.ChannelKey == PaymentProviders.ZaloPay)) return 13;
            var prepared = await gateway.PrepareRefundAsync(owner, new RefundRequest
            {
                MerchantOrderId = "o", MerchantRefundId = "r1", RefundAmount = Money.Vnd(10000),
                Payment = new PaymentIdentifiers
                {
                    Binding = owner, ProviderKey = owner.ProviderKey, MerchantOrderId = "o",
                    ProviderOrderId = air ? "intent" : "order", ProviderTransactionId = air ? null : "77"
                }
            });
            if (prepared.Binding != owner || string.IsNullOrWhiteSpace(prepared.ProviderRefundRequestId)) return 11;
            if (owner.ChannelKey == PaymentProviders.ZaloPay &&
                prepared != await gateway.PrepareZaloPayRefundAsync(owner, prepared)) return 12;
        }

        var dynamicServices = new ServiceCollection();
        dynamicServices.AddScoped(_ => new MerchantStore());
        dynamicServices.AddGlobalPay().AddMomo().UseConfigurationStore<MerchantStore>();
        dynamicServices.AddHttpClient(GlobalPayServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new RecordedResponses());
        using var external = dynamicServices.BuildServiceProvider(validateScopes: true);
        var payments = external.GetRequiredService<IPaymentGateway>();
        var tenant = new PaymentScope("vn-store", true, new[] { PaymentProviders.Momo });
        var merchant = await payments.GetRegistrationAsync(tenant, PaymentProviders.Momo);
        if ((await payments.GetAvailablePaymentMethodsAsync(merchant.Binding)).Count == 0) return 8;
        if (!(await payments.GetCapabilitiesAsync(merchant.Binding)).Supports(
            PaymentCapability.CreatePayment | PaymentCapability.ConfirmPayment)) return 14;
        var ipn = await payments.VerifyNotificationAsync(merchant.Binding, WebhookRawContext.FromUtf8(callback));
        if (ipn is not PaymentNotification ok || ok.Payment.Identifiers?.Binding != merchant.Binding) return 9;
        await VerifyCheckout(gateway, scope);
        await VerifyCheckout(payments, tenant);
        using var client = new HttpClient(new RecordedResponses());
        var admin = new PaymentGatewayBuilder().UseHttpTransport(new GlobalPay.Http.DefaultPaymentHttpTransport(client))
            .AddAirwallex(o =>
            {
                o.ClientId = "pay";
                o.WebhookManagement = new AirwallexWebhookCredentials("admin", "management-key");
            }).AddAirwallexWebhookManagement().Build();
        var aw = await admin.GetRegistrationAsync(scope, PaymentProviders.Airwallex);
        if ((await admin.GetCapabilitiesAsync(aw.Binding)).Available != PaymentCapability.ManageWebhooks) return 15;
        var hook = await admin.CreateAirwallexWebhookAsync(aw.Binding, new AirwallexCreateWebhookRequest
        {
            RequestId = "r", Url = "https://merchant.example/callback", Version = "2022-11-11",
            Events = new[] { "payment_intent.succeeded" }
        });
        if (hook.Id != "wh_test" || hook.GetSigningSecret() != "key-for-signatures") return 10;
        Console.WriteLine($"PASS package consumer on CLR {Environment.Version}");
        return 0;
    }

    private const string Endpoint = "https://merchant.example/ipn";

    private static async Task VerifyCheckout(IPaymentGateway gateway, PaymentScope scope)
    {
        var choice = await gateway.ResolveBindingAsync(scope, PaymentProviders.Momo, new CreatePaymentRequest
        {
            MerchantOrderId = "order", PaymentAttemptId = "attempt", Amount = Money.Vnd(50000),
            ReturnUrl = "https://merchant.example/return", ProviderOptions = new MomoPaymentOptions { AutoCapture = false }
        });
        if (string.IsNullOrEmpty(choice.Request.SelectionFingerprint) || choice.Request.ProviderOrderId != "attempt")
            throw new InvalidOperationException("Incomplete payment reservation");
        try
        {
            await gateway.CreatePaymentAsync(choice with { Request = choice.Request with { ProviderOptions = null } });
            throw new InvalidOperationException("Missing manual capture condition was accepted.");
        }
        catch (GlobalPayException ex) when (ex.ProviderErrorCode == "PAYMENT_ROUTE_CHANGED") { }
        var order = await gateway.CreatePaymentAsync(choice);
        if (order.Identifiers?.Binding != choice.Binding || order.Identifiers.ProviderOrderId != "attempt" ||
            order.Status != PaymentStatus.RequiresAction || order.ToString().Contains("private_token"))
            throw new InvalidOperationException("Invalid bound checkout");
    }

    private sealed class RecordedResponses : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/v2/gateway/api/create" &&
                !(await request.Content!.ReadAsStringAsync()).Contains("\"autoCapture\":false"))
                throw new InvalidOperationException("Unexpected MoMo capture mode");
            var json = request.RequestUri!.AbsolutePath switch
            {
                "/v2/gateway/api/create" => """
                    {"resultCode":0,"orderId":"attempt","requestId":"attempt","amount":50000,"payUrl":"https://pay/private_token"}
                    """,
                "/api/v1/authentication/login" => """{"token":"admin"}""",
                "/api/v1/webhooks/create" when request.Headers.Authorization?.Parameter == "admin" => """
                    {"id":"wh_test","url":"https://merchant.example/callback","secret":"key-for-signatures",
                     "events":["payment_intent.succeeded"],"request_id":"r","version":"2022-11-11"}
                    """,
                _ => throw new InvalidOperationException("Unexpected channel request")
            };
            return new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class MerchantStore : IPaymentConfigurationStore
    {
        private readonly PaymentBinding _merchant = new(new PaymentAddress("vn-store", true, PaymentProviders.Momo),
            "reg-42", PaymentProviders.Momo, "p");
        private readonly MomoOptions _options = new() { PartnerCode = "p", AccessKey = "a", SecretKey = "s", DefaultIpnUrl = Endpoint };

        public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken ct) =>
            Task.FromResult<PaymentRegistration?>(address == _merchant.Address
                ? new PaymentRegistration(_merchant, 1, MerchantState.Active, MomoPaymentProvider.Describe(_options))
                : null);

        public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision, CancellationToken ct) =>
            Task.FromResult<PaymentConfiguration?>(binding == _merchant && expectedRevision == 1
                ? new MomoConfiguration(_merchant, 1, _options) : null);
    }
}
