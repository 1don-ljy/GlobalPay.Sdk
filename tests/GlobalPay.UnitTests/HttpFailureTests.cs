using System.Diagnostics;
using System.Net;
using GlobalPay.Providers.Momo;
using System.Text.Json;
using System.Text.Json.Serialization;
using GlobalPay.Http;
using Xunit;

namespace GlobalPay.UnitTests;

[JsonSerializable(typeof(JsonElement))]
internal partial class HttpTestJson : JsonSerializerContext { }

public sealed class HttpFailureTests
{
    internal static Task<JsonElement> Send(IPaymentHttpTransport transport, CancellationToken token = default) =>
        transport.SendFormUrlEncodedAsync(PaymentProviders.Momo, new Uri("https://example.org/secret?key=private"),
            new Dictionary<string, string> { ["key"] = "sensitive" }, HttpTestJson.Default.JsonElement, cancellationToken: token);

    [Fact]
    public async Task ThrowingLoggerCannotMaskSuccessOrProtocolOrHttpError()
    {
        var traces = new List<PaymentHttpTrace>();
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            RecordedHttpMessageHandler.JsonResponse("{\"ok\":true}"),
            RecordedHttpMessageHandler.JsonResponse("not json"),
            RecordedHttpMessageHandler.JsonResponse("error", HttpStatusCode.BadGateway)
        });
        using var client = new HttpClient(new RecordedHttpMessageHandler((_, _, _) => responses.Dequeue()));
        var http = new DefaultPaymentHttpTransport(client, new PaymentHttpOptions
        {
            OnRequestCompleted = trace => { traces.Add(trace); throw new InvalidOperationException(); }
        });
        Assert.True((await Send(http)).GetProperty("ok").GetBoolean());
        await Assert.ThrowsAsync<PaymentProtocolException>(() => Send(http));
        var error = await Assert.ThrowsAsync<PaymentApiException>(() => Send(http));
        Assert.Equal(502, error.HttpStatusCode);
        Assert.Equal("HTTP_ERROR", error.ProviderErrorCode);
        Assert.Equal(3, traces.Count);
        Assert.All(traces, trace =>
        {
            Assert.Equal("https://example.org/", trace.RequestUri.AbsoluteUri);
            Assert.NotEmpty(trace.CorrelationId!);
        });
    }

    [Fact]
    public async Task BusinessRejectionsCarryTheHostTraceAndProviderCode()
    {
        using var activity = new Activity("checkout").SetIdFormat(ActivityIdFormat.W3C).Start();
        PaymentHttpTrace? observed = null;
        using var client = new HttpClient(new RecordedHttpMessageHandler((_, _, _) =>
            RecordedHttpMessageHandler.JsonResponse("""{"resultCode":1001,"message":"private"}""")));
        var transport = new DefaultPaymentHttpTransport(client, new PaymentHttpOptions { OnRequestCompleted = t => observed = t });
        var provider = new MomoPaymentProvider(transport, new MomoOptions { PartnerCode = "p", AccessKey = "a", SecretKey = "s" });
        var result = await provider.QueryPaymentAsync(new QueryPaymentRequest { MerchantOrderId = "order" });
        Assert.Equal(PaymentStatus.Failed, result.Status);
        Assert.Equal(activity.TraceId.ToString(), observed?.CorrelationId);
        Assert.Equal("1001", observed?.ProviderCode);
        Assert.DoesNotContain("private", observed.ToString());
    }

    [Fact]
    public async Task TimeoutNetworkFailureAndCallerCancellationAreDistinct()
    {
        using var client = new HttpClient(new BlockingHandler());
        var http = new DefaultPaymentHttpTransport(client, new PaymentHttpOptions { Timeout = TimeSpan.FromMilliseconds(40) });
        var timeout = await Assert.ThrowsAsync<PaymentApiException>(() => Send(http));
        Assert.Equal("TIMEOUT", timeout.ProviderErrorCode);
        using var cancel = new CancellationTokenSource();
        var task = Send(http, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        using var failing = new HttpClient(new RecordedHttpMessageHandler((_, _, _) => throw new HttpRequestException()));
        var network = await Assert.ThrowsAsync<PaymentApiException>(() => Send(new DefaultPaymentHttpTransport(failing)));
        Assert.Equal("NETWORK_ERROR", network.ProviderErrorCode);
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
