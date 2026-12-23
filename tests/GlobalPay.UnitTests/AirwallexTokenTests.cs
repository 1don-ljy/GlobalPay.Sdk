using System.Net;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using Xunit;
using static GlobalPay.UnitTests.RecordedHttpMessageHandler;

namespace GlobalPay.UnitTests;

public sealed class AirwallexTokenTests
{
    private static AirwallexPaymentProvider Provider(HttpClient client) =>
        new(new DefaultPaymentHttpTransport(client), new AirwallexOptions { ClientId = "id", ApiKey = "key" });

    private static readonly QueryPaymentRequest Query = new() { MerchantOrderId = "o", ProviderOrderId = "pi" };

    [Theory]
    [InlineData(401, 2)]
    [InlineData(403, 1)]
    public async Task AuthenticationFailureNeverReplaysPaymentAndOnly401Invalidates(int status, int logins)
    {
        var handler = new RecordedHttpMessageHandler((request, _, _) => request.RequestUri!.AbsolutePath.EndsWith("/login")
            ? JsonResponse("""{"token":"token"}""") : JsonResponse("{}", (HttpStatusCode)status));
        using var client = new HttpClient(handler);
        var provider = Provider(client);
        await Assert.ThrowsAsync<PaymentApiException>(() => provider.CreatePaymentAsync(
            new CreatePaymentRequest { MerchantOrderId = "o", Amount = Money.Usd(10) }));
        Assert.Equal(2, handler.Requests.Count);
        await Assert.ThrowsAsync<PaymentApiException>(() => provider.QueryPaymentAsync(Query));
        Assert.Equal(logins + 2, handler.Requests.Count);
        Assert.Equal(logins, handler.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/login")));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(200)]
    public async Task LoginErrorsNeverExposeRawBodies(int status)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            JsonResponse("""{"code":"credentials_invalid","token":{"secret":"marker"}}""", (HttpStatusCode)status));
        using var client = new HttpClient(handler);
        var ex = await Assert.ThrowsAnyAsync<PaymentApiException>(() => Provider(client).QueryPaymentAsync(Query));
        Assert.Null(ex.RawResponseBody);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain("marker", ex.ToString());
        Assert.Equal(status, ex.HttpStatusCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task LateRejectionCannotEvictTheNewTokenEvenWithIdenticalText()
    {
        var handler = new LateResponse();
        using var client = new HttpClient(handler);
        var provider = Provider(client);
        var stale = provider.QueryPaymentAsync(Query);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Assert.ThrowsAsync<PaymentApiException>(() => provider.QueryPaymentAsync(Query));
            await provider.QueryPaymentAsync(Query);
        }
        finally { handler.Release.TrySetResult(); }
        await Assert.ThrowsAsync<PaymentApiException>(() => stale);
        await provider.QueryPaymentAsync(Query);
        Assert.Equal(2, handler.Logins);
    }

    private sealed class LateResponse : HttpMessageHandler
    {
        public int Logins;
        private int _queries;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login"))
            {
                Interlocked.Increment(ref Logins);
                return JsonResponse("""{"token":"same"}""");
            }
            int n = Interlocked.Increment(ref _queries);
            if (n == 1)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            return n <= 2 ? JsonResponse("{}", HttpStatusCode.Unauthorized) :
                JsonResponse("""{"id":"pi","merchant_order_id":"o","currency":"USD","amount":10,"status":"SUCCEEDED"}""");
        }
    }
}
