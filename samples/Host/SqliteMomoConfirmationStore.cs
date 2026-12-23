using GlobalPay.Providers.Momo;
using Microsoft.Data.Sqlite;

namespace GlobalPay.Samples;

/// <summary>
/// Example for workers on one host sharing a durable local database. Initialize during provisioning.
/// Use the same authoritative database for every registration of the same MoMo partner.
/// </summary>
public sealed class SqliteMomoConfirmationStore : IMomoConfirmationStore
{
    // SQLite permits one writer per database. Queue local writers before opening connections.
    // Bounded stripes avoid retaining a semaphore for every file ever seen. The database constraints
    // still decide ownership across processes, path aliases and restarts.
    private static readonly SemaphoreSlim[] Writers = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly string _path;
    private readonly SemaphoreSlim _writer;

    public SqliteMomoConfirmationStore(string databasePath)
    {
        _path = Path.GetFullPath(databasePath);
        _writer = Writers[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(_path) % Writers.Length];
    }

    private SqliteConnection Open(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = mode, Pooling = false, DefaultTimeout = 5
        }.ToString());
        db.Open();
        return db;
    }

    public void Initialize()
    {
        using var db = Open(SqliteOpenMode.ReadWriteCreate);
        using var command = db.CreateCommand();
        // Sharing a partner under multiple registration names must not permit a second command.
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS momo_confirmations(
                sandbox INTEGER NOT NULL, partner TEXT NOT NULL, channel_order TEXT NOT NULL,
                tenant TEXT NOT NULL, provider TEXT NOT NULL, registration TEXT NOT NULL,
                business_order TEXT NOT NULL, attempt TEXT, creation_request TEXT, product TEXT,
                authorization TEXT NOT NULL, amount_vnd INTEGER NOT NULL CHECK(amount_vnd > 0),
                action TEXT NOT NULL CHECK(action IN ('Capture','Cancel')), request_id TEXT NOT NULL,
                outcome TEXT NOT NULL DEFAULT 'Pending' CHECK(outcome IN ('Pending','Succeeded','Cancelled')),
                PRIMARY KEY(sandbox,partner,channel_order),
                UNIQUE(sandbox,partner,authorization), UNIQUE(sandbox,partner,request_id));
            """;
        command.ExecuteNonQuery();
    }

    // One atomic autocommit statement. The insert commits before permission to send is returned.
    public Task<bool> TryReserveAsync(MomoConfirmationDecision decision, CancellationToken cancellationToken) =>
        WriteAsync(decision, null, """
            INSERT INTO momo_confirmations(
                sandbox,partner,channel_order,tenant,provider,registration,business_order,attempt,creation_request,
                product,authorization,amount_vnd,action,request_id)
            VALUES($sandbox,$partner,$order,$tenant,$provider,$registration,$business,$attempt,$creation,
                   $product,$authorization,$amount,$action,$request)
            ON CONFLICT DO NOTHING
            """, cancellationToken);

    public async Task CompleteAsync(MomoConfirmationDecision decision, PaymentStatus status, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((decision.Action, status) is not ((MomoConfirmationAction.Capture, PaymentStatus.Succeeded)
            or (MomoConfirmationAction.Cancel, PaymentStatus.Cancelled)))
            throw new InvalidOperationException("Outcome disagrees with the reserved decision.");

        bool completed = await WriteAsync(decision, status, """
            UPDATE momo_confirmations SET outcome=$outcome
            WHERE sandbox=$sandbox AND partner=$partner AND channel_order=$order
              AND tenant=$tenant AND provider=$provider AND registration=$registration
              AND business_order=$business AND attempt IS $attempt AND creation_request IS $creation
              AND product IS $product AND authorization=$authorization AND amount_vnd=$amount
              AND action=$action AND request_id=$request AND outcome IN ('Pending',$outcome)
            """, cancellationToken);
        if (!completed) throw new InvalidOperationException("Missing or conflicting MoMo decision.");
    }

    private async Task<bool> WriteAsync(MomoConfirmationDecision decision, PaymentStatus? outcome, string sql,
        CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            BindDecision(command, decision);
            if (outcome.HasValue) command.Parameters.AddWithValue("$outcome", outcome.Value.ToString());
            cancellationToken.ThrowIfCancellationRequested();
            return command.ExecuteNonQuery() == 1;
        }
        finally { _writer.Release(); }
    }

    public (MomoConfirmationDecision Decision, PaymentStatus Status)? Find(PaymentBinding binding, string providerOrderId)
    {
        using var db = Open(SqliteOpenMode.ReadOnly);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT business_order,attempt,creation_request,product,authorization,amount_vnd,action,request_id,outcome
            FROM momo_confirmations
            WHERE sandbox=$sandbox AND partner=$partner AND channel_order=$order
              AND tenant=$tenant AND provider=$provider AND registration=$registration
            """;
        BindOrder(command, binding, providerOrderId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var ids = new PaymentIdentifiers
        {
            Binding = binding, ProviderKey = binding.ProviderKey, ProviderOrderId = providerOrderId,
            MerchantOrderId = reader.GetString(0), PaymentAttemptId = reader.IsDBNull(1) ? null : reader.GetString(1),
            ProviderRequestId = reader.IsDBNull(2) ? null : reader.GetString(2),
            PaymentMethodCode = reader.IsDBNull(3) ? null : reader.GetString(3)
        };
        var decision = new MomoConfirmationDecision(ids, reader.GetString(4), Money.Vnd(reader.GetInt64(5)),
            Enum.Parse<MomoConfirmationAction>(reader.GetString(6)), reader.GetString(7));
        return (decision, Enum.Parse<PaymentStatus>(reader.GetString(8)));
    }

    /// <summary>Query only. A missing response or another authorization never releases a decision.</summary>
    public async Task<PaymentStatus> ReconcileAsync(IPaymentGateway gateway, PaymentBinding binding, string providerOrderId,
        CancellationToken cancellationToken = default)
    {
        var (decision, status) = Find(binding, providerOrderId)
            ?? throw new InvalidOperationException("No decision for this binding and order.");
        if (status != PaymentStatus.Pending) return status;

        var result = await gateway.QueryPaymentAsync(binding, new QueryPaymentRequest
        {
            Payment = decision.Payment, MerchantOrderId = decision.Payment.MerchantOrderId!, ExpectedAmount = decision.Amount
        }, cancellationToken);
        if (result.Status is PaymentStatus.Succeeded or PaymentStatus.Cancelled or PaymentStatus.Authorized)
        {
            if (result.Identifiers?.Binding != binding || result.Identifiers.ProviderOrderId != providerOrderId ||
                result.ProviderTransactionId != decision.ProviderAuthorizationId || result.Amount != decision.Amount ||
                (result.Status == PaymentStatus.Succeeded && result.Identifiers.ProviderTransactionId != decision.ProviderAuthorizationId))
                throw new PaymentProtocolException("Query disagrees with the reserved hold.", binding.ProviderKey);
            if (result.Status != PaymentStatus.Authorized)
                await CompleteAsync(decision, result.Status, cancellationToken);
        }
        // An in-flight confirmation or another reconciler may already have completed the same decision.
        return Find(binding, providerOrderId)?.Status ?? throw new InvalidOperationException("Missing MoMo decision.");
    }

    private static void BindOrder(SqliteCommand command, PaymentBinding binding, string order)
    {
        if (binding.ChannelKey != PaymentProviders.Momo || binding.AccountId != null || string.IsNullOrWhiteSpace(order))
            throw new ArgumentException("Expected a bound MoMo order.");
        command.Parameters.AddWithValue("$sandbox", binding.Address.UseSandbox);
        command.Parameters.AddWithValue("$partner", binding.MerchantId);
        command.Parameters.AddWithValue("$order", order);
        command.Parameters.AddWithValue("$tenant", binding.Address.TenantId);
        command.Parameters.AddWithValue("$provider", binding.ProviderKey.Value);
        command.Parameters.AddWithValue("$registration", binding.RegistrationId);
    }

    private static void BindDecision(SqliteCommand command, MomoConfirmationDecision decision)
    {
        var payment = decision.Payment;
        if (payment.Binding == null || payment.ProviderKey != payment.Binding.ProviderKey ||
            payment.AccountId != null || payment.ProviderTransactionId != null || decision.Amount.Currency != Currency.VND ||
            string.IsNullOrWhiteSpace(payment.MerchantOrderId) || string.IsNullOrWhiteSpace(decision.ProviderAuthorizationId) ||
            string.IsNullOrWhiteSpace(decision.RequestId) || decision.RequestId == payment.ProviderRequestId)
            throw new ArgumentException("Invalid MoMo decision.");
        BindOrder(command, payment.Binding, payment.ProviderOrderId!);
        command.Parameters.AddWithValue("$business", payment.MerchantOrderId);
        command.Parameters.AddWithValue("$attempt", (object?)payment.PaymentAttemptId ?? DBNull.Value);
        command.Parameters.AddWithValue("$creation", (object?)payment.ProviderRequestId ?? DBNull.Value);
        command.Parameters.AddWithValue("$product", (object?)payment.PaymentMethodCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$authorization", decision.ProviderAuthorizationId);
        command.Parameters.AddWithValue("$amount", decision.Amount.ToMinorUnits());
        command.Parameters.AddWithValue("$action", decision.Action.ToString());
        command.Parameters.AddWithValue("$request", decision.RequestId);
    }
}
