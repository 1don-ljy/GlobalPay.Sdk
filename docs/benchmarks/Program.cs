using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;

// One process per SDK build/round. Uses public APIs only. No network or payment credentials.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 5 || !int.TryParse(args[1], out int round) || round < 0 ||
    !int.TryParse(args[2], out int durationMs) || durationMs is < 1 or > 10000 ||
    !int.TryParse(args[3], out int warmupMs) || warmupMs is < 1 or > 10000 ||
    args[0].Length == 0 || args[0].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
{
    Console.Error.WriteLine("Usage: LockBench <label> <round> <duration-ms> <warmup-ms> <new.csv>");
    return 2;
}
string strategy = args[0];
string output = args[4];
ThreadPool.GetMinThreads(out int worker, out int io);
ThreadPool.SetMinThreads(Math.Max(48, worker), io);
var cases = new Scenario[] {
    new("single", 1, 256),
    new("one-key", 16, 1),
    new("hot-80", 16, 256),
    new("spread-4", 4, 256),
    new("spread-16", 16, 256),
    new("spread-32", 32, 1024),
    new("collision", 16, 64),
    new("strict", 16, 256),
    new("strict-io", 16, 256),
    new("evict", 16, 1024, 128),
    new("checkout", 16, 256),
    new("checkout-io", 16, 256),
};
using var results = new StreamWriter(File.Open(output, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)) { AutoFlush = true };
results.WriteLine("strategy,round,scenario,workers,merchants,capacity,ops,seconds,ops_s,p50_us,p95_us,p99_us,p999_us,max_us,alloc_B_op,contentions_per_1000,cpu_us_op,reads,loads,logins,orders,errors,retained_B");
foreach (var scenario in cases.Skip(round % cases.Length).Concat(cases.Take(round % cases.Length)))
{
    using var app = new Fixture(scenario);
    app.Prime();
    Measure(app, warmupMs, false);
    Measure(app, scenario.Name.EndsWith("-io", StringComparison.Ordinal) ? durationMs * 2 : durationMs, true);
}
foreach (int slots in new[] { 0, 1, 1024 })
{
    // Measure retained managed memory with one common immutable backing Store.
    using var app = new Fixture(new("memory", 1, Math.Max(slots, 1)));
    app.Prime();
    int count = slots < 2 ? 128 : 8;
    var roots = new IPaymentGateway[count];
    long start = GC.GetTotalMemory(true);
    for (int i = 0; i < count; i++)
    {
        roots[i] = app.Build();
        for (int j = 0; j < slots; j++) app.Touch(roots[i], app.Bindings[j]);
    }
    long bytes = (GC.GetTotalMemory(true) - start) / count;
    GC.KeepAlive(roots);
    results.WriteLine($"{strategy},{round},memory-{slots},1,{slots},1024,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,{bytes}");
}

return 0;

void Measure(Fixture app, int ms, bool report)
{
    var s = app.Scenario;
    var workers = new WorkerStats[s.Workers];
    using var ready = new CountdownEvent(s.Workers);
    using var begin = new ManualResetEventSlim();
    using var finished = new CountdownEvent(s.Workers);
    long end = 0;
    for (int i = 0; i < workers.Length; i++)
    {
        int id = i;
        var stats = workers[i] = new WorkerStats();
        var thread = new Thread(() =>
        {
            int mask = s.Merchants - 1;
            uint seed = (uint)(12345 + id * 10777 + round * 32003);
            int index = 0;
            ready.Signal();
            begin.Wait();
            try
            {
                long now;
                do
                {
                    // Xorshift for fixed per-worker address traces. Every merchant count is a power of two.
                    seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
                    var selected = (int)(seed & mask);
                    if (s.Name == "hot-80" && seed % 5 != 0) selected = 0;
                    var b = app.Bindings[selected];
                    long before = Stopwatch.GetTimestamp();
                    if (app.Checkout)
                        app.Pay(b, id, index, report).GetAwaiter().GetResult();
                    else app.Touch(app.Gateway, b);
                    now = Stopwatch.GetTimestamp();
                    stats.Observe(now - before);
                    index++;
                } while (now < end);
            }
            catch (Exception error) { stats.Error = error; }
            finally { finished.Signal(); }
        })
        { IsBackground = true };
        thread.Start();
    }
    ready.Wait();
    if (report) GC.Collect(2, GCCollectionMode.Forced, true);
    app.Reset();
    using var proc = Process.GetCurrentProcess();
    double cpu = proc.TotalProcessorTime.TotalMicroseconds;
    long bytes = GC.GetTotalAllocatedBytes(true), contended = Monitor.LockContentionCount;
    long start = Stopwatch.GetTimestamp();
    end = start + ms * Stopwatch.Frequency / 1000;
    begin.Set();
    if (!finished.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Workers stalled");
    double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
    bytes = GC.GetTotalAllocatedBytes(true) - bytes;
    contended = Monitor.LockContentionCount - contended;
    cpu = proc.TotalProcessorTime.TotalMicroseconds - cpu;
    foreach (var w in workers)
        if (w.Error != null) throw new InvalidOperationException($"{strategy} {s.Name} worker", w.Error);
    var totals = new WorkerStats();
    foreach (var stat in workers) totals.Add(stat);
    double n = totals.Count;
    if (n == 0 || (app.Checkout && app.Http.Orders != n) ||
        (s.Name.StartsWith("strict", StringComparison.Ordinal) && app.Store.Reads != n) ||
        (s.Name is not ("evict" or "strict" or "strict-io") && (app.Store.Reads != 0 || app.Store.Loads != 0)) ||
        (s.Name != "evict" && app.Store.Loads != 0))
        throw new Exception($"Invalid counters {s.Name}: ops={n} orders={app.Http.Orders} reads={app.Store.Reads} loads={app.Store.Loads}");
    if (!report) return;
    results.WriteLine($"{strategy},{round},{s.Name},{s.Workers},{s.Merchants},{s.Capacity},{n},{seconds:F6},{n / seconds:F1},{totals.Percentile(.5):F3},{totals.Percentile(.95):F3},{totals.Percentile(.99):F3},{totals.Percentile(.999):F3},{totals.Max * 1e6 / Stopwatch.Frequency:F3},{bytes / n:F2},{1000 * contended / n:F3},{cpu / n:F4},{app.Store.Reads},{app.Store.Loads},{app.Http.Logins},{app.Http.Orders},0,0");
}

sealed record Scenario(string Name, int Workers, int Merchants, int Capacity = 1024);

sealed class WorkerStats
{
    // 64 sub-buckets per power of two. Record every operation, no sampled percentiles.
    readonly long[] hist = new long[64 * 64];
    public long Count, Max;
    public Exception? Error;
    public void Observe(long ticks)
    {
        int shift = Math.Max(0, BitOperations.Log2((ulong)ticks) - 6);
        hist[(int)(ticks >> shift) + (shift << 6)]++;
        Max = Math.Max(ticks, Max); Count++;
    }
    public void Add(WorkerStats s)
    {
        for (int i = 0; i < hist.Length; i++) hist[i] += s.hist[i];
        Count += s.Count; Max = Math.Max(s.Max, Max);
    }
    public double Percentile(double q)
    {
        long rank = (long)Math.Ceiling(Count * q);
        for (int i = 0; i < hist.Length; i++)
        {
            if ((rank -= hist[i]) > 0) continue;
            int shift = Math.Max(0, (i >> 6) - 1);
            return ((long)(i - (shift << 6)) << shift) * 1e6 / Stopwatch.Frequency;
        }
        throw new InvalidOperationException();
    }
}

sealed class Fixture : IDisposable
{
    static readonly PaymentOperation<PaymentProviderKey, bool> Check = new(PaymentProviders.Airwallex, true,
        (p, k, ct) => Task.FromResult(p.ProviderKey == k));
    static readonly PaymentScope Scope = new("tenant", true);
    public readonly Scenario Scenario;
    public readonly PaymentBinding[] Bindings;
    public readonly IPaymentGateway Gateway;
    public readonly MemoryStore Store;
    public readonly OfflineHttp Http = new();
    public readonly bool Checkout;
    readonly HttpClient _client;
    readonly DefaultPaymentHttpTransport _transport;

    public Fixture(Scenario s)
    {
        Scenario = s;
        Checkout = s.Name.StartsWith("checkout", StringComparison.Ordinal);
        var keys = new List<PaymentBinding>();
        for (int i = 0; keys.Count < s.Merchants; ++i)
        {
            var id = "merchant-" + i;
            var address = Scope.Address(new PaymentProviderKey(id));
            if (s.Name == "collision" && (address.GetHashCode() & 63) != 0) continue;
            keys.Add(new PaymentBinding(address, id, PaymentProviders.Airwallex, id));
        }
        Bindings = keys.ToArray();
        Store = new MemoryStore(Bindings);
        _client = new HttpClient(Http);
        _transport = new DefaultPaymentHttpTransport(_client);
        Gateway = Build();
    }
    public IPaymentGateway Build()
    {
        var builder = new PaymentGatewayBuilder().UseHttpTransport(_transport)
            .AddAirwallex().UseConfigurationStore(Store, new PaymentResolverOptions
            {
                MetadataLifetime = Scenario.Name.StartsWith("strict", StringComparison.Ordinal) ? TimeSpan.Zero : TimeSpan.FromMinutes(5),
                MaxEntries = Scenario.Capacity
            });
        builder.AddOperation(Check);
        return builder.Build();
    }

    public void Prime()
    {
        for (int i = 0; i < Math.Min(Scenario.Capacity, Bindings.Length); i++)
        {
            Touch(Gateway, Bindings[i]);
            if (Checkout) Pay(Bindings[i], -1, i, false).GetAwaiter().GetResult();
        }
        Http.Delay = Scenario.Name == "checkout-io";
        Store.Delay = Scenario.Name == "strict-io";
    }
    public void Reset() { Store.Reads = Store.Loads = Http.Orders = Http.Logins = 0; }
    public void Touch(IPaymentGateway gateway, PaymentBinding b)
    {
        if (!gateway.ExecuteAsync(b, Check, b.ProviderKey).GetAwaiter().GetResult())
            throw new Exception("Wrong merchant");
    }
    public async Task Pay(PaymentBinding b, int worker, int count, bool measured)
    {
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = "order",
            PaymentAttemptId = $"bench-{worker}-{count}-{measured}",
            Amount = Money.Usd(10)
        };
        var choice = await Gateway.ResolveBindingAsync(Scope, b.ProviderKey, request);
        var payment = await Gateway.CreatePaymentAsync(choice);
        if (payment.Identifiers?.Binding != b || payment.Status != PaymentStatus.RequiresAction) throw new Exception("Wrong order or binding");
    }
    public void Dispose() => _client.Dispose();
}

sealed class MemoryStore : IPaymentConfigurationStore
{
    readonly Dictionary<PaymentAddress, (PaymentRegistration Meta, AirwallexConfiguration Config)> rows = new();
    public int Reads, Loads;
    public bool Delay;
    private static async Task<PaymentRegistration?> Delayed(PaymentRegistration value, CancellationToken ct)
    {
        await Task.Delay(10, ct).ConfigureAwait(false);
        return value;
    }
    public MemoryStore(PaymentBinding[] merchants)
    {
        foreach (var b in merchants)
        {
            var options = new AirwallexOptions { ProviderKey = b.ProviderKey, ClientId = b.MerchantId, ApiKey = "fake-" + b.MerchantId };
            rows.Add(b.Address, (new PaymentRegistration(b, 1, MerchantState.Active, AirwallexPaymentProvider.Describe(options)),
                new AirwallexConfiguration(b, 1, options)));
        }
    }
    public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken ct)
    {
        Interlocked.Increment(ref Reads);
        var result = rows[address].Meta;
        return Delay ? Delayed(result, ct) : Task.FromResult<PaymentRegistration?>(result);
    }
    public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long revision, CancellationToken ct)
    {
        Interlocked.Increment(ref Loads);
        var row = rows[binding.Address];
        if (binding != row.Meta.Binding || revision != 1) throw new InvalidOperationException("Wrong store request");
        return Task.FromResult<PaymentConfiguration?>(row.Config);
    }
}

sealed class OfflineHttp : HttpMessageHandler
{
    public int Logins, Orders;
    public bool Delay;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string body;
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/api/v1/authentication/login":
                Interlocked.Increment(ref Logins);
                body = """{"token":"offline","expires_at":"2099-01-01T00:00:00Z"}""";
                break;
            case "/api/v1/pa/payment_intents/create":
                Interlocked.Increment(ref Orders);
                if (Delay) await Task.Delay(10, ct).ConfigureAwait(false);
                body = """{"id":"pi_fake","merchant_order_id":"order","status":"REQUIRES_PAYMENT_METHOD","client_secret":"offline","currency":"USD","amount":10}""";
                break;
            default: throw new InvalidOperationException("Unexpected path");
        }
        return new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
