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
    private DateTimeOffset _now = new(2026, 12, 12, 16, 59, 0, TimeSpan.Zero);

    public HostLifecycleTests()
    {
        _handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(req.RequestUri!.AbsolutePath switch
        {
            "/v2/create" => """{"return_code":1,"order_url":"https://pay","zp_trans_token":"token"}""",
            "/v2/query" => """{"return_code":3,"sub_return_code":-63}""",
            "/v2/refund" when _timeout => throw new TaskCanceledException(),
            "/v2/refund" => """{"return_code":1,"refund_id":100}""",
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

    private async Task<ZaloPayHost> Paid()
    {
        var host = Restart();
        var created = await host.CheckoutAsync("order", "attempt", Money.Vnd(50000));
        WebhookRawContext Signed(long amount)
        {
            var data = $$"""{"app_id":42,"app_trans_id":"{{created.Identifiers!.ProviderOrderId}}","amount":{{amount}},"zp_trans_id":777}""";
            string mac = ZaloPayPaymentProvider.ComputeWebhookMac("k2", data);
            string json = System.Text.Json.JsonSerializer.Serialize(data, TestStringContext.Default.String);
            return WebhookRawContext.FromUtf8($$"""{"type":1,"data":{{json}},"mac":"{{mac}}"}""");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.HandleAsync(Signed(1)));
        await host.HandleAsync(Signed(50000));
        await Restart().HandleAsync(Signed(50000));
        await host.CheckoutAsync("order", "attempt", Money.Vnd(50000)); // stale query cannot roll back fulfillment
        Assert.Equal(1L, Scalar("SELECT count(*) FROM fulfillment_outbox"));
        Assert.Equal("Succeeded", Scalar("SELECT state FROM attempts"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM observations WHERE event='777'"));
        Assert.Single(_handler.Requests, r => r.Uri.AbsolutePath == "/v2/create");
        return host;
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
