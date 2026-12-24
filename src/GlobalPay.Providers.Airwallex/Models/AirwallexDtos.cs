using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlobalPay.Providers.Airwallex.Models;

internal sealed class AirwallexAuthResponse
{
    [JsonPropertyName("token")]
    public string Token { get; set; } = string.Empty;

    [JsonPropertyName("expires_at")]
    public string? ExpiresAt { get; set; }
}

internal sealed class AirwallexCreateIntentRequest
{
    [JsonPropertyName("request_id")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("merchant_order_id")]
    public string MerchantOrderId { get; set; } = string.Empty;

    [JsonPropertyName("descriptor")]
    public string? Descriptor { get; set; }

    [JsonPropertyName("return_url")]
    public string? ReturnUrl { get; set; }

    [JsonPropertyName("customer_id")]
    public string? CustomerId { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }
}

internal sealed class AirwallexNextActionDto
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("qrcode")]
    public string? QrCode { get; set; }
}

// Absence, null and duplicate pagination fields cannot establish uniqueness.
internal sealed class AirwallexPaymentIntentPage
{
    private bool? _more;
    private AirwallexPaymentIntentResponse?[]? _items;

    [JsonPropertyName("has_more")]
    public bool? HasMore
    {
        get => _more;
        set => _more = _more == null && value != null ? value : throw new JsonException("Invalid has_more.");
    }

    [JsonPropertyName("items")]
    public AirwallexPaymentIntentResponse?[]? Items
    {
        get => _items;
        set => _items = _items == null && value != null ? value : throw new JsonException("Invalid items.");
    }
}

internal sealed class AirwallexPaymentIntentResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    // Keep the JSON object intact until we can reject ambiguous keys and non-string values.
    private JsonElement _metadata;
    [JsonPropertyName("metadata")]
    public JsonElement Metadata
    {
        get => _metadata;
        set => _metadata = _metadata.ValueKind == JsonValueKind.Undefined
            ? value : throw new JsonException("Duplicate payment metadata.");
    }

    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => Status;

    [JsonPropertyName("connected_account_id")]
    public string? ConnectedAccountId { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("request_id")]
    public string? RequestId { get; set; }

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("merchant_order_id")]
    public string MerchantOrderId { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("captured_amount")]
    public decimal? CapturedAmount { get; set; }

    [JsonPropertyName("client_secret")]
    public string? ClientSecret { get; set; }

    [JsonPropertyName("next_action")]
    public AirwallexNextActionDto? NextAction { get; set; }

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; set; }
}

internal sealed class AirwallexCreateRefundRequest
{
    [JsonPropertyName("request_id")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("payment_intent_id")]
    public string PaymentIntentId { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }
}

internal sealed class AirwallexRefundResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => Status;

    [JsonPropertyName("connected_account_id")]
    public string? ConnectedAccountId { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("request_id")]
    public string? RequestId { get; set; }

    [JsonPropertyName("payment_intent_id")]
    public string? PaymentIntentId { get; set; }

    [JsonPropertyName("account_id")]
    public string? AccountId { get; set; }

    [JsonPropertyName("amount")]
    public decimal? Amount { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; set; }
}

internal sealed class AirwallexWebhookPayload
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("accountId")]
    public string? SubscriptionAccountId { get; set; }

    [JsonPropertyName("account_id")]
    public string? AccountId { get; set; }

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; set; }

    [JsonPropertyName("data")]
    public AirwallexWebhookDataWrapper? Data { get; set; }
}

internal sealed class AirwallexWebhookDataWrapper
{
    [JsonPropertyName("object")]
    public JsonElement Object { get; set; }
}

internal sealed class AirwallexPaymentMethodTypesPageResponse
{
    [JsonRequired, JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("items")]
    public List<AirwallexPaymentMethodTypeItemDto>? Items { get; set; }
}

internal sealed class AirwallexPaymentMethodTypeItemDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("transaction_mode")]
    public string? TransactionMode { get; set; }

    [JsonPropertyName("flows")]
    public List<string>? Flows { get; set; }

    [JsonPropertyName("transaction_currencies")]
    public List<string>? TransactionCurrencies { get; set; }

    [JsonPropertyName("country_codes")]
    public List<string>? CountryCodes { get; set; }

    [JsonPropertyName("active")]
    public bool Active { get; set; } = true;

    [JsonPropertyName("resources")]
    public AirwallexMethodResourcesDto? Resources { get; set; }
}

internal sealed class AirwallexMethodResourcesDto
{
    [JsonPropertyName("has_schema")]
    public bool HasSchema { get; set; }

    [JsonPropertyName("logo_url")]
    public string? LogoUrl { get; set; }

    [JsonPropertyName("logos")]
    public AirwallexMethodLogosDto? Logos { get; set; }
}

internal sealed class AirwallexMethodLogosDto
{
    [JsonPropertyName("png")]
    public string? Png { get; set; }

    [JsonPropertyName("svg")]
    public string? Svg { get; set; }
}

internal sealed class AirwallexBanksPageResponse
{
    [JsonRequired, JsonPropertyName("has_more")]
    public bool HasMore { get; set; }

    [JsonPropertyName("items")]
    public List<AirwallexBankItemDto>? Items { get; set; }
}

internal sealed class AirwallexBankItemDto
{
    [JsonPropertyName("bank_name")]
    public string BankName { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("resources")]
    public AirwallexMethodResourcesDto? Resources { get; set; }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AirwallexAuthResponse))]
[JsonSerializable(typeof(AirwallexCreateIntentRequest))]
[JsonSerializable(typeof(AirwallexPaymentIntentResponse))]
[JsonSerializable(typeof(AirwallexPaymentIntentPage))]
[JsonSerializable(typeof(AirwallexCreateRefundRequest))]
[JsonSerializable(typeof(AirwallexRefundResponse))]
[JsonSerializable(typeof(AirwallexWebhookPayload))]
[JsonSerializable(typeof(AirwallexPaymentMethodTypesPageResponse))]
[JsonSerializable(typeof(AirwallexBanksPageResponse))]
[JsonSerializable(typeof(AirwallexWebhookWriteDto))]
[JsonSerializable(typeof(AirwallexWebhookDto))]
[JsonSerializable(typeof(AirwallexWebhookPageDto))]
[JsonSerializable(typeof(AirwallexWebhookDeletionDto))]
internal partial class AirwallexJsonContext : JsonSerializerContext
{
}
