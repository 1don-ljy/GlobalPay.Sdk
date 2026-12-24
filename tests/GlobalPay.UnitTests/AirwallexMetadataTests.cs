using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class AirwallexMetadataTests
{
    private static IPaymentGateway Gateway(HttpClient client) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(new AirwallexOptions
            {
                ClientId = "client", ApiKey = "test", WebhookAccountId = "owner",
                WebhookSecret = "secret", WebhookTimestampTolerance = TimeSpan.FromMinutes(5)
            }).Build();

    private static string Intent(string? metadata) =>
        """{"id":"int_a","merchant_order_id":"LC_57001","amount":100,"captured_amount":100,"currency":"HKD","status":"SUCCEEDED" """
        + (metadata == null ? "" : ",\"metadata\":" + metadata) + "}";

    private static WebhookRawContext Notification(string intent, string key = "secret") =>
        AirwallexWebhookTests.Sign(
            """{"account_id":"owner","id":"e","name":"payment_intent.succeeded","data":{"object":""" + intent + "}}",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), key);

    private static readonly QueryPaymentRequest Query = new()
    {
        MerchantOrderId = "LC_57001", ProviderOrderId = "int_a", ExpectedAmount = Money.Hkd(100)
    };

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"order_type":"recharge","order_no":"57001","Key":"first","key":"second"}""")]
    public async Task ResultsExposeOnlyObservedMetadataEvenWhenItDiffersFromTheOrder(string? metadata)
    {
        var intent = Intent(metadata);
        var handler = new RecordedHttpMessageHandler((req, body, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
                return RecordedHttpMessageHandler.JsonResponse("""{"token":"bearer"}""");
            if (req.Method == HttpMethod.Post)
            {
                using var json = JsonDocument.Parse(body);
                Assert.Equal("low_consume", json.RootElement.GetProperty("metadata").GetProperty("order_type").GetString());
            }
            return RecordedHttpMessageHandler.JsonResponse(intent);
        });
        using var client = new HttpClient(handler);
        var gateway = Gateway(client);
        var choice = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.Airwallex,
            new CreatePaymentRequest
            {
                MerchantOrderId = Query.MerchantOrderId, Amount = Money.Hkd(100), PaymentAttemptId = "attempt",
                Metadata = new Dictionary<string, string> { ["order_type"] = "low_consume" }
            });
        var created = await gateway.CreatePaymentAsync(choice);
        var queried = await gateway.QueryPaymentAsync(choice.Binding, Query);
        var notice = Assert.IsType<PaymentNotification>(await gateway.VerifyNotificationAsync(choice.Binding, Notification(intent)));
        Assert.Equal(PaymentStatus.Succeeded, notice.Payment.PaymentStatus);
        foreach (var value in new[] { created.Metadata, queried.Metadata, notice.Payment.Metadata })
        {
            if (metadata is null or "null") Assert.Null(value);
            else if (metadata == "{}") Assert.Empty(value!);
            else
            {
                Assert.Equal("recharge", value!["order_type"]);
                Assert.Equal("57001", value["order_no"]);
                Assert.Equal("first", value["Key"]);
                Assert.Equal("second", value["key"]);
                Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)value).Clear());
            }
        }
        Assert.Equal("low_consume", choice.Request.Metadata!["order_type"]);
    }

    [Theory]
    [InlineData("""{"order_type":"conflict"},"metadata":null""")]
    [InlineData("""null,"METADATA":{}""")]
    [InlineData("""{"type":"one","type":"two"}""")]
    [InlineData("""{"amount":100}""")]
    [InlineData("""{"order_type":null}""")]
    [InlineData("[]")]
    public async Task MalformedMetadataCannotSilentlyDisableBusinessChecks(string metadata)
    {
        string intent = Intent(metadata);
        using var client = new HttpClient(new RecordedHttpMessageHandler((req, _, _) =>
            RecordedHttpMessageHandler.JsonResponse(req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal)
                ? """{"token":"bearer"}""" : intent)));
        var gateway = Gateway(client);
        var binding = (await gateway.GetRegistrationAsync(GatewayScenarios.Sandbox, PaymentProviders.Airwallex)).Binding;
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryPaymentAsync(binding, Query));
        await Assert.ThrowsAsync<WebhookSignatureException>(() => gateway.VerifyNotificationAsync(binding, Notification(intent, "wrong")));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.VerifyNotificationAsync(binding, Notification(intent)));
    }
}
