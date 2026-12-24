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
public sealed partial class MomoPaymentProvider : IPaymentLookupProvider, IRefundPreparationProvider, IRefundQueryProvider, IWebhookPaymentProvider, IPaymentMethodQueryProvider, IPaymentMerchantIdentity
{
    private readonly IPaymentHttpTransport _transport;
    private readonly MomoOptions _options;

    public PaymentProviderKey ProviderKey => _options.ProviderKey;
    string IPaymentMerchantIdentity.MerchantId => _options.PartnerCode;
    string? IPaymentMerchantIdentity.AccountId => null;
    public PaymentProviderDescriptor Descriptor { get; }

    public MomoPaymentProvider(IPaymentHttpTransport transport, MomoOptions options)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options?.Snapshot() ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        Descriptor = Describe(_options);
    }

    public static PaymentProviderDescriptor Describe(MomoOptions options)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        return Describe(options, options.ConfirmationStore != null);
    }

    /// <summary>Describe a directory revision without loading credentials or resolving the decision store.
    /// Live confirmation requires the same durable journal on every worker.</summary>
    public static PaymentProviderDescriptor Describe(MomoOptions options, bool hasConfirmationStore)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        var descriptor = new PaymentProviderDescriptor
        {
            Capabilities = PaymentCapability.CreatePayment | PaymentCapability.QueryPayment | PaymentCapability.FindPayment |
                PaymentCapability.PrepareRefund | PaymentCapability.Refund | PaymentCapability.QueryRefund |
                PaymentCapability.QueryPaymentMethods | PaymentCapability.VerifyPaymentNotification,
            ProviderKey = options.ProviderKey,
            ChannelKey = PaymentProviders.Momo,
            Preparation = new Checkout(options),
            UseSandbox = options.UseSandbox,
            DisplayName = "MoMo E-Wallet (Vietnam)",
            Priority = options.Priority,
            SupportedCountries = new[] { "VN" },
            HasFixedPaymentCurrencies = true,
            SupportedCurrencies = new[] { Currency.VND },
            Methods = BuildMethods(options),
            SupportedWalletBrands = new[] { "momo" }
        };
        return options.UseSandbox || hasConfirmationStore
            ? descriptor.WithOperation(PaymentCapability.ConfirmPayment, MomoGatewayBuilderExtensions.ConfirmPayment)
            : descriptor;
    }

    public async Task<PaymentResult> CreatePaymentAsync(
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.Amount.EnsurePositive();
        if (_options.BindNotificationUrl && (string.IsNullOrEmpty(_options.DefaultIpnUrl) ||
            (request.NotifyUrl != null && request.NotifyUrl != _options.DefaultIpnUrl)))
            throw new ArgumentException("External registrations require the configured callback endpoint.", nameof(request));
        if (request.Amount.Currency != Currency.VND)
        {
            throw new GlobalPayException(
                $"MoMo Pay only supports VND currency, but '{request.Amount.Currency}' was provided.",
                ProviderKey);
        }

        var momoExt = GetOptions(request.ProviderOptions);
        string orderId = request.ProviderOrderId ?? request.PaymentAttemptId ?? request.MerchantOrderId;
        string requestId = request.ResolveRequestId() ?? orderId;
        if (string.IsNullOrWhiteSpace(orderId)) throw new ArgumentException("MoMo orderId is required.");

        string redirectUrl = !string.IsNullOrWhiteSpace(request.ReturnUrl)
            ? request.ReturnUrl!
            : _options.DefaultRedirectUrl;
        string ipnUrl = !string.IsNullOrWhiteSpace(request.NotifyUrl)
            ? request.NotifyUrl!
            : _options.DefaultIpnUrl;
        string requestType = SelectRequestType(request, momoExt, Descriptor, _options.DefaultRequestType);
        if (_options.RequireCheckoutUrls && (string.IsNullOrWhiteSpace(ipnUrl) || string.IsNullOrWhiteSpace(redirectUrl)))
            throw new ArgumentException("MoMo checkout requires both IPN and redirect URLs.", nameof(request));
        string extraData = momoExt.ExtraData ?? string.Empty;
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
            orderId,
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
            OrderId = orderId,
            OrderInfo = orderInfo,
            RedirectUrl = redirectUrl,
            IpnUrl = ipnUrl,
            RequestType = requestType,
            ExtraData = extraData,
            Lang = _options.Language,
            AutoCapture = momoExt.AutoCapture,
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

        ValidateEcho(response.PartnerCode, response.OrderId, orderId, response.RequestId, requestId);
        CheckRequestResult(response.ResultCode);
        var status = response.ResultCode == 0 ? PaymentStatus.RequiresAction : MapResultCodeToStatus(response.ResultCode);
        var nextAction = PaymentNextAction.None;
        if (response.ResultCode == 0)
        {
            if (response.OrderId != orderId || response.RequestId != requestId || response.Amount != amount)
                throw new PaymentProtocolException("MoMo create response does not match the request.", ProviderKey);

            bool qr = request.PreferredMethod == PaymentMethodType.QrCode;
            bool canRedirect = !string.IsNullOrWhiteSpace(response.PayUrl);
            bool canOpenApp = !string.IsNullOrWhiteSpace(response.Deeplink);
            if (qr ? string.IsNullOrWhiteSpace(response.QrCodeUrl) :
                !canRedirect && (!canOpenApp || request.PreferredMethod is PaymentMethodType.Card or PaymentMethodType.RedirectGateway))
                throw new PaymentProtocolException("MoMo create response has no usable payment action.", ProviderKey);

            nextAction = new PaymentNextAction
            {
                ActionType = qr ? NextActionType.QrCode : canRedirect ? NextActionType.RedirectUrl : NextActionType.DeepLink,
                RedirectUrl = response.PayUrl, QrCodeContent = response.QrCodeUrl, DeepLinkUrl = response.Deeplink
            };
        }

        return new PaymentResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = orderId,
            ProviderTransactionId = requestId,
            Identifiers = new PaymentIdentifiers
            {
                ProviderKey = ProviderKey, MerchantOrderId = request.MerchantOrderId, PaymentAttemptId = request.PaymentAttemptId,
                ProviderOrderId = orderId, ProviderRequestId = requestId, PaymentMethodCode = requestType
            },
            Status = status,
            Amount = Money.Vnd(amount),
            NextAction = nextAction,
            RawStatusCode = response.ResultCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.Message
        };
    }

    async Task<PaymentResult?> IPaymentLookupProvider.FindPaymentAsync(QueryPaymentRequest request, CancellationToken ct)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (request.ExpectedAmount is { } amount && amount.Currency != Currency.VND)
            throw new ArgumentException("MoMo payments require VND.", nameof(request));
        _ = GetOptions(request.ProviderOptions);
        // Only the bare legacy form asserts that the merchant reference itself was sent as orderId.
        // Never reconstruct an identified attempt from its request ID or settlement transaction.
        if (request.ResolveOrderId(ProviderKey) == null && (request.Payment != null || request.ProviderTransactionId != null))
            throw new ArgumentException("Supply the original MoMo orderId for this payment.", nameof(request));

        // Result 42 can mean either an invalid ID or no match. Preserve the query error and hold evidence.
        return await QueryPaymentAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<PaymentResult> QueryPaymentAsync(
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (request.ProviderTransactionId is { } legacy && request.Payment?.ProviderTransactionId is { } confirmed && legacy != confirmed)
            throw new ArgumentException("Conflicting settlement transaction IDs.", nameof(request));

        string? originalOrder = request.ResolveOrderId(ProviderKey);
        string orderId = originalOrder ??
            (request.Payment?.PaymentAttemptId == null ? request.MerchantOrderId :
                throw new ArgumentException("An identified payment attempt requires its original ProviderOrderId.",
                    nameof(request.ProviderOrderId)));
        if (string.IsNullOrWhiteSpace(orderId)) throw new ArgumentException("MoMo orderId is required.");
        string requestId = Guid.NewGuid().ToString("N");
        string signature = ComputeQuerySignature(
            _options.AccessKey,
            _options.SecretKey,
            orderId,
            _options.PartnerCode,
            requestId);

        var payload = new MomoQueryRequest
        {
            PartnerCode = _options.PartnerCode,
            RequestId = requestId,
            OrderId = orderId,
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

        ValidateEcho(response.PartnerCode, response.OrderId, orderId, response.RequestId, requestId);
        CheckRequestResult(response.ResultCode);
        var status = MapResultCodeToStatus(response.ResultCode);
        string? transaction = response.TransId > 0
            ? response.TransId.ToString(CultureInfo.InvariantCulture) : null;
        // Never synthesize a matching order for a cancellation used in bound hold reconciliation.
        if ((status == PaymentStatus.Cancelled && request.Payment?.Binding != null &&
             request.ExpectedAmount != null && response.OrderId != orderId) ||
            (status is PaymentStatus.Succeeded or PaymentStatus.Authorized &&
             (response.OrderId != orderId || transaction == null || response.Amount <= 0)) ||
            (transaction != null && request.Payment?.ProviderTransactionId is { } expectedId && expectedId != transaction) ||
            (response.Amount > 0 && request.ExpectedAmount is { } expected && Money.Vnd(response.Amount) != expected))
            throw new PaymentProtocolException("MoMo query returned an incomplete or mismatched transaction.", ProviderKey);

        var ids = new PaymentIdentifiers
        {
            ProviderKey = ProviderKey, MerchantOrderId = request.MerchantOrderId, PaymentAttemptId = request.Payment?.PaymentAttemptId,
            ProviderOrderId = orderId, ProviderRequestId = request.Payment?.ProviderRequestId,
            PaymentMethodCode = request.Payment?.PaymentMethodCode,
            ProviderTransactionId = status == PaymentStatus.Succeeded ? transaction : null
        };
        var amount = Money.Vnd(response.Amount);
        // A status-only query can report a hold, but cannot authorize an operation against an unverified reservation.
        MomoAuthorization? authorization = null;
        if (status == PaymentStatus.Authorized && transaction != null && originalOrder != null &&
            request.ExpectedAmount == amount &&
            request.Payment is { Binding: { } binding, ProviderTransactionId: null, AccountId: null } &&
            binding.ChannelKey == PaymentProviders.Momo && binding.ProviderKey == ProviderKey && binding.AccountId == null &&
            binding.MerchantId == _options.PartnerCode && binding.Address.UseSandbox == _options.UseSandbox)
            authorization = new MomoAuthorization(ids with { Binding = binding }, amount, transaction);

        return new PaymentResult
        {
            ProviderKey = ProviderKey,
            MerchantOrderId = orderId,
            ProviderTransactionId = response.TransId.ToString(CultureInfo.InvariantCulture),
            Identifiers = ids,
            Authorization = authorization,
            Status = status,
            Amount = amount,
            RawStatusCode = response.ResultCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.Message
        };
    }

    string IRefundPreparationProvider.PrepareRefundRequestId(RefundRequest request) => ValidateRefund(request).RequestId;

    private (long Transaction, long Amount, string RequestId) ValidateRefund(RefundRequest request)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.RefundAmount.EnsurePositive();
        if (request.RefundAmount.Currency != Currency.VND)
            throw new GlobalPayException("Momo refunds require VND.", ProviderKey);
        request.ValidateFor(ProviderKey);
        if (request.ProviderTransactionId is { } legacy && request.Payment?.ProviderTransactionId is { } confirmed && legacy != confirmed)
            throw new ArgumentException("Conflicting settlement transaction IDs.", nameof(request));
        string? original = request.Payment == null ? request.ProviderTransactionId : request.Payment.ProviderTransactionId;
        if (request.MerchantRefundId == (request.Payment?.ProviderOrderId ?? request.MerchantOrderId) ||
            !long.TryParse(original, NumberStyles.None, CultureInfo.InvariantCulture, out long transId) || transId <= 0)
        {
            throw new ArgumentException("MoMo refunds require a confirmed transId from a successful query or verified payment notification.", nameof(request));
        }

        string requestId = request.ProviderRefundRequestId ?? request.IdempotencyKey ?? request.MerchantRefundId;
        var requested = GetOptions(request.ProviderOptions).RequestType;
        if (requested != null && request.Payment?.PaymentMethodCode is { } saved && saved != requested)
            throw new ArgumentException("Refund product differs from the original payment.");
        var product = request.Payment?.PaymentMethodCode ?? requested ?? _options.DefaultRequestType;
        return (transId, ValidateAmount(request.RefundAmount, product), requestId);
    }

    public async Task<RefundResult> RefundAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        var (transId, amount, requestId) = ValidateRefund(request);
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

        ValidateEcho(response.PartnerCode, response.OrderId, request.MerchantRefundId, response.RequestId, requestId);
        CheckRequestResult(response.ResultCode);
        if (response.ResultCode == 0 && (response.OrderId != request.MerchantRefundId || response.RequestId != requestId))
            throw new PaymentProtocolException("MoMo refund does not match the request.", ProviderKey);
        var (status, transaction, _) = ReadRefundEvidence(response.ResultCode, response.TransId, response.Amount, request.RefundAmount);

        return new RefundResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = ProviderKey, Payment = request.Payment, MerchantRefundId = request.MerchantRefundId,
                ProviderRefundRequestId = requestId,
                ProviderRefundId = transaction
            },
            ProviderKey = ProviderKey,
            MerchantOrderId = request.MerchantOrderId,
            MerchantRefundId = request.MerchantRefundId,
            ProviderRefundId = response.TransId.ToString(CultureInfo.InvariantCulture),
            RefundAmount = request.RefundAmount,
            Status = status,
            RawStatusCode = response.ResultCode.ToString(CultureInfo.InvariantCulture),
            StatusMessage = response.Message
        };
    }

    private void ValidateEcho(string partner, string order, string expectedOrder, string request, string expectedRequest)
    {
        if ((!string.IsNullOrEmpty(partner) && partner != _options.PartnerCode) ||
            (!string.IsNullOrEmpty(order) && order != expectedOrder) ||
            (!string.IsNullOrEmpty(request) && request != expectedRequest))
            throw new PaymentProtocolException("MoMo returned a different partner, order or request ID.", ProviderKey);
    }

    private static readonly MomoPaymentOptions DefaultPaymentOptions = new();

    private static MomoPaymentOptions GetOptions(IProviderPaymentOptions? options) =>
        options == null ? DefaultPaymentOptions : options as MomoPaymentOptions ?? throw new ArgumentException("Expected MoMo options.");

    private sealed class Checkout : PaymentPreparation
    {
        private readonly string _defaultProduct;
        private readonly bool _needsIpn;
        private readonly bool _needsRedirect;
        public Checkout(MomoOptions options) : base(options.DefaultIpnUrl, options.DefaultRedirectUrl)
        {
            _defaultProduct = options.DefaultRequestType;
            _needsIpn = options.RequireCheckoutUrls && string.IsNullOrWhiteSpace(options.DefaultIpnUrl);
            _needsRedirect = options.RequireCheckoutUrls && string.IsNullOrWhiteSpace(options.DefaultRedirectUrl);
            RequiresExternalCallback = true;
        }

        protected override bool CanAutoSelect(PaymentRouteCriteria criteria, PaymentProviderDescriptor descriptor) =>
            criteria.PaymentMethod != PaymentMethodType.Any ||
            descriptor.Methods.Any(m => m.MethodCode == _defaultProduct && m.IsActive && m.SupportsAmount(criteria.Amount));

        protected override string GetChannelTerms(CreatePaymentRequest request) =>
            GetOptions(request.ProviderOptions).AutoCapture ? "auto" : "manual";

        protected override string? GetCorrelationTerm(CreatePaymentRequest request) =>
            GetOptions(request.ProviderOptions).ExtraData is { Length: > 0 } value ? value : null;

        public override CreatePaymentRequest Prepare(PaymentProviderDescriptor descriptor, CreatePaymentRequest request)
        {
            if ((_needsIpn && string.IsNullOrWhiteSpace(request.NotifyUrl)) ||
                (_needsRedirect && string.IsNullOrWhiteSpace(request.ReturnUrl)))
                throw new ArgumentException("MoMo checkout requires both IPN and redirect URLs.", nameof(request));
            var options = GetOptions(request.ProviderOptions);
            string product = SelectRequestType(request, options, descriptor, _defaultProduct);
            string order = request.ProviderOrderId ?? request.PaymentAttemptId ?? request.MerchantOrderId;
            if (string.IsNullOrWhiteSpace(order)) throw new ArgumentException("MoMo orderId is required.");
            return request with
            {
                PaymentMethodCode = product, ProviderOrderId = order, ProviderOptions = options,
                ProviderRequestId = request.ResolveRequestId() ?? order
            };
        }
    }

    private static string SelectRequestType(CreatePaymentRequest request, MomoPaymentOptions? options,
        PaymentProviderDescriptor descriptor, string defaultProduct)
    {
        if (options?.RequestType != null && request.PaymentMethodCode != null && options.RequestType != request.PaymentMethodCode)
            throw new ArgumentException("Conflicting MoMo products.");
        string? code = options?.RequestType ?? request.PaymentMethodCode;
        if (code == null && request.PreferredMethod == PaymentMethodType.Any) code = defaultProduct;
        var methods = descriptor.Methods.Where(m =>
            (code == null || m.MethodCode == code) && m.SupportsAmount(request.Amount) &&
            (request.PreferredMethod == PaymentMethodType.Any || m.Category == request.PreferredMethod));
        var selected = methods.OrderByDescending(m => m.MethodCode == defaultProduct).FirstOrDefault();
        if (selected == null) throw new ArgumentException("MoMo product is disabled, conflicting or outside its limits.");
        if (options?.AutoCapture == false && selected.MethodCode is not ("captureWallet" or "payWithCC"))
            throw new ArgumentException("Manual capture requires a MoMo wallet or international card.");
        return selected.MethodCode;
    }

    private static long ValidateAmount(Money value, string requestType)
    {
        long amount = value.ToMinorUnits();
        long minimum = requestType == "payWithATM" ? 10_000 : 1_000;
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
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Descriptor.FilterMethods(query));
    }

    private static IReadOnlyList<AvailablePaymentMethod> BuildMethods(MomoOptions options)
    {
        var methods = new List<AvailablePaymentMethod>();
        void Add(string code, string title, PaymentMethodType type, params string[] flows) =>
            methods.Add(new AvailablePaymentMethod
            {
                ProviderKey = options.ProviderKey, MethodCode = code, DisplayName = title, Category = type,
                Flows = Array.AsReadOnly(flows), SupportedCurrencies = Array.AsReadOnly(new[] { Currency.VND }),
                SupportedCountries = Array.AsReadOnly(new[] { "VN" }),
                MinimumAmount = code == "payWithATM" ? 10_000 : 1_000, MaximumAmount = 50_000_000
            });

        Add("captureWallet", "MoMo Wallet", PaymentMethodType.Wallet, "redirect", "deeplink");
        Add("captureWallet", "MoMo QR", PaymentMethodType.QrCode, "qrcode");
        Add("captureWallet", "MoMo Web", PaymentMethodType.RedirectGateway, "redirect");
        if (options.EnablePayWithMethod || options.DefaultRequestType == "payWithMethod")
            Add("payWithMethod", "MoMo Checkout", PaymentMethodType.RedirectGateway, "redirect");
        if (options.EnableInternationalCard || options.DefaultRequestType == "payWithCC")
            Add("payWithCC", "International Card", PaymentMethodType.Card, "redirect");
        if (options.EnableDomesticCard || options.DefaultRequestType == "payWithATM")
            Add("payWithATM", "Domestic ATM / NAPAS Card", PaymentMethodType.Card, "redirect");
        return methods;
    }

    public Task<WebhookEvent> VerifyAndParseWebhookAsync(
        WebhookRawContext context,
        CancellationToken cancellationToken = default)
    {
        if (context is null) throw new ArgumentNullException(nameof(context));

        cancellationToken.ThrowIfCancellationRequested();
        MomoIpnPayload? ipn;
        try { ipn = JsonSerializer.Deserialize(context.RawBody.Span, MomoJsonContext.Default.MomoIpnPayload); }
        catch (JsonException) { throw new WebhookSignatureException("Invalid or incomplete MoMo IPN.", ProviderKey); }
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

        if (ipn.PartnerCode != _options.PartnerCode)
            throw new WebhookSignatureException("MoMo partner mismatch.", ProviderKey);
        var status = MapResultCodeToStatus(ipn.ResultCode);
        if (string.IsNullOrWhiteSpace(ipn.OrderId) || string.IsNullOrWhiteSpace(ipn.RequestId) ||
            ipn.Amount <= 0 || ipn.ResponseTime <= 0 ||
            (status is PaymentStatus.Succeeded or PaymentStatus.Authorized && ipn.TransId <= 0))
            throw new PaymentProtocolException("MoMo IPN has no verifiable order or transaction.", ProviderKey);

        return Task.FromResult(new WebhookEvent
        {
            ProviderKey = ProviderKey,
            EventId = ipn.RequestId + ":" + ipn.ResultCode.ToString(CultureInfo.InvariantCulture),
            EventType = "momo.payment." + status.ToString().ToLowerInvariant(),
            RawStatusCode = ipn.ResultCode.ToString(CultureInfo.InvariantCulture),
            Identifiers = new PaymentIdentifiers
            {
                ProviderKey = ProviderKey, ProviderOrderId = ipn.OrderId, ProviderRequestId = ipn.RequestId,
                ProviderTransactionId = status == PaymentStatus.Succeeded ? ipn.TransId.ToString(CultureInfo.InvariantCulture) : null
            },
            MerchantOrderId = ipn.OrderId,
            ProviderTransactionId = ipn.TransId.ToString(CultureInfo.InvariantCulture),
            PaymentStatus = status,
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

    // A failed API request does not establish the state of a payment or a refund.
    private void CheckRequestResult(int code)
    {
        if (code is 10 or 11 or 12 or 13 or 20 or 21 or 22 or 42 or 45 or 47)
            throw new GlobalPayException("MoMo could not process this request. Reconcile the original transaction.",
                ProviderKey, code.ToString(CultureInfo.InvariantCulture));
    }

    // https://developers.momo.vn/v3/docs/payment/api/result-handling/resultcode/
    // Duplicate IDs (40/41), concurrent operations (43), and unknown responses stay unresolved.
    private static bool IsFinalRejection(int code) => code is 98 or 99 or 1001 or 1002 or 1003 or 1004
        or 1005 or 1006 or 1007 or 1017 or 1026 or 1080 or 1081 or 1088 or 2019 or 4001 or 4002 or 4100;

    private static PaymentStatus MapResultCodeToStatus(int resultCode) => resultCode switch
    {
        0 => PaymentStatus.Succeeded,
        9000 => PaymentStatus.Authorized,
        1003 or 1006 or 1017 => PaymentStatus.Cancelled,
        1005 => PaymentStatus.Expired,
        _ when IsFinalRejection(resultCode) => PaymentStatus.Failed,
        _ => PaymentStatus.Pending
    };
}

/// <summary>
/// Fluent builder extensions for registering Vietnam MoMo Pay on both <see cref="PaymentGatewayBuilder"/> and DI <c>GlobalPayServiceBuilder</c>.
/// </summary>
public static partial class MomoGatewayBuilderExtensions
{
    public static TBuilder AddMomo<TBuilder>(
        this TBuilder builder,
        MomoOptions options)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (options is null) throw new ArgumentNullException(nameof(options));

        if (builder is IPaymentRegistrationBuilder registrations) registrations.AddOperation(ConfirmPayment);
        var snapshot = options.Snapshot();
        builder.AddProvider(transport => new MomoPaymentProvider(transport, snapshot));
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
