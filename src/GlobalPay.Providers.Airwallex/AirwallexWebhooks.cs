using System.Globalization;
using System.Text.Json;
using GlobalPay.Providers.Airwallex.Models;
using GlobalPay.Security;

namespace GlobalPay.Providers.Airwallex;

public sealed partial class AirwallexPaymentProvider
{
    public bool CanHandleWebhook(WebhookRawContext context) =>
        _options.CanVerify && context != null &&
        context.TryGetHeader(SignatureHeaderName, out _) && context.TryGetHeader(TimestampHeaderName, out _);

    public async Task<WebhookEvent> VerifyAndParseWebhookAsync(
        WebhookRawContext context, CancellationToken cancellationToken = default)
    {
        var notification = await VerifyNotificationAsync(context, cancellationToken).ConfigureAwait(false);
        return notification is PaymentNotification payment
            ? payment.Payment : throw new NonPaymentWebhookException(notification);
    }

    public Task<WebhookNotification> VerifyNotificationAsync(
        WebhookRawContext context, CancellationToken cancellationToken = default)
    {
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (!_options.CanVerify || !context.TryGetHeader(TimestampHeaderName, out var timestamp) ||
            !context.TryGetHeader(SignatureHeaderName, out var signature) ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out long milliseconds) ||
            milliseconds is <= 0 or > 253402300799999L)
            throw new WebhookSignatureException("Airwallex webhook disabled or missing valid signature headers.", ProviderKey);

        var expected = ComputeWebhookSignature(_options.WebhookSecret, timestamp, context.RawBody.Span);
        if (!CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive(expected, signature))
            throw new WebhookSignatureException("Invalid Airwallex webhook signature.", ProviderKey);
        if (_options.WebhookTimestampTolerance is { } tolerance &&
            (_options.UtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)).Duration() > tolerance)
            throw new WebhookSignatureException("Airwallex delivery timestamp outside configured tolerance.", ProviderKey);

        try
        {
            var envelope = JsonSerializer.Deserialize(context.RawBody.Span, AirwallexJsonContext.Default.AirwallexWebhookPayload);
            if (envelope == null || string.IsNullOrWhiteSpace(envelope.Id) || string.IsNullOrWhiteSpace(envelope.Name))
                throw new PaymentProtocolException("Missing Airwallex event identity.", ProviderKey);
            string? account = envelope.SubscriptionAccountId ?? envelope.AccountId;
            if ((envelope.AccountId != null && envelope.AccountId != account) ||
                ((_options.WebhookAccountId ?? _options.OnBehalfOfAccountId) is { } bound && bound != account))
                throw new WebhookSignatureException("Airwallex account mismatch.", ProviderKey);
            return Task.FromResult(ParseNotification(envelope, account));
        }
        catch (JsonException ex)
        {
            throw new PaymentProtocolException("Malformed Airwallex webhook.", ProviderKey, ex);
        }
    }

    private WebhookNotification ParseNotification(AirwallexWebhookPayload envelope, string? account)
    {
        string name = envelope.Name;
        bool refund = name is "refund.received" or "refund.accepted" or "refund.settled" or "refund.succeeded" or "refund.failed";
        bool payment = name is "payment_intent.succeeded" or "payment_intent.requires_capture" or "payment_intent.cancelled"
            or "payment_intent.requires_payment_method" or "payment_intent.requires_customer_action"
            or "payment_intent.pending" or "payment_intent.pending_review";
        if (!payment && !refund) return new UnsupportedNotification(ProviderKey, envelope.Id, name, account);

        if (envelope.Data?.Object.ValueKind != JsonValueKind.Object)
            throw new PaymentProtocolException("Missing Airwallex event object.", ProviderKey);
        var obj = envelope.Data.Object;
        if (refund)
        {
            var item = obj.Deserialize(AirwallexJsonContext.Default.AirwallexRefundResponse);
            if (item?.Amount == null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.PaymentIntentId) ||
                string.IsNullOrWhiteSpace(item.Status) || name != "refund." + item.Status.ToLowerInvariant())
                throw new PaymentProtocolException("Incomplete or inconsistent Airwallex refund event.", ProviderKey);
            ValidateObjectAccount(_options.OnBehalfOfAccountId, item.ConnectedAccountId, account, item.AccountId);
            string? merchantRefund = null;
            item.Metadata?.TryGetValue("merchant_refund_id", out merchantRefund);
            return new RefundNotification(ProviderKey, envelope.Id, name, account, item.PaymentIntentId!, item.Id,
                MapRefundStatus(item.Status), ParseMoney(item.Amount.Value, item.Currency), item.Status)
            {
                MerchantRefundId = merchantRefund, ProviderRefundRequestId = item.RequestId
            };
        }

        var intent = obj.Deserialize(AirwallexJsonContext.Default.AirwallexPaymentIntentResponse);
        if (intent == null || string.IsNullOrWhiteSpace(intent.Id) || string.IsNullOrWhiteSpace(intent.MerchantOrderId) ||
            string.IsNullOrWhiteSpace(intent.Status) || name != "payment_intent." + intent.Status.ToLowerInvariant())
            throw new PaymentProtocolException("Incomplete or inconsistent Airwallex payment event.", ProviderKey);

        ValidateObjectAccount(_options.OnBehalfOfAccountId, intent.ConnectedAccountId, account);
        var (amount, captured, status, _) = ReadIntent(intent);
        return new PaymentNotification(new WebhookEvent
        {
            ProviderKey = ProviderKey, EventId = envelope.Id, EventType = name, SubscriptionAccountId = account,
            MerchantOrderId = intent.MerchantOrderId, ProviderTransactionId = intent.Id,
            PaymentStatus = status, Amount = amount, CapturedAmount = captured,
            Metadata = ReadMetadata(intent.Metadata),
            Identifiers = new PaymentIdentifiers
            {
                ProviderKey = ProviderKey, MerchantOrderId = intent.MerchantOrderId, ProviderOrderId = intent.Id,
                ProviderRequestId = intent.RequestId, AccountId = _options.OnBehalfOfAccountId
            },
            RawMessage = name, RawStatusCode = intent.Status,
            RecommendedAckBody = "{\"received\":true}", RecommendedAckStatusCode = 200
        });
    }

    private Money ParseMoney(decimal amount, string currency, Currency? originalCurrency = null, bool allowZero = false)
    {
        var value = ParseExactMoney(amount, currency, originalCurrency);
        if (value.Amount < 0 || (!allowZero && value.Amount == 0))
            throw new PaymentProtocolException("Invalid Airwallex amount or currency.", ProviderKey);
        return value;
    }

    private Money ParseExactMoney(decimal amount, string currency, Currency? originalCurrency)
    {
        try
        {
            var parsed = new Currency(currency);
            if (originalCurrency is { } original && original.Code == parsed.Code) parsed = original;
            return Money.FromMajorExact(amount, parsed);
        }
        catch (ArgumentException ex)
        {
            throw new PaymentProtocolException("Invalid Airwallex amount or currency.", ProviderKey, ex);
        }
    }

    public static string ComputeWebhookSignature(string webhookSecret, string timestamp, ReadOnlySpan<byte> rawBody) =>
        CryptoHelper.ComputeHmacSha256Hex(webhookSecret, timestamp, rawBody);
}
