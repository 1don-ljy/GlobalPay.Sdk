using System.Net;
using System.Text;
using GlobalPay.Http;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class HttpResponseLimitTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task DefaultLimitAppliesToUntrustedLengthAndDoesNotKeepAnOversizedBody(HttpStatusCode status)
    {
        const int limit = 1024 * 1024;
        var stream = new ShortReads(Encoding.UTF8.GetBytes("{}" + new string(' ', limit + 128)), 8192);
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            new HttpResponseMessage(status) { Content = new StreamContent(stream) });
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<PaymentApiException>(() => HttpFailureTests.Send(new DefaultPaymentHttpTransport(client)));
        Assert.Equal("RESPONSE_TOO_LARGE", error.ProviderErrorCode);
        Assert.Equal((int)status, error.HttpStatusCode);
        Assert.Null(error.RawResponseBody);
        Assert.Equal(limit + 1, stream.Consumed);
        Assert.True(stream.Closed);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void InvalidLimitsAreRejected(int limit) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentHttpOptions { MaxResponseBytes = limit });

    [Theory]
    [InlineData(1000L, 0)]
    [InlineData(1L, 6)]
    [InlineData(null, 6)]
    public async Task HandlesLargeSmallAndMissingContentLengthWithoutLeakingATruncatedError(long? declared, int read)
    {
        var stream = new ShortReads(Encoding.UTF8.GetBytes("secret response"), 2);
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentLength = declared;
            response.Headers.TransferEncodingChunked = declared == null;
            return response;
        });
        using var client = new HttpClient(handler);
        PaymentHttpTrace? trace = null;
        var transport = new DefaultPaymentHttpTransport(client, new PaymentHttpOptions
        {
            MaxResponseBytes = 5, OnRequestCompleted = t => trace = t
        });
        var error = await Assert.ThrowsAsync<PaymentApiException>(() => transport.SendJsonAsync<object, System.Text.Json.JsonElement>(
            PaymentProviders.Momo, HttpMethod.Get, new Uri("https://example.org/private"), null, null, HttpTestJson.Default.JsonElement));
        Assert.Equal("RESPONSE_TOO_LARGE", error.ProviderErrorCode);
        Assert.Equal(503, trace?.StatusCode);
        Assert.Equal(error.ProviderErrorCode, trace?.ProviderCode);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Null(error.RawResponseBody);
        Assert.Equal(read, stream.Consumed);
        Assert.True(stream.Closed);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LimitIsInBytesAndExactLengthPreservesEncodingAndBom(bool charset)
    {
        string json = """{"ref":"支付"}""";
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(json)).ToArray();
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
        {
            var content = new StreamContent(new ShortReads(bytes, 1));
            if (charset) content.Headers.ContentType = new("application/json") { CharSet = "utf-16" };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var client = new HttpClient(handler);
        var options = new PaymentHttpOptions { MaxResponseBytes = bytes.Length };
        var transport = new DefaultPaymentHttpTransport(client, options);
        var result = await HttpFailureTests.Send(transport);
        Assert.Equal("支付", result.GetProperty("ref").GetString());
        options.MaxResponseBytes--;
        var error = await Assert.ThrowsAsync<PaymentApiException>(() => HttpFailureTests.Send(transport));
        Assert.Equal("RESPONSE_TOO_LARGE", error.ProviderErrorCode);
    }

    [Fact]
    public async Task ChunkedGzipOnLoopbackIsLimitedAfterDecompression()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = stop.Token;
        async Task Reply()
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var network = peer.GetStream();
            using var headers = new StreamReader(network, Encoding.ASCII, leaveOpen: true);
            while (await headers.ReadLineAsync(token) is { Length: > 0 }) { }
            using var bytes = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(bytes, System.IO.Compression.CompressionMode.Compress, true))
                gzip.Write(Encoding.UTF8.GetBytes("{}" + new string(' ', 4096)));
            Assert.True(bytes.Length < 128);
            var start = "HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n";
            await network.WriteAsync(Encoding.ASCII.GetBytes(start + $"{bytes.Length:X}\r\n"), token);
            await network.WriteAsync(bytes.ToArray(), token);
            await network.WriteAsync(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n"), token);
        }

        var reply = Reply();
        using var handler = Assert.IsType<SocketsHttpHandler>(DefaultPaymentHttpTransport.CreatePooledHandler());
        handler.UseProxy = false;
        using var client = new HttpClient(handler);
        var transport = new DefaultPaymentHttpTransport(client, new PaymentHttpOptions { MaxResponseBytes = 128 });
        var error = await Assert.ThrowsAsync<PaymentApiException>(() => transport.SendJsonAsync<object, System.Text.Json.JsonElement>(
            PaymentProviders.Momo, HttpMethod.Get, new Uri($"http://{listener.LocalEndpoint}/"), null, null,
            HttpTestJson.Default.JsonElement, cancellationToken: token));
        await reply;
        Assert.Equal("RESPONSE_TOO_LARGE", error.ProviderErrorCode);
        Assert.Null(error.RawResponseBody);
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("client")]
    [InlineData("transport")]
    public async Task CancellationAndBothTimeoutsStillApplyAfterHeaders(string source)
    {
        var stream = new BlockedRead();
        var handler = new RecordedHttpMessageHandler((_, _, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        using var client = new HttpClient(handler);
        using var cancel = new CancellationTokenSource();
        var timeout = TimeSpan.FromMilliseconds(150);
        if (source == "client") client.Timeout = timeout;
        PaymentHttpTrace? trace = null;
        var options = new PaymentHttpOptions
        {
            MaxResponseBytes = 128, Timeout = source == "transport" ? timeout : TimeSpan.FromSeconds(10),
            OnRequestCompleted = t => trace = t
        };
        var pending = HttpFailureTests.Send(new DefaultPaymentHttpTransport(client, options), cancel.Token);
        await stream.Reading.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (source == "caller")
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal("CANCELLED", trace?.ProviderCode);
        }
        else
        {
            var error = await Assert.ThrowsAsync<PaymentApiException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal("TIMEOUT", error.ProviderErrorCode);
            Assert.Equal("TIMEOUT", trace?.ProviderCode);
        }
        Assert.Equal(200, trace?.StatusCode);
        Assert.True(stream.Closed);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SmallerClientLimitAndConcurrentResponseBudgetsAreRespected()
    {
        int calls = 0;
        using var client = new HttpClient(new ParallelResponses(() => Interlocked.Increment(ref calls)))
            { MaxResponseContentBufferSize = 2 };
        var transport = new DefaultPaymentHttpTransport(client, new PaymentHttpOptions { MaxResponseBytes = 10 });
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(async _ =>
        {
            try { await HttpFailureTests.Send(transport); return "ok"; }
            catch (PaymentApiException error) { return error.ProviderErrorCode; }
        }));
        Assert.Equal(16, results.Count(result => result == "ok"));
        Assert.Equal(16, results.Count(result => result == "RESPONSE_TOO_LARGE"));
        Assert.Equal(32, calls);
    }

    private sealed class ParallelResponses(Func<int> next) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Yield();
            return RecordedHttpMessageHandler.JsonResponse(next() % 2 == 0 ? "{}" : "{} ");
        }
    }

    private sealed class BlockedRead() : ShortReads(Array.Empty<byte>(), 1)
    {
        public readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Reading.TrySetResult();
            return _blocked.Task; // Simulate a legacy stream that ignores the token and only unblocks on close.
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            _blocked.TrySetException(new ObjectDisposedException("stream"));
        }
    }

    private class ShortReads(byte[] bytes, int chunkSize) : Stream
    {
        public int Consumed { get; private set; }
        public bool Closed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Length => throw new NotSupportedException();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = Math.Min(chunkSize, Math.Min(count, bytes.Length - Consumed));
            Array.Copy(bytes, Consumed, buffer, offset, read);
            Consumed += read;
            return read;
        }
        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }
    }
}
