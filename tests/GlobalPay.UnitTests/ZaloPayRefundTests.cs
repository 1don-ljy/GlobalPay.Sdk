using GlobalPay.Http;
using GlobalPay.Providers.ZaloPay;
using GlobalPay.Security;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ZaloPayRefundTests
{
    private DateTimeOffset _now = new(2026, 12, 12, 16, 59, 0, TimeSpan.Zero);

    private ZaloPayPaymentProvider Create(HttpClient client) => new(new DefaultPaymentHttpTransport(client),
        new ZaloPayOptions { AppId = 42, Key1 = "k1", Key2 = "k2", UtcNow = () => _now });

    private static readonly RefundRequest Refund = new()
    {
        MerchantOrderId = "o", MerchantRefundId = "r", ProviderTransactionId = "99", RefundAmount = Money.Vnd(50000)
    };

    [Theory]
    [InlineData(1, 1, RefundStatus.Succeeded)]
    [InlineData(2, -14, RefundStatus.Failed)]
    [InlineData(2, -32, RefundStatus.Failed)]
    [InlineData(3, -1, RefundStatus.Pending)]
    [InlineData(2, -16, RefundStatus.Pending)]
    [InlineData(2, -101, RefundStatus.Pending)]
    [InlineData(2, -500, RefundStatus.Pending)]
    public async Task OnlyQueryConfirmsAnAcceptedRefund(int code, int sub, RefundStatus expected)
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath == "/v2/refund" ? """{"return_code":1,"refund_id":88}""" :
                $$"""{"return_code":{{code}},"sub_return_code":{{sub}}}"""));
        using var client = new HttpClient(handler);
        var provider = Create(client);
        string id = provider.GenerateRefundRequestId("r");
        var submit = await provider.RefundAsync(Refund with { ProviderRefundRequestId = id });
        Assert.Equal("261212_42_r", submit.MerchantRefundId);
        Assert.Equal("r", submit.Identifiers!.MerchantRefundId);
        Assert.Equal(id, submit.Identifiers.ProviderRefundRequestId);
        Assert.Equal("88", submit.ProviderRefundId);
        Assert.Equal(RefundStatus.Pending, submit.Status);
        var gateway = new PaymentGateway(new[] { provider });
        var query = await gateway.QueryRefundAsync(await gateway.BindingAsync(provider.ProviderKey),
            new QueryRefundRequest { MerchantRefundId = "r", ProviderRefundRequestId = id, ProviderRefundId = "88" });
        Assert.Equal(expected, query.Status);
        Assert.Equal(sub.ToString(), query.RawSubStatusCode);
        Assert.Null(query.ConfirmedAmount);
        Assert.Equal("88", query.Identifiers.ProviderRefundId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("amount=50000", handler.Requests[0].Body);
        Assert.Contains("zp_trans_id=99", handler.Requests[0].Body);
        Assert.Equal("/v2/query_refund", handler.Requests[1].Uri.AbsolutePath);
        // Independently checked using Node.js HMAC-SHA256 and the fixed UTC+7 fixture.
        Assert.Contains("mac=1545ed0afcc9ad37059a7c97de0acbc92e87a732705eed864c8994daa7a04088", handler.Requests[1].Body);
        Assert.Contains("mac=" + CryptoHelper.ComputeHmacSha256Hex("k1", $"42|{id}|{_now.ToUnixTimeMilliseconds()}"), handler.Requests[1].Body);
    }

    [Theory]
    [InlineData(1, RefundStatus.Succeeded)]
    [InlineData(3, RefundStatus.Pending)]
    [InlineData(2, RefundStatus.Failed)]
    public async Task QueryRetainsTheOriginalPaymentWithoutInventingChannelEvidence(int code, RefundStatus status)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            $$"""{"return_code":{{code}},"sub_return_code":{{(code == 2 ? -14 : 1)}}}"""));
        using var client = new HttpClient(handler);
        var provider = Create(client);
        var gateway = new PaymentGateway(new[] { provider });
        var binding = await gateway.BindingAsync(provider.ProviderKey);
        var payment = new PaymentIdentifiers
        {
            Binding = binding, ProviderKey = binding.ProviderKey, MerchantOrderId = "order", PaymentAttemptId = "attempt",
            ProviderOrderId = "261212_order", ProviderTransactionId = "777", ProviderRequestId = "original",
            PaymentMethodCode = "zalopayapp"
        };
        var query = new QueryRefundRequest
        {
            Binding = binding, MerchantRefundId = "r", ProviderRefundRequestId = provider.GenerateRefundRequestId("r"),
            ProviderRefundId = "88", Payment = payment, ExpectedAmount = Money.Vnd(10000)
        };
        var result = await gateway.QueryRefundAsync(binding, query);
        Assert.Equal(status, result.Status);
        Assert.Equal(payment, result.Identifiers.Payment);
        Assert.Equal("88", result.Identifiers.ProviderRefundId);
        Assert.Null(result.ConfirmedAmount);
        var replay = await provider.QueryRefundAsync(query with { Payment = result.Identifiers.Payment });
        Assert.Equal(payment, replay.Identifiers.Payment);
        var unknown = await provider.QueryRefundAsync(query with { Payment = null, ProviderRefundId = null });
        Assert.Null(unknown.Identifiers.Payment);
        Assert.Null(unknown.Identifiers.ProviderRefundId);
        Assert.Null(unknown.ConfirmedAmount);
    }

    [Fact]
    public async Task DirectLookupRejectsPaymentFromAnotherMerchantBeforeHttp()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var provider = Create(client);
        var binding = await new PaymentGateway(new[] { provider }).BindingAsync(provider.ProviderKey);
        var other = new PaymentBinding(new PaymentAddress("other", true, binding.ProviderKey),
            binding.RegistrationId, binding.ChannelKey, binding.MerchantId);
        foreach (var payment in new[]
        {
            new PaymentIdentifiers { ProviderKey = PaymentProviders.Momo },
            new PaymentIdentifiers { ProviderKey = provider.ProviderKey, Binding = other },
            new PaymentIdentifiers { ProviderKey = provider.ProviderKey, AccountId = "other" }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => provider.QueryRefundAsync(new QueryRefundRequest
            {
                Binding = binding, Payment = payment, MerchantRefundId = "r",
                ProviderRefundRequestId = provider.GenerateRefundRequestId("r")
            }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task InvalidReservationAmountStopsEvenWhenTheChannelOmitsTheAmount()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            RecordedHttpMessageHandler.JsonResponse("""{"return_code":1}"""));
        using var client = new HttpClient(handler);
        var provider = Create(client);
        var gateway = new PaymentGateway(new[] { provider });
        var binding = await gateway.BindingAsync(provider.ProviderKey);
        var request = new QueryRefundRequest
        {
            MerchantRefundId = "r", ProviderRefundRequestId = provider.GenerateRefundRequestId("r"),
            ExpectedAmount = Money.Usd(10)
        };
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.QueryRefundAsync(binding, request));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.QueryRefundAsync(request));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            provider.QueryRefundAsync(request with { ExpectedAmount = Money.Vnd(0) }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GatewayChecksRefundReservationAndOnlyComparesReportedAmounts()
    {
        var json = """{"return_code":1}""";
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(json));
        using var client = new HttpClient(handler);
        var provider = Create(client);
        var gateway = new PaymentGateway(new[] { provider });
        var binding = await gateway.BindingAsync(provider.ProviderKey);
        var query = new QueryRefundRequest
        {
            MerchantRefundId = "r", ProviderRefundRequestId = provider.GenerateRefundRequestId("r"),
            ExpectedAmount = Money.Vnd(50000)
        };
        await Assert.ThrowsAsync<GlobalPayException>(() => gateway.QueryRefundAsync(binding, query with
        {
            Payment = new PaymentIdentifiers { ProviderKey = PaymentProviders.Momo }
        }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            gateway.QueryRefundAsync(binding, query with { ExpectedAmount = Money.Vnd(0) }));
        Assert.Empty(handler.Requests);
        Assert.Null((await gateway.QueryRefundAsync(binding, query)).ConfirmedAmount);
        json = """{"return_code":1,"amount":null}""";
        var unreported = await gateway.QueryRefundAsync(binding, query);
        Assert.Equal(RefundStatus.Succeeded, unreported.Status);
        Assert.Null(unreported.ConfirmedAmount);
        json = """{"return_code":1,"amount":50001}""";
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryRefundAsync(binding, query));
        json = """{"return_code":1,"amount":50000}""";
        Assert.Equal(query.ExpectedAmount, (await gateway.QueryRefundAsync(binding, query)).ConfirmedAmount);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(9999, true)]
    public async Task ReportedInvalidAmountCannotConfirmARefund(long amount, bool hasExpected)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            $$"""{"return_code":1,"sub_return_code":1,"amount":{{amount}}}"""));
        using var client = new HttpClient(handler);
        var provider = Create(client);
        var query = new QueryRefundRequest
        {
            MerchantRefundId = "r", ProviderRefundRequestId = provider.GenerateRefundRequestId("r"),
            ExpectedAmount = hasExpected ? Money.Vnd(10000) : null
        };
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.QueryRefundAsync(query));
        var gateway = new PaymentGateway(new[] { provider });
        var binding = await gateway.BindingAsync(provider.ProviderKey);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.QueryRefundAsync(binding, query));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("261212_42_saved")]
    public async Task PreparationCombinesGenerationAndValidationButCannotReplaceASavedId(string? legacyKey)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException("Unexpected I/O."));
        using var client = new HttpClient(handler);
        IPaymentGateway Restart() => new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddZaloPay(new ZaloPayOptions { AppId = 42, Key1 = "k1", Key2 = "k2", UtcNow = () => _now }).Build();
        var gateway = Restart();
        var binding = await gateway.BindingAsync(PaymentProviders.ZaloPay);
        var input = Refund with { IdempotencyKey = legacyKey };
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.ValidateZaloPayRefundAsync(binding, input));
        var generated = await gateway.GenerateZaloPayRefundRequestIdAsync(binding, input.MerchantRefundId);
        var saved = await gateway.PrepareZaloPayRefundAsync(binding, input);
        Assert.Equal(input with { Binding = binding, ProviderRefundRequestId = legacyKey ?? generated }, saved);
        Assert.Equal(saved, await gateway.PrepareRefundAsync(binding, input));
        await gateway.ValidateZaloPayRefundAsync(binding, saved);

        var restarted = Restart();
        Assert.Equal(saved, await restarted.PrepareZaloPayRefundAsync(binding, saved));
        Assert.Equal(saved, await restarted.PrepareRefundAsync(binding, saved));
        foreach (var invalid in new[]
        {
            saved with { IdempotencyKey = "261212_42_other" },
            saved with { ProviderRefundRequestId = "261212_43_r", IdempotencyKey = null },
            saved with { ProviderTransactionId = null }
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => restarted.PrepareZaloPayRefundAsync(binding, invalid));
            await Assert.ThrowsAsync<ArgumentException>(() => restarted.PrepareRefundAsync(binding, invalid));
            await Assert.ThrowsAsync<ArgumentException>(() => restarted.ValidateZaloPayRefundAsync(binding, invalid));
        }

        _now = _now.AddMinutes(2);
        await Assert.ThrowsAsync<ArgumentException>(() => Restart().PrepareZaloPayRefundAsync(binding, saved));
        await Assert.ThrowsAsync<ArgumentException>(() => Restart().PrepareRefundAsync(binding, saved));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedRefundIdIsRejectedWithOnlyTheObservedEvidence(bool throughGateway)
    {
        using var client = new HttpClient(new RecordedHttpMessageHandler((_, _, _) =>
            RecordedHttpMessageHandler.JsonResponse("""{"return_code":1,"refund_id":101,"return_message":"private"}""")));
        var provider = Create(client);
        var query = new QueryRefundRequest
        {
            MerchantRefundId = "r", ProviderRefundRequestId = provider.GenerateRefundRequestId("r"),
            ProviderRefundId = "100", ExpectedAmount = Money.Vnd(50000)
        };
        var gateway = new PaymentGateway(new[] { provider });
        var binding = await gateway.BindingAsync(provider.ProviderKey);
        var error = await Assert.ThrowsAsync<PaymentProtocolException>(() => throughGateway
            ? gateway.QueryRefundAsync(binding, query) : provider.QueryRefundAsync(query));
        Assert.Equal("INVALID_RESPONSE", error.ProviderErrorCode);
        Assert.Null(error.RawResponseBody);
        IRefundConflictEvidence conflict = Assert.IsType<ZaloPayRefundConflictException>(error.InnerException);
        Assert.Equal(RefundStatus.Succeeded, conflict.ObservedStatus);
        Assert.Equal("101", conflict.ObservedRefundId);
        Assert.Null(conflict.ObservedAmount);
        Assert.Equal("1", conflict.RawStatusCode);
        Assert.Null(conflict.RawSubStatusCode);
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationUsesOneClockSnapshotAtVietnamMidnight(bool legacy)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException("Unexpected I/O"));
        using var client = new HttpClient(handler);
        int reads = 0;
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddZaloPay(new ZaloPayOptions
            {
                AppId = 42, Key1 = "k1", Key2 = "k2", UtcNow = () => _now.AddMinutes(2 * reads++)
            }).Build();
        var binding = await gateway.BindingAsync(PaymentProviders.ZaloPay);
        reads = 0;
        var prepared = legacy ? await gateway.PrepareZaloPayRefundAsync(binding, Refund)
            : await gateway.PrepareRefundAsync(binding, Refund);
        Assert.Equal("261212_42_r", prepared.ProviderRefundRequestId);
        Assert.Equal(1, reads);
        await Assert.ThrowsAsync<ArgumentException>(() => gateway.RefundAsync(binding, prepared));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ConflictingSubmissionAmountPreservesAcceptanceWithoutClaimingSettlement()
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(
            """{"return_code":1,"sub_return_code":1,"amount":0,"refund_id":88,"return_message":"private"}"""));
        using var client = new HttpClient(handler);
        IPaymentGateway gateway = new PaymentGateway(new[] { Create(client) });
        var binding = await gateway.BindingAsync(PaymentProviders.ZaloPay);
        var prepared = await gateway.PrepareRefundAsync(binding, Refund);
        var error = await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.RefundAsync(binding, prepared));
        var evidence = Assert.IsAssignableFrom<IRefundConflictEvidence>(error.InnerException);
        Assert.Equal(RefundStatus.Pending, evidence.ObservedStatus);
        Assert.Equal("88", evidence.ObservedRefundId);
        Assert.Equal(Money.Vnd(0), evidence.ObservedAmount);
        Assert.Equal("1", evidence.RawStatusCode);
        Assert.Equal("1", evidence.RawSubStatusCode);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TimeoutThenRestartAfterVietnamMidnightUsesOnlyPersistedId()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => req.RequestUri!.AbsolutePath == "/v2/refund"
            ? throw new TaskCanceledException() : RecordedHttpMessageHandler.JsonResponse("""{"return_code":1}"""));
        using var client = new HttpClient(handler);
        var provider = Create(client);
        string saved = provider.GenerateRefundRequestId("r");
        var request = Refund with { ProviderRefundRequestId = saved, RefundAmount = Money.Vnd(10000) };
        var timeout = await Assert.ThrowsAsync<PaymentApiException>(() => provider.RefundAsync(request));
        Assert.Equal("TIMEOUT", timeout.ProviderErrorCode);
        _now = _now.AddMinutes(2);
        var restarted = Create(client);
        await Assert.ThrowsAsync<ArgumentException>(() => restarted.RefundAsync(request));
        var result = await restarted.QueryRefundAsync(new QueryRefundRequest { MerchantRefundId = "r", ProviderRefundRequestId = saved });
        Assert.Equal(RefundStatus.Succeeded, result.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("amount=10000", handler.Requests[0].Body);
        Assert.All(handler.Requests, r => Assert.Contains("m_refund_id=261212_42_r", r.Body));
    }

    [Theory]
    [InlineData("261212_43_r")]
    [InlineData("261332_42_r")]
    [InlineData("261213_42_r")]
    [InlineData("261212_42_")]
    [InlineData("garbage")]
    public async Task RejectsUnusableIdsBeforeHttp(string id)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var provider = Create(client);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RefundAsync(Refund with { ProviderRefundRequestId = id }));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.QueryRefundAsync(new QueryRefundRequest
        {
            MerchantRefundId = "r", ProviderRefundRequestId = id
        }));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"return_code\":1,\"m_refund_id\":\"other\"}")]
    public async Task NoSyntheticRefundForInvalidResponse(string json)
    {
        using var client = new HttpClient(new RecordedHttpMessageHandler((_, _, _) => RecordedHttpMessageHandler.JsonResponse(json)));
        var provider = Create(client);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.RefundAsync(Refund));
        await Assert.ThrowsAsync<PaymentProtocolException>(() => provider.QueryRefundAsync(new QueryRefundRequest
        {
            MerchantRefundId = "r", ProviderRefundRequestId = provider.GenerateRefundRequestId("r")
        }));
    }
}
