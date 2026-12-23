using System.Net;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;
using GlobalPay.Samples;

// A worker pauses inside the HTTP handler so the test can kill it after the claim has committed.
internal sealed class MomoWorker : HttpMessageHandler
{
    internal static async Task Run(string database)
    {
        var store = new SqliteMomoConfirmationStore(database);
        using var http = new HttpClient(new MomoWorker());
        var binding = new PaymentBinding(new PaymentAddress("tenant", false, new("shop")),
            "reg", PaymentProviders.Momo, "partner");
        var gateway = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
            .AddMomo(binding, new MomoOptions
            {
                UseSandbox = false, ProviderKey = binding.ProviderKey, PartnerCode = "partner",
                AccessKey = "a", SecretKey = "s", ConfirmationStore = store
            }).Build();
        var hold = await gateway.QueryPaymentAsync(binding, new QueryPaymentRequest
        {
            MerchantOrderId = "business", ExpectedAmount = Money.Vnd(50000),
            Payment = new PaymentIdentifiers
            {
                Binding = binding, ProviderKey = binding.ProviderKey, MerchantOrderId = "business",
                ProviderOrderId = "order", PaymentAttemptId = "attempt", ProviderRequestId = "create"
            }
        });
        Console.WriteLine("ready");
        var action = Enum.Parse<MomoConfirmationAction>(Console.ReadLine()!);
        try
        {
            await gateway.ConfirmMomoPaymentAsync(binding, new MomoConfirmationRequest
            {
                Authorization = hold, Action = action, RequestId = "decision-" + action
            });
        }
        catch (GlobalPayException ex) when (ex.ProviderErrorCode == "MOMO_CONFIRMATION_RESERVED")
        {
            var saved = store.Find(binding, "order")!.Value;
            Console.WriteLine($"blocked {saved.Decision.RequestId} {saved.Status}");
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri!.AbsolutePath == "/v2/gateway/api/query")
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"orderId":"order","amount":50000,"transId":77,"resultCode":9000}""")
            };
        if (request.RequestUri.AbsolutePath != "/v2/gateway/api/confirm") throw new InvalidOperationException();
        Console.WriteLine("sent");
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException();
    }
}
