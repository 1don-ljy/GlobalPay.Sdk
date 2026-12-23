using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class GatewayRoutingSniffingAndEndToEndTests
{
    [Fact]
    public async Task EndToEnd_ExplicitKey_RouteResolution_And_TokenCaching_WorksAcrossAllThreeProviders()
    {
        int airwallexLoginCalls = 0;

        var handler = new RecordedHttpMessageHandler((req, body, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;

            // 1. Airwallex OAuth2 Login
            if (path.EndsWith("/api/v1/authentication/login", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref airwallexLoginCalls);
                return RecordedHttpMessageHandler.JsonResponse(
                    "{\"token\":\"awx_bearer_token_123\",\"expires_at\":\"2099-01-01T00:00:00Z\"}");
            }

            // 2. Airwallex Create PaymentIntent
            if (path.EndsWith("/api/v1/pa/payment_intents/create", StringComparison.Ordinal))
            {
                Assert.Equal("Bearer awx_bearer_token_123", req.Headers.Authorization?.ToString());
                return RecordedHttpMessageHandler.JsonResponse(
                    "{\"id\":\"int_awx_999\",\"merchant_order_id\":\"ORD_AWX_1\",\"amount\":49.90,\"currency\":\"USD\",\"status\":\"REQUIRES_CUSTOMER_ACTION\",\"client_secret\":\"sec_xyz\",\"next_action\":{\"type\":\"redirect\",\"url\":\"https://checkout.airwallex.com/pay/int_awx_999\"}}");
            }

            // 3. Airwallex Refund
            if (path.EndsWith("/api/v1/pa/refunds/create", StringComparison.Ordinal))
            {
                return RecordedHttpMessageHandler.JsonResponse(
                    "{\"id\":\"rfd_awx_1\",\"payment_intent_id\":\"int_awx_999\",\"amount\":10.00,\"currency\":\"USD\",\"status\":\"SUCCEEDED\"}");
            }

            // 4. MoMo Create Payment
            if (path.EndsWith("/v2/gateway/api/create", StringComparison.Ordinal))
            {
                return RecordedHttpMessageHandler.JsonResponse(
                    "{\"partnerCode\":\"MOMO_TEST\",\"orderId\":\"ORD_MOMO_1\",\"requestId\":\"REQ_MOMO_1\",\"amount\":150000,\"resultCode\":0,\"message\":\"Successful.\",\"payUrl\":\"https://test-payment.momo.vn/pay/1\",\"deeplink\":\"momo://app?action=pay\",\"qrCodeUrl\":\"00020101021226...\"}");
            }

            // 5. ZaloPay Create Order (FormUrlEncoded)
            if (path.EndsWith("/v2/create", StringComparison.Ordinal))
            {
                Assert.Contains("app_id=2553", body);
                Assert.Contains("mac=", body);
                return RecordedHttpMessageHandler.JsonResponse(
                    "{\"return_code\":1,\"return_message\":\"Giao dich thanh cong\",\"zp_trans_token\":\"zp_tok_888\",\"order_url\":\"https://qcgateway.zalopay.vn/openinapp\",\"qr_code\":\"000201010212...\"}");
            }

            throw new InvalidOperationException($"Unexpected test URI: {req.RequestUri}");
        });

        using var httpClient = new HttpClient(handler);
        var transport = new DefaultPaymentHttpTransport(httpClient);

        IPaymentGateway gateway = new PaymentGatewayBuilder()
            .UseHttpTransport(transport)
            .AddAirwallex(opt =>
            {
                opt.ClientId = "awx_client";
                opt.ApiKey = "awx_key";
                opt.EnableWebhooks = false;
            })
            .AddMomo(opt =>
            {
                opt.PartnerCode = "MOMO_TEST";
                opt.AccessKey = "momo_access";
                opt.SecretKey = "momo_secret";
                opt.DefaultRedirectUrl = "https://merchant.local/return";
                opt.DefaultIpnUrl = "https://merchant.local/ipn";
            })
            .AddZaloPay(opt =>
            {
                opt.AppId = 2553;
                opt.Key1 = "PcY4iZIKFCIdgZvA6ueMcMHHUbRLYjPL";
                opt.Key2 = "kLtgPl8HHhfvMuDHPwKfgfsY4Ydm9eIz";
            })
            .Build();

        // A. Rule-based routing test: USD Card -> Airwallex; VND Wallet ("momo") -> MoMo; VND Wallet ("zalopay") -> ZaloPay
        Assert.Equal(PaymentProviders.Airwallex, await gateway.SelectKeyAsync(new PaymentRouteCriteria
        {
            Currency = Currency.USD,
            PaymentMethod = PaymentMethodType.Card
        }));

        Assert.Equal(PaymentProviders.Momo, await gateway.SelectKeyAsync(new PaymentRouteCriteria
        {
            Currency = Currency.VND,
            CountryCode = "VN",
            PaymentMethod = PaymentMethodType.Wallet,
            WalletBrand = "momo"
        }));

        Assert.Equal(PaymentProviders.ZaloPay, await gateway.SelectKeyAsync(new PaymentRouteCriteria
        {
            Currency = Currency.VND,
            CountryCode = "VN",
            PaymentMethod = PaymentMethodType.Wallet,
            WalletBrand = "zalopay"
        }));

        // B. Explicit Airwallex CreatePayment + Refund (verifies OAuth2 token is fetched once and cached!)
        var awxResult = await gateway.CreatePaymentAsync(await gateway.BindingAsync(PaymentProviders.Airwallex), new CreatePaymentRequest
        {
            MerchantOrderId = "ORD_AWX_1",
            ProviderRequestId = "e0fc8fd3-764a-49ce-ac3f-3a6fced4a1c0",
            Amount = Money.Usd(49.90m),
            Description = "Global SaaS Pro Plan"
        });
        Assert.Equal(PaymentProviders.Airwallex, awxResult.ProviderKey);
        Assert.Equal("int_awx_999", awxResult.ProviderTransactionId);
        Assert.Equal(PaymentStatus.RequiresAction, awxResult.Status);
        Assert.Equal("https://checkout.airwallex.com/pay/int_awx_999", awxResult.NextAction.RedirectUrl);

        var awxRefund = await gateway.RefundAsync(awxResult.Identifiers!.Binding!, new RefundRequest
        {
            MerchantOrderId = "ORD_AWX_1",
            MerchantRefundId = "RFD_AWX_1",
            ProviderTransactionId = "int_awx_999",
            RefundAmount = Money.Usd(10.00m)
        });
        Assert.Equal(RefundStatus.Succeeded, awxRefund.Status);
        Assert.Equal(1, airwallexLoginCalls); // Token was reused across CreatePayment and Refund!

        // C. Explicit MoMo CreatePayment
        var momoResult = await gateway.CreatePaymentAsync(await gateway.BindingAsync(PaymentProviders.Momo), new CreatePaymentRequest
        {
            MerchantOrderId = "ORD_MOMO_1",
            IdempotencyKey = "REQ_MOMO_1",
            Amount = Money.Vnd(150_000),
            PreferredMethod = PaymentMethodType.QrCode
        });
        Assert.Equal(PaymentProviders.Momo, momoResult.ProviderKey);
        Assert.Equal(NextActionType.QrCode, momoResult.NextAction.ActionType);
        Assert.Equal("momo://app?action=pay", momoResult.NextAction.DeepLinkUrl);

        // D. Route-based ZaloPay CreatePayment
        var zaloResult = await gateway.SubmitRoutedAsync(
            new PaymentRouteCriteria { Currency = Currency.VND, WalletBrand = "zalopay" },
            new CreatePaymentRequest
            {
                MerchantOrderId = "ORD_ZP_1",
                ProviderOrderId = await gateway.GenerateZaloPayOrderIdAsync(
                    await gateway.BindingAsync(PaymentProviders.ZaloPay), "zp1"),
                Amount = Money.Vnd(85_000)
            });
        Assert.Equal(PaymentProviders.ZaloPay, zaloResult.ProviderKey);
        Assert.Equal("zp_tok_888", zaloResult.ProviderTransactionId);
    }

    [Fact]
    public async Task ExplicitEndpointsVerifyAllThreeChannels()
    {
        const string awxWebhookSecret = "whsec_awx_live_123";
        const string momoAccessKey = "klm05TvNBzhg7h7j";
        const string momoSecretKey = "at67qH6mk8w5Y1nAyMoYKMWACiEi2bsa";
        const string zaloKey1 = "PcY4iZIKFCIdgZvA6ueMcMHHUbRLYjPL";
        const string zaloKey2 = "kLtgPl8HHhfvMuDHPwKfgfsY4Ydm9eIz";

        var services = new ServiceCollection();
        services.AddGlobalPay()
            .AddAirwallex(o =>
            {
                o.ClientId = "id";
                o.ApiKey = "key";
                o.WebhookSecret = awxWebhookSecret;
                o.WebhookAccountId = "merchant";
                o.WebhookTimestampTolerance = TimeSpan.FromMinutes(3);
                o.UtcNow = () => DateTimeOffset.FromUnixTimeMilliseconds(1702290000000);
            })
            .AddMomo(o =>
            {
                o.PartnerCode = "MOMOBKUN20180529";
                o.AccessKey = momoAccessKey;
                o.SecretKey = momoSecretKey;
            })
            .AddZaloPay(o =>
            {
                o.AppId = 2553;
                o.Key1 = zaloKey1;
                o.Key2 = zaloKey2;
            });

        using var sp = services.BuildServiceProvider();
        var gateway = sp.GetRequiredService<IPaymentGateway>();

        // 1. Verify Airwallex Webhook
        const string awxBody = "{\"id\":\"evt_01\",\"account_id\":\"merchant\",\"name\":\"payment_intent.succeeded\",\"data\":{\"object\":{\"id\":\"int_101\",\"merchant_order_id\":\"ORD_AWX_101\",\"amount\":120.50,\"captured_amount\":120.50,\"currency\":\"USD\",\"status\":\"SUCCEEDED\"}}}";
        const string awxTimestamp = "1702290000000";
        string awxSig = AirwallexPaymentProvider.ComputeWebhookSignature(
            awxWebhookSecret,
            awxTimestamp,
            System.Text.Encoding.UTF8.GetBytes(awxBody));

        var awxEvt = await gateway.VerifyPaymentAsync(PaymentProviders.Airwallex, WebhookRawContext.FromUtf8(
            awxBody,
            new Dictionary<string, string>
            {
                ["x-timestamp"] = awxTimestamp,
                ["x-signature"] = awxSig
            }));

        Assert.Equal(PaymentProviders.Airwallex, awxEvt.ProviderKey);
        Assert.Equal("ORD_AWX_101", awxEvt.MerchantOrderId);
        Assert.Equal(PaymentStatus.Succeeded, awxEvt.PaymentStatus);
        Assert.Equal(Money.Usd(120.50m), awxEvt.Amount);
        Assert.Equal(200, awxEvt.RecommendedAckStatusCode);
        Assert.Equal("""{"received":true}""", awxEvt.RecommendedAckBody);

        // 2. Verify MoMo IPN Webhook
        string momoSig = MomoPaymentProvider.ComputeIpnSignature(
            accessKey: momoAccessKey,
            secretKey: momoSecretKey,
            amount: 200000,
            extraData: "",
            message: "Successful.",
            orderId: "ORD_MOMO_202",
            orderInfo: "VIP Order",
            orderType: "momo_wallet",
            partnerCode: "MOMOBKUN20180529",
            payType: "qr",
            requestId: "REQ_202",
            responseTime: 1702290000000,
            resultCode: 0,
            transId: 99887766);

        string momoBody =
            $"{{\"partnerCode\":\"MOMOBKUN20180529\",\"orderId\":\"ORD_MOMO_202\",\"requestId\":\"REQ_202\",\"amount\":200000,\"orderInfo\":\"VIP Order\",\"orderType\":\"momo_wallet\",\"transId\":99887766,\"resultCode\":0,\"message\":\"Successful.\",\"payType\":\"qr\",\"responseTime\":1702290000000,\"extraData\":\"\",\"signature\":\"{momoSig}\"}}";

        var momoEvt = await gateway.VerifyPaymentAsync(PaymentProviders.Momo, WebhookRawContext.FromUtf8(momoBody));
        Assert.Equal(PaymentProviders.Momo, momoEvt.ProviderKey);
        Assert.Equal("ORD_MOMO_202", momoEvt.MerchantOrderId);
        Assert.Equal("99887766", momoEvt.ProviderTransactionId);
        Assert.Equal(PaymentStatus.Succeeded, momoEvt.PaymentStatus);
        Assert.Equal(Money.Vnd(200_000), momoEvt.Amount);
        Assert.Equal(204, momoEvt.RecommendedAckStatusCode);
        Assert.Equal(string.Empty, momoEvt.RecommendedAckBody);

        // 3. Verify ZaloPay Callback Webhook
        const string zaloInnerData = "{\"app_id\":2553,\"app_trans_id\":\"261211_ORD_ZP_303\",\"app_time\":1702290000000,\"app_user\":\"buyer1\",\"amount\":95000,\"embed_data\":\"{}\",\"item\":\"[]\",\"zp_trans_id\":261211000999,\"server_time\":1702290001000,\"channel\":38}";
        string zaloMac = ZaloPayPaymentProvider.ComputeWebhookMac(zaloKey2, zaloInnerData);
        string escapedInner = zaloInnerData.Replace("\"", "\\\"");
        string zaloBody = $"{{\"data\":\"{escapedInner}\",\"mac\":\"{zaloMac}\",\"type\":1}}";

        var zaloEvt = await gateway.VerifyPaymentAsync(PaymentProviders.ZaloPay, WebhookRawContext.FromUtf8(zaloBody));
        Assert.Equal(PaymentProviders.ZaloPay, zaloEvt.ProviderKey);
        Assert.Equal("261211_ORD_ZP_303", zaloEvt.MerchantOrderId);
        Assert.Equal("261211000999", zaloEvt.ProviderTransactionId);
        Assert.Equal(PaymentStatus.Succeeded, zaloEvt.PaymentStatus);
        Assert.Equal(Money.Vnd(95_000), zaloEvt.Amount);
        Assert.Equal(200, zaloEvt.RecommendedAckStatusCode);
        Assert.Equal("""{"return_code":1,"return_message":"success"}""", zaloEvt.RecommendedAckBody);

        // 4. Tampered signature must throw WebhookSignatureException
        string tamperedBody = zaloBody.Replace("95000", "1000");
        await Assert.ThrowsAsync<WebhookSignatureException>(() =>
            gateway.VerifyPaymentAsync(PaymentProviders.ZaloPay, WebhookRawContext.FromUtf8(tamperedBody)));
    }

    [Fact]
    public async Task AvailablePaymentMethodsAndBoundBankQueriesUseOneGateway()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) =>
        {
            string pathAndQuery = req.RequestUri!.PathAndQuery;

            if (pathAndQuery.EndsWith("/api/v1/authentication/login", StringComparison.Ordinal))
            {
                return RecordedHttpMessageHandler.JsonResponse(
                    "{\"token\":\"awx_tok_methods\",\"expires_at\":\"2099-01-01T00:00:00Z\"}");
            }

            if (pathAndQuery.StartsWith("/api/v1/pa/config/payment_method_types", StringComparison.Ordinal))
            {
                Assert.Contains("transaction_currency=VND", pathAndQuery);
                Assert.Contains("country_code=VN", pathAndQuery);
                return RecordedHttpMessageHandler.JsonResponse(
                    "{\"has_more\":false,\"items\":[" +
                    "{\"name\":\"card\",\"display_name\":\"Card\",\"transaction_mode\":\"oneoff\",\"flows\":[\"redirect\"],\"transaction_currencies\":[\"USD\",\"VND\"],\"country_codes\":[\"US\",\"VN\"],\"active\":true,\"resources\":{\"has_schema\":false,\"logos\":{\"svg\":\"https://cdn.airwallex.com/card.svg\"}}}," +
                    "{\"name\":\"vn_bank_transfer\",\"display_name\":\"Vietnam Bank Transfer\",\"transaction_mode\":\"oneoff\",\"flows\":[\"redirect\",\"qrcode\"],\"transaction_currencies\":[\"VND\"],\"country_codes\":[\"VN\"],\"active\":true,\"resources\":{\"has_schema\":true,\"logos\":{\"png\":\"https://cdn.airwallex.com/vnbank.png\"}}}" +
                    "]}");
            }

            if (pathAndQuery.StartsWith("/api/v1/pa/config/banks", StringComparison.Ordinal))
            {
                Assert.Contains("payment_method_type=vn_bank_transfer", pathAndQuery);
                Assert.Contains("country_code=VN", pathAndQuery);
                return RecordedHttpMessageHandler.JsonResponse(
                    "{\"has_more\":false,\"items\":[" +
                    "{\"bank_name\":\"vietcombank\",\"display_name\":\"Vietcombank\",\"resources\":{\"logos\":{\"svg\":\"https://cdn.airwallex.com/vcb.svg\"}}}," +
                    "{\"bank_name\":\"techcombank\",\"display_name\":\"Techcombank\",\"resources\":{\"logos\":{\"png\":\"https://cdn.airwallex.com/tcb.png\"}}}" +
                    "]}");
            }

            throw new InvalidOperationException($"Unexpected URI: {req.RequestUri}");
        });

        using var httpClient = new HttpClient(handler);
        var transport = new DefaultPaymentHttpTransport(httpClient);

        IPaymentGateway gateway = new PaymentGatewayBuilder()
            .UseHttpTransport(transport)
            .AddAirwallex(o => { o.ClientId = "id"; o.ApiKey = "key"; })
            .AddMomo(o => { o.PartnerCode = "MOMO"; o.AccessKey = "ak"; o.SecretKey = "sk"; })
            .AddZaloPay(o => { o.AppId = 2553; o.Key1 = "k1"; o.Key2 = "k2"; })
            .Build();

        // 1. Unified capability query on Airwallex (dynamic HTTP call to /api/v1/pa/config/payment_method_types)
        var binding = await gateway.BindingAsync(PaymentProviders.Airwallex);
        var awxMethods = await gateway.GetAvailablePaymentMethodsAsync(
            binding,
            new AvailablePaymentMethodsQuery
            {
                TransactionCurrency = Currency.VND,
                CountryCode = "VN"
            });

        Assert.Equal(2, awxMethods.Count);
        Assert.Equal("card", awxMethods[0].MethodCode);
        Assert.Equal(PaymentMethodType.Card, awxMethods[0].Category);
        Assert.Equal("vn_bank_transfer", awxMethods[1].MethodCode);
        Assert.True(awxMethods[1].HasBankList);

        // 2. Aggregated checkout methods across all registered providers (Airwallex + MoMo + ZaloPay) for VND/VN
        var allVnMethods = await gateway.GetAllAvailablePaymentMethodsAsync(GatewayScenarios.Sandbox, new AvailablePaymentMethodsQuery
        {
            TransactionCurrency = Currency.VND,
            CountryCode = "VN"
        });
        Assert.Equal(8, allVnMethods.Count); // 2 Airwallex + 3 MoMo + 3 ZaloPay

        var banks = await gateway.GetAirwallexBanksAsync(binding, "vn_bank_transfer", countryCode: "VN");

        Assert.Equal(2, banks.Count);
        Assert.Equal("vietcombank", banks[0].BankName);
        Assert.Equal("Vietcombank", banks[0].DisplayName);
        Assert.Equal("https://cdn.airwallex.com/vcb.svg", banks[0].LogoUrl);
    }
}
