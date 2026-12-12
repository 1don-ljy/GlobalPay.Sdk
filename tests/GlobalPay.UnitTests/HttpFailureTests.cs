using System.Net;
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
