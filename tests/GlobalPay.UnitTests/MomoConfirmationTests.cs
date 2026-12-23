using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using GlobalPay.Security;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MomoConfirmationTests
{
    private static readonly PaymentBinding Binding = new(new PaymentAddress("tenant", true, new("shop")),
        "reg", PaymentProviders.Momo, "p");
    private static readonly MomoConfirmationRequest Command = new()
    {
        RequestId = "confirm", Action = MomoConfirmationAction.Capture, Description = "hold",
        Authorization = new PaymentResult
        {
            ProviderKey = Binding.ProviderKey, MerchantOrderId = "channel", Status = PaymentStatus.Authorized,
            RawStatusCode = "9000", Amount = Money.Vnd(50000), ProviderTransactionId = "77",
            Identifiers = new PaymentIdentifiers
            {
                Binding = Binding, ProviderKey = Binding.ProviderKey, MerchantOrderId = "business",
                ProviderOrderId = "channel", ProviderRequestId = "created"
            }
        }
    };

    private const string Success = """
        {"partnerCode":"p","requestId":"confirm","orderId":"channel","requestType":"capture","resultCode":0,"amount":50000,"transId":77}
        """;

    private static IPaymentGateway Build(HttpClient http, MerchantState state = MerchantState.Draining) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddMomo(Binding, new MomoOptions
            {
                ProviderKey = Binding.ProviderKey, PartnerCode = "p", SecretKey = "s", AccessKey = "a"
            }, state).Build();

    [Theory]
    [InlineData(MomoConfirmationAction.Capture, "capture", PaymentStatus.Succeeded)]
    [InlineData(MomoConfirmationAction.Cancel, "cancel", PaymentStatus.Cancelled)]
    public async Task CompletesTheOriginalHoldWhileDraining(MomoConfirmationAction action, string type, PaymentStatus expected)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            RecordedHttpMessageHandler.JsonResponse(Success.Replace("capture", type)));
        using var http = new HttpClient(handler);
        var result = await Build(http).ConfirmMomoPaymentAsync(Binding, Command with { Action = action });
        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("/v2/gateway/api/confirm", sent.Uri.AbsolutePath);
        using var data = JsonDocument.Parse(sent.Body);
        var root = data.RootElement;
        Assert.Equal("confirm", root.GetProperty("requestId").GetString());
        Assert.Equal("channel", root.GetProperty("orderId").GetString());
        Assert.Equal(type, root.GetProperty("requestType").GetString());
        Assert.Equal(50000, root.GetProperty("amount").GetInt64());
        var expectedSignature = CryptoHelper.ComputeHmacSha256Hex("s",
            "accessKey=a&amount=50000&description=hold&orderId=channel&partnerCode=p&requestId=confirm&requestType=" + type);
        Assert.True(CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expectedSignature, root.GetProperty("signature").GetString()));
        Assert.Equal(expected, result.Status);
        Assert.Equal(Binding, result.Identifiers!.Binding);
        Assert.Equal("created", result.Identifiers.ProviderRequestId);
        Assert.Equal("business", result.Identifiers.MerchantOrderId);
        Assert.Equal(action == MomoConfirmationAction.Capture ? "77" : null, result.Identifiers.ProviderTransactionId);
    }

    [Theory]
    [InlineData("capture", "cancel")]
    [InlineData("50000", "49999")]
    [InlineData("77", "78")]
    [InlineData("channel", "other")]
    [InlineData("confirm", "other")]
    [InlineData("partnerCode", "absent")]
    [InlineData("resultCode", "absent")]
    public async Task RequiresConsistentAuthorizationEvidence(string before, string after)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            RecordedHttpMessageHandler.JsonResponse(Success.Replace(before, after)));
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => Build(http).ConfirmMomoPaymentAsync(Binding, Command));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UnknownConfirmationNeverMarksThePaymentFailedOrSettledOrRetries()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse("""{"resultCode":41}"""));
        using var http = new HttpClient(handler);
        var result = await Build(http).ConfirmMomoPaymentAsync(Binding, Command);
        Assert.Equal(PaymentStatus.Pending, result.Status);
        Assert.Equal("41", result.RawStatusCode);
        Assert.Null(result.Identifiers!.ProviderTransactionId);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("captureWallet", true)]
    [InlineData("payWithCC", true)]
    [InlineData("payWithATM", false)]
    [InlineData("payWithMethod", false)]
    public async Task OnlyProductsSupportingTwoStepsCanReserveAManualHold(string product, bool supportsManual)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddMomo(new MomoOptions
            {
                PartnerCode = "p", AccessKey = "a", SecretKey = "s", DefaultRequestType = product,
                DefaultIpnUrl = "https://merchant.example/ipn", DefaultRedirectUrl = "https://merchant.example/return"
            }).Build();
        var order = new CreatePaymentRequest
        {
            MerchantOrderId = "order", PaymentAttemptId = "attempt", Amount = Money.Vnd(50000)
        };
        var automatic = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.Momo, order);
        Assert.Equal(product, automatic.Request.PaymentMethodCode);
        var manual = order with { ProviderOptions = new MomoPaymentOptions { AutoCapture = false } };
        if (supportsManual)
        {
            var choice = await gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.Momo, manual);
            Assert.Equal(product, choice.Request.PaymentMethodCode);
            Assert.False(Assert.IsType<MomoPaymentOptions>(choice.Request.ProviderOptions).AutoCapture);
        }
        else
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                gateway.ResolveBindingAsync(GatewayScenarios.Sandbox, PaymentProviders.Momo, manual));
        }
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RejectsInvalidActionsWrongHoldsAndRevocationBeforeDispatch()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var gateway = Build(http);
        var auth = Command.Authorization;
        foreach (var invalid in new[]
        {
            Command with { Action = default }, Command with { RequestId = "created" },
            Command with { Authorization = auth with { Status = PaymentStatus.Succeeded } },
            Command with { Authorization = auth with { Amount = Money.Usd(10) } },
            Command with { Authorization = auth with { Identifiers = auth.Identifiers! with { Binding = null } } },
            Command with { Authorization = auth with { Identifiers = auth.Identifiers! with { ProviderOrderId = "other" } } }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.ConfirmMomoPaymentAsync(Binding, invalid));
        await Assert.ThrowsAsync<GlobalPayException>(() => Build(http, MerchantState.Revoked).ConfirmMomoPaymentAsync(Binding, Command));
        Assert.Empty(handler.Requests);
    }
}
