using Microsoft.Data.Sqlite;

namespace GlobalPay.Samples;

/// <summary>Single-site VND example. External I/O is always outside the transaction that reserves funds.</summary>
public sealed class ZaloPayHost
{
    private readonly IPaymentGateway _gateway;
    private readonly PaymentBinding _binding;
    private readonly string _database;
    private readonly string _scope;

    public ZaloPayHost(IPaymentGateway gateway, PaymentBinding binding, string databasePath,
        bool importVerifiedLegacyScope = false)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _binding = binding ?? throw new ArgumentNullException(nameof(binding));
        if (binding.ChannelKey != PaymentProviders.ZaloPay || binding.AccountId != null)
            throw new ArgumentException("Expected a ZaloPay registration.", nameof(binding));
        var address = binding.Address;
        _scope = FormattableString.Invariant($"v2/{address.UseSandbox}/{address.TenantId.Length}:{address.TenantId}/{binding.RegistrationId}");
        _database = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        using var db = Open();
        db.Execute("""
            CREATE TABLE IF NOT EXISTS payment_bindings(
                scope TEXT PRIMARY KEY, tenant TEXT, sandbox INTEGER, registration TEXT, provider_key TEXT,
                channel TEXT, merchant_id TEXT, UNIQUE(tenant,sandbox,provider_key));
            CREATE TABLE IF NOT EXISTS selected_revisions(
                scope TEXT, attempt TEXT, revision INTEGER, PRIMARY KEY(scope,attempt));
            CREATE TABLE IF NOT EXISTS selected_terms(
                scope TEXT, attempt TEXT, product TEXT NOT NULL, fingerprint TEXT NOT NULL, PRIMARY KEY(scope,attempt));
            CREATE TABLE IF NOT EXISTS attempts(
                scope TEXT, attempt TEXT, merchant TEXT, channel_order TEXT, amount INTEGER, currency TEXT,
                state TEXT, settlement TEXT, PRIMARY KEY(scope,attempt), UNIQUE(scope,channel_order));
            CREATE TABLE IF NOT EXISTS settlement_conflicts(
                scope TEXT, settlement TEXT, original_attempt TEXT, conflicting_attempt TEXT,
                PRIMARY KEY(scope,settlement,conflicting_attempt));
            CREATE TABLE IF NOT EXISTS refunds(
                scope TEXT, refund TEXT, attempt TEXT, request TEXT, amount INTEGER, state TEXT, provider_refund TEXT,
                PRIMARY KEY(scope,refund), UNIQUE(scope,request));
            CREATE TABLE IF NOT EXISTS refund_checks(
                scope TEXT, refund TEXT, check_id TEXT, started_at TEXT DEFAULT CURRENT_TIMESTAMP,
                PRIMARY KEY(scope,refund,check_id));
            CREATE TABLE IF NOT EXISTS refund_reviews(
                scope TEXT, refund TEXT, prior_state TEXT, observed_state TEXT, observed_refund TEXT,
                observed_amount INTEGER, code TEXT, subcode TEXT, PRIMARY KEY(scope,refund));
            CREATE TABLE IF NOT EXISTS observations(
                scope TEXT, event TEXT, reference TEXT, code TEXT, subcode TEXT, PRIMARY KEY(scope,event));
            CREATE TABLE IF NOT EXISTS duplicate_payments(
                scope TEXT, merchant TEXT, first_attempt TEXT, extra_attempt TEXT,
                PRIMARY KEY(scope,extra_attempt));
            CREATE TABLE IF NOT EXISTS fulfillment_outbox(
                scope TEXT, merchant TEXT, attempt TEXT, PRIMARY KEY(scope,merchant));
            """);
        db.Execute("INSERT OR IGNORE INTO payment_bindings VALUES($scope,$p0,$p1,$p2,$p3,$p4,$p5)",
            address.TenantId, address.UseSandbox, binding.RegistrationId, binding.ProviderKey.Value,
            binding.ChannelKey.Value, binding.MerchantId);
        db.Required("""
            SELECT 1 FROM payment_bindings WHERE scope=$scope AND tenant=$p0 AND sandbox=$p1
            AND registration=$p2 AND provider_key=$p3 AND channel=$p4 AND merchant_id=$p5
            """, address.TenantId, address.UseSandbox, binding.RegistrationId, binding.ProviderKey.Value,
            binding.ChannelKey.Value, binding.MerchantId);

        // A v1 partition did not record tenant or app ID. Only the host can confirm its unique owner.
        var oldScope = $"{address.UseSandbox}/{binding.ProviderKey}";
        if (db.Row("SELECT 1 FROM attempts WHERE scope=$p0 LIMIT 1", oldScope) != null)
        {
            if (!importVerifiedLegacyScope) throw new InvalidOperationException("Verify the legacy merchant mapping first.");
            db.Execute("UPDATE attempts SET scope=$scope WHERE scope=$p0", oldScope);
            db.Execute("UPDATE refunds SET scope=$scope WHERE scope=$p0", oldScope);
            db.Execute("UPDATE observations SET scope=$scope WHERE scope=$p0", oldScope);
            db.Execute("UPDATE fulfillment_outbox SET scope=$scope WHERE scope=$p0", oldScope);
        }
        try
        {
            db.Execute("""
                CREATE UNIQUE INDEX IF NOT EXISTS attempts_settlement_owner
                ON attempts(scope,settlement) WHERE settlement IS NOT NULL
                """);
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException("Resolve existing duplicate settlement ownership before checkout.", error);
        }
        db.Commit();
    }

    public async Task<PaymentResult> CheckoutAsync(string order, string attempt, Money value)
    {
        if (string.IsNullOrWhiteSpace(order) || string.IsNullOrWhiteSpace(attempt))
            throw new ArgumentException("Both order and attempt are required.");
        long amount = Vnd(value);
        bool AlreadyReserved(Session db)
        {
            var saved = db.Row("SELECT merchant,amount FROM attempts WHERE scope=$scope AND attempt=$p0", attempt);
            if (saved == null) return false;
            if ((string)saved[0] != order || (long)saved[1] != amount)
                throw new InvalidOperationException("Attempt reused with different terms.");
            return true;
        }
        bool exists;
        using (var db = Open()) exists = AlreadyReserved(db);
        if (exists) return await QueryAsync(attempt);

        var scope = new PaymentScope(_binding.Address.TenantId, _binding.Address.UseSandbox, new[] { _binding.ProviderKey });
        var choice = await _gateway.ResolveBindingAsync(scope, _binding.ProviderKey, new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = attempt, Amount = value
        });
        if (choice.Binding != _binding) throw new InvalidOperationException("Merchant identity changed.");
        var id = choice.Request.ProviderOrderId ?? throw new InvalidOperationException("Missing channel order ID.");
        using (var db = Open())
        {
            // Another request may have reserved this attempt while configuration was being read.
            exists = AlreadyReserved(db);
            if (!exists)
            {
                db.Execute("INSERT INTO attempts VALUES($scope,$p0,$p1,$p2,$p3,'VND','Pending',NULL)", attempt, order, id, amount);
                db.Execute("INSERT INTO selected_revisions VALUES($scope,$p0,$p1)", attempt, choice.Revision);
                db.Execute("INSERT INTO selected_terms VALUES($scope,$p0,$p1,$p2)", attempt,
                    choice.Request.PaymentMethodCode!, choice.Request.SelectionFingerprint!);
            }
            db.Commit();
        }
        if (exists) return await QueryAsync(attempt);
        var result = await _gateway.CreatePaymentAsync(choice);
        return RecordResult(id, result);
    }

    public async Task<PaymentResult> QueryAsync(string attempt)
    {
        object[] row;
        using (var db = Open())
            row = db.Required("""
                SELECT merchant,channel_order,amount,settlement,product FROM attempts
                LEFT JOIN selected_terms USING(scope,attempt) WHERE scope=$scope AND attempt=$p0 AND currency='VND'
                """, attempt);
        var result = await _gateway.QueryPaymentAsync(_binding, new QueryPaymentRequest
        {
            MerchantOrderId = (string)row[0], ExpectedAmount = Money.Vnd((long)row[2]),
            Payment = new PaymentIdentifiers
            {
                Binding = _binding, ProviderKey = _binding.ProviderKey, MerchantOrderId = (string)row[0],
                PaymentAttemptId = attempt, ProviderOrderId = (string)row[1],
                ProviderTransactionId = row[3] as string, PaymentMethodCode = row[4] as string
            }
        });
        return RecordResult((string)row[1], result);
    }

    public async Task<WebhookEvent> HandleAsync(WebhookRawContext input)
    {
        var notification = await _gateway.VerifyNotificationAsync(_binding, input);
        if (notification is not PaymentNotification payment) throw new NonPaymentWebhookException(notification);
        var evt = payment.Payment;
        RecordPayment(evt.Identifiers!.ProviderOrderId!, evt.EventId, evt.PaymentStatus, evt.Amount,
            evt.Identifiers.ProviderTransactionId, evt.EventType, null);
        return evt;
    }

    private PaymentResult RecordResult(string id, PaymentResult result)
    {
        var saved = RecordPayment(id, null, result.Status, result.Amount, result.Identifiers?.ProviderTransactionId,
            result.RawStatusCode, result.RawSubStatusCode);
        if (saved.State == result.Status) return result;

        // A callback or newer query won the race. Do not offer a second checkout or
        // expose the token and raw status of a stale response as the settled result.
        return result with
        {
            Status = saved.State, Amount = saved.Amount, NextAction = PaymentNextAction.None,
            RawStatusCode = null, RawSubStatusCode = null, StatusMessage = null, ExtraData = null,
            ProviderTransactionId = saved.Settlement ?? string.Empty,
            Identifiers = result.Identifiers is { } ids ? ids with { ProviderTransactionId = saved.Settlement } : null
        };
    }

    private (PaymentStatus State, Money Amount, string? Settlement) RecordPayment(
        string id, string? eventId, PaymentStatus state, Money amount, string? settlement, string? code, string? sub)
    {
        using var db = Open();
        var row = db.Required("""
            SELECT attempt,merchant,amount,state,settlement FROM attempts
            WHERE scope=$scope AND channel_order=$p0 AND currency='VND'
            """, id);
        var current = Enum.Parse<PaymentStatus>((string)row[3]);
        var reserved = Money.Vnd((long)row[2]);
        var priorSettlement = row[4] as string;
        if ((state == PaymentStatus.Succeeded && (string.IsNullOrWhiteSpace(settlement) || amount != reserved)) ||
            (settlement != null && row[4] is string original && settlement != original))
            throw new InvalidOperationException("Unexpected amount or transaction. Review before fulfillment.");
        // Check query and callback observations in the same immediate write transaction.
        // A different order must never consume the first order's settlement or callback ID.
        if (settlement != null && db.Row("""
            SELECT attempt FROM attempts WHERE scope=$scope AND settlement=$p0 AND attempt<>$p1
            """, settlement, row[0]) is { } owner)
        {
            db.Execute("INSERT OR IGNORE INTO settlement_conflicts VALUES($scope,$p0,$p1,$p2)",
                settlement, owner[0], row[0]);
            db.Commit();
            throw new InvalidOperationException("Settlement already belongs to another attempt. Review before fulfillment.");
        }
        if (eventId != null)
        {
            var prior = db.Row("SELECT reference FROM observations WHERE scope=$scope AND event=$p0", eventId);
            if (prior != null)
            {
                if ((string)prior[0] != id) throw new InvalidOperationException("Event already belongs to another order.");
                return (current, reserved, priorSettlement);
            }
        }
        db.Log(eventId, id, code, sub);
        // ZaloPay success is evidenced by a verified callback or a matching query.
        // Keep weaker observations for reconciliation without reopening a closed attempt.
        bool closed = current is PaymentStatus.Expired or PaymentStatus.Failed or PaymentStatus.Cancelled;
        if (current == PaymentStatus.Succeeded || (closed && state != PaymentStatus.Succeeded))
        {
            db.Commit();
            return (current, reserved, priorSettlement);
        }

        db.Execute("UPDATE attempts SET state=$p1,settlement=COALESCE($p2,settlement) WHERE scope=$scope AND channel_order=$p0",
            id, state.ToString(), settlement);
        if (state == PaymentStatus.Succeeded)
        {
            db.Execute("INSERT OR IGNORE INTO fulfillment_outbox VALUES($scope,$p0,$p1)", row[1], row[0]);
            // A second paid attempt requires review, never a second fulfillment.
            db.Execute("""
                INSERT OR IGNORE INTO duplicate_payments(scope,merchant,first_attempt,extra_attempt)
                SELECT scope,merchant,attempt,$p1 FROM fulfillment_outbox
                WHERE scope=$scope AND merchant=$p0 AND attempt<>$p1
                """, row[1], row[0]);
        }
        db.Commit();
        return (state, reserved, settlement ?? priorSettlement);
    }

    public async Task<RefundStatus> RefundAsync(string attempt, string refund, Money value)
    {
        long amount = Vnd(value);
        RefundStatus? Existing(Session db)
        {
            var existing = db.Row("SELECT attempt,amount,state FROM refunds WHERE scope=$scope AND refund=$p0", refund);
            if (existing == null) return null;
            if ((string)existing[0] != attempt || (long)existing[1] != amount)
                throw new InvalidOperationException("Refund ID reused with different terms.");
            if ((string)existing[2] == "Review") throw ReviewRequired();
            return Enum.Parse<RefundStatus>((string)existing[2]);
        }

        object[] ReadPaid(Session db)
        {
            var paid = db.Required("""
                SELECT merchant,channel_order,settlement,amount,product FROM attempts LEFT JOIN selected_terms USING(scope,attempt)
                WHERE scope=$scope AND attempt=$p0 AND state='Succeeded' AND currency='VND'
                """, attempt);
            if (db.Row("SELECT 1 FROM refunds WHERE scope=$scope AND attempt=$p0 AND state='Review' LIMIT 1", attempt) != null)
                throw ReviewRequired();
            // A concurrent query may contradict a failure that previously released the balance.
            if (db.Row("""
                SELECT 1 FROM refunds JOIN refund_checks USING(scope,refund)
                WHERE scope=$scope AND attempt=$p0 AND state='Failed' LIMIT 1
                """, attempt) != null)
                throw new InvalidOperationException("Reconcile outstanding refund checks before reusing released funds.");
            var held = db.Required("""
                SELECT COALESCE(SUM(amount),0) FROM refunds
                WHERE scope=$scope AND attempt=$p0 AND state <> 'Failed'
                """, attempt);
            if (amount > (long)paid[3] - (long)held[0]) throw new InvalidOperationException("Insufficient refundable balance.");
            return paid;
        }

        object[] original;
        using (var db = Open())
        {
            if (Existing(db) is { } existing) return existing;
            original = ReadPaid(db);
        }
        var request = await _gateway.PrepareRefundAsync(_binding, new RefundRequest
        {
            MerchantOrderId = (string)original[0], MerchantRefundId = refund, RefundAmount = value,
            Payment = new PaymentIdentifiers
            {
                Binding = _binding, ProviderKey = _binding.ProviderKey, MerchantOrderId = (string)original[0],
                PaymentAttemptId = attempt, ProviderOrderId = (string)original[1], ProviderTransactionId = (string)original[2],
                PaymentMethodCode = original[4] as string
            }
        });
        string id = request.ProviderRefundRequestId!;
        using (var db = Open())
        {
            if (Existing(db) is { } existing) return existing;
            if (!ReadPaid(db).SequenceEqual(original)) throw new InvalidOperationException("Original payment changed.");
            db.Execute("INSERT INTO refunds VALUES($scope,$p0,$p1,$p2,$p3,'Pending',NULL)", refund, attempt, id, amount);
            db.Commit();
        }

        // A timeout or malformed reply leaves the reservation pending. Never generate a new ID on retry.
        RefundResult result;
        try { result = await _gateway.RefundAsync(_binding, request); }
        catch (PaymentProtocolException error) when (error.InnerException is IRefundConflictEvidence conflict)
        {
            return RecordConflict(refund, id, error, conflict);
        }
        return RecordRefund(result.Identifiers!, result.Status, result.RawStatusCode, result.RawSubStatusCode, null);
    }

    public async Task<RefundStatus> ReconcileAsync(string refund)
    {
        object[] row;
        string checkId = Guid.NewGuid().ToString("N");
        using (var db = Open())
        {
            row = db.Required("SELECT request,provider_refund,amount FROM refunds WHERE scope=$scope AND refund=$p0", refund);
            // One durable marker per reader. A faster query cannot release another reader's hold.
            db.Execute("INSERT INTO refund_checks(scope,refund,check_id) VALUES($scope,$p0,$p1)", refund, checkId);
            db.Commit();
        }

        RefundQueryResult result;
        try
        {
            result = await _gateway.QueryRefundAsync(_binding, new QueryRefundRequest
            {
                Binding = _binding, MerchantRefundId = refund, ProviderRefundRequestId = (string)row[0],
                ProviderRefundId = row[1] as string, ExpectedAmount = Money.Vnd((long)row[2])
            });
        }
        catch (PaymentProtocolException error) when (error.InnerException is IRefundConflictEvidence conflict)
        {
            return RecordConflict(refund, (string)row[0], error, conflict, checkId);
        }
        catch
        {
            // No conflicting observation was returned. Preserve the previous state, including any pending funds.
            using var db = Open();
            db.EndCheck(refund, checkId);
            db.Commit();
            throw;
        }
        return RecordRefund(result.Identifiers, result.Status, result.RawStatusCode, result.RawSubStatusCode,
            result.ConfirmedAmount, checkId);
    }

    private RefundStatus RecordConflict(string refund, string request, PaymentProtocolException error,
        IRefundConflictEvidence conflict, string? checkId = null)
    {
        // Locate the reservation by our own keys, even when the response names another merchant refund.
        var ids = new RefundIdentifiers
        {
            ProviderKey = _binding.ProviderKey, MerchantRefundId = refund, ProviderRefundRequestId = request,
            ProviderRefundId = conflict.ObservedRefundId
        };
        return RecordRefund(ids, conflict.ObservedStatus, conflict.RawStatusCode, conflict.RawSubStatusCode,
            conflict.ObservedAmount, checkId, error);
    }

    private static InvalidOperationException ReviewRequired(Exception? cause = null) =>
        new("Conflicting refund evidence. Review the original payment before issuing further refunds.", cause);

    private RefundStatus RecordRefund(RefundIdentifiers ids, RefundStatus state, string? code, string? sub,
        Money? confirmed, string? checkId = null, PaymentProtocolException? conflict = null)
    {
        using var db = Open();
        var row = db.Required("""
            SELECT amount,state,provider_refund FROM refunds WHERE scope=$scope AND refund=$p0 AND request=$p1
            """, ids.MerchantRefundId, ids.ProviderRefundRequestId);
        string prior = (string)row[1];
        if (checkId != null) db.EndCheck(ids.MerchantRefundId, checkId);
        db.Log(null, ids.ProviderRefundRequestId, code, sub);
        bool conflictingFinal = prior is "Succeeded" or "Failed" && state != RefundStatus.Pending && prior != state.ToString();
        if (conflict != null || prior == "Review" || conflictingFinal || (confirmed != null && confirmed != Money.Vnd((long)row[0])) ||
            (ids.ProviderRefundId != null && row[2] is string saved && saved != ids.ProviderRefundId))
        {
            // Keep the original refund and first conflict. Later observations cannot release the hold.
            db.Execute("""
                INSERT OR IGNORE INTO refund_reviews VALUES($scope,$p0,$p1,$p2,$p3,$p4,$p5,$p6)
                """, ids.MerchantRefundId, prior, state.ToString(), ids.ProviderRefundId, confirmed?.ToMinorUnits(), code, sub);
            db.Execute("UPDATE refunds SET state='Review' WHERE scope=$scope AND refund=$p0", ids.MerchantRefundId);
            db.Commit();
            throw ReviewRequired(conflict);
        }
        if (prior == "Pending")
            db.Execute("""
                UPDATE refunds SET state=$p1, provider_refund=COALESCE($p2,provider_refund)
                WHERE scope=$scope AND refund=$p0
                """, ids.MerchantRefundId, state.ToString(), ids.ProviderRefundId);
        else state = Enum.Parse<RefundStatus>(prior);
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

        public void EndCheck(string refund, string checkId) =>
            Execute("DELETE FROM refund_checks WHERE scope=$scope AND refund=$p0 AND check_id=$p1", refund, checkId);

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
