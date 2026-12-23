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
    private static readonly QueryPaymentRequest Query = new()
    {
        MerchantOrderId = "business", ExpectedAmount = Money.Vnd(50000),
        Payment = new PaymentIdentifiers
        {
            Binding = Binding, ProviderKey = Binding.ProviderKey, MerchantOrderId = "business",
            ProviderOrderId = "channel", ProviderRequestId = "created", PaymentAttemptId = "attempt"
        }
    };

    private static MomoConfirmationRequest Command(PaymentResult authorization) => new()
    {
        RequestId = "confirm", Action = MomoConfirmationAction.Capture, Description = "hold",
        Authorization = authorization
    };

    private const string Hold = """
        {"partnerCode":"p","orderId":"channel","resultCode":9000,"amount":50000,"transId":77}
        """;

    private static RecordedHttpMessageHandler Respond(string confirmation) => new((request, _, _) =>
        RecordedHttpMessageHandler.JsonResponse(request.RequestUri!.AbsolutePath == "/v2/gateway/api/query"
            ? Hold : confirmation));

    private const string Success = """
        {"partnerCode":"p","requestId":"confirm","orderId":"channel","requestType":"capture","resultCode":0,"amount":50000,"transId":77}
        """;

    private static IPaymentGateway Build(HttpClient http, MerchantState state = MerchantState.Draining) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddMomo(Binding, new MomoOptions
            {
                ProviderKey = Binding.ProviderKey, PartnerCode = "p", SecretKey = "s", AccessKey = "a",
                DefaultIpnUrl = "https://merchant.example/ipn", DefaultRedirectUrl = "https://merchant.example/return"
            }, state).Build();

    [Theory]
    [InlineData(MomoConfirmationAction.Capture, "capture", PaymentStatus.Succeeded)]
    [InlineData(MomoConfirmationAction.Cancel, "cancel", PaymentStatus.Cancelled)]
    public async Task CompletesTheOriginalHoldWhileDraining(MomoConfirmationAction action, string type, PaymentStatus expected)
    {
        var handler = Respond(Success.Replace("capture", type));
        using var http = new HttpClient(handler);
        var gateway = Build(http);
        var authorized = await gateway.QueryPaymentAsync(Binding, Query);
        Assert.Equal("77", authorized.Authorization?.ProviderAuthorizationId);
        Assert.Null(authorized.Identifiers!.ProviderTransactionId);
        var result = await gateway.ConfirmMomoPaymentAsync(Binding, Command(authorized) with { Action = action });
        Assert.Null(result.Authorization);
        Assert.Equal(2, handler.Requests.Count);
        var sent = handler.Requests[1];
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
        var handler = Respond(Success.Replace(before, after));
        using var http = new HttpClient(handler);
        var gateway = Build(http);
        var command = Command(await gateway.QueryPaymentAsync(Binding, Query));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.ConfirmMomoPaymentAsync(Binding, command));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task UnknownConfirmationNeverMarksThePaymentFailedOrSettledOrRetries()
    {
        var handler = Respond("""{"resultCode":41}""");
        using var http = new HttpClient(handler);
        var gateway = Build(http);
        var command = Command(await gateway.QueryPaymentAsync(Binding, Query));
        var result = await gateway.ConfirmMomoPaymentAsync(Binding, command);
        Assert.Equal(PaymentStatus.Pending, result.Status);
        Assert.Equal("41", result.RawStatusCode);
        Assert.Null(result.Identifiers!.ProviderTransactionId);
        Assert.Null(result.Authorization);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AnUncertainDecisionBlocksReplaysAndOppositeActionsEvenAfterAnotherQuery()
    {
        var handler = Respond("""{"resultCode":41}""");
        using var http = new HttpClient(handler);
        var gateway = Build(http);
        var original = Command(await gateway.QueryPaymentAsync(Binding, Query));
        var second = Command(await gateway.QueryPaymentAsync(Binding, Query));
        Assert.Equal(PaymentStatus.Pending, (await gateway.ConfirmMomoPaymentAsync(Binding, original)).Status);
        foreach (var replay in new[]
        {
            original, original with { Action = MomoConfirmationAction.Cancel, RequestId = "other" },
            second, second with { Action = MomoConfirmationAction.Cancel, RequestId = "new-id" }
        })
        {
            var error = await Assert.ThrowsAsync<GlobalPayException>(() =>
                gateway.ConfirmMomoPaymentAsync(Binding, replay));
            Assert.Equal("MOMO_CONFIRMATION_RESERVED", error.ProviderErrorCode);
        }
        Assert.Single(handler.Requests, x => x.Uri.AbsolutePath.EndsWith("/confirm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConcurrentCopiesOfOneHoldHaveExactlyOneSenderAcrossGatewayInstances()
    {
        int sends = 0;
        var gateways = Enumerable.Range(0, 16).Select(_ => new HttpClient(
            new RecordedHttpMessageHandler((request, _, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
                    return RecordedHttpMessageHandler.JsonResponse(Hold);
                Interlocked.Increment(ref sends);
                return RecordedHttpMessageHandler.JsonResponse("""{"resultCode":41}""");
            }))).ToArray();
        try
        {
            var original = await Build(gateways[0]).QueryPaymentAsync(Binding, Query);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = gateways.Select(async (client, i) =>
            {
                var command = Command(original with { }) with
                {
                    RequestId = $"decision-{i}",
                    Action = i % 2 == 0 ? MomoConfirmationAction.Cancel : MomoConfirmationAction.Capture
                };
                var gateway = Build(client);
                await start.Task;
                try { return (await gateway.ConfirmMomoPaymentAsync(Binding, command)).Status.ToString(); }
                catch (GlobalPayException e) { return e.ProviderErrorCode; }
            }).ToArray();
            start.SetResult();
            var results = await Task.WhenAll(calls);
            Assert.Single(results, x => x == "Pending");
            Assert.Equal(15, results.Count(x => x == "MOMO_CONFIRMATION_RESERVED"));
            Assert.Equal(1, sends);
        }
        finally { foreach (var client in gateways) client.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveConfirmationRequiresACommittedDecisionBeforeSending(bool storageFailure)
    {
        var live = new PaymentBinding(new PaymentAddress("tenant", false, Binding.ProviderKey),
            "reg", PaymentProviders.Momo, "p");
        var handler = Respond(Success);
        using var http = new HttpClient(handler);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddMomo(live, new MomoOptions
            {
                UseSandbox = false, ProviderKey = live.ProviderKey, PartnerCode = "p", SecretKey = "s", AccessKey = "a",
                ConfirmationStore = storageFailure ? new UnavailableStore() : null
            }).Build();
        var hold = await gateway.QueryPaymentAsync(live, Query with { Payment = Query.Payment! with { Binding = live } });
        var command = Command(hold);
        if (storageFailure)
            await Assert.ThrowsAsync<IOException>(() => gateway.ConfirmMomoPaymentAsync(live, command));
        else
            Assert.Equal("MOMO_CONFIRMATION_STORE_REQUIRED", (await Assert.ThrowsAsync<GlobalPayException>(() =>
                gateway.ConfirmMomoPaymentAsync(live, command))).ProviderErrorCode);
        Assert.Equal("/v2/gateway/api/query", Assert.Single(handler.Requests).Uri.AbsolutePath);
    }

    private sealed class UnavailableStore : IMomoConfirmationStore
    {
        public Task<bool> TryReserveAsync(MomoConfirmationDecision decision, CancellationToken cancellationToken) =>
            throw new IOException();
        public Task CompleteAsync(MomoConfirmationDecision decision, PaymentStatus status, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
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

    [Theory]
    [InlineData("12345", MomoConfirmationAction.Capture)]
    [InlineData("12345", MomoConfirmationAction.Cancel)]
    [InlineData("ref-text", MomoConfirmationAction.Capture)]
    [InlineData("ref-text", MomoConfirmationAction.Cancel)]
    public async Task CreationRequestIdNeverAuthorizesConfirmation(string id, MomoConfirmationAction action)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            RecordedHttpMessageHandler.JsonResponse("""{"resultCode":9000}"""));
        using var http = new HttpClient(handler);
        var gateway = Build(http, MerchantState.Active);
        var selection = await gateway.ResolveBindingAsync(new PaymentScope("tenant", true), Binding.ProviderKey,
            new CreatePaymentRequest
            {
                MerchantOrderId = "business", PaymentAttemptId = "channel", ProviderRequestId = id,
                Amount = Money.Vnd(50000), ProviderOptions = new MomoPaymentOptions { AutoCapture = false }
            });
        var created = await gateway.CreatePaymentAsync(selection);
        Assert.Equal(PaymentStatus.Authorized, created.Status);
        Assert.Equal(id, created.Identifiers!.ProviderRequestId);
        Assert.Null(created.Identifiers.ProviderTransactionId);
        Assert.Null(created.Authorization);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ConfirmMomoPaymentAsync(Binding,
            Command(created) with { Action = action }));
        Assert.Equal("/v2/gateway/api/create", Assert.Single(handler.Requests).Uri.AbsolutePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MatchingRequestAndAuthorizationNumbersAreAllowedAfterQuery(bool topLevelOrder)
    {
        var handler = Respond(Success);
        using var http = new HttpClient(handler);
        var gateway = Build(http);
        var authorized = await gateway.QueryPaymentAsync(Binding, Query with
        {
            ProviderOrderId = topLevelOrder ? "channel" : null,
            Payment = Query.Payment! with { ProviderOrderId = topLevelOrder ? null : "channel", ProviderRequestId = "77" }
        });
        Assert.Equal("77", authorized.Authorization?.ProviderAuthorizationId);
        var captured = await gateway.ConfirmMomoPaymentAsync(Binding, Command(authorized));
        Assert.Equal(PaymentStatus.Succeeded, captured.Status);
        Assert.Equal("77", captured.Identifiers!.ProviderTransactionId);
    }

    [Fact]
    public async Task QueryWithoutOriginalBindingOrAmountCannotAuthorizeConfirmation()
    {
        var handler = Respond(Success);
        using var http = new HttpClient(handler);
        var gateway = Build(http);
        foreach (var query in new[]
        {
            Query with { ExpectedAmount = null },
            Query with { Payment = Query.Payment! with { Binding = null } },
            Query with { Payment = Query.Payment! with { ProviderTransactionId = "77" } }
        })
        {
            var result = await gateway.QueryPaymentAsync(Binding, query);
            Assert.Null(result.Authorization);
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.ConfirmMomoPaymentAsync(Binding, Command(result)));
        }
        await Assert.ThrowsAsync<PaymentProtocolException>(() =>
            gateway.QueryPaymentAsync(Binding, Query with { ExpectedAmount = Money.Vnd(49999) }));
        Assert.All(handler.Requests, r => Assert.Equal("/v2/gateway/api/query", r.Uri.AbsolutePath));
    }

    private sealed record FakeAuthorization(string ProviderAuthorizationId) : IPaymentAuthorization;

    [Fact]
    public async Task RejectsInvalidActionsWrongHoldsAndRevocationBeforeDispatch()
    {
        var handler = Respond(Success);
        using var http = new HttpClient(handler);
        var gateway = Build(http);
        var auth = await gateway.QueryPaymentAsync(Binding, Query);
        var command = Command(auth);
        foreach (var invalid in new[]
        {
            command with { Action = default }, command with { RequestId = "created" },
            Command(auth with { Status = PaymentStatus.Succeeded }),
            Command(auth with { Amount = Money.Usd(10) }),
            Command(auth with { Amount = Money.Vnd(49999) }),
            Command(auth with { Authorization = null }),
            Command(auth with { Authorization = new FakeAuthorization("77") }),
            Command(auth with { ProviderTransactionId = "78" }),
            Command(auth with { Identifiers = auth.Identifiers! with { Binding = null } }),
            Command(auth with { Identifiers = auth.Identifiers! with { PaymentAttemptId = "other" } }),
            Command(auth with { MerchantOrderId = "other", Identifiers = auth.Identifiers! with { ProviderOrderId = "other" } })
        })
            await Assert.ThrowsAsync<ArgumentException>(() => gateway.ConfirmMomoPaymentAsync(Binding, invalid));
        var other = new PaymentBinding(new PaymentAddress("other", true, Binding.ProviderKey),
            Binding.RegistrationId, Binding.ChannelKey, Binding.MerchantId);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ConfirmMomoPaymentAsync(other,
            Command(auth with { Identifiers = auth.Identifiers! with { Binding = other } })));
        await Assert.ThrowsAsync<GlobalPayException>(() => Build(http, MerchantState.Revoked).ConfirmMomoPaymentAsync(Binding, command));
        Assert.Equal("/v2/gateway/api/query", Assert.Single(handler.Requests).Uri.AbsolutePath);
    }
}
