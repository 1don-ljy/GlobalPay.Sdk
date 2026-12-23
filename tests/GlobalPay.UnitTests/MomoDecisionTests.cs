using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using GlobalPay.Samples;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MomoDecisionTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"momo-{Guid.NewGuid():N}.db");
    private static readonly PaymentBinding Binding = new(new PaymentAddress("tenant", false, new("shop")),
        "reg", PaymentProviders.Momo, "partner");
    private static readonly QueryPaymentRequest Query = new()
    {
        MerchantOrderId = "business", ExpectedAmount = Money.Vnd(50000),
        Payment = new PaymentIdentifiers
        {
            Binding = Binding, ProviderKey = Binding.ProviderKey, MerchantOrderId = "business",
            ProviderOrderId = "order", PaymentAttemptId = "attempt", ProviderRequestId = "create",
            PaymentMethodCode = "captureWallet"
        }
    };

    private const string Hold = """{"orderId":"order","amount":50000,"transId":77,"resultCode":9000}""";
    private const string Capture = """
        {"partnerCode":"partner","orderId":"order","requestId":"confirm","amount":50000,"transId":77,"requestType":"capture","resultCode":0}
        """;

    public MomoDecisionTests() => new SqliteMomoConfirmationStore(_db).Initialize();
    public void Dispose() => File.Delete(_db);

    private IPaymentGateway Build(HttpClient http, TimeSpan? timeout = null, IMomoConfirmationStore? store = null) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http,
            new PaymentHttpOptions { Timeout = timeout ?? TimeSpan.FromSeconds(5) }))
            .AddMomo(Binding, new MomoOptions
            {
                ProviderKey = Binding.ProviderKey, UseSandbox = false, PartnerCode = "partner", SecretKey = "s", AccessKey = "a",
                ConfirmationStore = store ?? new SqliteMomoConfirmationStore(_db)
            }, MerchantState.Draining).Build();

    private static async Task<PaymentResult> Decide(IPaymentGateway gateway, MomoConfirmationAction action,
        string id = "confirm", CancellationToken token = default)
    {
        var hold = await gateway.QueryPaymentAsync(Binding, Query);
        return await gateway.ConfirmMomoPaymentAsync(Binding, new MomoConfirmationRequest
        {
            Authorization = hold, RequestId = id, Action = action
        }, token);
    }

    [Theory]
    [InlineData(MomoConfirmationAction.Capture, PaymentStatus.Succeeded)]
    [InlineData(MomoConfirmationAction.Cancel, PaymentStatus.Cancelled)]
    public async Task TerminalDecisionSurvivesRestartAndPreventsReplay(MomoConfirmationAction action, PaymentStatus expected)
    {
        var handler = new RecordedHttpMessageHandler((r, _, _) => RecordedHttpMessageHandler.JsonResponse(
            r.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal) ? Hold :
            action == MomoConfirmationAction.Capture ? Capture : Capture.Replace("capture", "cancel")));
        using var client = new HttpClient(handler);
        Assert.Equal(expected, (await Decide(Build(client), action)).Status);
        var reopened = new SqliteMomoConfirmationStore(_db);
        Assert.Equal(expected, await reopened.ReconcileAsync(Build(client), Binding, "order"));
        var saved = reopened.Find(Binding, "order")!.Value;
        Assert.Equal(Query.Payment, saved.Decision.Payment);
        Assert.Equal("77", saved.Decision.ProviderAuthorizationId);
        Assert.Equal(action, saved.Decision.Action);
        Assert.Equal("confirm", saved.Decision.RequestId);
        Assert.Equal(2, handler.Requests.Count);
        foreach (var next in new[] { MomoConfirmationAction.Capture, MomoConfirmationAction.Cancel })
        {
            var error = await Assert.ThrowsAsync<GlobalPayException>(() => Decide(Build(client), next));
            Assert.Equal("MOMO_CONFIRMATION_RESERVED", error.ProviderErrorCode);
        }
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/confirm", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedConfirmationNeverReleasesTheHoldAndRecoveryOnlyQueries(bool callerCancelled)
    {
        var store = new SqliteMomoConfirmationStore(_db);
        var handler = new SlowChannel(store);
        using var client = new HttpClient(handler);
        using var cancel = new CancellationTokenSource();
        var gateway = Build(client, callerCancelled ? null : TimeSpan.FromMilliseconds(200));
        var task = Decide(gateway, MomoConfirmationAction.Capture, token: cancel.Token);
        await handler.Sending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (callerCancelled)
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
        else
            Assert.Equal("TIMEOUT", (await Assert.ThrowsAsync<PaymentApiException>(() => task)).ProviderErrorCode);

        var restarted = Build(client);
        Assert.Equal(PaymentStatus.Pending, await store.ReconcileAsync(restarted, Binding, "order"));
        Assert.Equal("MOMO_CONFIRMATION_RESERVED", (await Assert.ThrowsAsync<GlobalPayException>(() =>
            Decide(restarted, MomoConfirmationAction.Cancel, "opposite"))).ProviderErrorCode);
        handler.QueryResult = Hold.Replace("9000", "0");
        var status = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => store.ReconcileAsync(restarted, Binding, "order"))));
        Assert.All(status, s => Assert.Equal(PaymentStatus.Succeeded, s));
        Assert.Equal(1, handler.Sends);
        Assert.Equal("confirm", store.Find(Binding, "order")!.Value.Decision.RequestId);
    }

    private sealed class SlowChannel(SqliteMomoConfirmationStore store) : HttpMessageHandler
    {
        public readonly TaskCompletionSource Sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string QueryResult = Hold;
        public int Sends;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
                return RecordedHttpMessageHandler.JsonResponse(QueryResult);
            Interlocked.Increment(ref Sends);
            Assert.Equal(PaymentStatus.Pending, store.Find(Binding, "order")?.Status);
            Sending.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentGatewaysCompeteForOneDecisionAndReplaysNeverSend(bool cancelAfterCommit)
    {
        var store = new SqliteMomoConfirmationStore(_db);
        int sends = 0;
        async Task<string> Compete(int index, Task start)
        {
            using var cts = new CancellationTokenSource();
            using var client = new HttpClient(new RecordedHttpMessageHandler((request, _, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
                    return RecordedHttpMessageHandler.JsonResponse(Hold);
                Interlocked.Increment(ref sends);
                return RecordedHttpMessageHandler.JsonResponse("""{"resultCode":41}""");
            }));
            var gateway = Build(client, store: cancelAfterCommit ? new CancelAfterCommit(new SqliteMomoConfirmationStore(_db), cts) : null);
            var hold = await gateway.QueryPaymentAsync(Binding, Query);
            await start;
            try
            {
                var result = await gateway.ConfirmMomoPaymentAsync(Binding, new MomoConfirmationRequest
                {
                    Authorization = hold, RequestId = $"decision-{index}",
                    Action = index % 2 == 0 ? MomoConfirmationAction.Capture : MomoConfirmationAction.Cancel
                }, cts.Token);
                return result.Status.ToString();
            }
            catch (GlobalPayException ex) when (ex.ProviderErrorCode == "MOMO_CONFIRMATION_RESERVED") { return "blocked"; }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { return "cancelled"; }
        }

        for (int round = 0; round < 2; round++)
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = Enumerable.Range(0, 32).Select(i => Compete(i, start.Task)).ToArray();
            start.SetResult();
            var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(round == 0 ? 31 : 32, results.Count(x => x == "blocked"));
            if (round == 0)
            {
                int winner = Array.IndexOf(results, cancelAfterCommit ? "cancelled" : "Pending");
                Assert.True(winner >= 0);
                Assert.Equal($"decision-{winner}", store.Find(Binding, "order")?.Decision.RequestId);
            }
            Assert.Equal(PaymentStatus.Pending, store.Find(Binding, "order")?.Status);
            Assert.Equal(cancelAfterCommit ? 0 : 1, sends);
        }
    }

    private sealed class CancelAfterCommit(IMomoConfirmationStore store, CancellationTokenSource cts) : IMomoConfirmationStore
    {
        public async Task<bool> TryReserveAsync(MomoConfirmationDecision decision, CancellationToken token)
        {
            bool inserted = await store.TryReserveAsync(decision, token);
            if (inserted) cts.Cancel();
            return inserted;
        }

        public Task CompleteAsync(MomoConfirmationDecision decision, PaymentStatus status, CancellationToken token) =>
            throw new InvalidOperationException();
    }

    [Fact]
    public async Task FailedCompletionWriteLeavesPendingAndCanOnlyBeReconciled()
    {
        var store = new SqliteMomoConfirmationStore(_db);
        var handler = new RecordedHttpMessageHandler((r, _, _) => RecordedHttpMessageHandler.JsonResponse(
            r.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal) ? Hold : Capture));
        using var client = new HttpClient(handler);
        var gateway = Build(client, store: new FailCompletion(store));
        await Assert.ThrowsAsync<IOException>(() => Decide(gateway, MomoConfirmationAction.Capture));
        Assert.Equal(PaymentStatus.Pending, store.Find(Binding, "order")?.Status);
        await Assert.ThrowsAsync<GlobalPayException>(() => Decide(Build(client), MomoConfirmationAction.Cancel, "other"));
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/confirm", StringComparison.Ordinal));
    }

    private sealed class FailCompletion(IMomoConfirmationStore store) : IMomoConfirmationStore
    {
        public Task<bool> TryReserveAsync(MomoConfirmationDecision decision, CancellationToken token) =>
            store.TryReserveAsync(decision, token);
        public Task CompleteAsync(MomoConfirmationDecision decision, PaymentStatus status, CancellationToken token) =>
            throw new IOException();
    }

    [Fact]
    public async Task ReconciliationChecksOrderAuthorizationAmountAndOriginalAction()
    {
        string query = Hold;
        var handler = new RecordedHttpMessageHandler((r, _, _) => RecordedHttpMessageHandler.JsonResponse(
            r.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal) ? query : """{"resultCode":41}"""));
        using var client = new HttpClient(handler);
        await Decide(Build(client), MomoConfirmationAction.Cancel);
        var store = new SqliteMomoConfirmationStore(_db);
        var gateway = Build(client);
        string cancelled = Hold.Replace("9000", "1006");
        foreach (var invalid in new[] { cancelled.Replace("77", "78"), cancelled.Replace("50000", "49999"),
            cancelled.Replace("orderId", "absent"), cancelled.Replace("transId", "absent") })
        {
            query = invalid;
            await Assert.ThrowsAsync<PaymentProtocolException>(() => store.ReconcileAsync(gateway, Binding, "order"));
            Assert.Equal(PaymentStatus.Pending, store.Find(Binding, "order")?.Status);
        }
        query = Hold.Replace("9000", "0");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReconcileAsync(gateway, Binding, "order"));
        Assert.Equal(PaymentStatus.Pending, store.Find(Binding, "order")?.Status);
        query = cancelled;
        Assert.Equal(PaymentStatus.Cancelled, await store.ReconcileAsync(gateway, Binding, "order"));
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/confirm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PartnerAndEnvironmentOwnOrderHoldAndRequestIdsButOnlyTheOriginalBindingCanRead()
    {
        var store = new SqliteMomoConfirmationStore(_db);
        var first = new MomoConfirmationDecision(Query.Payment!, "77", Money.Vnd(50000), MomoConfirmationAction.Cancel, "d");
        Assert.True(await store.TryReserveAsync(first, default));
        var alias = new PaymentBinding(new PaymentAddress("other", false, new("other")), "alias", PaymentProviders.Momo, "partner");
        var changed = first with
        {
            Payment = Query.Payment! with { ProviderOrderId = "order2" }, ProviderAuthorizationId = "78", RequestId = "d2"
        };
        Assert.Null(store.Find(alias, "order"));
        foreach (var collision in new[]
        {
            changed with { RequestId = "d" }, changed with { ProviderAuthorizationId = "77" },
            changed with { Payment = Query.Payment! with { Binding = alias, ProviderKey = alias.ProviderKey } }
        })
            Assert.False(await store.TryReserveAsync(collision, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CompleteAsync(first with { Amount = Money.Vnd(10000) }, PaymentStatus.Cancelled, default));
        Assert.True(await store.TryReserveAsync(changed, default));
        foreach (var binding in new[]
        {
            new PaymentBinding(Binding.Address, "reg", PaymentProviders.Momo, "another"),
            new PaymentBinding(new PaymentAddress("tenant", true, Binding.ProviderKey), "reg", PaymentProviders.Momo, "partner")
        })
            Assert.True(await store.TryReserveAsync(first with { Payment = Query.Payment! with { Binding = binding } }, default));
    }
}
