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
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    public string UserAgent { get; set; } = "GlobalPay-DotNet-Sdk/1.0";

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
    TimeSpan Elapsed);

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
/// Automatically manages connection pooling and DNS refresh on both .NET 8+ (SocketsHttpHandler) and .NET Framework 4.6.2.
/// </summary>
public sealed class DefaultPaymentHttpTransport : IPaymentHttpTransport
{
    private static readonly Lazy<HttpClient> SharedFallbackClient = new(CreatePooledHttpClient, isThreadSafe: true);

    private readonly HttpClient _httpClient;
    private readonly PaymentHttpOptions _options;

    public DefaultPaymentHttpTransport(HttpClient? httpClient = null, PaymentHttpOptions? options = null)
    {
        _options = options ?? new PaymentHttpOptions();
        _httpClient = httpClient ?? SharedFallbackClient.Value;
    }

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
        var startTime = DateTimeOffset.UtcNow;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_options.Timeout);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new PaymentApiException(
                $"HTTP transport failed while calling provider '{providerKey}' at '{request.RequestUri}'.",
                providerKey,
                httpStatusCode: 0,
                innerException: ex);
        }

        using (response)
        {
            string rawBody = response.Content is null
                ? string.Empty
                : await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            var elapsed = DateTimeOffset.UtcNow - startTime;
            _options.OnRequestCompleted?.Invoke(new PaymentHttpTrace(
                providerKey,
                request.Method.Method,
                request.RequestUri!,
                (int)response.StatusCode,
                elapsed));

            if (!response.IsSuccessStatusCode)
            {
                throw new PaymentApiException(
                    $"Provider '{providerKey}' returned non-success HTTP {(int)response.StatusCode} ({response.StatusCode}).",
                    providerKey,
                    (int)response.StatusCode,
                    rawResponseBody: rawBody);
            }

            if (string.IsNullOrWhiteSpace(rawBody))
            {
                throw new PaymentApiException(
                    $"Provider '{providerKey}' returned an empty response body.",
                    providerKey,
                    (int)response.StatusCode);
            }

            try
            {
                TResponse? result = JsonSerializer.Deserialize(rawBody, responseTypeInfo);
                return result ?? throw new PaymentApiException(
                    $"Provider '{providerKey}' deserialized response to null.",
                    providerKey,
                    (int)response.StatusCode,
                    rawResponseBody: rawBody);
            }
            catch (JsonException jsonEx)
            {
                throw new PaymentApiException(
                    $"Failed to deserialize response from provider '{providerKey}'.",
                    providerKey,
                    (int)response.StatusCode,
                    rawResponseBody: rawBody,
                    innerException: jsonEx);
            }
        }
    }

    private static HttpClient CreatePooledHttpClient()
    {
#if NET8_0_OR_GREATER
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            MaxConnectionsPerServer = 128,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        return new HttpClient(handler, disposeHandler: true);
#else
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        return new HttpClient(handler, disposeHandler: true);
#endif
    }
}
