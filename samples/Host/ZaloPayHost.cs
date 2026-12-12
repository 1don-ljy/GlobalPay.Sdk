using GlobalPay.Providers.ZaloPay;
using Microsoft.Data.Sqlite;

namespace GlobalPay.Samples;

/// <summary>Single-site VND example. External I/O is always outside the transaction that reserves funds.</summary>
public sealed class ZaloPayHost
{
    private readonly ZaloPayPaymentProvider _provider;
    private readonly string _database;
    private readonly string _scope;

    public ZaloPayHost(IPaymentGateway gateway, PaymentProviderKey key, string databasePath)
    {
        _provider = gateway.GetProvider<ZaloPayPaymentProvider>(key);
        _scope = $"{_provider.Descriptor.UseSandbox}/{key}";
        _database = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        using var db = Open();
        db.Execute("""
            CREATE TABLE IF NOT EXISTS attempts(
                scope TEXT, attempt TEXT, merchant TEXT, channel_order TEXT, amount INTEGER, currency TEXT,
                state TEXT, settlement TEXT, PRIMARY KEY(scope,attempt), UNIQUE(scope,channel_order));
            CREATE TABLE IF NOT EXISTS refunds(
                scope TEXT, refund TEXT, attempt TEXT, request TEXT, amount INTEGER, state TEXT, provider_refund TEXT,
                PRIMARY KEY(scope,refund), UNIQUE(scope,request));
            CREATE TABLE IF NOT EXISTS observations(
                scope TEXT, event TEXT, reference TEXT, code TEXT, subcode TEXT, PRIMARY KEY(scope,event));
            CREATE TABLE IF NOT EXISTS fulfillment_outbox(
                scope TEXT, merchant TEXT, attempt TEXT, PRIMARY KEY(scope,merchant));
            """);
        db.Commit();
    }

    public async Task<PaymentResult> CheckoutAsync(string order, string attempt, Money value)
    {
        if (string.IsNullOrWhiteSpace(order) || string.IsNullOrWhiteSpace(attempt))
            throw new ArgumentException("Both order and attempt are required.");
        long amount = Vnd(value);
        string id;
        bool exists;
        using (var db = Open())
        {
            var saved = db.Row("SELECT merchant,amount,channel_order FROM attempts WHERE scope=$scope AND attempt=$p0", attempt);
            exists = saved != null;
            if (saved != null && ((string)saved[0] != order || (long)saved[1] != amount))
                throw new InvalidOperationException("Attempt reused with different terms.");
            id = saved != null ? (string)saved[2] : _provider.GenerateOrderId(attempt);
            if (!exists)
            {
                if (!_provider.Descriptor.Methods.Any(m => m.SupportsAmount(value)))
                    throw new ArgumentOutOfRangeException(nameof(value));
                db.Execute("INSERT INTO attempts VALUES($scope,$p0,$p1,$p2,$p3,'VND','Pending',NULL)", attempt, order, id, amount);
            }
            db.Commit();
        }

        if (exists) return await QueryAsync(attempt);
        var result = await _provider.CreatePaymentAsync(new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = attempt, ProviderOrderId = id, Amount = value
        });
        RecordPayment(id, null, result.Status, result.Amount, result.Identifiers?.ProviderTransactionId,
            result.RawStatusCode, result.RawSubStatusCode);
        return result;
    }

    public async Task<PaymentResult> QueryAsync(string attempt)
    {
        object[] row;
        using (var db = Open())
            row = db.Required("SELECT merchant,channel_order,amount FROM attempts WHERE scope=$scope AND attempt=$p0", attempt);
        var result = await _provider.QueryPaymentAsync(new QueryPaymentRequest
        {
            MerchantOrderId = (string)row[0], ProviderOrderId = (string)row[1], ExpectedAmount = Money.Vnd((long)row[2])
        });
        RecordPayment((string)row[1], null, result.Status, result.Amount, result.Identifiers?.ProviderTransactionId,
            result.RawStatusCode, result.RawSubStatusCode);
        return result;
    }

    public async Task<WebhookEvent> HandleAsync(WebhookRawContext input)
    {
        var evt = await _provider.VerifyAndParseWebhookAsync(input);
        RecordPayment(evt.Identifiers!.ProviderOrderId!, evt.EventId, evt.PaymentStatus, evt.Amount,
            evt.Identifiers.ProviderTransactionId, evt.EventType, null);
        return evt;
    }

    private void RecordPayment(string id, string? eventId, PaymentStatus state, Money amount, string? settlement, string? code, string? sub)
    {
        using var db = Open();
        var row = db.Required("""
            SELECT attempt,merchant,amount,state,settlement FROM attempts
            WHERE scope=$scope AND channel_order=$p0 AND currency='VND'
            """, id);
        if ((state == PaymentStatus.Succeeded && (string.IsNullOrWhiteSpace(settlement) || amount != Money.Vnd((long)row[2]))) ||
            (settlement != null && row[4] is string original && settlement != original))
            throw new InvalidOperationException("Unexpected amount or transaction. Review before fulfillment.");
        if (eventId != null)
        {
            var prior = db.Row("SELECT reference FROM observations WHERE scope=$scope AND event=$p0", eventId);
            if (prior != null)
            {
                if ((string)prior[0] != id) throw new InvalidOperationException("Event already belongs to another order.");
                return;
            }
        }
        db.Log(eventId, id, code, sub);
        if ((string)row[3] != "Succeeded")
        {
            db.Execute("UPDATE attempts SET state=$p1,settlement=$p2 WHERE scope=$scope AND channel_order=$p0",
                id, state.ToString(), settlement);
            if (state == PaymentStatus.Succeeded)
                db.Execute("INSERT OR IGNORE INTO fulfillment_outbox VALUES($scope,$p0,$p1)", row[1], row[0]);
        }
        db.Commit();
    }

    public async Task<RefundStatus> RefundAsync(string attempt, string refund, Money value)
    {
        long amount = Vnd(value);
        RefundRequest request;
        using (var db = Open())
        {
            var existing = db.Row("SELECT attempt,amount,state FROM refunds WHERE scope=$scope AND refund=$p0", refund);
            if (existing != null)
            {
                if ((string)existing[0] != attempt || (long)existing[1] != amount)
                    throw new InvalidOperationException("Refund ID reused with different terms.");
                return Enum.Parse<RefundStatus>((string)existing[2]);
            }
            var paid = db.Required("""
                SELECT merchant,channel_order,settlement,amount FROM attempts
                WHERE scope=$scope AND attempt=$p0 AND state='Succeeded' AND currency='VND'
                """, attempt);
            var held = db.Required("""
                SELECT COALESCE(SUM(amount),0) FROM refunds
                WHERE scope=$scope AND attempt=$p0 AND state <> 'Failed'
                """, attempt);
            if (amount > (long)paid[3] - (long)held[0]) throw new InvalidOperationException("Insufficient refundable balance.");
            string id = _provider.GenerateRefundRequestId(refund);
            db.Execute("INSERT INTO refunds VALUES($scope,$p0,$p1,$p2,$p3,'Pending',NULL)", refund, attempt, id, amount);
            request = new RefundRequest
            {
                MerchantOrderId = (string)paid[0], MerchantRefundId = refund, ProviderRefundRequestId = id, RefundAmount = value,
                Payment = new PaymentIdentifiers
                {
                    ProviderKey = _provider.ProviderKey, MerchantOrderId = (string)paid[0], PaymentAttemptId = attempt,
                    ProviderOrderId = (string)paid[1], ProviderTransactionId = (string)paid[2]
                }
            };
            _provider.ValidateRefundRequest(request);
            db.Commit();
        }

        // A timeout or malformed reply leaves the reservation pending. Never generate a new ID on retry.
        var result = await _provider.RefundAsync(request);
        return RecordRefund(result.Identifiers!, result.Status, result.RawStatusCode, result.RawSubStatusCode, null);
    }

    public async Task<RefundStatus> ReconcileAsync(string refund)
    {
        object[] row;
        using (var db = Open())
            row = db.Required("SELECT request,provider_refund FROM refunds WHERE scope=$scope AND refund=$p0", refund);
        var result = await _provider.QueryRefundAsync(new QueryRefundRequest
        {
            MerchantRefundId = refund, ProviderRefundRequestId = (string)row[0], ProviderRefundId = row[1] as string
        });
        return RecordRefund(result.Identifiers, result.Status, result.RawStatusCode, result.RawSubStatusCode, result.ConfirmedAmount);
    }

    private RefundStatus RecordRefund(RefundIdentifiers ids, RefundStatus state, string? code, string? sub, Money? confirmed)
    {
        using var db = Open();
        var row = db.Required("""
            SELECT amount,state,provider_refund FROM refunds WHERE scope=$scope AND refund=$p0 AND request=$p1
            """, ids.MerchantRefundId, ids.ProviderRefundRequestId);
        if ((confirmed != null && confirmed != Money.Vnd((long)row[0])) ||
            (ids.ProviderRefundId != null && row[2] is string saved && saved != ids.ProviderRefundId))
            throw new InvalidOperationException("Refund mismatch. Review the original request.");
        db.Log(null, ids.ProviderRefundRequestId, code, sub);
        if ((string)row[1] == "Pending")
            db.Execute("""
                UPDATE refunds SET state=$p1, provider_refund=COALESCE($p2,provider_refund)
                WHERE scope=$scope AND refund=$p0
                """, ids.MerchantRefundId, state.ToString(), ids.ProviderRefundId);
        else state = Enum.Parse<RefundStatus>((string)row[1]);
        db.Commit();
        return state;
    }

    private static long Vnd(Money amount)
    {
        amount.EnsurePositive();
        if (amount.Currency != Currency.VND) throw new ArgumentException("Expected VND.");
        return amount.ToMinorUnits();
    }

    private Session Open() => new(_database, _scope);

    private sealed class Session : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly SqliteTransaction _transaction;
        private readonly string _scope;

        public Session(string database, string scope)
        {
            _connection = new SqliteConnection(database);
            _connection.Open();
            _transaction = _connection.BeginTransaction(deferred: false);
            _scope = scope;
        }

        public void Log(string? id, string reference, string? code, string? sub) =>
            Execute("INSERT INTO observations VALUES($scope,$p0,$p1,$p2,$p3)", id ?? Guid.NewGuid().ToString("N"), reference, code, sub);

        private SqliteCommand Command(string sql, object?[] args)
        {
            var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = sql;
            if (sql.Contains("$scope", StringComparison.Ordinal)) command.Parameters.AddWithValue("$scope", _scope);
            for (int i = 0; i < args.Length; i++) command.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
            return command;
        }

        public void Execute(string sql, params object?[] args)
        {
            using var command = Command(sql, args);
            command.ExecuteNonQuery();
        }

        public object[]? Row(string sql, params object?[] args)
        {
            using var command = Command(sql, args);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            return values;
        }

        public object[] Required(string sql, params object?[] args) =>
            Row(sql, args) ?? throw new InvalidOperationException("Record not found in the selected merchant and environment.");

        public void Commit() => _transaction.Commit();
        public void Dispose()
        {
            _transaction.Dispose();
            _connection.Dispose();
        }
    }
}
