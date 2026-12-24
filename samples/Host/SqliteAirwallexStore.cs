using System.Globalization;
using GlobalPay.Providers.Airwallex;
using Microsoft.Data.Sqlite;

namespace GlobalPay.Samples;

/// <summary>
/// Example host for API-only Airwallex merchants. The database stores versioned secret references.
/// Run Initialize once before accepting requests. Only the trusted provisioning service calls Save.
/// </summary>
public sealed class SqliteAirwallexStore : IPaymentConfigurationStore, IPaymentRegistrationDirectory
{
    private readonly string _connection;
    private readonly string _configurationSource;
    private readonly Func<string, CancellationToken, Task<string>> _secret;
    private readonly HashSet<PaymentAddress> _reserved;

    public SqliteAirwallexStore(string databasePath, Func<string, CancellationToken, Task<string>> secret,
        IEnumerable<PaymentAddress>? fixedAddresses = null, string? configurationReplicaPath = null)
    {
        _connection = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        // Revisions, directory pages and revocations always come from the primary. A trusted replica
        // can supply a secret reference only for the exact binding and revision selected there.
        _configurationSource = configurationReplicaPath == null ? _connection : new SqliteConnectionStringBuilder
        {
            DataSource = configurationReplicaPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString();
        _secret = secret;
        _reserved = new HashSet<PaymentAddress>(fixedAddresses ?? Array.Empty<PaymentAddress>());
    }

    public void Initialize()
    {
        using var connection = new SqliteConnection(_connection);
        connection.Open();
        using var tx = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS airwallex_merchants(
                tenant TEXT NOT NULL, sandbox INTEGER NOT NULL, provider_key TEXT NOT NULL, registration TEXT NOT NULL,
                client TEXT NOT NULL, account TEXT, revision INTEGER NOT NULL, state INTEGER NOT NULL, secret_ref TEXT NOT NULL, login_account TEXT,
                PRIMARY KEY(tenant,sandbox,provider_key), UNIQUE(tenant,sandbox,registration));
            CREATE TABLE IF NOT EXISTS merchant_consumers(
                node TEXT PRIMARY KEY NOT NULL, sequence INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS merchant_changes(
                sequence INTEGER PRIMARY KEY AUTOINCREMENT, tenant TEXT NOT NULL, sandbox INTEGER NOT NULL,
                provider_key TEXT NOT NULL, revision INTEGER NOT NULL);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('airwallex_merchants') WHERE name='login_account'";
        if (command.ExecuteScalar() is 0L)
        {
            command.CommandText = "ALTER TABLE airwallex_merchants ADD COLUMN login_account TEXT";
            command.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public long Save(PaymentBinding binding, string secretReference, MerchantState state, long expectedRevision)
    {
        if (_reserved.Contains(binding.Address) || binding.ChannelKey != PaymentProviders.Airwallex ||
            string.IsNullOrWhiteSpace(secretReference) || expectedRevision < 0 || !Enum.IsDefined(state))
            throw new ArgumentException("Invalid or reserved registration.");
        long revision = checked(expectedRevision + 1);
        using var connection = new SqliteConnection(_connection);
        connection.Open();
        using var tx = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = expectedRevision == 0
            ? """
                INSERT INTO airwallex_merchants(
                    tenant,sandbox,provider_key,registration,client,account,revision,state,secret_ref,login_account)
                VALUES($tenant,$sandbox,$key,$id,$client,$account,$revision,$state,$ref,$login)
                """
            : """
                UPDATE airwallex_merchants SET revision=$revision,state=$state,secret_ref=$ref
                WHERE tenant=$tenant AND sandbox=$sandbox AND provider_key=$key AND revision=$expected
                    AND registration=$id AND client=$client AND account IS $account AND login_account IS $login
                """;
        Bind(command, binding.Address);
        command.Parameters.AddWithValue("$id", binding.RegistrationId);
        command.Parameters.AddWithValue("$client", binding.MerchantId);
        command.Parameters.AddWithValue("$account", (object?)binding.AccountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$login", (object?)binding.LoginAsAccountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$ref", secretReference);
        command.Parameters.AddWithValue("$state", (int)state);
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$expected", expectedRevision);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Revision conflict or changed identity.");
        command.CommandText = "INSERT INTO merchant_changes(tenant,sandbox,provider_key,revision) VALUES($tenant,$sandbox,$key,$revision)";
        command.ExecuteNonQuery();
        tx.Commit();
        return revision;
    }

    /// <summary>Apply one batch per call. Give each running gateway its own stable node ID.
    /// Resume from the last acknowledged sequence. A failed batch can safely be replayed.</summary>
    public long ApplyPendingChanges(IMerchantCacheInvalidator invalidator, string node)
    {
        if (string.IsNullOrWhiteSpace(node)) throw new ArgumentException("A node ID is required.", nameof(node));
        using var connection = new SqliteConnection(_connection);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sequence FROM merchant_consumers WHERE node=$node";
        command.Parameters.AddWithValue("$node", node);
        long prior = command.ExecuteScalar() is long cursor ? cursor : 0;
        long next = ApplyChanges(invalidator, prior);
        if (next == prior) return prior;

        command.CommandText = """
            INSERT INTO merchant_consumers(node,sequence) VALUES($node,$next)
            ON CONFLICT(node) DO UPDATE SET sequence=MAX(sequence,excluded.sequence)
            """;
        command.Parameters.AddWithValue("$next", next);
        command.ExecuteNonQuery();
        return next;
    }

    // Callers with their own durable cursors can also use this lower-level overload.
    public long ApplyChanges(IMerchantCacheInvalidator invalidator, long after)
    {
        using var connection = new SqliteConnection(_connection);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sequence,tenant,sandbox,provider_key,revision FROM merchant_changes
            WHERE sequence>$after ORDER BY sequence LIMIT 100
            """;
        command.Parameters.AddWithValue("$after", after);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var address = new PaymentAddress(reader.GetString(1), reader.GetBoolean(2), new PaymentProviderKey(reader.GetString(3)));
            invalidator.Invalidate(address, reader.GetInt64(4));
            after = reader.GetInt64(0);
        }
        return after;
    }

    public async Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken cancellationToken)
    {
        await using var db = new SqliteConnection(_connection);
        await db.OpenAsync(cancellationToken);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT provider_key,registration,client,account,revision,state,login_account FROM airwallex_merchants
            WHERE tenant=$tenant AND sandbox=$sandbox AND provider_key=$key
            """;
        Bind(cmd, address);
        await using var row = await cmd.ExecuteReaderAsync(cancellationToken);
        return await row.ReadAsync(cancellationToken) ? Metadata(row, address.TenantId, address.UseSandbox) : null;
    }

    public async Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision,
        CancellationToken cancellationToken)
    {
        string reference;
        await using (var db = new SqliteConnection(_configurationSource))
        {
            await db.OpenAsync(cancellationToken);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT secret_ref FROM airwallex_merchants WHERE tenant=$tenant AND sandbox=$sandbox
                AND provider_key=$key AND registration=$id AND client=$client AND account IS $account AND login_account IS $login
                AND revision=$expected AND state IN ($active,$draining)
                """;
            Bind(cmd, binding.Address);
            cmd.Parameters.AddWithValue("$id", binding.RegistrationId);
            cmd.Parameters.AddWithValue("$client", binding.MerchantId);
            cmd.Parameters.AddWithValue("$account", (object?)binding.AccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$login", (object?)binding.LoginAsAccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$expected", expectedRevision);
            cmd.Parameters.AddWithValue("$active", (int)MerchantState.Active);
            cmd.Parameters.AddWithValue("$draining", (int)MerchantState.Draining);
            if (await cmd.ExecuteScalarAsync(cancellationToken) is not string value) return null;
            reference = value;
        }

        // Secret resolution can outlive rotation or revocation, even when the notification is lost.
        var apiKey = await _secret(reference, cancellationToken);
        var current = await GetRevisionAsync(binding.Address, cancellationToken);
        if (current == null || current.Binding != binding || current.Revision != expectedRevision ||
            current.State == MerchantState.Revoked) return null;
        return new AirwallexConfiguration(binding, expectedRevision, new AirwallexOptions
        {
            ProviderKey = binding.ProviderKey, UseSandbox = binding.Address.UseSandbox,
            ClientId = binding.MerchantId, OnBehalfOfAccountId = binding.AccountId,
            LoginAsAccountId = binding.LoginAsAccountId, ApiKey = apiKey, EnableWebhooks = false
        });
    }

    public async Task<PaymentRegistrationPage> GetPageAsync(PaymentScope scope, string? cursor, int pageSize,
        CancellationToken cancellationToken)
    {
        if (pageSize <= 0) throw new ArgumentOutOfRangeException(nameof(pageSize));
        await using var db = new SqliteConnection(_connection);
        await db.OpenAsync(cancellationToken);
        using var tx = db.BeginTransaction(deferred: true);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(sequence),0) FROM merchant_changes";
        var snapshot = Convert.ToString(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture)!;
        if (scope.AllowedKeys?.Count == 0) return new PaymentRegistrationPage(Array.Empty<PaymentRegistration>(), snapshot);
        cmd.CommandText = """
            SELECT provider_key,registration,client,account,revision,state,login_account FROM airwallex_merchants
            WHERE tenant=$tenant AND sandbox=$sandbox AND provider_key>$cursor
            """;
        cmd.Parameters.AddWithValue("$tenant", scope.TenantId);
        cmd.Parameters.AddWithValue("$sandbox", scope.UseSandbox);
        cmd.Parameters.AddWithValue("$cursor", cursor ?? "");
        if (scope.AllowedKeys is { } keys)
        {
            var names = keys.Select((key, i) => cmd.Parameters.AddWithValue("$k" + i, key.Value).ParameterName);
            cmd.CommandText += " AND provider_key IN (" + string.Join(",", names) + ")";
        }
        cmd.CommandText += " ORDER BY provider_key LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", (long)pageSize + 1);
        await using var rows = await cmd.ExecuteReaderAsync(cancellationToken);
        var items = new List<PaymentRegistration>();
        while (await rows.ReadAsync(cancellationToken))
        {
            if (items.Count == pageSize)
                return new PaymentRegistrationPage(items, snapshot, items[^1].Binding.ProviderKey.Value);
            items.Add(Metadata(rows, scope.TenantId, scope.UseSandbox));
        }
        return new PaymentRegistrationPage(items, snapshot);
    }

    private static PaymentRegistration Metadata(SqliteDataReader row, string tenant, bool sandbox)
    {
        var address = new PaymentAddress(tenant, sandbox, new PaymentProviderKey(row.GetString(0)));
        var binding = new PaymentBinding(address, row.GetString(1), PaymentProviders.Airwallex,
            row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3), row.IsDBNull(6) ? null : row.GetString(6));
        var descriptor = AirwallexPaymentProvider.Describe(new AirwallexOptions
        {
            ProviderKey = address.ProviderKey, UseSandbox = sandbox
        });
        return new PaymentRegistration(binding, row.GetInt64(4), (MerchantState)row.GetInt32(5), descriptor);
    }

    private static void Bind(SqliteCommand cmd, PaymentAddress address)
    {
        cmd.Parameters.AddWithValue("$tenant", address.TenantId);
        cmd.Parameters.AddWithValue("$sandbox", address.UseSandbox);
        cmd.Parameters.AddWithValue("$key", address.ProviderKey.Value);
    }
}
