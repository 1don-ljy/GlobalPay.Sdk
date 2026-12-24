using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex.Models;

namespace GlobalPay.Providers.Airwallex;

/// <summary>
/// Official-spec Airwallex payment provider implementation.
/// Features automatic OAuth2 bearer token caching & refresh, PaymentIntents API, Refunds API,
/// dynamic PaymentMethodTypes & Banks query APIs, and HMAC-SHA256 webhook verification (x-timestamp + raw body).
/// </summary>
public sealed partial class AirwallexPaymentProvider : IAirwallexPaymentProvider, IRefundPreparationProvider, IRefundQueryProvider, IWebhookNotificationProvider, IPaymentLoginIdentity
{
    public const string TimestampHeaderName = "x-timestamp";
    public const string SignatureHeaderName = "x-signature";

    private readonly IPaymentHttpTransport _transport;
    private readonly AirwallexOptions _options;
    private readonly TokenCache _paymentTokens = new();
    private readonly TokenCache? _managementTokens;
    private sealed record BearerToken(string Value, DateTimeOffset RefreshAt);
    private sealed class TokenCache
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        private BearerToken? _token;
        internal BearerToken? Token => Volatile.Read(ref _token);
        internal void Publish(BearerToken token) => Volatile.Write(ref _token, token);
        internal void Reject(BearerToken token) => Interlocked.CompareExchange(ref _token, null, token);
    }

    public PaymentProviderKey ProviderKey => _options.ProviderKey;
    string IPaymentMerchantIdentity.MerchantId => _options.ClientId;
    string? IPaymentMerchantIdentity.AccountId => _options.OnBehalfOfAccountId;
    string? IPaymentLoginIdentity.LoginAsAccountId => _options.LoginAsAccountId;
    public PaymentProviderDescriptor Descriptor { get; }

    public AirwallexPaymentProvider(IPaymentHttpTransport transport, AirwallexOptions options)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options?.Snapshot() ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        if (_options.WebhookManagement != null) _managementTokens = new TokenCache();

        Descriptor = Describe(_options);
    }

    /// <summary>Project the merchant's checkout settings without requiring any credentials.</summary>
    public static PaymentProviderDescriptor Describe(AirwallexOptions options)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        return Describe(options, !options.WebhookOnly, options.CanVerify, options.WebhookManagement != null);
    }

    /// <summary>Project secret-free directory settings. Supply the effective credential and verification
    /// roles of this revision without loading API keys, signing secrets or administrative credentials.</summary>
    public static PaymentProviderDescriptor Describe(AirwallexOptions options, bool supportsPayments,
        bool canVerifyWebhooks, bool canManageWebhooks)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        var capabilities = supportsPayments
            ? PaymentCapability.CreatePayment | PaymentCapability.QueryPayment | PaymentCapability.FindPayment |
              PaymentCapability.PrepareRefund | PaymentCapability.Refund | PaymentCapability.QueryRefund |
              PaymentCapability.QueryPaymentMethods
            : PaymentCapability.None;
        if (canVerifyWebhooks && options.EnableWebhooks != false)
            capabilities |= PaymentCapability.VerifyPaymentNotification | PaymentCapability.VerifyRefundNotification;

        var checkout = (options.CheckoutMethodCodes ?? new[] { "card" }).Select(code => new AvailablePaymentMethod
        {
            ProviderKey = options.ProviderKey, MethodCode = code, DisplayName = code,
            Category = InferMethodCategory(code), RequiresClientSelection = true
        }).ToArray();
        var descriptor = new PaymentProviderDescriptor
        {
            ProviderKey = options.ProviderKey,
            ChannelKey = PaymentProviders.Airwallex,
            Preparation = new Checkout(options.CheckoutMethodCodes == null),
            SupportsPayments = supportsPayments,
            Capabilities = capabilities,
            UseSandbox = options.UseSandbox,
            DisplayName = "Airwallex Global Payments",
            Priority = options.Priority,
            SupportedCountries = new[] { "US", "GB", "SG", "HK", "AU", "EU", "VN", "JP" },
            SupportedCurrencies = new[]
            {
                Currency.USD, Currency.EUR, Currency.GBP, Currency.HKD,
                Currency.SGD, Currency.AUD, Currency.CNY, Currency.VND, Currency.JPY
            },
            Methods = supportsPayments ? checkout : Array.Empty<AvailablePaymentMethod>(),
            SupportedWalletBrands = checkout.Where(m => m.Category == PaymentMethodType.Wallet).Select(m => m.MethodCode).ToArray()
        };
        return AirwallexGatewayBuilderExtensions.DescribeOperations(descriptor, canManageWebhooks);
    }

    public async Task<PaymentResult> CreatePaymentAsync(
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.Amount.EnsurePositive();

        string requestId = request.ResolveRequestId() ?? (request.Binding == null
            ? Guid.NewGuid().ToString("D")
            : throw new ArgumentException("Reserve an Airwallex request ID before gateway submission.", nameof(request)));
        string? selection = ResolveCheckoutMethod(request, Descriptor, _options.CheckoutMethodCodes == null);
        string? account = ResolveAccount(request.ProviderOptions, null);
        var awxOptions = request.ProviderOptions as AirwallexPaymentOptions;
        if (selection != null && !Descriptor.Methods.Any(m => m.MethodCode == selection))
        {
            // The static descriptor cannot vouch for a live, merchant-specific checkout product.
            var active = await GetAvailablePaymentMethodsAsync(new AvailablePaymentMethodsQuery
            {
                CountryCode = request.SelectedRoute?.CountryCode, Amount = request.Amount
            }, cancellationToken).ConfigureAwait(false);
            if (!active.Any(m => m.IsActive && m.MethodCode == selection && m.TransactionMode == "oneoff"))
                throw new GlobalPayException("This checkout method is unavailable.", ProviderKey, "PAYMENT_ROUTE_CHANGED");
        }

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

        var response = await SendAuthenticatedAsync(HttpMethod.Post, "/api/v1/pa/payment_intents/create",
            payload, AirwallexJsonContext.Default.AirwallexCreateIntentRequest,
            AirwallexJsonContext.Default.AirwallexPaymentIntentResponse, account, cancellationToken).ConfigureAwait(false);
        if (response.RequestId != null && response.RequestId != requestId)
            throw new PaymentProtocolException("Airwallex request ID mismatch.", ProviderKey);
        return MapToPaymentResult(response, request.MerchantOrderId, request.Amount, new PaymentIdentifiers
        {
            ProviderKey = ProviderKey, MerchantOrderId = request.MerchantOrderId, PaymentAttemptId = request.PaymentAttemptId,
            ProviderOrderId = response.Id, ProviderRequestId = requestId, AccountId = account, PaymentMethodCode = selection
        });
    }

    public async Task<PaymentResult> QueryPaymentAsync(
        QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        string? id = request.ResolveOrderId(ProviderKey) ?? request.ProviderTransactionId;
        if (request.ProviderTransactionId != null && request.ProviderTransactionId != id)
            throw new ArgumentException("Conflicting PaymentIntent IDs.", nameof(request));
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(request.MerchantOrderId))
            throw new ArgumentException("Airwallex queries require the original order and PaymentIntent ID.");
        string? account = ResolveAccount(request.ProviderOptions, request.Payment);

        var response = await SendAuthenticatedAsync<AirwallexCreateIntentRequest, AirwallexPaymentIntentResponse>(
            HttpMethod.Get, "/api/v1/pa/payment_intents/" + Uri.EscapeDataString(id!), null, null,
            AirwallexJsonContext.Default.AirwallexPaymentIntentResponse, account, cancellationToken).ConfigureAwait(false);
        if (response.Id != id || (request.Payment?.ProviderRequestId is { } original && response.RequestId != null && response.RequestId != original))
            throw new PaymentProtocolException("Airwallex returned a different payment intent.", ProviderKey);
        return MapToPaymentResult(response, request.MerchantOrderId, request.ExpectedAmount, new PaymentIdentifiers
        {
            ProviderKey = ProviderKey, MerchantOrderId = request.MerchantOrderId, PaymentAttemptId = request.Payment?.PaymentAttemptId,
            ProviderOrderId = id, ProviderRequestId = request.Payment?.ProviderRequestId ?? response.RequestId, AccountId = account,
            PaymentMethodCode = request.Payment?.PaymentMethodCode
        });
    }

    string IRefundPreparationProvider.PrepareRefundRequestId(RefundRequest request) => ValidateRefund(request).RequestId;

    private (string Intent, string? Account, string RequestId) ValidateRefund(RefundRequest request)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        request.RefundAmount.EnsurePositive();
        request.ValidateFor(ProviderKey);
        string? intent = request.Payment == null ? request.ProviderTransactionId : request.Payment.ProviderOrderId;
        if (request.ProviderTransactionId != null && request.ProviderTransactionId != intent)
            throw new ArgumentException("Conflicting PaymentIntent IDs.", nameof(request));
        if (string.IsNullOrWhiteSpace(intent)) throw new ArgumentException("Airwallex refunds require the PaymentIntent ID.");
        string? account = ResolveAccount(request.ProviderOptions, request.Payment);
        if (_options.WebhookOnly)
            throw new GlobalPayException("Payment API credentials are not configured.", ProviderKey, "PAYMENT_API_DISABLED");
        return (intent!, account, request.ProviderRefundRequestId ?? request.IdempotencyKey ?? request.MerchantRefundId);
    }

    public async Task<RefundResult> RefundAsync(
        RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        var (intent, account, requestId) = ValidateRefund(request);
        var payload = new AirwallexCreateRefundRequest
        {
            RequestId = requestId,
            PaymentIntentId = intent,
            Amount = request.RefundAmount.Amount,
            Reason = request.Reason,
            Metadata = new Dictionary<string, string>
            {
                ["merchant_order_id"] = request.MerchantOrderId,
                ["merchant_refund_id"] = request.MerchantRefundId
            }
        };

        var response = await SendAuthenticatedAsync(HttpMethod.Post, "/api/v1/pa/refunds/create", payload,
            AirwallexJsonContext.Default.AirwallexCreateRefundRequest, AirwallexJsonContext.Default.AirwallexRefundResponse,
            account, cancellationToken).ConfigureAwait(false);
        var (amount, _) = ValidateRefundResponse(response, requestId, request.MerchantRefundId,
            request.MerchantOrderId, intent, account, request.RefundAmount);
        return new RefundResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = ProviderKey, MerchantRefundId = request.MerchantRefundId, ProviderRefundRequestId = requestId,
                ProviderRefundId = response.Id, Payment = request.Payment ?? new PaymentIdentifiers
                {
                    ProviderKey = ProviderKey, ProviderOrderId = intent, MerchantOrderId = request.MerchantOrderId, AccountId = account
                }
            },
            ProviderKey = ProviderKey,
            MerchantOrderId = request.MerchantOrderId,
            MerchantRefundId = request.MerchantRefundId,
            ProviderRefundId = response.Id,
            RefundAmount = amount,
            Status = MapRefundStatus(response.Status),
            RawStatusCode = response.Status
        };
    }

    /// <summary>Retrieve a known refund under the original merchant and connected account.</summary>
    public async Task<RefundQueryResult> QueryRefundAsync(QueryRefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        var id = request.ProviderRefundId;
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || string.IsNullOrWhiteSpace(request.MerchantRefundId) ||
            string.IsNullOrWhiteSpace(request.ProviderRefundRequestId))
            throw new ArgumentException("Airwallex requires the saved refund ID, merchant refund ID and original request ID.");
        if (request.Payment != null && request.Payment.ProviderKey != ProviderKey)
            throw new ArgumentException("Payment belongs to another registration.");
        request.ExpectedAmount?.EnsurePositive();
        var account = ResolveAccount(null, request.Payment);
        var item = await SendAuthenticatedAsync<AirwallexCreateRefundRequest, AirwallexRefundResponse>(
            HttpMethod.Get, "/api/v1/pa/refunds/" + Uri.EscapeDataString(id!), null, null,
            AirwallexJsonContext.Default.AirwallexRefundResponse, account, cancellationToken).ConfigureAwait(false);
        var (amount, order) = ValidateRefundResponse(item, request.ProviderRefundRequestId, request.MerchantRefundId,
            request.Payment?.MerchantOrderId, request.Payment?.ProviderOrderId, account, request.ExpectedAmount, id);

        return new RefundQueryResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = ProviderKey, MerchantRefundId = request.MerchantRefundId,
                ProviderRefundRequestId = request.ProviderRefundRequestId, ProviderRefundId = item.Id,
                Payment = (request.Payment ?? new PaymentIdentifiers { ProviderKey = ProviderKey }) with
                {
                    ProviderOrderId = item.PaymentIntentId, AccountId = account,
                    MerchantOrderId = request.Payment?.MerchantOrderId ?? order
                }
            },
            Status = MapRefundStatus(item.Status), RawStatusCode = item.Status, ConfirmedAmount = amount
        };
    }

    private void ValidateObjectAccount(string? expected, string? connectedAccountId,
        string? eventAccount = null, string? refundAccountId = null)
    {
        if (connectedAccountId != null && connectedAccountId != expected)
            throw new PaymentProtocolException("Unexpected Airwallex connected account.", ProviderKey);

        // Retain the existing refund account_id check even when connected_account_id matches.
        if (refundAccountId != null && (string.IsNullOrWhiteSpace(refundAccountId) ||
            ((expected ?? eventAccount) is { } owner && refundAccountId != owner)))
            throw new PaymentProtocolException("Unexpected Airwallex refund account.", ProviderKey);

        // Unlike an API call scoped by x-on-behalf-of, a platform event may cover several merchants.
        if (eventAccount != null && expected != null && eventAccount != expected &&
            connectedAccountId == null && refundAccountId == null)
            throw new PaymentProtocolException("Missing Airwallex event ownership. Query the original transaction.", ProviderKey);
    }

    private (Money Amount, string? MerchantOrderId) ValidateRefundResponse(AirwallexRefundResponse item,
        string requestId, string merchantRefundId, string? merchantOrderId, string? intent, string? account,
        Money? expectedAmount, string? refundId = null)
    {
        ValidateObjectAccount(account, item.ConnectedAccountId, refundAccountId: item.AccountId);
        string? refund = null, order = null;
        bool hasRefund = item.Metadata?.TryGetValue("merchant_refund_id", out refund) == true;
        bool hasOrder = item.Metadata?.TryGetValue("merchant_order_id", out order) == true;
        // A lookup must independently link the saved provider refund to our request. Creation may omit both echoes.
        if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Status) ||
            string.IsNullOrWhiteSpace(item.PaymentIntentId) || (intent != null && item.PaymentIntentId != intent) ||
            (refundId != null && item.RequestId == null && !hasRefund) ||
            (item.RequestId != null && item.RequestId != requestId) ||
            (hasRefund && refund != merchantRefundId) ||
            (hasOrder && (string.IsNullOrWhiteSpace(order) || (merchantOrderId != null && order != merchantOrderId))) ||
            item.Amount == null)
            throw new PaymentProtocolException("Airwallex refund does not match the reservation.", ProviderKey);

        // Only expose observations after verifying the account, payment and echoed reservation.
        var amount = ParseExactMoney(item.Amount.Value, item.Currency, expectedAmount?.Currency);
        if ((refundId != null && item.Id != refundId) || amount.Amount <= 0 ||
            (expectedAmount != null && amount != expectedAmount))
            throw new PaymentProtocolException("Airwallex refund does not match the reservation.", ProviderKey,
                new RefundConflict(ProviderKey, item.Id, item.Status, amount));
        return (amount, order);
    }

    private sealed class RefundConflict : GlobalPayException, IRefundConflictEvidence
    {
        public RefundStatus ObservedStatus { get; }
        public string ObservedRefundId { get; }
        public Money? ObservedAmount { get; }
        public string RawStatusCode { get; }
        public string? RawSubStatusCode => null;

        internal RefundConflict(PaymentProviderKey key, string id, string status, Money amount)
            : base("Airwallex refund evidence conflicts with the original reservation.", key)
        {
            ObservedStatus = MapRefundStatus(status);
            ObservedRefundId = id;
            ObservedAmount = amount;
            RawStatusCode = status;
        }
    }

    public async Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(
        AvailablePaymentMethodsQuery? query = null,
        CancellationToken cancellationToken = default)
    {
        query ??= new AvailablePaymentMethodsQuery();
        if (_options.WebhookOnly) return Array.Empty<AvailablePaymentMethod>();
        if (query.UseSandbox.HasValue && query.UseSandbox != _options.UseSandbox) return Array.Empty<AvailablePaymentMethod>();
        if (query.Amount is { } amount)
        {
            amount.EnsurePositive();
            if (query.TransactionCurrency.HasValue && query.TransactionCurrency != amount.Currency)
                throw new ArgumentException("Inconsistent transaction currency.");
            query = query with { TransactionCurrency = amount.Currency };
        }
        // A live method cannot widen the registration's routing limits.
        if ((query.TransactionCurrency is { } currency && !Descriptor.SupportedCurrencies.Contains(currency)) ||
            (!string.IsNullOrWhiteSpace(query.CountryCode) &&
             !Descriptor.SupportedCountries.Contains(query.CountryCode!, StringComparer.OrdinalIgnoreCase)))
            return Array.Empty<AvailablePaymentMethod>();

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

        var items = await ReadPagesAsync<AirwallexPaymentMethodTypesPageResponse, AirwallexPaymentMethodTypeItemDto>(
            sb.ToString(), AirwallexJsonContext.Default.AirwallexPaymentMethodTypesPageResponse,
            p => (p.HasMore, p.Items), item => (item.Name, item.TransactionMode ?? "oneoff"), cancellationToken)
            .ConfigureAwait(false);

        var list = new List<AvailablePaymentMethod>(items.Count);
        foreach (var item in items)
        {
            var mode = string.IsNullOrWhiteSpace(item.TransactionMode) ? "oneoff" : item.TransactionMode!;
            if ((query.ActiveOnly && !item.Active) ||
                (!string.IsNullOrWhiteSpace(query.TransactionMode) && query.TransactionMode != mode) ||
                (_options.CheckoutMethodCodes != null && !_options.CheckoutMethodCodes.Contains(item.Name)))
            {
                continue;
            }

            var currencies = new List<Currency>();
            if (item.TransactionCurrencies is not null)
            {
                foreach (var code in item.TransactionCurrencies)
                {
                    try { currencies.Add(new Currency(code)); }
                    catch (ArgumentException ex)
                    {
                        throw new PaymentProtocolException("Invalid Airwallex configuration currency.", ProviderKey, ex);
                    }
                }
            }

            if ((query.TransactionCurrency.HasValue && currencies.Count > 0 && !currencies.Contains(query.TransactionCurrency.Value)) ||
                (!string.IsNullOrWhiteSpace(query.CountryCode) && item.CountryCodes is { Count: > 0 } &&
                    !item.CountryCodes.Contains(query.CountryCode!, StringComparer.OrdinalIgnoreCase))) continue;
            list.Add(new AvailablePaymentMethod
            {
                ProviderKey = ProviderKey,
                MethodCode = item.Name,
                RequiresClientSelection = true,
                RequiresExplicitProvider = !Descriptor.Methods.Any(m => m.MethodCode == item.Name),
                DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName!,
                Category = InferMethodCategory(item.Name),
                TransactionMode = mode,
                Flows = item.Flows is not null ? item.Flows.ToArray() : Array.Empty<string>(),
                SupportedCurrencies = currencies,
                SupportedCountries = item.CountryCodes is not null ? item.CountryCodes.ToArray() : Array.Empty<string>(),
                HasBankList = item.Resources?.HasSchema ?? false,
                LogoUrl = item.Resources?.Logos?.Svg ?? item.Resources?.Logos?.Png ?? item.Resources?.LogoUrl,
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

        var items = await ReadPagesAsync<AirwallexBanksPageResponse, AirwallexBankItemDto>(
            sb.ToString(), AirwallexJsonContext.Default.AirwallexBanksPageResponse,
            p => (p.HasMore, p.Items), item => (item.BankName, ""), cancellationToken).ConfigureAwait(false);

        var banks = new List<AirwallexBankInfo>(items.Count);
        foreach (var item in items)
        {
            banks.Add(new AirwallexBankInfo
            {
                BankName = item.BankName,
                DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.BankName : item.DisplayName!,
                LogoUrl = item.Resources?.Logos?.Svg ?? item.Resources?.Logos?.Png ?? item.Resources?.LogoUrl
            });
        }

        return banks;
    }

    private async Task<List<TItem>> ReadPagesAsync<TPage, TItem>(string path, JsonTypeInfo<TPage> type,
        Func<TPage, (bool More, List<TItem>? Items)> read, Func<TItem, (string Name, string Mode)> key,
        CancellationToken cancellationToken)
    {
        var result = new List<TItem>();
        var seen = new HashSet<(string, string)>();
        for (int page = 0; page < _options.MaxConfigurationPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = path + "&page_size=100&page_num=" + page.ToString(CultureInfo.InvariantCulture);
            var response = await SendAuthenticatedAsync<AirwallexCreateIntentRequest, TPage>(
                HttpMethod.Get, url, null, null, type, cancellationToken: cancellationToken).ConfigureAwait(false);
            var (more, items) = read(response);
            if (items == null || (more && items.Count == 0))
                throw new PaymentProtocolException("Missing or non-advancing Airwallex configuration page.", ProviderKey);
            int before = result.Count;
            foreach (var item in items)
            {
                if (item == null || string.IsNullOrWhiteSpace(key(item).Name))
                    throw new PaymentProtocolException("Invalid Airwallex configuration item.", ProviderKey);
                if (seen.Add(key(item))) result.Add(item);
            }
            if (items.Count != 0 && before == result.Count)
                throw new PaymentProtocolException("Repeated Airwallex configuration page.", ProviderKey);
            if (!more) return result;
        }
        throw new PaymentProtocolException("Airwallex configuration page limit reached with results outstanding.", ProviderKey);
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

        if (_options.WebhookOnly)
            throw new GlobalPayException("Payment API credentials are not configured.", ProviderKey, "PAYMENT_API_DISABLED");
        onBehalfOfAccountId = ValidateAccount(onBehalfOfAccountId);
        var token = await GetValidBearerTokenAsync(_paymentTokens, _options.GetEffectiveBaseUrl(),
            _options.ClientId, _options.ApiKey, _options.LoginAsAccountId, cancellationToken).ConfigureAwait(false);
        string path = relativePathAndQuery.StartsWith("/", StringComparison.Ordinal)
            ? relativePathAndQuery
            : "/" + relativePathAndQuery;
        var uri = new Uri($"{_options.GetEffectiveBaseUrl()}{path}");

        return await SendWithTokenAsync(_paymentTokens, token, method, uri, requestBody,
            requestTypeInfo, responseTypeInfo, onBehalfOfAccountId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> SendWithTokenAsync<TRequest, TResponse>(TokenCache cache, BearerToken token,
        HttpMethod method, Uri uri, TRequest? body, JsonTypeInfo<TRequest>? requestType, JsonTypeInfo<TResponse> responseType,
        string? account, CancellationToken ct)
    {
        try
        {
            return await _transport.SendJsonAsync(ProviderKey, method, uri, body, requestType, responseType,
                BuildAuthHeaders(token.Value, account), ct).ConfigureAwait(false);
        }
        catch (PaymentApiException ex) when (ex.HttpStatusCode == 401)
        {
            // A late response must not clear a newer login. Never replay the failed operation.
            cache.Reject(token);
            throw;
        }
    }

    private string? ResolveAccount(IProviderPaymentOptions? options, PaymentIdentifiers? payment)
    {
        if (options != null && options is not AirwallexPaymentOptions)
            throw new ArgumentException("Airwallex requires AirwallexPaymentOptions.");
        string? requested = (options as AirwallexPaymentOptions)?.OnBehalfOfAccountId;
        string? account = ValidateAccount(requested ?? payment?.AccountId);
        if (payment != null && payment.AccountId != account)
            throw new ArgumentException("Cannot switch accounts on an existing payment.");
        return account;
    }

    private string? ValidateAccount(string? account)
    {
        if (account != null && (string.IsNullOrWhiteSpace(account) || account.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            (_options.OnBehalfOfAccountId != null && _options.OnBehalfOfAccountId != account)))
            throw new ArgumentException("Invalid or conflicting connected account.");
        return _options.OnBehalfOfAccountId ?? account;
    }

    private sealed class Checkout : PaymentPreparation
    {
        private readonly bool _dynamic;
        public Checkout(bool dynamicMethods) => _dynamic = dynamicMethods;

        protected override bool CanAutoSelect(PaymentRouteCriteria criteria, PaymentProviderDescriptor descriptor) =>
            _dynamic || descriptor.Methods.Count(m => criteria.PaymentMethod == PaymentMethodType.Any ||
                criteria.PaymentMethod == m.Category) == 1;

        // A previous open checkout (including a legacy reservation without a product)
        // cannot silently inherit the new merchant allowlist.
        protected override string? GetChannelTerms(CreatePaymentRequest request) =>
            !_dynamic && request.PaymentMethodCode == null ? "restricted" : null;

        protected override string? GetCorrelationTerm(CreatePaymentRequest request) => request.CustomerId;

        protected override IReadOnlyList<string?>? GetOrderDetails(CreatePaymentRequest request) =>
            request.ProviderOptions is AirwallexPaymentOptions { StatementDescriptor: { } descriptor }
                ? new[] { descriptor } : null;

        public override bool SupportsExplicitProduct(PaymentRouteCriteria criteria) =>
            _dynamic && !string.IsNullOrWhiteSpace(criteria.PaymentMethodCode) &&
            (criteria.PaymentMethod == PaymentMethodType.Any ||
                InferMethodCategory(criteria.PaymentMethodCode!) == criteria.PaymentMethod);

        public override CreatePaymentRequest Prepare(PaymentProviderDescriptor descriptor, CreatePaymentRequest request) =>
            request with
            {
                ProviderRequestId = request.ResolveRequestId() ?? throw new ArgumentException("Reserve a stable Airwallex request ID."),
                PaymentMethodCode = ResolveCheckoutMethod(request, descriptor, _dynamic)
            };
    }

    private static string? ResolveCheckoutMethod(CreatePaymentRequest request, PaymentProviderDescriptor descriptor,
        bool dynamicMethods)
    {
        if (request.ProviderOrderId != null) throw new ArgumentException("Airwallex assigns the intent ID.");
        if (!string.IsNullOrWhiteSpace(request.NotifyUrl))
            throw new ArgumentException("Airwallex requires a webhook subscription. Order-level NotifyUrl is unsupported.", nameof(request));
        string? code = request.PaymentMethodCode;
        if (dynamicMethods && code == null && request.PreferredMethod == PaymentMethodType.Any) return null;
        var available = descriptor.Methods.Where(m =>
            (code == null || m.MethodCode == code) &&
            (request.PreferredMethod == PaymentMethodType.Any || request.PreferredMethod == m.Category)).ToArray();
        if (available.Length == 1) return available[0].MethodCode;
        if (dynamicMethods && !string.IsNullOrWhiteSpace(code) &&
            (request.PreferredMethod == PaymentMethodType.Any || InferMethodCategory(code!) == request.PreferredMethod))
            return code;
        throw new ArgumentException("Select a single enabled Airwallex method code matching the request.");
    }

    private static PaymentMethodType InferMethodCategory(string methodName)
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
        if (lower.Contains("qr"))
        {
            return PaymentMethodType.QrCode;
        }
        return PaymentMethodType.Wallet;
    }

    private async Task<BearerToken> GetValidBearerTokenAsync(TokenCache cache, string baseUrl,
        string clientId, string apiKey, string? loginAsAccountId, CancellationToken cancellationToken)
    {
        var cached = cache.Token;
        if (cached != null && _options.UtcNow() < cached.RefreshAt) return cached;

        await cache.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cached = cache.Token;
            if (cached != null && _options.UtcNow() < cached.RefreshAt) return cached;

            var authHeaders = new Dictionary<string, string>
            {
                ["x-client-id"] = clientId,
                ["x-api-key"] = apiKey
            };
            if (loginAsAccountId != null) authHeaders.Add("x-login-as", loginAsAccountId);

            var loginUri = new Uri($"{baseUrl}/api/v1/authentication/login");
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
                throw new PaymentProtocolException("Airwallex authentication returned an empty bearer token.", ProviderKey);
            }

            var refreshAt = DateTimeOffset.TryParse(authResp.ExpiresAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsedExpiry)
                ? parsedExpiry.AddSeconds(-60) : _options.UtcNow().AddMinutes(20);
            var fresh = new BearerToken(authResp.Token, refreshAt);
            cache.Publish(fresh);
            return fresh;
        }
        catch (PaymentProtocolException ex)
        {
            throw new PaymentProtocolException("Invalid Airwallex authentication response.", ProviderKey,
                httpStatusCode: ex.HttpStatusCode);
        }
        catch (PaymentApiException ex)
        {
            throw new PaymentApiException("Airwallex authentication failed.", ProviderKey,
                ex.HttpStatusCode, SafeErrorCode(ex));
        }
        finally
        {
            cache.Gate.Release();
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

    private IReadOnlyDictionary<string, string>? ReadMetadata(JsonElement metadata)
    {
        if (metadata.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (metadata.ValueKind != JsonValueKind.Object)
            throw new PaymentProtocolException("Expected an Airwallex metadata object.", ProviderKey);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in metadata.EnumerateObject())
        {
            if (pair.Value.ValueKind != JsonValueKind.String || values.ContainsKey(pair.Name))
                throw new PaymentProtocolException("Invalid or duplicate Airwallex metadata entry.", ProviderKey);
            values.Add(pair.Name, pair.Value.GetString()!);
        }
        return values;
    }

    private PaymentResult MapToPaymentResult(AirwallexPaymentIntentResponse response, string order,
        Money? expected, PaymentIdentifiers identifiers)
    {
        ValidateObjectAccount(identifiers.AccountId, response.ConnectedAccountId);
        var (amount, captured, status, closed) = ReadIntent(response, expected?.Currency);
        if (string.IsNullOrWhiteSpace(response.Id) || response.MerchantOrderId != order || string.IsNullOrWhiteSpace(response.Status) ||
            (expected.HasValue && amount != expected.Value))
            throw new PaymentProtocolException("Airwallex payment does not match the order.", ProviderKey);
        PaymentNextAction nextAction;
        if (closed)
        {
            nextAction = PaymentNextAction.None;
        }
        else if (response.NextAction is not null && (!string.IsNullOrWhiteSpace(response.NextAction.Url) ||
            !string.IsNullOrWhiteSpace(response.NextAction.QrCode)))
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
            MerchantOrderId = order,
            Identifiers = identifiers,
            ProviderTransactionId = response.Id,
            Metadata = ReadMetadata(response.Metadata),
            Status = response.Status == "REQUIRES_PAYMENT_METHOD" && nextAction.ActionType != NextActionType.None
                ? PaymentStatus.RequiresAction : status,
            Amount = amount, CapturedAmount = captured,
            NextAction = identifiers.PaymentMethodCode == null || nextAction.ActionType == NextActionType.None
                ? nextAction : nextAction with { PaymentMethodCode = identifiers.PaymentMethodCode },
            RawStatusCode = response.Status
        };
    }

    private (Money Amount, Money? Captured, PaymentStatus Status, bool Closed) ReadIntent(
        AirwallexPaymentIntentResponse intent, Currency? originalCurrency = null)
    {
        var amount = ParseMoney(intent.Amount, intent.Currency, originalCurrency);
        Money? captured = intent.CapturedAmount is { } value
            ? ParseMoney(value, intent.Currency, amount.Currency, allowZero: true) : null;
        var status = MapPaymentStatus(intent.Status);
        // A closed intent must not offer another payment, even when the capture needs reconciliation.
        bool closed = status is PaymentStatus.Succeeded or PaymentStatus.Cancelled or PaymentStatus.Failed;
        if (status == PaymentStatus.Succeeded && captured != amount)
            status = PaymentStatus.Pending;
        return (amount, captured, status, closed);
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
public static partial class AirwallexGatewayBuilderExtensions
{
    public static TBuilder AddAirwallex<TBuilder>(
        this TBuilder builder,
        AirwallexOptions options)
        where TBuilder : IPaymentGatewayBuilder
    {
        if (builder is null) throw new ArgumentNullException(nameof(builder));
        if (options is null) throw new ArgumentNullException(nameof(options));

        if (builder is IPaymentRegistrationBuilder registrations) RegisterOperations(registrations);
        var snapshot = options.Snapshot();
        builder.AddProvider(transport => new AirwallexPaymentProvider(transport, snapshot));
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
