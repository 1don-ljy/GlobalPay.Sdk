using System.Globalization;
using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.ZaloPay.Models;
using GlobalPay.Security;

namespace GlobalPay.Providers.ZaloPay;

/// <summary>
/// Official Vietnam ZaloPay v2 payment provider implementation.
/// Supports CreateOrder (/v2/create), Query (/v2/query), Refund (/v2/refund),
/// and Dual-Key (Key1 request MAC + Key2 callback MAC) HMAC-SHA256 verification.
/// </summary>
public sealed class ZaloPayPaymentProvider : IRefundablePaymentProvider, IWebhookPaymentProvider, IPaymentMethodQueryProvider
{
    private readonly IPaymentHttpTransport _transport;
    private readonly ZaloPayOptions _options;

    public PaymentProviderKey ProviderKey => _options.ProviderKey;
    public PaymentProviderDescriptor Descriptor { get; }

    public ZaloPayPaymentProvider(IPaymentHttpTransport transport, ZaloPayOptions options)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        Descriptor = new PaymentProviderDescriptor
        {
            ProviderKey = _options.ProviderKey,
            DisplayName = "ZaloPay E-Wallet (Vietnam)",
            Priority = _options.Priority,
            SupportedCountries = new[] { "VN" },
            SupportedCurrencies = new[] { Currency.VND },
            SupportedMethods = new[]
            {
                PaymentMethodType.Wallet,
                PaymentMethodType.QrCode,
                PaymentMethodType.RedirectGateway
            },
            SupportedWalletBrands = new[] { "zalopay" }
        };
    }

    public async Task<PaymentResult> CreatePaymentAsync(
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.Amount.EnsurePositive();
        if (request.Amount.Currency != Currency.VND)
        {
            throw new GlobalPayException(
                $"ZaloPay only supports VND currency, but '{request.Amount.Currency}' was provided.",
                ProviderKey);
        }

        var zpOptions = request.ProviderOptions as ZaloPayPaymentOptions;
        long appTime = zpOptions?.ExplicitAppTimeMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long amount = request.Amount.ToMinorUnits();
        string appTransId = FormatAppTransId(request.MerchantOrderId, appTime);
        string appUser = string.IsNullOrWhiteSpace(request.CustomerId) ? _options.DefaultAppUser : request.CustomerId!;
        string itemsJson = string.IsNullOrWhiteSpace(zpOptions?.ItemsJson) ? "[]" : zpOptions!.ItemsJson!;

        string embedDataJson;
        if (!string.IsNullOrWhiteSpace(zpOptions?.EmbedDataJson))
        {
            embedDataJson = zpOptions!.EmbedDataJson!;
        }
        else if (!string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            embedDataJson = JsonSerializer.Serialize(
                new ZaloPayEmbedDataDto { RedirectUrl = request.ReturnUrl },
                ZaloPayJsonContext.Default.ZaloPayEmbedDataDto);
        }
        else
        {
            embedDataJson = "{}";
        }

        string bankCode = zpOptions?.BankCode ?? _options.DefaultBankCode;
        string callbackUrl = !string.IsNullOrWhiteSpace(request.NotifyUrl)
            ? request.NotifyUrl!
            : _options.DefaultCallbackUrl;
        string description = string.IsNullOrWhiteSpace(request.Description)
            ? $"ZaloPay payment for order {appTransId}"
            : request.Description;

        string mac = ComputeCreateOrderMac(
            _options.Key1,
            _options.AppId,
            appTransId,
            appUser,
            amount,
            appTime,
            embedDataJson,
            itemsJson);

        var form = new Dictionary<string, string>
        {
            ["app_id"] = _options.AppId.ToString(CultureInfo.InvariantCulture),
            ["app_user"] = appUser,
            ["app_time"] = appTime.ToString(CultureInfo.InvariantCulture),
            ["amount"] = amount.ToString(CultureInfo.InvariantCulture),
            ["app_trans_id"] = appTransId,
            ["embed_data"] = embedDataJson,
            ["item"] = itemsJson,
            ["description"] = description,
            ["bank_code"] = bankCode,
            ["mac"] = mac
        };

        if (!string.IsNullOrWhiteSpace(callbackUrl))
        {
            form["callback_url"] = callbackUrl;
        }

        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/v2/create");
        var response = await _transport.SendFormUrlEncodedAsync(
            ProviderKey,
            uri,
            form,
            ZaloPayJsonContext.Default.ZaloPayCreateResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        PaymentStatus status = response.ReturnCode == 1
            ? PaymentStatus.RequiresAction
            : PaymentStatus.Failed;

        var nextAction = response.ReturnCode == 1
            ? new PaymentNextAction
            {
                ActionType = !string.IsNullOrWhiteSpace(response.QrCode) && request.PreferredMethod == PaymentMethodType.QrCode
                    ? NextActionType.QrCode
                    : NextActionType.RedirectUrl,
                RedirectUrl = response.OrderUrl,
                QrCodeContent = response.QrCode,
                ClientSecret = response.ZpTransToken
            }
            : PaymentNextAction.None;

        return new PaymentResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = appTransId,
            ProviderTransactionId = response.ZpTransToken ?? appTransId,
            Status = status,
            Amount = Money.Vnd(amount),
            NextAction = nextAction,
            RawStatusCode = response.ReturnCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.ReturnMessage
        };
    }

    public async Task<PaymentResult> QueryPaymentAsync(
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));

        string appTransId = request.MerchantOrderId;
        string mac = ComputeQueryOrderMac(_options.Key1, _options.AppId, appTransId);

        var form = new Dictionary<string, string>
        {
            ["app_id"] = _options.AppId.ToString(CultureInfo.InvariantCulture),
            ["app_trans_id"] = appTransId,
            ["mac"] = mac
        };

        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/v2/query");
        var response = await _transport.SendFormUrlEncodedAsync(
            ProviderKey,
            uri,
            form,
            ZaloPayJsonContext.Default.ZaloPayQueryResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        PaymentStatus status = response.ReturnCode switch
        {
            1 => PaymentStatus.Succeeded,
            2 => PaymentStatus.Failed,
            3 => PaymentStatus.Pending,
            _ => PaymentStatus.Pending
        };

        return new PaymentResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = appTransId,
            ProviderTransactionId = response.ZpTransId.ToString(CultureInfo.InvariantCulture),
            Status = status,
            Amount = Money.Vnd(response.Amount),
            RawStatusCode = response.ReturnCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.ReturnMessage
        };
    }

    public async Task<RefundResult> RefundAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.RefundAmount.EnsurePositive();
        if (request.RefundAmount.Currency != Currency.VND)
            throw new GlobalPayException("ZaloPay refunds require VND.", ProviderKey);
        if (string.IsNullOrWhiteSpace(request.ProviderTransactionId))
        {
            throw new ArgumentException("ZaloPay RefundAsync requires ProviderTransactionId (zp_trans_id).", nameof(request));
        }

        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long amount = request.RefundAmount.ToMinorUnits();
        string description = string.IsNullOrWhiteSpace(request.Reason)
            ? $"Refund for {request.MerchantOrderId}"
            : request.Reason!;
        string mRefundId = FormatRefundId(_options.AppId, request.MerchantRefundId, timestamp);

        string mac = ComputeRefundMac(
            _options.Key1,
            _options.AppId,
            request.ProviderTransactionId!,
            amount,
            description,
            timestamp);

        var form = new Dictionary<string, string>
        {
            ["app_id"] = _options.AppId.ToString(CultureInfo.InvariantCulture),
            ["m_refund_id"] = mRefundId,
            ["zp_trans_id"] = request.ProviderTransactionId!,
            ["amount"] = amount.ToString(CultureInfo.InvariantCulture),
            ["timestamp"] = timestamp.ToString(CultureInfo.InvariantCulture),
            ["description"] = description,
            ["mac"] = mac
        };

        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/v2/refund");
        var response = await _transport.SendFormUrlEncodedAsync(
            ProviderKey,
            uri,
            form,
            ZaloPayJsonContext.Default.ZaloPayRefundResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        RefundStatus status = response.ReturnCode switch
        {
            1 => RefundStatus.Succeeded,
            2 => RefundStatus.Failed,
            _ => RefundStatus.Pending
        };

        return new RefundResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = request.MerchantOrderId,
            MerchantRefundId = mRefundId,
            ProviderRefundId = response.RefundId.ToString(CultureInfo.InvariantCulture),
            RefundAmount = Money.Vnd(amount),
            Status = status,
            RawStatusCode = response.ReturnCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.ReturnMessage
        };
    }

    public bool CanHandleWebhook(WebhookRawContext context)
    {
        if (context is null || context.RawBody.Length == 0)
        {
            return false;
        }

        string body = context.GetBodyAsUtf8String();
        return body.IndexOf("\"data\"", StringComparison.Ordinal) >= 0 &&
               body.IndexOf("\"mac\"", StringComparison.Ordinal) >= 0 &&
               body.IndexOf("app_trans_id", StringComparison.Ordinal) >= 0;
    }

    public Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(
        AvailablePaymentMethodsQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        if (query?.TransactionCurrency is not null && query.TransactionCurrency.Value != Currency.VND)
        {
            return Task.FromResult<IReadOnlyList<AvailablePaymentMethod>>(Array.Empty<AvailablePaymentMethod>());
        }

        if (!string.IsNullOrWhiteSpace(query?.CountryCode) &&
            !string.Equals(query!.CountryCode, "VN", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<IReadOnlyList<AvailablePaymentMethod>>(Array.Empty<AvailablePaymentMethod>());
        }

        IReadOnlyList<AvailablePaymentMethod> methods = new[]
        {
            new AvailablePaymentMethod
            {
                ProviderKey = ProviderKey,
                MethodCode = "zalopayapp",
                DisplayName = "ZaloPay E-Wallet / VietQR",
                Category = PaymentMethodType.Wallet,
                Flows = new[] { "redirect", "qrcode", "deeplink" },
                SupportedCurrencies = new[] { Currency.VND },
                SupportedCountries = new[] { "VN" }
            },
            new AvailablePaymentMethod
            {
                ProviderKey = ProviderKey,
                MethodCode = "ATM",
                DisplayName = "ZaloPay Domestic Bank / ATM",
                Category = PaymentMethodType.BankTransfer,
                Flows = new[] { "redirect" },
                SupportedCurrencies = new[] { Currency.VND },
                SupportedCountries = new[] { "VN" }
            },
            new AvailablePaymentMethod
            {
                ProviderKey = ProviderKey,
                MethodCode = "CC",
                DisplayName = "ZaloPay Visa / Mastercard / JCB",
                Category = PaymentMethodType.Card,
                Flows = new[] { "redirect" },
                SupportedCurrencies = new[] { Currency.VND },
                SupportedCountries = new[] { "VN" }
            }
        };

        return Task.FromResult(methods);
    }

    public Task<WebhookEvent> VerifyAndParseWebhookAsync(
        WebhookRawContext context,
        CancellationToken cancellationToken = default)
    {
        if (context is null) throw new ArgumentNullException(nameof(context));

        string json = context.GetBodyAsUtf8String();
        ZaloPayCallbackEnvelope? envelope = JsonSerializer.Deserialize(
            json,
            ZaloPayJsonContext.Default.ZaloPayCallbackEnvelope);

        if (envelope is null || string.IsNullOrWhiteSpace(envelope.Data) || string.IsNullOrWhiteSpace(envelope.Mac))
        {
            throw new WebhookSignatureException("Invalid ZaloPay callback envelope: missing 'data' or 'mac'.", ProviderKey);
        }

        string expectedMac = ComputeWebhookMac(_options.Key2, envelope.Data);
        if (!CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expectedMac, envelope.Mac))
        {
            throw new WebhookSignatureException("ZaloPay callback MAC verification failed (Key2 mismatch).", ProviderKey);
        }

        ZaloPayCallbackInnerData? inner = JsonSerializer.Deserialize(
            envelope.Data,
            ZaloPayJsonContext.Default.ZaloPayCallbackInnerData);

        if (inner is null)
        {
            throw new WebhookSignatureException("Failed to deserialize ZaloPay callback inner 'data' JSON.", ProviderKey);
        }

        return Task.FromResult(new WebhookEvent
        {
            ProviderKey = ProviderKey,
            EventId = inner.ZpTransId.ToString(CultureInfo.InvariantCulture),
            EventType = "zalopay.payment.succeeded",
            MerchantOrderId = inner.AppTransId,
            ProviderTransactionId = inner.ZpTransId.ToString(CultureInfo.InvariantCulture),
            PaymentStatus = PaymentStatus.Succeeded,
            Amount = Money.Vnd(inner.Amount),
            OccurredAt = inner.ServerTime > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(inner.ServerTime)
                : DateTimeOffset.UtcNow,
            RecommendedAckBody = "{\"return_code\":1,\"return_message\":\"success\"}",
            RecommendedAckStatusCode = 200
        });
    }

    /// <summary>
    /// Computes ZaloPay v2 CreateOrder MAC using Key1:
    /// HMAC_SHA256(key1, app_id|app_trans_id|app_user|amount|app_time|embed_data|item)
    /// </summary>
    public static string ComputeCreateOrderMac(
        string key1,
        int appId,
        string appTransId,
        string appUser,
        long amount,
        long appTime,
        string embedData,
        string item)
    {
        string data =
            $"{appId.ToString(CultureInfo.InvariantCulture)}|{appTransId}|{appUser}|" +
            $"{amount.ToString(CultureInfo.InvariantCulture)}|{appTime.ToString(CultureInfo.InvariantCulture)}|" +
            $"{embedData}|{item}";

        return CryptoHelper.ComputeHmacSha256Hex(key1, data);
    }

    /// <summary>
    /// Computes ZaloPay v2 QueryOrder MAC using Key1:
    /// HMAC_SHA256(key1, app_id|app_trans_id|key1)
    /// </summary>
    public static string ComputeQueryOrderMac(string key1, int appId, string appTransId)
    {
        string data = $"{appId.ToString(CultureInfo.InvariantCulture)}|{appTransId}|{key1}";
        return CryptoHelper.ComputeHmacSha256Hex(key1, data);
    }

    /// <summary>
    /// Computes ZaloPay v2 Refund MAC using Key1:
    /// HMAC_SHA256(key1, app_id|zp_trans_id|amount|description|timestamp)
    /// </summary>
    public static string ComputeRefundMac(
        string key1,
        int appId,
        string zpTransId,
        long amount,
        string description,
        long timestamp)
    {
        string data =
            $"{appId.ToString(CultureInfo.InvariantCulture)}|{zpTransId}|" +
            $"{amount.ToString(CultureInfo.InvariantCulture)}|{description}|" +
            $"{timestamp.ToString(CultureInfo.InvariantCulture)}";

        return CryptoHelper.ComputeHmacSha256Hex(key1, data);
    }

    /// <summary>
    /// Computes ZaloPay v2 Webhook callback MAC using Key2:
    /// HMAC_SHA256(key2, dataJsonString)
    /// </summary>
    public static string ComputeWebhookMac(string key2, string rawDataJsonString) =>
        CryptoHelper.ComputeHmacSha256Hex(key2, rawDataJsonString);

    /// <summary>
    /// Ensures app_trans_id conforms to ZaloPay's mandatory yyMMdd_xxxx prefix rule.
    /// If already prefixed with yyMMdd_, returns as-is.
    /// </summary>
    public static string FormatAppTransId(string merchantOrderId, long unixTimeMs)
    {
        if (merchantOrderId.Length > 7 && merchantOrderId[6] == '_')
        {
            return merchantOrderId;
        }

        // Vietnam time zone is UTC+7
        DateTimeOffset vnTime = DateTimeOffset.FromUnixTimeMilliseconds(unixTimeMs).ToOffset(TimeSpan.FromHours(7));
        string prefix = vnTime.ToString("yyMMdd", CultureInfo.InvariantCulture);
        return $"{prefix}_{merchantOrderId}";
    }

    private static string FormatRefundId(int appId, string merchantRefundId, long unixTimeMs)
    {
        if (merchantRefundId.Length > 7 && merchantRefundId[6] == '_')
        {
            return merchantRefundId;
        }

        DateTimeOffset vnTime = DateTimeOffset.FromUnixTimeMilliseconds(unixTimeMs).ToOffset(TimeSpan.FromHours(7));
        string prefix = vnTime.ToString("yyMMdd", CultureInfo.InvariantCulture);
        return $"{prefix}_{appId.ToString(CultureInfo.InvariantCulture)}_{merchantRefundId}";
    }
}

/// <summary>
/// Fluent builder extensions for registering Vietnam ZaloPay on both <see cref="PaymentGatewayBuilder"/> and DI <c>GlobalPayServiceBuilder</c>.
/// </summary>
public static class ZaloPayGatewayBuilderExtensions
{
    public static TBuilder AddZaloPay<TBuilder>(
        this TBuilder builder,
        ZaloPayOptions options)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (options is null) throw new ArgumentNullException(nameof(options));

        builder.AddProvider(transport => new ZaloPayPaymentProvider(transport, options));
        return builder;
    }

    public static TBuilder AddZaloPay<TBuilder>(
        this TBuilder builder,
        Action<ZaloPayOptions> configure)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (configure is null) throw new ArgumentNullException(nameof(configure));

        var options = new ZaloPayOptions();
        configure(options);
        return builder.AddZaloPay(options);
    }
}
