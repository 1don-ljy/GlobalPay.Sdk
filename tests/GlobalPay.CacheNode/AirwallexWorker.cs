using Microsoft.Data.Sqlite;

// Single-order integration fixture. SQLite represents independent durable host and channel state.
// Only the fake host updates its payment, ledger and device outbox in a shared transaction.
internal static class AirwallexWorker
{
    public static async Task Run(string path)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        string Read(string query)
        {
            sql.CommandText = query;
            return (string)sql.ExecuteScalar()!;
        }
        void Write(string query, string value)
        {
            sql.CommandText = query;
            sql.Parameters.Clear();
            sql.Parameters.AddWithValue("$value", value);
            if (sql.ExecuteNonQuery() != 1) throw new InvalidOperationException("Unexpected reservation state.");
        }

        string? observed = null;
        while (Console.ReadLine() is { } op)
        {
            switch (op)
            {
                case "create":
                    sql.CommandText = """
                        CREATE TABLE reservation(saved TEXT NOT NULL, intent TEXT);
                        CREATE TABLE channel(item TEXT NOT NULL);
                        CREATE TABLE ledger(intent TEXT PRIMARY KEY, amount INTEGER NOT NULL);
                        CREATE TABLE jobs(intent TEXT PRIMARY KEY);
                        """;
                    sql.ExecuteNonQuery();
                    await AirwallexRecoverySmoke.Create("LC_57001", "low_consume",
                        value => Write("INSERT INTO reservation(saved) VALUES($value)", value),
                        value => Write("INSERT INTO channel(item) VALUES($value)", value), waitForDeadline: true);
                    Console.WriteLine("timeout");
                    break;
                case "partial":
                case "conflict":
                case "lookup":
                case "notify":
                    var saved = Read("SELECT saved FROM reservation");
                    var item = Read("SELECT item FROM channel");
                    if (op == "partial") item = item.Replace("\"captured_amount\":100", "\"captured_amount\":80");
                    if (op == "conflict") item = item.Replace("low_consume", "recharge");
                    observed = await AirwallexRecoverySmoke.Observe(saved, item, op is "conflict" or "notify");
                    Console.WriteLine(observed ?? "hold");
                    break;
                case "apply":
                    if (observed == null) throw new InvalidOperationException("No verified payment.");
                    using (var tx = db.BeginTransaction(deferred: false))
                    {
                        sql.Transaction = tx;
                        sql.Parameters.Clear();
                        sql.Parameters.AddWithValue("$intent", observed);
                        sql.CommandText = "UPDATE reservation SET intent=$intent WHERE intent IS NULL";
                        if (sql.ExecuteNonQuery() == 1)
                        {
                            sql.CommandText = "INSERT INTO ledger VALUES($intent,100); INSERT INTO jobs VALUES($intent)";
                            sql.ExecuteNonQuery();
                        }
                        else if (Read("SELECT intent FROM reservation") != observed)
                            throw new InvalidOperationException("Conflicting PaymentIntent.");
                        tx.Commit();
                        sql.Transaction = null;
                    }
                    observed = null;
                    Console.WriteLine("ok");
                    break;
                case "totals":
                    Console.WriteLine(Read("""
                        SELECT COALESCE(intent,'unlinked') || ' ' || (SELECT COALESCE(SUM(amount),0) FROM ledger)
                            || ' ' || (SELECT COUNT(*) FROM jobs) FROM reservation
                        """));
                    break;
                default:
                    throw new InvalidOperationException("Unknown recovery operation.");
            }
        }
    }
}
