using System.Text;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using GlobalPay.Security;
using Xunit;

namespace GlobalPay.UnitTests;

// Fixed UTF-8 digests verified outside the SDK with Node.js crypto.createHmac('sha256', key).update(raw).digest('hex').
// Input strings are retained alongside each expected digest so concatenation and crypto regressions are independent.
public sealed class OfficialSignatureAndMoneyTests
{
    [Fact]
    public void Money_ZeroDecimalAndTwoDecimalCurrencies_Prevents100xScalingBug()
    {
        var vnd = Money.Vnd(150_000);
        Assert.Equal("VND", vnd.Currency.Code);
        Assert.Equal(0, vnd.Currency.DecimalDigits);
        Assert.Equal(150_000L, vnd.ToMinorUnits());
        Assert.Equal("150000", vnd.ToMajorString());

        var usd = Money.Usd(19.99m);
        Assert.Equal("USD", usd.Currency.Code);
        Assert.Equal(2, usd.Currency.DecimalDigits);
        Assert.Equal(1999L, usd.ToMinorUnits());
        Assert.Equal("19.99", usd.ToMajorString());

        var usdFromMinor = Money.FromMinor(2550, Currency.USD);
        Assert.Equal(25.50m, usdFromMinor.Amount);
    }

    [Fact]
    public void Momo_OfficialDocumentationTestVector_MatchesExactHmacSha256()
    {
        // Official MoMo documentation test credentials & vector
        const string partnerCode = "MOMOBKUN20180529";
        const string accessKey = "klm05TvNBzhg7h7j";
        const string secretKey = "at67qH6mk8w5Y1nAyMoYKMWACiEi2bsa";

        string sig = MomoPaymentProvider.ComputeCreateSignature(
            accessKey: accessKey,
            secretKey: secretKey,
            amount: 50000,
            extraData: "",
            ipnUrl: "https://webhook.site/b3088a6a-2d17-4f8d-a383-71389a6c600b",
            orderId: "MM1540456472575",
            orderInfo: "SDK team.",
            partnerCode: partnerCode,
            redirectUrl: "https://webhook.site/b3088a6a-2d17-4f8d-a383-71389a6c600b",
            requestId: "MM1540456472575",
            requestType: "captureWallet");

        const string expectedRaw =
            "accessKey=klm05TvNBzhg7h7j&amount=50000&extraData=&ipnUrl=https://webhook.site/b3088a6a-2d17-4f8d-a383-71389a6c600b" +
            "&orderId=MM1540456472575&orderInfo=SDK team.&partnerCode=MOMOBKUN20180529" +
            "&redirectUrl=https://webhook.site/b3088a6a-2d17-4f8d-a383-71389a6c600b&requestId=MM1540456472575&requestType=captureWallet";

        Assert.Equal(CryptoHelper.ComputeHmacSha256Hex(secretKey, expectedRaw), sig);
        Assert.Equal("d659ba435188e074d1a37687a1673d62522e19827c6223c30fa0b7ed787b3f95", sig);
        Assert.Equal(64, sig.Length);
        Assert.Equal("398ecd21f290d12afbbbdee3bda60b6c166a3b04cd1dfd39adffb32538f739e5",
            MomoPaymentProvider.ComputeIpnSignature("a", "s", 50000, "", "ok", "o", "info", "wallet", "p", "qr", "id", 123, 0, 77));
    }

    [Fact]
    public void ZaloPay_OfficialDocumentationTestVector_MatchesCreateAndWebhookMac()
    {
        // Official ZaloPay sandbox credentials (AppId 2553)
        const int appId = 2553;
        const string key1 = "PcY4iZIKFCIdgZvA6ueMcMHHUbRLYjPL";
        const string key2 = "kLtgPl8HHhfvMuDHPwKfgfsY4Ydm9eIz";

        string createMac = ZaloPayPaymentProvider.ComputeCreateOrderMac(
            key1: key1,
            appId: appId,
            appTransId: "231211_ORD001",
            appUser: "user123",
            amount: 50000,
            appTime: 1702280000000,
            embedData: "{}",
            item: "[]");

        string expectedCreateMac = CryptoHelper.ComputeHmacSha256Hex(
            key1,
            "2553|231211_ORD001|user123|50000|1702280000000|{}|[]");

        Assert.Equal(expectedCreateMac, createMac);
        Assert.Equal("7353135da287a3e5a52c49a8af9aabba3b373a3eef21cf9c62f6c5660825b841", createMac);

        const string callbackDataJson = "{\"app_id\":2553,\"app_trans_id\":\"231211_ORD001\",\"amount\":50000,\"zp_trans_id\":231211000001}";
        string callbackMac = ZaloPayPaymentProvider.ComputeWebhookMac(key2, callbackDataJson);
        Assert.Equal(CryptoHelper.ComputeHmacSha256Hex(key2, callbackDataJson), callbackMac);
        Assert.Equal("8421f8b2050347951329741357de3e85c7119abc4a5f34fbce533b50f04ac47f", callbackMac);
    }

    [Fact]
    public void Airwallex_WebhookSignatureVector_VerifiesTimestampPlusRawBody()
    {
        const string secret = "whsec_test_airwallex_secret";
        const string timestamp = "1702280000000";
        const string rawJson = "{\"id\":\"evt_123\",\"name\":\"payment_intent.succeeded\"}";

        byte[] rawBytes = Encoding.UTF8.GetBytes(rawJson);
        string signature = AirwallexPaymentProvider.ComputeWebhookSignature(secret, timestamp, rawBytes);
        string expected = CryptoHelper.ComputeHmacSha256Hex(secret, timestamp + rawJson);

        Assert.Equal(expected, signature);
        Assert.Equal("425481f23db6f1503a3a7d74dc79bae9d6671c27d305f42a8ed03292699794a4", signature);
        Assert.True(CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expected.ToUpperInvariant(), signature));
        Assert.False(CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expected, signature + "00"));
    }
}
