using System.Net;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Samples;

if (args is ["recover", "momo" or "zalopay", _] or ["refund", "airwallex" or "momo" or "zalopay", _])
{
    var reservation = args[2];
    bool refund = args[0] == "refund";
    void Save(string value)
    {
        using var writer = new StreamWriter(File.Open(reservation, FileMode.CreateNew, FileAccess.Write));
        writer.Write(value);
    }
    switch (Console.ReadLine())
    {
        case "submit":
            if (refund) await RefundRecoverySmoke.Submit(args[1], Save);
            else await VietnamRecoverySmoke.Submit(args[1], Save);
            Console.WriteLine("timeout");
            break;
        case "lookup":
            var saved = File.ReadAllText(reservation);
            if (refund) await RefundRecoverySmoke.Recover(args[1], saved);
            else await VietnamRecoverySmoke.Recover(args[1], saved);
            Console.WriteLine(refund ? "refunded" : "paid");
            break;
    }
    return;
}

if (args is ["capabilities", var settings])
{
    var worker = new CapabilitySmoke(() => File.ReadAllText(settings));
    while (Console.ReadLine() is { } input)
        Console.WriteLine(await worker.ReadAsync(long.Parse(input, System.Globalization.CultureInfo.InvariantCulture)));
    return;
}

if (args is ["airwallex", var paymentDatabase])
{
    await AirwallexWorker.Run(paymentDatabase);
    return;
}

if (args is ["momo", var database])
{
    await MomoWorker.Run(database);
    return;
}

// Test-only process. Each invocation has its own provider cache, tokens and change cursor.
var store = new SqliteAirwallexStore(args[0], (reference, _) => Task.FromResult(reference),
    configurationReplicaPath: args[1]);
var node = args[2];
var scope = new PaymentScope("tenant", true);
var binding = new PaymentBinding(scope.Address(new("shop")), "reg", PaymentProviders.Airwallex, "client");
var handler = new Channel();
using var client = new HttpClient(handler);
var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
    .AddAirwallex().UseConfigurationStore(store, new PaymentResolverOptions
    {
        MaxEntries = 1, MetadataLifetime = args[3] == "strict" ? TimeSpan.Zero : TimeSpan.FromMinutes(5)
    }).Build();

while (Console.ReadLine() is { } command)
{
    int before = handler.Calls;
    string outcome;
    try
    {
        switch (command)
        {
            case "apply":
                outcome = $"cursor-{store.ApplyPendingChanges((IMerchantCacheInvalidator)gateway, node)}";
                break;
            case "evict":
                await gateway.GetRegistrationAsync(scope, new PaymentProviderKey("other"));
                outcome = "evicted";
                break;
            case "read":
                await gateway.GetAirwallexBanksAsync(binding, "bank");
                outcome = handler.Version;
                break;
            default:
                throw new InvalidOperationException("Unexpected cache test command.");
        }
    }
    catch (GlobalPayException ex) { outcome = ex.ProviderErrorCode ?? "error"; }
    Console.WriteLine($"{outcome} {handler.Calls - before}");
}

sealed class Channel : HttpMessageHandler
{
    internal int Calls { get; private set; }
    internal string Version { get; private set; } = "";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        string body;
        if (request.RequestUri!.AbsolutePath == "/api/v1/authentication/login")
        {
            var key = request.Headers.GetValues("x-api-key").Single();
            if (key is not ("v1" or "v2")) throw new InvalidOperationException("Unexpected test key.");
            body = $$"""{"token":"{{key}}"}""";
        }
        else
        {
            Version = request.Headers.Authorization!.Parameter!;
            body = """{"items":[],"has_more":false}""";
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
