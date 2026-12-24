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
public sealed partial class ZaloPayPaymentProvider : IPaymentLookupProvider, IRefundPreparationProvider, IRefundQueryProvider, IWebhookPaymentProvider, IPaymentMethodQueryProvider, IPaymentMerchantIdentity
{
    private readonly IPaymentHttpTransport _transport;
    private readonly ZaloPayOptions _options;

    public PaymentProviderKey ProviderKey => _options.ProviderKey;
    string IPaymentMerchantIdentity.MerchantId => _options.AppId.ToString(CultureInfo.InvariantCulture);
    string? IPaymentMerchantIdentity.AccountId => null;
    public PaymentProviderDescriptor Descriptor { get; }

    public ZaloPayPaymentProvider(IPaymentHttpTransport transport, ZaloPayOptions options)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options?.Snapshot() ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        Descriptor = Describe(_options);
    }

    public static PaymentProviderDescriptor Describe(ZaloPayOptions options)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        var descriptor = new PaymentProviderDescriptor
        {
            Capabilities = PaymentCapability.CreatePayment | PaymentCapability.QueryPayment | PaymentCapability.FindPayment |
                PaymentCapability.PrepareRefund | PaymentCapability.Refund | PaymentCapability.QueryRefund |
                PaymentCapability.QueryPaymentMethods | PaymentCapability.VerifyPaymentNotification,
            ProviderKey = options.ProviderKey,
            ChannelKey = PaymentProviders.ZaloPay,
            Preparation = new Checkout(options),
            UseSandbox = options.UseSandbox,
            DisplayName = "ZaloPay E-Wallet (Vietnam)",
            Priority = options.Priority,
            SupportedCountries = new[] { "VN" },
            HasFixedPaymentCurrencies = true,
            SupportedCurrencies = new[] { Currency.VND },
            Methods = BuildMethods(options),
            SupportedWalletBrands = new[] { "zalopay" }
        };
        return ZaloPayGatewayBuilderExtensions.DescribeOperations(descriptor);
    }

    public async Task<PaymentResult> CreatePaymentAsync(
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.Amount.EnsurePositive();
        if (_options.BindNotificationUrl && (string.IsNullOrEmpty(_options.DefaultCallbackUrl) ||
            (request.NotifyUrl != null && request.NotifyUrl != _options.DefaultCallbackUrl)))
            throw new ArgumentException("External registrations require the configured callback endpoint.", nameof(request));
        if (request.Amount.Currency != Currency.VND)
        {
            throw new GlobalPayException(
                $"ZaloPay only supports VND currency, but '{request.Amount.Currency}' was provided.",
                ProviderKey);
        }

        if (request.ProviderOptions is not (null or ZaloPayPaymentOptions)) throw new ArgumentException("Expected ZaloPay options.");
        var zpOptions = request.ProviderOptions as ZaloPayPaymentOptions;
        var requestId = request.ResolveRequestId();
        if (request.Binding != null && string.IsNullOrWhiteSpace(request.ProviderOrderId))
            throw new ArgumentException("Reserve app_trans_id before gateway submission.", nameof(request));
        long appTime = ResolveCreateTime(_options.UtcNow(), zpOptions?.ExplicitAppTimeMs);
        long amount = request.Amount.ToMinorUnits();
        string appTransId = request.ProviderOrderId ?? FormatAppTransId(requestId ?? request.MerchantOrderId, appTime);
        ValidateOrderId(appTransId, appTime);
        string appUser = string.IsNullOrWhiteSpace(request.CustomerId) ? _options.DefaultAppUser : request.CustomerId!;
        if (string.IsNullOrWhiteSpace(appUser)) throw new ArgumentException("ZaloPay requires app_user.");
        string itemsJson = string.IsNullOrWhiteSpace(zpOptions?.ItemsJson) ? "[]" : zpOptions!.ItemsJson!;

        var (bankCode, embedDataJson, methodCode, _) = SelectMethod(request, zpOptions, Descriptor,
            _options.DefaultBankCode, _options.EnableLegacyCardBankCodes);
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
        bool qr = methodCode == "vietqr";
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
                PaymentAttemptId = request.PaymentAttemptId, ProviderOrderId = appTransId, PaymentMethodCode = methodCode
            },
            RawSubStatusCode = response.SubReturnCode?.ToString(CultureInfo.InvariantCulture),
            Status = status,
            Amount = Money.Vnd(amount),
            NextAction = nextAction,
            RawStatusCode = response.ReturnCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.ReturnMessage
        };
    }

    /// <summary>Prepare the channel order ID with the same clock and validation used at submission.</summary>
    public string GenerateOrderId(string paymentAttemptId)
    {
        if (string.IsNullOrWhiteSpace(paymentAttemptId)) throw new ArgumentException("Payment attempt ID is required.");
        long time = _options.UtcNow().ToUnixTimeMilliseconds();
        string id = FormatAppTransId(paymentAttemptId, time);
        ValidateOrderId(id, time);
        return id;
    }

    private static long ResolveCreateTime(DateTimeOffset now, long? supplied)
    {
        var current = now.ToUnixTimeMilliseconds();
        if (supplied.HasValue && VietnamDate(supplied.Value) != VietnamDate(current))
            throw new ArgumentException("Explicit app_time must fall on the current Vietnam date.",
                nameof(ZaloPayPaymentOptions.ExplicitAppTimeMs));
        return supplied ?? current;
    }

    private static void ValidateOrderId(string id, long? time)
    {
        if (!HasDatePrefix(id) || id.Length > 40 ||
            id.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '|') ||
            !DateTime.TryParseExact("20" + id.Substring(0, 6), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            (time.HasValue && date != VietnamDate(time.Value)))
            throw new ArgumentException("Invalid app_trans_id or Vietnam date prefix.", nameof(id));
    }

    async Task<PaymentResult?> IPaymentLookupProvider.FindPaymentAsync(QueryPaymentRequest request, CancellationToken ct)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (request.ExpectedAmount is { } amount && amount.Currency != Currency.VND)
            throw new ArgumentException("ZaloPay payments require VND.", nameof(request));
        string? original = request.ResolveOrderId(ProviderKey);
        if (original == null && (request.Payment != null || request.ProviderTransactionId != null))
            throw new ArgumentException("Supply the original app_trans_id for this payment.", nameof(request));

        // A historical app_trans_id retains its original Vietnam date even after midnight or restart.
        string id = original ?? request.MerchantOrderId;
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("An app_trans_id is required.", nameof(request));
        ValidateOrderId(id, time: null);
        var query = original == null ? request with { ProviderOrderId = id } : request;
        var (order, response) = await ReadOrderAsync(query, ct).ConfigureAwait(false);
        if (response.SubReturnCode == -101)
        {
            if (response.ReturnCode != 2 || response.IsProcessing || response.Amount != 0 || response.ZpTransId != 0)
                throw new PaymentProtocolException("Conflicting ZaloPay order absence evidence.", ProviderKey);
            return null;
        }
        if (response.SubReturnCode is -92 or -401 or -402)
            throw new GlobalPayException("ZaloPay rejected the order lookup.", ProviderKey,
                response.SubReturnCode.Value.ToString(CultureInfo.InvariantCulture));
        return MapOrder(query, order, response);
    }

    public async Task<PaymentResult> QueryPaymentAsync(
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        var (order, response) = await ReadOrderAsync(request, cancellationToken).ConfigureAwait(false);
        return MapOrder(request, order, response);
    }

    private async Task<(string Order, ZaloPayQueryResponse Response)> ReadOrderAsync(QueryPaymentRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (request.ProviderTransactionId is { } legacy && request.Payment?.ProviderTransactionId is { } confirmed && legacy != confirmed)
            throw new ArgumentException("Conflicting settlement transaction IDs.", nameof(request));

        if (request.ProviderOptions is not (null or ZaloPayPaymentOptions)) throw new ArgumentException("Expected ZaloPay options.");
        string appTransId = request.ResolveOrderId(ProviderKey) ??
            (request.Payment?.PaymentAttemptId == null ? request.MerchantOrderId :
                throw new ArgumentException("An identified payment attempt requires its original ProviderOrderId.",
                    nameof(request.ProviderOrderId)));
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
        return (appTransId, response);
    }

    private PaymentResult MapOrder(QueryPaymentRequest request, string appTransId, ZaloPayQueryResponse response)
    {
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
                PaymentMethodCode = request.Payment?.PaymentMethodCode,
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

    string IRefundPreparationProvider.PrepareRefundRequestId(RefundRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        // Generate and validate against one Vietnam date, even at the midnight boundary.
        long timestamp = _options.UtcNow().ToUnixTimeMilliseconds();
        var id = request.ProviderRefundRequestId ?? request.IdempotencyKey ?? FormatRefundId(request.MerchantRefundId, timestamp);
        return PrepareRefund(request with { ProviderRefundRequestId = id }, timestamp).RefundId;
    }

    /// <summary>Run local validation before committing a reservation. Submission checks again at send time.</summary>
    public void ValidateRefundRequest(RefundRequest request) =>
        PrepareRefund(request, _options.UtcNow().ToUnixTimeMilliseconds());

    private (string Transaction, long Amount, string RefundId) PrepareRefund(RefundRequest request, long timestamp)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (request.ProviderOptions is not (null or ZaloPayPaymentOptions)) throw new ArgumentException("Expected ZaloPay options.");
        request.RefundAmount.EnsurePositive();
        if (request.RefundAmount.Currency != Currency.VND)
            throw new GlobalPayException("ZaloPay refunds require VND.", ProviderKey);
        request.ValidateFor(ProviderKey);
        if (request.ProviderTransactionId is { } legacy && request.Payment?.ProviderTransactionId is { } confirmed && legacy != confirmed)
            throw new ArgumentException("Conflicting settlement transaction IDs.", nameof(request));
        string? transaction = request.Payment == null ? request.ProviderTransactionId : request.Payment.ProviderTransactionId;
        if (!long.TryParse(transaction, NumberStyles.None, CultureInfo.InvariantCulture, out long original) || original <= 0)
            throw new ArgumentException("ZaloPay refunds require a confirmed zp_trans_id from a successful query or verified payment notification.", nameof(request));

        long amount = request.RefundAmount.ToMinorUnits();
        if (amount < _options.MinimumRefundVnd || amount > _options.MaximumRefundVnd)
            throw new ArgumentOutOfRangeException(nameof(request), "ZaloPay refund outside configured limits.");
        if (request.Binding != null && string.IsNullOrWhiteSpace(request.ProviderRefundRequestId))
            throw new ArgumentException("Reserve m_refund_id before gateway submission.", nameof(request));
        string id = request.ProviderRefundRequestId ?? FormatRefundId(request.MerchantRefundId, timestamp);
        ValidateRefundId(id, timestamp, submitting: true);
        return (transaction!, amount, id);
    }

    public async Task<RefundResult> RefundAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        long timestamp = _options.UtcNow().ToUnixTimeMilliseconds();
        var (transaction, amount, mRefundId) = PrepareRefund(request, timestamp);
        string description = string.IsNullOrWhiteSpace(request.Reason)
            ? $"Refund for {request.MerchantOrderId}"
            : request.Reason!;

        string mac = ComputeRefundMac(
            _options.Key1,
            _options.AppId,
            transaction,
            amount,
            description,
            timestamp);

        var form = new Dictionary<string, string>
        {
            ["app_id"] = _options.AppId.ToString(CultureInfo.InvariantCulture),
            ["m_refund_id"] = mRefundId,
            ["zp_trans_id"] = transaction,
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

        ValidateRefundStatus(response);

        // Acceptance is not settlement. Ambiguous or duplicate submissions must be reconciled by the original ID.
        var status = response.ReturnCode == 2 && response.SubReturnCode is -13 or -32 or -401 or -402
            ? RefundStatus.Failed : RefundStatus.Pending;
        string? refundId = RefundId(response);
        string code = response.ReturnCode.ToString(CultureInfo.InvariantCulture);
        string? subCode = response.SubReturnCode?.ToString(CultureInfo.InvariantCulture);
        bool wrongId = response.MerchantRefundId != null && response.MerchantRefundId != mRefundId;
        if (wrongId || (response.Amount is { } echoed && echoed != amount))
            throw new PaymentProtocolException(wrongId ? "ZaloPay returned a different m_refund_id." : "ZaloPay refund amount mismatch.",
                ProviderKey, new ZaloPayRefundConflictException(ProviderKey, status, refundId,
                    response.Amount is { } reported ? Money.Vnd(reported) : null, code, subCode));
        return new RefundResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = ProviderKey, Payment = request.Payment, MerchantRefundId = request.MerchantRefundId,
                ProviderRefundRequestId = mRefundId, ProviderRefundId = refundId
            },
            RawSubStatusCode = subCode,
            ProviderKey = ProviderKey,
            MerchantOrderId = request.MerchantOrderId,
            MerchantRefundId = mRefundId,
            ProviderRefundId = refundId ?? string.Empty,
            RefundAmount = Money.Vnd(amount),
            Status = status,
            RawStatusCode = code,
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
        if (request.ExpectedAmount is { } reserved)
        {
            reserved.EnsurePositive();
            if (reserved.Currency != Currency.VND) throw new ArgumentException("ZaloPay refunds require VND.", nameof(request));
        }
        var binding = request.Binding ?? request.Payment?.Binding;
        if ((request.Payment is { } payment && (payment.ProviderKey != ProviderKey || payment.AccountId != null ||
                (payment.Binding != null && payment.Binding != binding))) ||
            (binding != null && (binding.ChannelKey != PaymentProviders.ZaloPay || binding.ProviderKey != ProviderKey ||
                binding.MerchantId != _options.AppId.ToString(CultureInfo.InvariantCulture) ||
                binding.Address.UseSandbox != _options.UseSandbox || binding.AccountId != null)))
            throw new ArgumentException("Refund belongs to another ZaloPay registration.", nameof(request));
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

        string? refundId = RefundId(response);
        Money? confirmed = response.Amount is { } amount ? Money.Vnd(amount) : null;
        string code = response.ReturnCode.ToString(CultureInfo.InvariantCulture);
        string? subCode = response.SubReturnCode?.ToString(CultureInfo.InvariantCulture);
        // -1 and -16 are in progress. -101, rate limits, service and request errors do not prove a failed refund.
        var status = (response.ReturnCode, response.SubReturnCode) switch
        {
            (1, null or 0 or 1) => RefundStatus.Succeeded,
            (2, -2 or -13 or -14 or -32) => RefundStatus.Failed,
            _ => RefundStatus.Pending
        };
        if ((response.MerchantRefundId != null && response.MerchantRefundId != id) ||
            (refundId != null && request.ProviderRefundId != null && request.ProviderRefundId != refundId) ||
            response.Amount is <= 0 || (confirmed != null && request.ExpectedAmount is { } expected && confirmed != expected))
        {
            // Preserve the public protocol failure and expose only the fields needed to hold the reservation.
            throw new PaymentProtocolException("ZaloPay refund query conflicts with the reservation.", ProviderKey,
                new ZaloPayRefundConflictException(ProviderKey, status, refundId, confirmed, code, subCode));
        }
        ValidateRefundStatus(response);
        return new RefundQueryResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = ProviderKey, MerchantRefundId = request.MerchantRefundId, ProviderRefundRequestId = id,
                // The query does not echo the original payment. Carry the verified reservation forward.
                ProviderRefundId = refundId ?? request.ProviderRefundId, Payment = request.Payment, Binding = binding
            },
            ConfirmedAmount = confirmed,
            Status = status,
            RawStatusCode = code,
            RawSubStatusCode = subCode,
            StatusMessage = response.SubReturnMessage ?? response.ReturnMessage
        };
    }

    private static string? RefundId(ZaloPayRefundResponse response) =>
        response.RefundId is > 0 ? response.RefundId.Value.ToString(CultureInfo.InvariantCulture) : null;

    private void ValidateRefundStatus(ZaloPayRefundResponse response)
    {
        if (response.ReturnCode is < 1 or > 3)
            throw new PaymentProtocolException("Invalid ZaloPay refund status.", ProviderKey);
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
public static partial class ZaloPayGatewayBuilderExtensions
{
    public static TBuilder AddZaloPay<TBuilder>(
        this TBuilder builder,
        ZaloPayOptions options)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (options is null) throw new ArgumentNullException(nameof(options));

        if (builder is IPaymentRegistrationBuilder registrations) RegisterOperations(registrations);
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
