using GlobalPay.Http;
using GlobalPay.Providers.ZaloPay;
using GlobalPay.Samples;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class HostLifecycleTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"globalpay-{Guid.NewGuid():N}.db");
    private readonly RecordedHttpMessageHandler _handler;
    private readonly HttpClient _client;
    private readonly IPaymentGateway _gateway;
    private bool _timeout;
    private int _refundCode = -101;
    private string? _refundSubmission;
    private string? _refundLookup;
    private bool _lookupTimeout;
    private string _query = """{"return_code":3,"sub_return_code":-63}""";
    private DateTimeOffset _now = new(2026, 12, 12, 16, 59, 0, TimeSpan.Zero);

    public HostLifecycleTests()
    {
        _handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(req.RequestUri!.AbsolutePath switch
        {
            "/v2/create" => """{"return_code":1,"order_url":"https://pay","zp_trans_token":"token"}""",
            "/v2/query" => _query,
            "/v2/refund" when _timeout => throw new TaskCanceledException(),
            "/v2/refund" => _refundSubmission ?? """{"return_code":1,"refund_id":100}""",
            "/v2/query_refund" when _lookupTimeout => throw new TaskCanceledException(),
            "/v2/query_refund" when _refundLookup != null => _refundLookup,
            "/v2/query_refund" when _refundCode == 1 => """{"return_code":1,"sub_return_code":1}""",
            "/v2/query_refund" => $$"""{"return_code":2,"sub_return_code":{{_refundCode}}}""",
            _ => throw new InvalidOperationException()
        }));
        _client = new HttpClient(_handler);
        _gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(_client))
            .AddZaloPay(o => { o.AppId = 42; o.Key1 = "k1"; o.Key2 = "k2"; o.UtcNow = () => _now; o.MinimumRefundVnd = 1000; }).Build();
    }

    private static readonly PaymentBinding Binding = new(new PaymentAddress(PaymentScope.DefaultTenant, true,
        PaymentProviders.ZaloPay), "zalopay", PaymentProviders.ZaloPay, "42");

    private ZaloPayHost Restart() => new(_gateway, Binding, _path);

    [Fact]
    public async Task RestartRestoresTheReservedChannelOrderAndProductWithoutResubmission()
    {
        var first = await Restart().CheckoutAsync("order", "attempt", Money.Vnd(50000));
        Assert.Equal("zalopayapp", Scalar("SELECT product FROM selected_terms"));
        Assert.Equal(44L, Scalar("SELECT length(fingerprint) FROM selected_terms"));
        _now = _now.AddDays(1);
        var restored = await Restart().CheckoutAsync("order", "attempt", Money.Vnd(50000));
        Assert.Equal(first.Identifiers, restored.Identifiers);
        Assert.Equal(Binding, restored.Identifiers!.Binding);
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/create");
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/query");
    }

    [Fact]
    public async Task MigrationRequiresAnExplicitIdentityAndReusesReservationsAndDeduplication()
    {
        var host = await Paid();
        await host.RefundAsync("attempt", "r", Money.Vnd(10000));
        using (var db = new SqliteConnection($"Data Source={_path};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                UPDATE attempts SET scope='True/zalopay';
                UPDATE refunds SET scope='True/zalopay';
                UPDATE observations SET scope='True/zalopay';
                UPDATE fulfillment_outbox SET scope='True/zalopay';
                DELETE FROM payment_bindings;
                """;
            command.ExecuteNonQuery();
        }
        Assert.Throws<InvalidOperationException>(() => Restart());
        var migrated = new ZaloPayHost(_gateway, Binding, _path, importVerifiedLegacyScope: true);
        Assert.Equal(RefundStatus.Pending, await migrated.RefundAsync("attempt", "r", Money.Vnd(10000)));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
        Assert.Equal(1L, Scalar("SELECT count(*) FROM observations WHERE event='777' AND scope LIKE 'v2/%'"));
        Assert.Equal("42", Scalar("SELECT merchant_id FROM payment_bindings"));
        var wrong = new PaymentBinding(Binding.Address, Binding.RegistrationId, Binding.ChannelKey, "99");
        Assert.Throws<InvalidOperationException>(() => new ZaloPayHost(_gateway, wrong, _path));
    }

    [Theory]
    [InlineData(-54, PaymentStatus.Expired)]
    [InlineData(-332, PaymentStatus.Failed)]
    public async Task LatePendingCannotReopenClosedAttemptsButConfirmedSuccessCanSettle(int code, PaymentStatus closed)
    {
        var host = Restart();
        await host.CheckoutAsync("order", "attempt", Money.Vnd(50000));
        _query = $$"""{"return_code":2,"sub_return_code":{{code}}}""";
        Assert.Equal(closed, (await host.QueryAsync("attempt")).Status);
        _query = """{"return_code":3,"sub_return_code":-63}""";
        var stale = await Restart().QueryAsync("attempt");
        Assert.Equal(closed, stale.Status);
        Assert.Equal(closed.ToString(), Scalar("SELECT state FROM attempts"));
        Assert.Null(stale.RawStatusCode);
        Assert.Equal(3L, Scalar("SELECT count(*) FROM observations"));
        _query = """{"return_code":1,"amount":50000,"zp_trans_id":777}""";
        Assert.Equal(PaymentStatus.Succeeded, (await host.QueryAsync("attempt")).Status);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM fulfillment_outbox"));
    }

    [Fact]
    public async Task TwoSuccessfulAttemptsAreRecordedButOnlyOneIsFulfilled()
    {
        var host = await Paid();
        await host.CheckoutAsync("order", "second", Money.Vnd(50000));
        _query = """{"return_code":1,"amount":50000,"zp_trans_id":778}""";
        await host.QueryAsync("second");
        await Restart().QueryAsync("second");
        Assert.Equal(2L, Scalar("SELECT count(*) FROM attempts WHERE state='Succeeded'"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM fulfillment_outbox"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM duplicate_payments"));
        Assert.Equal("attempt/second", Scalar("SELECT first_attempt || '/' || extra_attempt FROM duplicate_payments"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ASettlementHasOneOwnerAcrossOrdersAndRestarts(bool firstCallback, bool secondCallback)
    {
        var host = Restart();
        var first = await host.CheckoutAsync("first", "a", Money.Vnd(50000));
        var second = await host.CheckoutAsync("second", "b", Money.Vnd(50000));
        _query = """{"return_code":1,"amount":50000,"zp_trans_id":777}""";
        if (firstCallback) await host.HandleAsync(Signed(first.Identifiers!.ProviderOrderId!, 50000));
        else await host.QueryAsync("a");
        for (int i = 0; i < 2; i++)
        {
            var restarted = Restart();
            if (secondCallback)
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    restarted.HandleAsync(Signed(second.Identifiers!.ProviderOrderId!, 50000)));
            else await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.QueryAsync("b"));
        }
        Assert.Equal("a", Scalar("SELECT attempt FROM attempts WHERE settlement='777'"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM fulfillment_outbox"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM attempts WHERE state='Succeeded'"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM settlement_conflicts WHERE original_attempt='a' AND conflicting_attempt='b'"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM observations WHERE event='777' AND reference LIKE '%_b'"));
    }

    [Fact]
    public async Task IndependentMerchantsMayHaveTheSameSettlementNumber()
    {
        await Paid();
        var key = new PaymentProviderKey("second-shop");
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(_client))
            .AddZaloPay(o =>
            {
                o.ProviderKey = key; o.AppId = 43; o.Key1 = "one"; o.Key2 = "two"; o.UtcNow = () => _now;
            }).Build();
        var binding = (await gateway.GetRegistrationAsync(GatewayScenarios.Sandbox, key)).Binding;
        var host = new ZaloPayHost(gateway, binding, _path);
        await host.CheckoutAsync("order", "attempt", Money.Vnd(50000));
        _query = """{"return_code":1,"amount":50000,"zp_trans_id":777}""";
        Assert.Equal(PaymentStatus.Succeeded, (await host.QueryAsync("attempt")).Status);
        Assert.Equal(2L, Scalar("SELECT count(DISTINCT scope) FROM attempts WHERE settlement='777' AND state='Succeeded'"));
        Assert.Equal(2L, Scalar("SELECT count(DISTINCT scope) FROM fulfillment_outbox"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM settlement_conflicts"));
    }

    [Fact]
    public async Task ConcurrentCallbacksCannotClaimTheSameSettlementForTwoOrders()
    {
        var tasks = new List<Func<Task<WebhookEvent>>>();
        foreach (var attempt in new[] { "a", "b" })
        {
            var host = Restart();
            var created = await host.CheckoutAsync("order-" + attempt, attempt, Money.Vnd(50000));
            var evt = Signed(created.Identifiers!.ProviderOrderId!, 50000);
            tasks.Add(() => host.HandleAsync(evt));
        }
        var results = await Task.WhenAll(tasks.Select(handle => Task.Run(() => Record.ExceptionAsync(handle))));
        Assert.Single(results, e => e == null);
        Assert.Single(results, e => e is InvalidOperationException);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM attempts WHERE settlement='777'"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM fulfillment_outbox"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM settlement_conflicts"));
    }

    [Fact]
    public async Task UpgradeRefusesConflictingLegacySettlementsWithoutDeletingHistory()
    {
        var host = Restart();
        await host.CheckoutAsync("order-a", "a", Money.Vnd(50000));
        await host.CheckoutAsync("order-b", "b", Money.Vnd(50000));
        Scalar("DROP INDEX attempts_settlement_owner; UPDATE attempts SET settlement='777'; SELECT 1");
        Assert.Throws<InvalidOperationException>(() => Restart());
        Assert.Equal(2L, Scalar("SELECT count(*) FROM attempts WHERE settlement='777'"));
    }

    private sealed class DelayedRequest(HttpMessageHandler inner, string path) : DelegatingHandler(inner)
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == path)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            }
            return await base.SendAsync(request, token);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateCreateReturnsCommittedStateAndNeverOffersAnotherPayment(bool callback)
    {
        var delay = new DelayedRequest(_handler, "/v2/create");
        using var client = new HttpClient(delay);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddZaloPay(o => { o.AppId = 42; o.Key1 = "k1"; o.Key2 = "k2"; o.UtcNow = () => _now; }).Build();
        var first = new ZaloPayHost(gateway, Binding, _path);
        var pending = first.CheckoutAsync("order", "attempt", Money.Vnd(50000));
        await delay.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Restart();
        if (callback)
        {
            var evt = Signed((string)Scalar("SELECT channel_order FROM attempts"), 50000);
            await second.HandleAsync(evt);
            await second.HandleAsync(evt);
        }
        else
        {
            _query = """{"return_code":2,"sub_return_code":-54}""";
            await second.QueryAsync("attempt");
        }
        delay.Release.SetResult();
        var result = await pending;
        Assert.Equal(callback ? PaymentStatus.Succeeded : PaymentStatus.Expired, result.Status);
        Assert.Equal(result.Status.ToString(), Scalar("SELECT state FROM attempts"));
        Assert.Equal(PaymentNextAction.None, result.NextAction);
        Assert.Null(result.RawStatusCode);
        Assert.Equal(callback ? "777" : null, result.Identifiers!.ProviderTransactionId);
        Assert.Equal(callback ? "777" : "", result.ProviderTransactionId);
        Assert.Equal(callback ? 1L : 0L, Scalar("SELECT count(*) FROM fulfillment_outbox"));
        Assert.Equal(callback ? 1L : 0L, Scalar("SELECT count(*) FROM observations WHERE event='777'"));
    }

    private static WebhookRawContext Signed(string id, long amount)
    {
        var data = $$"""{"app_id":42,"app_trans_id":"{{id}}","amount":{{amount}},"zp_trans_id":777}""";
        string mac = ZaloPayPaymentProvider.ComputeWebhookMac("k2", data);
        string json = System.Text.Json.JsonSerializer.Serialize(data, TestStringContext.Default.String);
        return WebhookRawContext.FromUtf8($$"""{"type":1,"data":{{json}},"mac":"{{mac}}"}""");
    }

    private async Task<ZaloPayHost> Paid()
    {
        var host = Restart();
        var created = await host.CheckoutAsync("order", "attempt", Money.Vnd(50000));
        var id = created.Identifiers!.ProviderOrderId!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.HandleAsync(Signed(id, 1)));
        await host.HandleAsync(Signed(id, 50000));
        await Restart().HandleAsync(Signed(id, 50000));
        var stale = await host.CheckoutAsync("order", "attempt", Money.Vnd(50000));
        Assert.Equal(PaymentStatus.Succeeded, stale.Status);
        Assert.Equal("777", stale.Identifiers!.ProviderTransactionId);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM fulfillment_outbox"));
        Assert.Equal("Succeeded", Scalar("SELECT state FROM attempts"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM observations WHERE event='777'"));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/create");
        return host;
    }

    [Theory]
    [InlineData("""{"return_code":1,"refund_id":99,"amount":0}""")]
    [InlineData("""{"return_code":2,"sub_return_code":-13,"refund_id":99,"m_refund_id":"other"}""")]
    public async Task SubmissionConflictPutsOriginalReservationInReviewAcrossRestarts(string response)
    {
        var host = await Paid();
        _refundSubmission = response;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.RefundAsync("attempt", "r", Money.Vnd(10000)));
        var protocol = Assert.IsType<PaymentProtocolException>(error.InnerException);
        Assert.IsAssignableFrom<IRefundConflictEvidence>(protocol.InnerException);
        Assert.Equal("r/Review", Scalar("SELECT refund || '/' || state FROM refunds"));
        Assert.Equal("99", Scalar("SELECT observed_refund FROM refund_reviews"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM refunds WHERE provider_refund IS NOT NULL"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restart().RefundAsync("attempt", "r", Money.Vnd(10000)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restart().RefundAsync("attempt", "new", Money.Vnd(1000)));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
    }

    [Fact]
    public async Task DurableReservationSurvivesTimeoutAndRestartUntilConfirmedFailure()
    {
        var host = await Paid();
        _timeout = true;
        await Assert.ThrowsAsync<PaymentApiException>(() => host.RefundAsync("attempt", "r", Money.Vnd(40000)));
        var saved = (string)Scalar("SELECT request FROM refunds");
        _now = _now.AddMinutes(2);
        var restarted = Restart();
        Assert.Equal(RefundStatus.Pending, await restarted.RefundAsync("attempt", "r", Money.Vnd(40000)));
        Assert.Equal(RefundStatus.Pending, await restarted.ReconcileAsync("r"));
        Assert.Contains("m_refund_id=" + saved, _handler.Requests[^1].Body);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RefundAsync("attempt", "r2", Money.Vnd(20000)));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
        _timeout = false;
        _refundCode = -14;
        Assert.Equal(RefundStatus.Failed, await restarted.ReconcileAsync("r"));
        Assert.Equal(RefundStatus.Pending, await restarted.RefundAsync("attempt", "r2", Money.Vnd(50000)));
        _refundCode = 1;
        Assert.Equal(RefundStatus.Succeeded, await restarted.ReconcileAsync("r2"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RefundAsync("attempt", "r3", Money.Vnd(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => restarted.RefundAsync("attempt", "r4", Money.Usd(1)));
    }

    [Theory]
    [InlineData(-14, 1, "Failed", "Succeeded")]
    [InlineData(1, -14, "Succeeded", "Failed")]
    public async Task OppositeRefundFinalsFreezeTheAttemptEvenAfterRestart(int first, int second,
        string prior, string observed)
    {
        var host = await Paid();
        await host.RefundAsync("attempt", "r", Money.Vnd(10000));
        _refundCode = first;
        Assert.Equal(prior, (await host.ReconcileAsync("r")).ToString());
        _refundCode = -101;
        Assert.Equal(prior, (await host.ReconcileAsync("r")).ToString());
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM refund_reviews"));
        _refundCode = second;
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ReconcileAsync("r"));
        var restarted = Restart();
        _refundCode = first;
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ReconcileAsync("r"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RefundAsync("attempt", "r", Money.Vnd(10000)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RefundAsync("attempt", "other", Money.Vnd(1000)));
        Assert.Equal("Review", Scalar("SELECT state FROM refunds WHERE refund='r'"));
        Assert.Equal(prior, Scalar("SELECT prior_state FROM refund_reviews"));
        Assert.Equal(observed, Scalar("SELECT observed_state FROM refund_reviews"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM refund_reviews"));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
    }

    [Theory]
    [InlineData(101, 50000, 1, 1, "Succeeded")]
    [InlineData(101, 50000, 2, -14, "Failed")]
    [InlineData(101, 50000, 3, -1, "Pending")]
    [InlineData(100, 49999, 1, 1, "Succeeded")]
    [InlineData(100, 0, 1, 1, "Succeeded")]
    [InlineData(100, -1, 1, 1, "Succeeded")]
    public async Task ConflictingRefundEvidenceSurvivesRestartAndBlocksConcurrentReplacements(
        int id, long amount, int code, int sub, string observed)
    {
        var host = await Paid();
        await host.RefundAsync("attempt", "r", Money.Vnd(50000));
        _refundLookup = """{"return_code":2,"sub_return_code":-14,"refund_id":100}""";
        Assert.Equal(RefundStatus.Failed, await host.ReconcileAsync("r"));
        _refundLookup = $$"""{"return_code":{{code}},"sub_return_code":{{sub}},"refund_id":{{id}},"amount":{{amount}}}""";
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ReconcileAsync("r"));

        _refundLookup = """{"return_code":1,"refund_id":102,"amount":1000}""";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restart().ReconcileAsync("r"));
        var others = new[] { Restart(), Restart() };
        await Task.WhenAll(others.Select((other, index) => Task.Run(() =>
            Assert.ThrowsAsync<InvalidOperationException>(() =>
                other.RefundAsync("attempt", "retry" + index, Money.Vnd(50000))))));
        Assert.Equal("Review/100", Scalar("SELECT state || '/' || provider_refund FROM refunds"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM refund_reviews"));
        Assert.Equal("Failed", Scalar("SELECT prior_state FROM refund_reviews"));
        Assert.Equal(observed, Scalar("SELECT observed_state FROM refund_reviews"));
        Assert.Equal(id.ToString(), Scalar("SELECT observed_refund FROM refund_reviews"));
        Assert.Equal(amount, Scalar("SELECT observed_amount FROM refund_reviews"));
        Assert.Equal($"{code}/{sub}", Scalar("SELECT code || '/' || subcode FROM refund_reviews"));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentReplacementWaitsForARecheckOfReleasedFunds(bool conflicting)
    {
        var host = await Paid();
        await host.RefundAsync("attempt", "r", Money.Vnd(50000));
        _refundCode = -14;
        Assert.Equal(RefundStatus.Failed, await host.ReconcileAsync("r"));

        var delay = new DelayedRequest(_handler, "/v2/query_refund");
        using var client = new HttpClient(delay);
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddZaloPay(o => { o.AppId = 42; o.Key1 = "k1"; o.Key2 = "k2"; o.UtcNow = () => _now; }).Build();
        var check = new ZaloPayHost(gateway, Binding, _path).ReconcileAsync("r");
        await delay.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // A faster recheck must not remove the marker for the delayed one.
        Assert.Equal(RefundStatus.Failed, await Restart().ReconcileAsync("r"));
        var concurrent = await Record.ExceptionAsync(() => Restart().RefundAsync("attempt", "other", Money.Vnd(50000)));
        if (conflicting) _refundLookup = """{"return_code":1,"refund_id":101,"amount":50000}""";
        delay.Release.SetResult();
        if (conflicting)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => check);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.RefundAsync("attempt", "next", Money.Vnd(50000)));
        }
        else Assert.Equal(RefundStatus.Failed, await check);
        Assert.IsType<InvalidOperationException>(concurrent);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM refund_checks"));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
        if (!conflicting)
            Assert.Equal(RefundStatus.Pending, await Restart().RefundAsync("attempt", "other", Money.Vnd(50000)));
    }

    [Fact]
    public async Task InterruptedCheckRequiresReviewBeforeReleasedFundsAreReused()
    {
        var host = await Paid();
        await host.RefundAsync("attempt", "r", Money.Vnd(50000));
        _refundCode = -14;
        Assert.Equal(RefundStatus.Failed, await host.ReconcileAsync("r"));
        // Simulate a crash between sending the query and persisting its result.
        Scalar("INSERT INTO refund_checks(scope,refund,check_id) SELECT scope,refund,'interrupted' FROM refunds; SELECT 1");
        var restarted = Restart();
        Assert.Equal(RefundStatus.Failed, await restarted.ReconcileAsync("r"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RefundAsync("attempt", "next", Money.Vnd(50000)));
        Assert.Equal("interrupted", Scalar("SELECT check_id FROM refund_checks"));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
    }

    [Fact]
    public async Task WrongMerchantRefundReferenceFreezesTheReservedAttempt()
    {
        var host = await Paid();
        await host.RefundAsync("attempt", "r", Money.Vnd(10000));
        _refundLookup = """{"return_code":1,"m_refund_id":"other","refund_id":100}""";
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ReconcileAsync("r"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restart().RefundAsync("attempt", "next", Money.Vnd(1000)));
        Assert.Equal("Pending", Scalar("SELECT prior_state FROM refund_reviews WHERE refund='r'"));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
    }

    [Fact]
    public async Task QueryTimeoutLeavesTheReservationAvailableForReconciliation()
    {
        var host = await Paid();
        await host.RefundAsync("attempt", "r", Money.Vnd(50000));
        _lookupTimeout = true;
        var error = await Assert.ThrowsAsync<PaymentApiException>(() => host.ReconcileAsync("r"));
        Assert.Equal("TIMEOUT", error.ProviderErrorCode);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM refund_checks"));
        Assert.Equal("Pending", Scalar("SELECT state FROM refunds"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM refund_reviews"));
        _lookupTimeout = false;
        _refundCode = 1;
        Assert.Equal(RefundStatus.Succeeded, await Restart().ReconcileAsync("r"));
    }

    [Fact]
    public async Task LocalLimitRejectionRollsBackReservationBeforeAnyHttp()
    {
        var host = await Paid();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.RefundAsync("attempt", "small", Money.Vnd(999)));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM refunds"));
        Assert.DoesNotContain(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
        Assert.Equal(RefundStatus.Pending, await host.RefundAsync("attempt", "full", Money.Vnd(50000)));
    }

    [Fact]
    public async Task IndependentConnectionsCannotOverbookRefunds()
    {
        var first = await Paid();
        var second = Restart();
        var tasks = new[] { first, second }.Select((host, index) => Task.Run(() =>
            Record.ExceptionAsync(() => host.RefundAsync("attempt", "r" + index, Money.Vnd(30000))))).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.Single(results, item => item == null);
        Assert.Single(results, item => item is InvalidOperationException);
        Assert.Equal(30000L, Scalar("SELECT sum(amount) FROM refunds"));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/refund");
    }

    private object Scalar(string sql)
    {
        using var db = new SqliteConnection($"Data Source={_path};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }

    public void Dispose()
    {
        _client.Dispose();
        File.Delete(_path);
    }
}
