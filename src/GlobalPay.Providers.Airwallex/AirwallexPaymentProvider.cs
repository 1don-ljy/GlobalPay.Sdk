using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex.Models;
using GlobalPay.Security;

namespace GlobalPay.Providers.Airwallex;

/// <summary>
/// Official-spec Airwallex payment provider implementation.
/// Features automatic OAuth2 bearer token caching & refresh, PaymentIntents API, Refunds API,
/// dynamic PaymentMethodTypes & Banks query APIs, and HMAC-SHA256 webhook verification (x-timestamp + raw body).
/// </summary>
public sealed class AirwallexPaymentProvider : IAirwallexPaymentProvider
{
    public const string TimestampHeaderName = "x-timestamp";
    public const string SignatureHeaderName = "x-signature";

    private readonly IPaymentHttpTransport _transport;
    private readonly AirwallexOptions _options;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _cachedBearerToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public PaymentProviderKey ProviderKey => _options.ProviderKey;
    public PaymentProviderDescriptor Descriptor { get; }

    public AirwallexPaymentProvider(IPaymentHttpTransport transport, AirwallexOptions options)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        Descriptor = new PaymentProviderDescriptor
        {
            ProviderKey = _options.ProviderKey,
            DisplayName = "Airwallex Global Payments",
            Priority = _options.Priority,
            SupportedCountries = new[] { "US", "GB", "SG", "HK", "AU", "EU", "VN", "JP" },
            SupportedCurrencies = new[]
            {
                Currency.USD, Currency.EUR, Currency.GBP, Currency.HKD,
                Currency.SGD, Currency.AUD, Currency.CNY, Currency.VND, Currency.JPY
            },
            SupportedMethods = new[]
            {
                PaymentMethodType.Card,
                PaymentMethodType.RedirectGateway,
                PaymentMethodType.Wallet,
                PaymentMethodType.QrCode,
                PaymentMethodType.BankTransfer
            },
            SupportedWalletBrands = new[] { "applepay", "googlepay", "alipay", "wechatpay" }
        };
    }

    public async Task<PaymentResult> CreatePaymentAsync(
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.Amount.EnsurePositive();

        string token = await GetValidBearerTokenAsync(cancellationToken).ConfigureAwait(false);
        string requestId = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : request.IdempotencyKey!;

        var awxOptions = request.ProviderOptions as AirwallexPaymentOptions;

        var payload = new AirwallexCreateIntentRequest
        {
            RequestId = requestId,
            Amount = request.Amount.Amount,
            Currency = request.Amount.Currency.Code,
            MerchantOrderId = request.MerchantOrderId,
            Descriptor = awxOptions?.StatementDescriptor ?? (string.IsNullOrWhiteSpace(request.Description) ? null : request.Description),
            ReturnUrl = request.ReturnUrl,
            CustomerId = request.CustomerId,
            Metadata = CopyMetadata(request.Metadata)
        };

        var headers = BuildAuthHeaders(token, awxOptions?.OnBehalfOfAccountId);
        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/api/v1/pa/payment_intents/create");

        var response = await _transport.SendJsonAsync(
            ProviderKey,
            HttpMethod.Post,
            uri,
            payload,
            AirwallexJsonContext.Default.AirwallexCreateIntentRequest,
            AirwallexJsonContext.Default.AirwallexPaymentIntentResponse,
            headers,
            cancellationToken).ConfigureAwait(false);

        return MapToPaymentResult(response);
    }

    public async Task<PaymentResult> QueryPaymentAsync(
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.ProviderTransactionId))
        {
            throw new ArgumentException("Airwallex QueryPaymentAsync requires ProviderTransactionId (PaymentIntent ID).", nameof(request));
        }

        string token = await GetValidBearerTokenAsync(cancellationToken).ConfigureAwait(false);
        var headers = BuildAuthHeaders(token, null);
        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/api/v1/pa/payment_intents/{Uri.EscapeDataString(request.ProviderTransactionId!)}");

        var response = await _transport.SendJsonAsync<AirwallexCreateIntentRequest, AirwallexPaymentIntentResponse>(
            ProviderKey,
            HttpMethod.Get,
            uri,
            requestBody: null,
            requestTypeInfo: null,
            AirwallexJsonContext.Default.AirwallexPaymentIntentResponse,
            headers,
            cancellationToken).ConfigureAwait(false);

        return MapToPaymentResult(response, fallbackMerchantOrderId: request.MerchantOrderId);
    }

    public async Task<RefundResult> RefundAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.RefundAmount.EnsurePositive();
        if (string.IsNullOrWhiteSpace(request.ProviderTransactionId))
        {
            throw new ArgumentException("Airwallex RefundAsync requires ProviderTransactionId (PaymentIntent ID).", nameof(request));
        }

        string token = await GetValidBearerTokenAsync(cancellationToken).ConfigureAwait(false);
        string requestId = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.MerchantRefundId
            : request.IdempotencyKey!;

        var payload = new AirwallexCreateRefundRequest
        {
            RequestId = requestId,
            PaymentIntentId = request.ProviderTransactionId!,
            Amount = request.RefundAmount.Amount,
            Reason = request.Reason,
            Metadata = new Dictionary<string, string>
            {
                ["merchant_order_id"] = request.MerchantOrderId,
                ["merchant_refund_id"] = request.MerchantRefundId
            }
        };

        var headers = BuildAuthHeaders(token, null);
        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/api/v1/pa/refunds/create");

        var response = await _transport.SendJsonAsync(
            ProviderKey,
            HttpMethod.Post,
            uri,
            payload,
            AirwallexJsonContext.Default.AirwallexCreateRefundRequest,
            AirwallexJsonContext.Default.AirwallexRefundResponse,
            headers,
            cancellationToken).ConfigureAwait(false);

        return new RefundResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = request.MerchantOrderId,
            MerchantRefundId = request.MerchantRefundId,
            ProviderRefundId = response.Id,
            RefundAmount = new Money(response.Amount, new Currency(response.Currency)),
            Status = MapRefundStatus(response.Status),
            RawStatusCode = response.Status
        };
    }

    public bool CanHandleWebhook(WebhookRawContext context)
    {
        if (context is null) return false;
        return context.TryGetHeader(SignatureHeaderName, out _) &&
               context.TryGetHeader(TimestampHeaderName, out _);
    }

    public async Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(
        AvailablePaymentMethodsQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        query ??= new AvailablePaymentMethodsQuery();

        var sb = new StringBuilder("/api/v1/pa/config/payment_method_types?__resources=true");
        if (query.ActiveOnly)
        {
            sb.Append("&active=true");
        }
        if (!string.IsNullOrWhiteSpace(query.TransactionMode))
        {
            sb.Append("&transaction_mode=").Append(Uri.EscapeDataString(query.TransactionMode));
        }
        if (query.TransactionCurrency.HasValue && !string.IsNullOrEmpty(query.TransactionCurrency.Value.Code))
        {
            sb.Append("&transaction_currency=").Append(Uri.EscapeDataString(query.TransactionCurrency.Value.Code));
        }
        if (!string.IsNullOrWhiteSpace(query.CountryCode))
        {
            sb.Append("&country_code=").Append(Uri.EscapeDataString(query.CountryCode!));
        }

        var response = await SendAuthenticatedAsync<AirwallexCreateIntentRequest, AirwallexPaymentMethodTypesPageResponse>(
            HttpMethod.Get,
            sb.ToString(),
            requestBody: null,
            requestTypeInfo: null,
            AirwallexJsonContext.Default.AirwallexPaymentMethodTypesPageResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (response.Items is null || response.Items.Count == 0)
        {
            return Array.Empty<AvailablePaymentMethod>();
        }

        var list = new List<AvailablePaymentMethod>(response.Items.Count);
        foreach (var item in response.Items)
        {
            if (query.ActiveOnly && !item.Active)
            {
                continue;
            }

            var currencies = new List<Currency>();
            if (item.TransactionCurrencies is not null)
            {
                foreach (var code in item.TransactionCurrencies)
                {
                    if (!string.IsNullOrWhiteSpace(code) && code.Trim().Length == 3)
                    {
                        currencies.Add(new Currency(code));
                    }
                }
            }

            list.Add(new AvailablePaymentMethod
            {
                ProviderKey = ProviderKey,
                MethodCode = item.Name,
                DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName!,
                Category = InferMethodCategory(item.Name, item.Flows),
                TransactionMode = string.IsNullOrWhiteSpace(item.TransactionMode) ? "oneoff" : item.TransactionMode!,
                Flows = item.Flows is not null ? item.Flows.ToArray() : Array.Empty<string>(),
                SupportedCurrencies = currencies,
                SupportedCountries = item.CountryCodes is not null ? item.CountryCodes.ToArray() : Array.Empty<string>(),
                HasBankList = item.Resources?.HasSchema ?? false,
                LogoUrl = item.Resources?.Logos?.Svg ?? item.Resources?.Logos?.Png,
                IsActive = item.Active
            });
        }

        return list;
    }

    public async Task<IReadOnlyList<AirwallexBankInfo>> GetAvailableBanksAsync(
        string paymentMethodType,
        string? countryCode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(paymentMethodType))
        {
            throw new ArgumentException("paymentMethodType is required.", nameof(paymentMethodType));
        }

        var sb = new StringBuilder("/api/v1/pa/config/banks?__resources=true&payment_method_type=")
            .Append(Uri.EscapeDataString(paymentMethodType));

        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            sb.Append("&country_code=").Append(Uri.EscapeDataString(countryCode!));
        }

        var response = await SendAuthenticatedAsync<AirwallexCreateIntentRequest, AirwallexBanksPageResponse>(
            HttpMethod.Get,
            sb.ToString(),
            requestBody: null,
            requestTypeInfo: null,
            AirwallexJsonContext.Default.AirwallexBanksPageResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (response.Items is null || response.Items.Count == 0)
        {
            return Array.Empty<AirwallexBankInfo>();
        }

        var banks = new List<AirwallexBankInfo>(response.Items.Count);
        foreach (var item in response.Items)
        {
            banks.Add(new AirwallexBankInfo
            {
                BankName = item.BankName,
                DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.BankName : item.DisplayName!,
                LogoUrl = item.Resources?.Logos?.Svg ?? item.Resources?.Logos?.Png
            });
        }

        return banks;
    }

    public async Task<TResponse> SendAuthenticatedAsync<TRequest, TResponse>(
        HttpMethod method,
        string relativePathAndQuery,
        TRequest? requestBody,
        JsonTypeInfo<TRequest>? requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        string? onBehalfOfAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(relativePathAndQuery))
        {
            throw new ArgumentException("relativePathAndQuery cannot be null or whitespace.", nameof(relativePathAndQuery));
        }

        string token = await GetValidBearerTokenAsync(cancellationToken).ConfigureAwait(false);
        var headers = BuildAuthHeaders(token, onBehalfOfAccountId);
        string path = relativePathAndQuery.StartsWith("/", StringComparison.Ordinal)
            ? relativePathAndQuery
            : "/" + relativePathAndQuery;
        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}{path}");

        return await _transport.SendJsonAsync(
            ProviderKey,
            method,
            uri,
            requestBody,
            requestTypeInfo,
            responseTypeInfo,
            headers,
            cancellationToken).ConfigureAwait(false);
    }

    private static PaymentMethodType InferMethodCategory(string methodName, List<string>? flows)
    {
        string lower = methodName.ToLowerInvariant();
        if (lower == "card" || lower.Contains("card"))
        {
            return PaymentMethodType.Card;
        }
        if (lower.Contains("bank") || lower == "fpx" || lower == "ach" || lower == "sepa")
        {
            return PaymentMethodType.BankTransfer;
        }
        if (flows is not null && flows.Contains("qrcode"))
        {
            return PaymentMethodType.QrCode;
        }
        return PaymentMethodType.Wallet;
    }

    public Task<WebhookEvent> VerifyAndParseWebhookAsync(
        WebhookRawContext context,
        CancellationToken cancellationToken = default)
    {
        if (context is null) throw new ArgumentNullException(nameof(context));

        if (!context.TryGetHeader(TimestampHeaderName, out string timestamp) ||
            !context.TryGetHeader(SignatureHeaderName, out string signature))
        {
            throw new WebhookSignatureException(
                "Missing required Airwallex webhook headers 'x-timestamp' or 'x-signature'.",
                ProviderKey);
        }

        string expectedSignature = ComputeWebhookSignature(_options.WebhookSecret, timestamp, context.RawBody.Span);
        if (!CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expectedSignature, signature))
        {
            throw new WebhookSignatureException(
                "Airwallex webhook HMAC-SHA256 signature verification failed.",
                ProviderKey);
        }

        string json = context.GetBodyAsUtf8String();
        AirwallexWebhookPayload? payload = JsonSerializer.Deserialize(
            json,
            AirwallexJsonContext.Default.AirwallexWebhookPayload);

        if (payload?.Data?.Object is null)
        {
            throw new WebhookSignatureException(
                "Airwallex webhook payload is missing 'data.object'.",
                ProviderKey);
        }

        var intent = payload.Data.Object;
        var currency = new Currency(string.IsNullOrWhiteSpace(intent.Currency) ? "USD" : intent.Currency);

        return Task.FromResult(new WebhookEvent
        {
            ProviderKey = ProviderKey,
            EventId = payload.Id,
            EventType = payload.Name,
            MerchantOrderId = intent.MerchantOrderId,
            ProviderTransactionId = intent.Id,
            PaymentStatus = MapPaymentStatus(intent.Status),
            Amount = new Money(intent.Amount, currency),
            RawMessage = payload.Name,
            RecommendedAckBody = "{\"received\":true}",
            RecommendedAckStatusCode = 200
        });
    }

    /// <summary>
    /// Computes Airwallex webhook HMAC-SHA256 hex digest: HMAC_SHA256(webhookSecret, x-timestamp + raw_json_body).
    /// Exposed publicly for unit testing against official test vectors.
    /// </summary>
    public static string ComputeWebhookSignature(string webhookSecret, string timestamp, ReadOnlySpan<byte> rawBody) =>
        CryptoHelper.ComputeHmacSha256Hex(webhookSecret, timestamp, rawBody);

    private async Task<string> GetValidBearerTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_cachedBearerToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _cachedBearerToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrEmpty(_cachedBearerToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _cachedBearerToken!;
            }

            var authHeaders = new Dictionary<string, string>
            {
                ["x-client-id"] = _options.ClientId,
                ["x-api-key"] = _options.ApiKey
            };

            var loginUri = new Uri($"{_options.GetEffectiveBaseUrl()}/api/v1/authentication/login");
            var authResp = await _transport.SendJsonAsync<AirwallexCreateIntentRequest, AirwallexAuthResponse>(
                ProviderKey,
                HttpMethod.Post,
                loginUri,
                requestBody: null,
                requestTypeInfo: null,
                AirwallexJsonContext.Default.AirwallexAuthResponse,
                authHeaders,
                cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(authResp.Token))
            {
                throw new PaymentApiException("Airwallex authentication returned an empty bearer token.", ProviderKey, 200);
            }

            _cachedBearerToken = authResp.Token;
            if (!string.IsNullOrWhiteSpace(authResp.ExpiresAt) &&
                DateTimeOffset.TryParse(authResp.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedExpiry))
            {
                // Refresh 60 seconds before actual expiry
                _tokenExpiresAt = parsedExpiry.AddSeconds(-60);
            }
            else
            {
                _tokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(20);
            }

            return _cachedBearerToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static Dictionary<string, string> BuildAuthHeaders(string bearerToken, string? onBehalfOf)
    {
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {bearerToken}"
        };

        if (!string.IsNullOrWhiteSpace(onBehalfOf))
        {
            headers["x-on-behalf-of"] = onBehalfOf!;
        }

        return headers;
    }

    private static Dictionary<string, string>? CopyMetadata(IReadOnlyDictionary<string, string>? source)
    {
        if (source is null || source.Count == 0)
        {
            return null;
        }

        var copy = new Dictionary<string, string>(source.Count);
        foreach (var kvp in source)
        {
            copy[kvp.Key] = kvp.Value;
        }
        return copy;
    }

    private PaymentResult MapToPaymentResult(AirwallexPaymentIntentResponse response, string? fallbackMerchantOrderId = null)
    {
        var currency = new Currency(string.IsNullOrWhiteSpace(response.Currency) ? "USD" : response.Currency);
        PaymentNextAction nextAction;

        if (response.NextAction is not null && !string.IsNullOrWhiteSpace(response.NextAction.Url))
        {
            nextAction = new PaymentNextAction
            {
                ActionType = !string.IsNullOrWhiteSpace(response.NextAction.QrCode) ? NextActionType.QrCode : NextActionType.RedirectUrl,
                RedirectUrl = response.NextAction.Url,
                QrCodeContent = response.NextAction.QrCode,
                ClientSecret = response.ClientSecret
            };
        }
        else if (!string.IsNullOrWhiteSpace(response.ClientSecret))
        {
            nextAction = PaymentNextAction.FromClientSdk(response.ClientSecret!);
        }
        else
        {
            nextAction = PaymentNextAction.None;
        }

        return new PaymentResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = string.IsNullOrWhiteSpace(response.MerchantOrderId)
                ? (fallbackMerchantOrderId ?? string.Empty)
                : response.MerchantOrderId,
            ProviderTransactionId = response.Id,
            Status = MapPaymentStatus(response.Status),
            Amount = new Money(response.Amount, currency),
            NextAction = nextAction,
            RawStatusCode = response.Status
        };
    }

    private static PaymentStatus MapPaymentStatus(string? status) => status?.ToUpperInvariant() switch
    {
        "SUCCEEDED" => PaymentStatus.Succeeded,
        "REQUIRES_CAPTURE" => PaymentStatus.Authorized,
        "REQUIRES_CUSTOMER_ACTION" => PaymentStatus.RequiresAction,
        "REQUIRES_PAYMENT_METHOD" => PaymentStatus.Pending,
        "CANCELLED" => PaymentStatus.Cancelled,
        "FAILED" => PaymentStatus.Failed,
        _ => PaymentStatus.Pending
    };

    private static RefundStatus MapRefundStatus(string? status) => status?.ToUpperInvariant() switch
    {
        "SUCCEEDED" or "SETTLED" => RefundStatus.Succeeded,
        "FAILED" => RefundStatus.Failed,
        _ => RefundStatus.Pending
    };
}

/// <summary>
/// Fluent builder extensions for registering Airwallex on both <see cref="PaymentGatewayBuilder"/> and DI <c>GlobalPayServiceBuilder</c>.
/// </summary>
public static class AirwallexGatewayBuilderExtensions
{
    public static TBuilder AddAirwallex<TBuilder>(
        this TBuilder builder,
        AirwallexOptions options)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (options is null) throw new ArgumentNullException(nameof(options));

        builder.AddProvider(transport => new AirwallexPaymentProvider(transport, options));
        return builder;
    }

    public static TBuilder AddAirwallex<TBuilder>(
        this TBuilder builder,
        Action<AirwallexOptions> configure)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (configure is null) throw new ArgumentNullException(nameof(configure));

        var options = new AirwallexOptions();
        configure(options);
        return builder.AddAirwallex(options);
    }
}
