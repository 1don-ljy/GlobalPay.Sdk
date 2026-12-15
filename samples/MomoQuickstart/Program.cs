using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using GlobalPay;
using GlobalPay.Http;

// This offline demo reconciles one authorized attempt. It never replays a payment.
var path = args.Length == 0 ? Path.Combine(AppContext.BaseDirectory, "attempt.json") : args[0];
var saved = File.Exists(path)
    ? JsonSerializer.Deserialize(File.ReadAllBytes(path), SampleJson.Default.SavedPayment)
        ?? throw new InvalidDataException("Invalid saved payment.")
    : null;
var mock = new MomoHandler(path, saved != null);
using var http = new HttpClient(mock);
var gateway = Examples.SingleMomo(name => "demo-" + name,
    "https://example.invalid/ipn", "https://example.invalid/return", new DefaultPaymentHttpTransport(http));

var result = await Examples.CheckoutAsync(gateway, "ORDER001", "PAY001", Money.Vnd(50000),
    saved, TryReserveAsync, CancellationToken.None);
if (mock.Calls != 1 || result.Status != (saved == null ? PaymentStatus.RequiresAction : PaymentStatus.Succeeded) ||
    (saved != null && result.Identifiers?.ProviderTransactionId != "77"))
    throw new InvalidOperationException("Unexpected checkout outcome.");
Console.WriteLine($"{(saved == null ? "CREATE" : "QUERY")} {result.Status} {path}");

async Task<bool> TryReserveAsync(PaymentSelection choice, SavedPayment row, CancellationToken ct)
{
    if (saved != null || string.IsNullOrEmpty(choice.Request.SelectionFingerprint))
        throw new InvalidOperationException("Expected one prepared attempt.");

    // Publish a complete query record without replacing a concurrent winner.
    // A real host commits its order, terms and reservation in one transaction.
    string temp = path + "." + Guid.NewGuid().ToString("N");
    try
    {
        await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(row, SampleJson.Default.SavedPayment), ct);
        File.Move(temp, path);
        return true;
    }
    catch (IOException) when (File.Exists(path)) { return false; }
    finally { File.Delete(temp); }
}

[JsonSerializable(typeof(SavedPayment))]
internal partial class SampleJson : JsonSerializerContext { }

internal sealed class MomoHandler(string path, bool query) : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
    {
        string operation = query ? "query" : "create";
        if (++Calls != 1 || !File.Exists(path) || message.Method != HttpMethod.Post ||
            message.RequestUri?.AbsolutePath != "/v2/gateway/api/" + operation)
            throw new InvalidOperationException("Expected one request after reservation.");

        using var json = JsonDocument.Parse(await message.Content!.ReadAsByteArrayAsync(ct));
        var body = json.RootElement;
        if (body.GetProperty("orderId").GetString() != "PAY001" ||
            body.GetProperty("partnerCode").GetString() != "demo-partner-code" ||
            (!query && (body.GetProperty("amount").GetInt64() != 50000 ||
                !body.GetProperty("autoCapture").GetBoolean() || body.GetProperty("requestId").GetString() != "PAY001")))
            throw new InvalidOperationException("Unexpected MoMo payment terms.");

        const string created = """{"resultCode":0,"orderId":"PAY001","requestId":"PAY001","amount":50000,"payUrl":"https://example.invalid/pay"}""";
        const string paid = """{"resultCode":0,"orderId":"PAY001","amount":50000,"transId":77}""";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(query ? paid : created, Encoding.UTF8, "application/json")
        };
    }
}
