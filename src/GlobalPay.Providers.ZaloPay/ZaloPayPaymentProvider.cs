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
public sealed class ZaloPayPaymentProvider : IRefundablePaymentProvider, IRefundQueryProvider, IWebhookPaymentProvider, IPaymentMethodQueryProvider
{
    private readonly IPaymentHttpTransport _transport;
    private readonly ZaloPayOptions _options;

    public PaymentProviderKey ProviderKey => _options.ProviderKey;
    public PaymentProviderDescriptor Descriptor { get; }

    public ZaloPayPaymentProvider(IPaymentHttpTransport transport, ZaloPayOptions options)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options?.Snapshot() ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        Descriptor = new PaymentProviderDescriptor
        {
            ProviderKey = _options.ProviderKey,
            ChannelKey = PaymentProviders.ZaloPay,
            UseSandbox = _options.UseSandbox,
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
        var requestId = request.ResolveRequestId();
        long appTime = zpOptions?.ExplicitAppTimeMs ?? _options.UtcNow().ToUnixTimeMilliseconds();
        long amount = request.Amount.ToMinorUnits();
        string appTransId = request.ProviderOrderId ?? FormatAppTransId(requestId ?? request.MerchantOrderId, appTime);
        if (!HasDatePrefix(appTransId) || appTransId.Length > 40 ||
            !appTransId.StartsWith(VietnamDate(appTime).ToString("yyMMdd_", CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            appTransId.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '|'))
            throw new ArgumentException("Expected a current Vietnam date prefix and valid app_trans_id.", nameof(request));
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

        PaymentStatus status = response.ReturnCode switch
        {
            1 => PaymentStatus.RequiresAction,
            2 when response.SubReturnCode == -68 => PaymentStatus.Pending,
            2 => PaymentStatus.Failed,
            3 => PaymentStatus.Pending,
            _ => throw new PaymentProtocolException("Invalid ZaloPay create status.", ProviderKey)
        };
        bool qr = request.PreferredMethod == PaymentMethodType.QrCode;
        if (response.ReturnCode == 1 && (qr ? string.IsNullOrWhiteSpace(response.QrCode) :
            string.IsNullOrWhiteSpace(response.OrderUrl) && string.IsNullOrWhiteSpace(response.ZpTransToken)))
            throw new PaymentProtocolException("Missing ZaloPay payment action.", ProviderKey);

        var nextAction = response.ReturnCode == 1
            ? new PaymentNextAction
            {
                ActionType = qr ? NextActionType.QrCode : !string.IsNullOrWhiteSpace(response.OrderUrl)
                    ? NextActionType.RedirectUrl : NextActionType.ClientSdk,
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
            Identifiers = new PaymentIdentifiers
            {
                ProviderKey = ProviderKey, MerchantOrderId = request.MerchantOrderId,
                PaymentAttemptId = request.PaymentAttemptId, ProviderOrderId = appTransId
            },
            RawSubStatusCode = response.SubReturnCode?.ToString(CultureInfo.InvariantCulture),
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

        string appTransId = request.ResolveOrderId(ProviderKey) ?? request.MerchantOrderId;
        if (string.IsNullOrWhiteSpace(appTransId)) throw new ArgumentException("An app_trans_id is required.");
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
            2 when response.SubReturnCode == -54 => PaymentStatus.Expired,
            2 when response.SubReturnCode is -332 or -333 => PaymentStatus.Failed,
            2 or 3 => PaymentStatus.Pending,
            _ => throw new PaymentProtocolException("Invalid ZaloPay query status.", ProviderKey)
        };
        string? transaction = response.ZpTransId > 0 ? response.ZpTransId.ToString(CultureInfo.InvariantCulture) : null;
        if (status == PaymentStatus.Succeeded && (response.IsProcessing || response.Amount <= 0 || transaction == null ||
            (request.ExpectedAmount is { } expected && Money.Vnd(response.Amount) != expected) ||
            (request.Payment?.ProviderTransactionId is { } original && original != transaction)))
            throw new PaymentProtocolException("ZaloPay did not confirm the expected transaction.", ProviderKey);
        return new PaymentResult
        {
            Identifiers = new PaymentIdentifiers
            {
                ProviderKey = ProviderKey,
                MerchantOrderId = request.Payment != null || request.ProviderOrderId != null ? request.MerchantOrderId : null,
                PaymentAttemptId = request.Payment?.PaymentAttemptId, ProviderOrderId = appTransId,
                ProviderTransactionId = status == PaymentStatus.Succeeded ? transaction : null
            },
            RawSubStatusCode = response.SubReturnCode?.ToString(CultureInfo.InvariantCulture),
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
        request.ValidateFor(ProviderKey);
        string? transaction = request.Payment == null ? request.ProviderTransactionId : request.Payment.ProviderTransactionId;
        if (!long.TryParse(transaction, NumberStyles.None, CultureInfo.InvariantCulture, out long original) || original <= 0)
            throw new ArgumentException("ZaloPay refunds require the confirmed zp_trans_id.", nameof(request));

        long timestamp = _options.UtcNow().ToUnixTimeMilliseconds();
        long amount = request.RefundAmount.ToMinorUnits();
        string description = string.IsNullOrWhiteSpace(request.Reason)
            ? $"Refund for {request.MerchantOrderId}"
            : request.Reason!;
        string mRefundId = request.ProviderRefundRequestId ?? FormatRefundId(request.MerchantRefundId, timestamp);
        ValidateRefundId(mRefundId, timestamp, submitting: true);

        string mac = ComputeRefundMac(
            _options.Key1,
            _options.AppId,
            transaction!,
            amount,
            description,
            timestamp);

        var form = new Dictionary<string, string>
        {
            ["app_id"] = _options.AppId.ToString(CultureInfo.InvariantCulture),
            ["m_refund_id"] = mRefundId,
            ["zp_trans_id"] = transaction!,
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

        ValidateRefundResponse(response, mRefundId);
        if (response.Amount is { } echoed && echoed != amount)
            throw new PaymentProtocolException("ZaloPay refund amount mismatch.", ProviderKey);

        // Acceptance is not settlement. Ambiguous or duplicate submissions must be reconciled by the original ID.
        var status = response.ReturnCode == 2 && response.SubReturnCode is -13 or -32 or -401 or -402
            ? RefundStatus.Failed : RefundStatus.Pending;
        string? refundId = RefundId(response);
        return new RefundResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = ProviderKey, Payment = request.Payment, MerchantRefundId = request.MerchantRefundId,
                ProviderRefundRequestId = mRefundId, ProviderRefundId = refundId
            },
            RawSubStatusCode = response.SubReturnCode?.ToString(CultureInfo.InvariantCulture),
            ProviderKey = ProviderKey,
            MerchantOrderId = request.MerchantOrderId,
            MerchantRefundId = mRefundId,
            ProviderRefundId = refundId ?? string.Empty,
            RefundAmount = Money.Vnd(amount),
            Status = status,
            RawStatusCode = response.ReturnCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.ReturnMessage
        };
    }

    /// <summary>Persist this ID before submitting. Reuse it unchanged for reconciliation, including after midnight.</summary>
    public string GenerateRefundRequestId(string merchantRefundId)
    {
        var timestamp = _options.UtcNow().ToUnixTimeMilliseconds();
        var id = FormatRefundId(merchantRefundId, timestamp);
        ValidateRefundId(id, timestamp, submitting: true);
        return id;
    }

    public async Task<RefundQueryResult> QueryRefundAsync(QueryRefundRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.MerchantRefundId)) throw new ArgumentException("A merchant refund ID is required.");
        long timestamp = _options.UtcNow().ToUnixTimeMilliseconds();
        string id = request.ProviderRefundRequestId;
        ValidateRefundId(id, timestamp, submitting: false);
        string app = _options.AppId.ToString(CultureInfo.InvariantCulture);
        string time = timestamp.ToString(CultureInfo.InvariantCulture);
        var form = new Dictionary<string, string>
        {
            ["app_id"] = app,
            ["m_refund_id"] = id,
            ["timestamp"] = time,
            ["mac"] = CryptoHelper.ComputeHmacSha256Hex(_options.Key1, $"{app}|{id}|{time}")
        };
        var response = await _transport.SendFormUrlEncodedAsync(ProviderKey,
            new Uri($"{_options.GetEffectiveBaseUrl()}/v2/query_refund"), form,
            ZaloPayJsonContext.Default.ZaloPayRefundResponse, cancellationToken: cancellationToken).ConfigureAwait(false);

        ValidateRefundResponse(response, id);
        string? refundId = RefundId(response);
        if (refundId != null && request.ProviderRefundId != null && request.ProviderRefundId != refundId)
            throw new PaymentProtocolException("ZaloPay returned a different refund transaction.", ProviderKey);
        // -1 and -16 are in progress. -101, rate limits, service and request errors do not prove a failed refund.
        var status = (response.ReturnCode, response.SubReturnCode) switch
        {
            (1, null or 0 or 1) => RefundStatus.Succeeded,
            (2, -2 or -13 or -14 or -32) => RefundStatus.Failed,
            _ => RefundStatus.Pending
        };
        return new RefundQueryResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = ProviderKey, MerchantRefundId = request.MerchantRefundId, ProviderRefundRequestId = id,
                ProviderRefundId = refundId ?? request.ProviderRefundId
            },
            ConfirmedAmount = response.Amount is > 0 ? Money.Vnd(response.Amount.Value) : null,
            Status = status,
            RawStatusCode = response.ReturnCode.ToString(CultureInfo.InvariantCulture),
            RawSubStatusCode = response.SubReturnCode?.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.SubReturnMessage ?? response.ReturnMessage
        };
    }

    private static string? RefundId(ZaloPayRefundResponse response) =>
        response.RefundId is > 0 ? response.RefundId.Value.ToString(CultureInfo.InvariantCulture) : null;

    private void ValidateRefundResponse(ZaloPayRefundResponse response, string id)
    {
        if (response.ReturnCode is < 1 or > 3 || (response.MerchantRefundId != null && response.MerchantRefundId != id))
            throw new PaymentProtocolException("Invalid ZaloPay refund status or m_refund_id.", ProviderKey);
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

        cancellationToken.ThrowIfCancellationRequested();
        ZaloPayCallbackEnvelope? envelope;
        try { envelope = JsonSerializer.Deserialize(context.RawBody.Span, ZaloPayJsonContext.Default.ZaloPayCallbackEnvelope); }
        catch (JsonException) { throw new WebhookSignatureException("Malformed ZaloPay callback.", ProviderKey); }

        if (envelope is null || string.IsNullOrWhiteSpace(envelope.Data) || string.IsNullOrWhiteSpace(envelope.Mac))
        {
            throw new WebhookSignatureException("Invalid ZaloPay callback envelope: missing 'data' or 'mac'.", ProviderKey);
        }

        string expectedMac = ComputeWebhookMac(_options.Key2, envelope.Data);
        if (!CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expectedMac, envelope.Mac))
        {
            throw new WebhookSignatureException("ZaloPay callback MAC verification failed (Key2 mismatch).", ProviderKey);
        }

        ZaloPayCallbackInnerData? inner;
        try { inner = JsonSerializer.Deserialize(envelope.Data, ZaloPayJsonContext.Default.ZaloPayCallbackInnerData); }
        catch (JsonException ex) { throw new PaymentProtocolException("Malformed ZaloPay callback data.", ProviderKey, ex); }
        if (inner == null || inner.AppId != _options.AppId)
            throw new WebhookSignatureException("ZaloPay callback application mismatch.", ProviderKey);
        if (envelope.Type != 1 || string.IsNullOrWhiteSpace(inner.AppTransId) ||
            inner.ZpTransId <= 0 || inner.Amount <= 0 || inner.ServerTime > 253402300799999L)
            throw new PaymentProtocolException("Invalid ZaloPay payment callback.", ProviderKey);

        return Task.FromResult(new WebhookEvent
        {
            Identifiers = new PaymentIdentifiers
            {
                ProviderKey = ProviderKey, ProviderOrderId = inner.AppTransId,
                ProviderTransactionId = inner.ZpTransId.ToString(CultureInfo.InvariantCulture)
            },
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
        if (HasDatePrefix(merchantOrderId))
        {
            return merchantOrderId;
        }

        // Vietnam time zone is UTC+7
        DateTimeOffset vnTime = DateTimeOffset.FromUnixTimeMilliseconds(unixTimeMs).ToOffset(TimeSpan.FromHours(7));
        string prefix = vnTime.ToString("yyMMdd", CultureInfo.InvariantCulture);
        return $"{prefix}_{merchantOrderId}";
    }

    private static DateTime VietnamDate(long timestamp) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToOffset(TimeSpan.FromHours(7)).Date;

    private static bool HasDatePrefix(string id) =>
        id.Length > 7 && id[6] == '_' && id.Take(6).All(c => c >= '0' && c <= '9');

    private string FormatRefundId(string merchantRefundId, long timestamp)
    {
        if (string.IsNullOrWhiteSpace(merchantRefundId)) throw new ArgumentException("A refund ID is required.");
        if (HasDatePrefix(merchantRefundId)) return merchantRefundId;
        return VietnamDate(timestamp).ToString("yyMMdd", CultureInfo.InvariantCulture) + "_" +
            _options.AppId.ToString(CultureInfo.InvariantCulture) + "_" + merchantRefundId;
    }

    private void ValidateRefundId(string id, long timestamp, bool submitting)
    {
        var today = VietnamDate(timestamp);
        string app = _options.AppId.ToString(CultureInfo.InvariantCulture) + "_";
        if (string.IsNullOrWhiteSpace(id) || id.Length > 45 || !HasDatePrefix(id) ||
            !DateTime.TryParseExact("20" + id.Substring(0, 6), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            date > today || (submitting && date != today) ||
            !id.Substring(7).StartsWith(app, StringComparison.Ordinal) || id.Length <= 7 + app.Length ||
            id.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '|'))
            throw new ArgumentException("Invalid ZaloPay refund ID, application or Vietnam date.", nameof(id));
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

        var snapshot = options.Snapshot();
        builder.AddProvider(transport => new ZaloPayPaymentProvider(transport, snapshot));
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
