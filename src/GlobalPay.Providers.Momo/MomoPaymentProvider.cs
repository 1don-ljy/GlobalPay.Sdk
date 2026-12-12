using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using GlobalPay.Http;
using GlobalPay.Providers.Momo.Models;
using GlobalPay.Security;

namespace GlobalPay.Providers.Momo;

/// <summary>
/// Official Vietnam MoMo Pay v2 payment provider implementation.
/// Supports PayUrl, App-to-App DeepLink, VietQR/MoMo QR, Query, Refund, and alphabetical HMAC-SHA256 IPN verification.
/// </summary>
public sealed class MomoPaymentProvider : IRefundablePaymentProvider, IWebhookPaymentProvider, IPaymentMethodQueryProvider
{
    private readonly IPaymentHttpTransport _transport;
    private readonly MomoOptions _options;

    public PaymentProviderKey ProviderKey => _options.ProviderKey;
    public PaymentProviderDescriptor Descriptor { get; }

    public MomoPaymentProvider(IPaymentHttpTransport transport, MomoOptions options)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        Descriptor = new PaymentProviderDescriptor
        {
            ProviderKey = _options.ProviderKey,
            DisplayName = "MoMo E-Wallet (Vietnam)",
            Priority = _options.Priority,
            SupportedCountries = new[] { "VN" },
            SupportedCurrencies = new[] { Currency.VND },
            SupportedMethods = new[]
            {
                PaymentMethodType.Wallet,
                PaymentMethodType.QrCode,
                PaymentMethodType.RedirectGateway
            },
            SupportedWalletBrands = new[] { "momo" }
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
                $"MoMo Pay only supports VND currency, but '{request.Amount.Currency}' was provided.",
                ProviderKey);
        }

        var momoExt = request.ProviderOptions as MomoPaymentOptions;
        string requestId = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.MerchantOrderId
            : request.IdempotencyKey!;

        string redirectUrl = !string.IsNullOrWhiteSpace(request.ReturnUrl)
            ? request.ReturnUrl!
            : _options.DefaultRedirectUrl;
        string ipnUrl = !string.IsNullOrWhiteSpace(request.NotifyUrl)
            ? request.NotifyUrl!
            : _options.DefaultIpnUrl;
        string requestType = !string.IsNullOrWhiteSpace(momoExt?.RequestType)
            ? momoExt!.RequestType!
            : _options.DefaultRequestType;
        string extraData = momoExt?.ExtraData ?? string.Empty;
        string orderInfo = string.IsNullOrWhiteSpace(request.Description)
            ? $"Payment for order {request.MerchantOrderId}"
            : request.Description;
        long amount = ValidateAmount(request.Amount, requestType);

        string signature = ComputeCreateSignature(
            _options.AccessKey,
            _options.SecretKey,
            amount,
            extraData,
            ipnUrl,
            request.MerchantOrderId,
            orderInfo,
            _options.PartnerCode,
            redirectUrl,
            requestId,
            requestType);

        var payload = new MomoCreatePaymentRequest
        {
            PartnerCode = _options.PartnerCode,
            RequestId = requestId,
            Amount = amount,
            OrderId = request.MerchantOrderId,
            OrderInfo = orderInfo,
            RedirectUrl = redirectUrl,
            IpnUrl = ipnUrl,
            RequestType = requestType,
            ExtraData = extraData,
            Lang = _options.Language,
            AutoCapture = momoExt?.AutoCapture ?? true,
            Signature = signature
        };

        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/v2/gateway/api/create");
        var response = await _transport.SendJsonAsync(
            ProviderKey,
            HttpMethod.Post,
            uri,
            payload,
            MomoJsonContext.Default.MomoCreatePaymentRequest,
            MomoJsonContext.Default.MomoCreatePaymentResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        PaymentStatus status = response.ResultCode == 0
            ? PaymentStatus.RequiresAction
            : PaymentStatus.Failed;

        var nextAction = response.ResultCode == 0
            ? new PaymentNextAction
            {
                ActionType = request.PreferredMethod == PaymentMethodType.QrCode && !string.IsNullOrWhiteSpace(response.QrCodeUrl)
                    ? NextActionType.QrCode
                    : NextActionType.RedirectUrl,
                RedirectUrl = response.PayUrl,
                QrCodeContent = response.QrCodeUrl,
                DeepLinkUrl = response.Deeplink
            }
            : PaymentNextAction.None;

        return new PaymentResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = string.IsNullOrWhiteSpace(response.OrderId) ? request.MerchantOrderId : response.OrderId,
            ProviderTransactionId = response.RequestId,
            Status = status,
            Amount = Money.Vnd(amount),
            NextAction = nextAction,
            RawStatusCode = response.ResultCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.Message
        };
    }

    public async Task<PaymentResult> QueryPaymentAsync(
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));

        string requestId = Guid.NewGuid().ToString("N");
        string signature = ComputeQuerySignature(
            _options.AccessKey,
            _options.SecretKey,
            request.MerchantOrderId,
            _options.PartnerCode,
            requestId);

        var payload = new MomoQueryRequest
        {
            PartnerCode = _options.PartnerCode,
            RequestId = requestId,
            OrderId = request.MerchantOrderId,
            Lang = _options.Language,
            Signature = signature
        };

        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/v2/gateway/api/query");
        var response = await _transport.SendJsonAsync(
            ProviderKey,
            HttpMethod.Post,
            uri,
            payload,
            MomoJsonContext.Default.MomoQueryRequest,
            MomoJsonContext.Default.MomoQueryResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new PaymentResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = response.OrderId,
            ProviderTransactionId = response.TransId.ToString(CultureInfo.InvariantCulture),
            Status = MapResultCodeToStatus(response.ResultCode),
            Amount = Money.Vnd(response.Amount),
            RawStatusCode = response.ResultCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.Message
        };
    }

    public async Task<RefundResult> RefundAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.RefundAmount.EnsurePositive();
        if (request.RefundAmount.Currency != Currency.VND)
            throw new GlobalPayException("Momo refunds require VND.", ProviderKey);
        if (string.IsNullOrWhiteSpace(request.ProviderTransactionId) ||
            !long.TryParse(request.ProviderTransactionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long transId))
        {
            throw new ArgumentException("MoMo RefundAsync requires a numeric ProviderTransactionId (transId).", nameof(request));
        }

        string requestId = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? request.MerchantRefundId
            : request.IdempotencyKey!;
        long amount = ValidateAmount(request.RefundAmount, _options.DefaultRequestType);
        string description = request.Reason ?? string.Empty;

        string signature = ComputeRefundSignature(
            _options.AccessKey,
            _options.SecretKey,
            amount,
            description,
            request.MerchantRefundId,
            _options.PartnerCode,
            requestId,
            transId);

        var payload = new MomoRefundRequest
        {
            PartnerCode = _options.PartnerCode,
            OrderId = request.MerchantRefundId,
            RequestId = requestId,
            Amount = amount,
            TransId = transId,
            Lang = _options.Language,
            Description = description,
            Signature = signature
        };

        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}/v2/gateway/api/refund");
        var response = await _transport.SendJsonAsync(
            ProviderKey,
            HttpMethod.Post,
            uri,
            payload,
            MomoJsonContext.Default.MomoRefundRequest,
            MomoJsonContext.Default.MomoRefundResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new RefundResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = request.MerchantOrderId,
            MerchantRefundId = request.MerchantRefundId,
            ProviderRefundId = response.TransId.ToString(CultureInfo.InvariantCulture),
            RefundAmount = Money.Vnd(response.Amount),
            Status = response.ResultCode == 0 ? RefundStatus.Succeeded : RefundStatus.Failed,
            RawStatusCode = response.ResultCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.Message
        };
    }

    private static long ValidateAmount(Money value, string requestType)
    {
        long amount = value.ToMinorUnits();
        long minimum = requestType is "payWithATM" or "payWithCC" ? 10_000 : 1_000;
        if (amount < minimum || amount > 50_000_000)
            throw new ArgumentOutOfRangeException(nameof(value), $"Expected {minimum} to 50000000 VND.");
        return amount;
    }

    public bool CanHandleWebhook(WebhookRawContext context)
    {
        if (context is null || context.RawBody.Length == 0)
        {
            return false;
        }

        string body = context.GetBodyAsUtf8String();
        return body.IndexOf("\"partnerCode\"", StringComparison.Ordinal) >= 0 &&
               body.IndexOf("\"signature\"", StringComparison.Ordinal) >= 0 &&
               body.IndexOf("\"resultCode\"", StringComparison.Ordinal) >= 0;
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
                MethodCode = "captureWallet",
                DisplayName = "MoMo E-Wallet / VietQR",
                Category = PaymentMethodType.Wallet,
                Flows = new[] { "redirect", "qrcode", "deeplink" },
                SupportedCurrencies = new[] { Currency.VND },
                SupportedCountries = new[] { "VN" }
            },
            new AvailablePaymentMethod
            {
                ProviderKey = ProviderKey,
                MethodCode = "payWithATM",
                DisplayName = "MoMo Domestic ATM / NAPAS Card",
                Category = PaymentMethodType.BankTransfer,
                Flows = new[] { "redirect" },
                SupportedCurrencies = new[] { Currency.VND },
                SupportedCountries = new[] { "VN" }
            },
            new AvailablePaymentMethod
            {
                ProviderKey = ProviderKey,
                MethodCode = "payWithCC",
                DisplayName = "MoMo International Credit Card",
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
        MomoIpnPayload? ipn = JsonSerializer.Deserialize(json, MomoJsonContext.Default.MomoIpnPayload);
        if (ipn is null || string.IsNullOrWhiteSpace(ipn.Signature))
        {
            throw new WebhookSignatureException("Invalid MoMo IPN JSON payload or missing signature.", ProviderKey);
        }

        string expectedSignature = ComputeIpnSignature(
            _options.AccessKey,
            _options.SecretKey,
            ipn.Amount,
            ipn.ExtraData,
            ipn.Message,
            ipn.OrderId,
            ipn.OrderInfo,
            ipn.OrderType,
            ipn.PartnerCode,
            ipn.PayType,
            ipn.RequestId,
            ipn.ResponseTime,
            ipn.ResultCode,
            ipn.TransId);

        if (!CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expectedSignature, ipn.Signature))
        {
            throw new WebhookSignatureException("MoMo IPN HMAC-SHA256 signature verification failed.", ProviderKey);
        }

        return Task.FromResult(new WebhookEvent
        {
            ProviderKey = ProviderKey,
            EventId = ipn.RequestId,
            EventType = ipn.ResultCode == 0 ? "momo.payment.succeeded" : "momo.payment.failed",
            MerchantOrderId = ipn.OrderId,
            ProviderTransactionId = ipn.TransId.ToString(CultureInfo.InvariantCulture),
            PaymentStatus = MapResultCodeToStatus(ipn.ResultCode),
            Amount = Money.Vnd(ipn.Amount),
            RawMessage = ipn.Message,
            RecommendedAckBody = string.Empty,
            RecommendedAckStatusCode = 204
        });
    }

    /// <summary>
    /// Computes MoMo v2 create payment HMAC-SHA256 signature using official alphabetical key ordering:
    /// accessKey=$accessKey&amp;amount=$amount&amp;extraData=$extraData&amp;ipnUrl=$ipnUrl&amp;orderId=$orderId&amp;orderInfo=$orderInfo&amp;partnerCode=$partnerCode&amp;redirectUrl=$redirectUrl&amp;requestId=$requestId&amp;requestType=$requestType
    /// </summary>
    public static string ComputeCreateSignature(
        string accessKey,
        string secretKey,
        long amount,
        string extraData,
        string ipnUrl,
        string orderId,
        string orderInfo,
        string partnerCode,
        string redirectUrl,
        string requestId,
        string requestType)
    {
        string rawHash =
            $"accessKey={accessKey}&amount={amount.ToString(CultureInfo.InvariantCulture)}&extraData={extraData}" +
            $"&ipnUrl={ipnUrl}&orderId={orderId}&orderInfo={orderInfo}&partnerCode={partnerCode}" +
            $"&redirectUrl={redirectUrl}&requestId={requestId}&requestType={requestType}";

        return CryptoHelper.ComputeHmacSha256Hex(secretKey, rawHash);
    }

    /// <summary>
    /// Computes MoMo v2 query status HMAC-SHA256 signature:
    /// accessKey=$accessKey&amp;orderId=$orderId&amp;partnerCode=$partnerCode&amp;requestId=$requestId
    /// </summary>
    public static string ComputeQuerySignature(
        string accessKey,
        string secretKey,
        string orderId,
        string partnerCode,
        string requestId)
    {
        string rawHash = $"accessKey={accessKey}&orderId={orderId}&partnerCode={partnerCode}&requestId={requestId}";
        return CryptoHelper.ComputeHmacSha256Hex(secretKey, rawHash);
    }

    /// <summary>
    /// Computes MoMo v2 refund HMAC-SHA256 signature:
    /// accessKey=$accessKey&amp;amount=$amount&amp;description=$description&amp;orderId=$orderId&amp;partnerCode=$partnerCode&amp;requestId=$requestId&amp;transId=$transId
    /// </summary>
    public static string ComputeRefundSignature(
        string accessKey,
        string secretKey,
        long amount,
        string description,
        string orderId,
        string partnerCode,
        string requestId,
        long transId)
    {
        string rawHash =
            $"accessKey={accessKey}&amount={amount.ToString(CultureInfo.InvariantCulture)}&description={description}" +
            $"&orderId={orderId}&partnerCode={partnerCode}&requestId={requestId}&transId={transId.ToString(CultureInfo.InvariantCulture)}";

        return CryptoHelper.ComputeHmacSha256Hex(secretKey, rawHash);
    }

    /// <summary>
    /// Computes MoMo v2 IPN webhook HMAC-SHA256 signature:
    /// accessKey=$accessKey&amp;amount=$amount&amp;extraData=$extraData&amp;message=$message&amp;orderId=$orderId&amp;orderInfo=$orderInfo&amp;orderType=$orderType&amp;partnerCode=$partnerCode&amp;payType=$payType&amp;requestId=$requestId&amp;responseTime=$responseTime&amp;resultCode=$resultCode&amp;transId=$transId
    /// </summary>
    public static string ComputeIpnSignature(
        string accessKey,
        string secretKey,
        long amount,
        string extraData,
        string message,
        string orderId,
        string orderInfo,
        string orderType,
        string partnerCode,
        string payType,
        string requestId,
        long responseTime,
        int resultCode,
        long transId)
    {
        string rawHash =
            $"accessKey={accessKey}&amount={amount.ToString(CultureInfo.InvariantCulture)}&extraData={extraData}" +
            $"&message={message}&orderId={orderId}&orderInfo={orderInfo}&orderType={orderType}" +
            $"&partnerCode={partnerCode}&payType={payType}&requestId={requestId}" +
            $"&responseTime={responseTime.ToString(CultureInfo.InvariantCulture)}" +
            $"&resultCode={resultCode.ToString(CultureInfo.InvariantCulture)}" +
            $"&transId={transId.ToString(CultureInfo.InvariantCulture)}";

        return CryptoHelper.ComputeHmacSha256Hex(secretKey, rawHash);
    }

    private static PaymentStatus MapResultCodeToStatus(int resultCode) => resultCode switch
    {
        0 => PaymentStatus.Succeeded,
        9000 => PaymentStatus.Authorized,
        1000 or 7000 or 7002 => PaymentStatus.Pending,
        1006 => PaymentStatus.Cancelled,
        1005 => PaymentStatus.Expired,
        _ => PaymentStatus.Failed
    };
}

/// <summary>
/// Fluent builder extensions for registering Vietnam MoMo Pay on both <see cref="PaymentGatewayBuilder"/> and DI <c>GlobalPayServiceBuilder</c>.
/// </summary>
public static class MomoGatewayBuilderExtensions
{
    public static TBuilder AddMomo<TBuilder>(
        this TBuilder builder,
        MomoOptions options)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (options is null) throw new ArgumentNullException(nameof(options));

        builder.AddProvider(transport => new MomoPaymentProvider(transport, options));
        return builder;
    }

    public static TBuilder AddMomo<TBuilder>(
        this TBuilder builder,
        Action<MomoOptions> configure)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (configure is null) throw new ArgumentNullException(nameof(configure));

        var options = new MomoOptions();
        configure(options);
        return builder.AddMomo(options);
    }
}
