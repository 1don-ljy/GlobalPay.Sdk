using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace GlobalPay.Http;

/// <summary>
/// Options for the unified HTTP transport layer.
/// </summary>
public sealed class PaymentHttpOptions
{
    /// <summary>Fixed registrations may explicitly trust an HTTPS API origin or path prefix.</summary>
    public static void ValidateCustomBaseUrl(string? value)
    {
        if (value == null) return;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Configure an absolute HTTPS payment API base URL without credentials, query or fragment.", nameof(value));
    }

    private int _maxResponseBytes = 1024 * 1024;

    /// <summary>Maximum bytes read per response, including HTTP errors, after handler decompression. Default 1 MiB.</summary>
    public int MaxResponseBytes
    {
        get => _maxResponseBytes;
        set => _maxResponseBytes = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(MaxResponseBytes));
    }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    public string UserAgent { get; set; } = "GlobalPay-DotNet-Sdk/2.0";

    /// <summary>
    /// Optional hook for structured logging / diagnostics without taking a hard dependency on ILogger.
    /// </summary>
    public Action<PaymentHttpTrace>? OnRequestCompleted { get; set; }
}

/// <summary>
/// Diagnostic trace record emitted after each HTTP call.
/// </summary>
public readonly record struct PaymentHttpTrace(
    PaymentProviderKey ProviderKey,
    string HttpMethod,
    Uri RequestUri,
    int StatusCode,
    TimeSpan Elapsed)
{
    public string? CorrelationId { get; init; }
    public string? ProviderCode { get; init; }
}

/// <summary>Opt-in channel status for diagnostics. Do not include payloads or credentials.</summary>
public interface IPaymentResponseDiagnostics
{
    string? ProviderCode { get; }
}

/// <summary>
/// Unified HTTP transport contract shared by all payment providers.
/// Enforces AOT-safe source-generated JSON serialization (<see cref="JsonTypeInfo{T}"/>) and pooled connections.
/// </summary>
public interface IPaymentHttpTransport
{
    Task<TResponse> SendJsonAsync<TRequest, TResponse>(
        PaymentProviderKey providerKey,
        HttpMethod method,
        Uri uri,
        TRequest? requestBody,
        JsonTypeInfo<TRequest>? requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default);

    Task<TResponse> SendFormUrlEncodedAsync<TResponse>(
        PaymentProviderKey providerKey,
        Uri uri,
        IReadOnlyDictionary<string, string> formFields,
        JsonTypeInfo<TResponse> responseTypeInfo,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default cross-framework implementation of <see cref="IPaymentHttpTransport"/>.
/// Uses pooled connections. On .NET Framework the host controls endpoint connection leases.
/// </summary>
public sealed class DefaultPaymentHttpTransport : IPaymentHttpTransport
{
    private static readonly Lazy<HttpClient> SharedFallbackClient = new(CreatePooledHttpClient, isThreadSafe: true);

    private readonly HttpClient? _httpClient;
    private readonly Func<HttpClient>? _createClient;
    private readonly PaymentHttpOptions _options;

    public DefaultPaymentHttpTransport(HttpClient? httpClient = null, PaymentHttpOptions? options = null)
    {
        _options = options ?? new PaymentHttpOptions();
        _httpClient = httpClient ?? SharedFallbackClient.Value;
    }

    private DefaultPaymentHttpTransport(PaymentHttpOptions options, Func<HttpClient> createClient)
    {
        _options = options;
        _createClient = createClient ?? throw new ArgumentNullException(nameof(createClient));
    }

    /// <summary>Creates and disposes a short-lived client per request. The factory owns the underlying handler pool.</summary>
    public static DefaultPaymentHttpTransport FromClientFactory(Func<HttpClient> createClient, PaymentHttpOptions? options = null)
        => new(options ?? new PaymentHttpOptions(), createClient);

    public async Task<TResponse> SendJsonAsync<TRequest, TResponse>(
        PaymentProviderKey providerKey,
        HttpMethod method,
        Uri uri,
        TRequest? requestBody,
        JsonTypeInfo<TRequest>? requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (requestBody is not null && requestTypeInfo is not null)
        {
            string jsonPayload = JsonSerializer.Serialize(requestBody, requestTypeInfo);
            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
        }
        else if (method == HttpMethod.Post || method == HttpMethod.Put)
        {
            request.Content = new StringContent(string.Empty, Encoding.UTF8, "application/json");
        }

        ApplyHeaders(request, headers);
        return await ExecuteAndDeserializeAsync(providerKey, request, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TResponse> SendFormUrlEncodedAsync<TResponse>(
        PaymentProviderKey providerKey,
        Uri uri,
        IReadOnlyDictionary<string, string> formFields,
        JsonTypeInfo<TResponse> responseTypeInfo,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new FormUrlEncodedContent(formFields)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        ApplyHeaders(request, headers);
        return await ExecuteAndDeserializeAsync(providerKey, request, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (!string.IsNullOrWhiteSpace(_options.UserAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);
        }

        if (headers is null)
        {
            return;
        }

        foreach (var kvp in headers)
        {
            if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value is not null)
            {
                request.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
            }
        }
    }

    private async Task<TResponse> ExecuteAndDeserializeAsync<TResponse>(
        PaymentProviderKey providerKey,
        HttpRequestMessage request,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
#if NET8_0_OR_GREATER
        string? correlation = Activity.Current?.TraceId.ToString();
#else
        string? correlation = null;
#endif
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int status = 0;
        string? code = null;
        TResponse? result = default;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var ownedClient = _createClient?.Invoke();
            var client = ownedClient ?? _httpClient!;
            // Headers-only completion ends HttpClient's timer early. Keep the shorter deadline through the body.
            var timeout = _options.Timeout;
            if (client.Timeout != Timeout.InfiniteTimeSpan && (timeout == Timeout.InfiniteTimeSpan || client.Timeout < timeout))
                timeout = client.Timeout;
            cts.CancelAfter(timeout);
            int limit = (int)Math.Min(client.MaxResponseContentBufferSize, _options.MaxResponseBytes);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            status = (int)response.StatusCode;
            var body = response.Content == null ? string.Empty :
                await ReadBoundedAsync(response.Content, limit, cts.Token).ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();
            if (body == null)
            {
                code = "RESPONSE_TOO_LARGE";
                throw new PaymentApiException($"Response from '{providerKey}' exceeded {limit} bytes.", providerKey, status, code);
            }
            if (!response.IsSuccessStatusCode)
            {
                code = "HTTP_ERROR";
                throw new PaymentApiException($"Provider '{providerKey}' returned HTTP {status}.", providerKey, status, code, body);
            }

            try
            {
                result = JsonSerializer.Deserialize(body, responseTypeInfo);
                if (result is null) throw new JsonException("Expected a non-null response.");
                return result;
            }
            catch (JsonException ex)
            {
                code = "INVALID_RESPONSE";
                throw new PaymentProtocolException($"Invalid response from '{providerKey}'.", providerKey, ex, status, body);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            code = "CANCELLED";
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or HttpRequestException or IOException
            or WebException or System.Net.Sockets.SocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            code = cts.IsCancellationRequested || ex is OperationCanceledException or TimeoutException or
                WebException { Status: WebExceptionStatus.Timeout } or
                System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut }
                ? "TIMEOUT" : "NETWORK_ERROR";
            throw new PaymentApiException($"HTTP transport failed for '{providerKey}' ({code}).", providerKey, status, code, innerException: ex);
        }
        finally
        {
            if (_options.OnRequestCompleted is { } trace)
            {
                try
                {
                    // Only expose the origin. Query strings and path segments can contain sensitive identifiers.
                    var uri = request.RequestUri!;
                    var origin = new UriBuilder(uri.Scheme, uri.Host, uri.Port).Uri;
                    trace(new PaymentHttpTrace(providerKey, request.Method.Method, origin, status, timer.Elapsed)
                    {
                        CorrelationId = correlation ?? Guid.NewGuid().ToString("N"),
                        ProviderCode = code ?? (result as IPaymentResponseDiagnostics)?.ProviderCode
                    });
                }
                catch (Exception)
                {
                    // Observability must never change the result of a financial operation.
                }
            }
        }
    }

    // Null means the limit was exceeded. Do not decode, deserialize or retain a prefix on this path.
    private static async Task<string?> ReadBoundedAsync(HttpContent content, int limit, CancellationToken token)
    {
        long? declared = content.Headers.ContentLength;
        if (declared > limit) return null;
#if NET8_0_OR_GREATER
        var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
#else
        var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
        // A legacy response stream may not interrupt an outstanding read on token cancellation.
        // The response owns the stream and disposes it on every exit.
        using var stop = token.Register(() =>
        {
            try { stream.Dispose(); }
            catch (Exception) { /* The original cancellation takes precedence. */ }
        });
        var bytes = new byte[(int)Math.Min(Math.Min(8192, limit), (declared ?? 8191) + 1)];
        int count = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (count == limit)
                {
                    if (await stream.ReadAsync(new byte[1], 0, 1, token).ConfigureAwait(false) != 0) return null;
                    break;
                }
                if (count == bytes.Length) Array.Resize(ref bytes, (int)Math.Min(limit, 2L * count));
                int read = await stream.ReadAsync(bytes, count, bytes.Length - count, token).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is IOException or ObjectDisposedException or HttpRequestException)
        {
            throw new OperationCanceledException("Response read cancelled.", ex, token);
        }

        token.ThrowIfCancellationRequested();
        // Keep HttpContent's charset and BOM handling on all target frameworks.
        using var bounded = new ByteArrayContent(bytes, 0, count);
        bounded.Headers.ContentType = content.Headers.ContentType;
        return await bounded.ReadAsStringAsync().ConfigureAwait(false);
    }

    private static HttpClient CreatePooledHttpClient() =>
        new(CreatePooledHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    internal static HttpMessageHandler CreatePooledHandler()
    {
#if NET8_0_OR_GREATER
        return new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            MaxConnectionsPerServer = 128,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
#else
        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
#endif
    }
}
