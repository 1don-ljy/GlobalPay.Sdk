using System.Text.Json.Serialization;

namespace GlobalPay.Providers.ZaloPay.Models;

internal sealed class ZaloPayEmbedDataDto
{
    [JsonPropertyName("redirecturl")]
    public string? RedirectUrl { get; set; }
}

internal sealed class ZaloPayCreateResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => ReturnCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [JsonRequired, JsonPropertyName("return_code")]
    public int ReturnCode { get; set; }

    [JsonPropertyName("return_message")]
    public string ReturnMessage { get; set; } = string.Empty;

    [JsonPropertyName("sub_return_code")]
    public int? SubReturnCode { get; set; }

    [JsonPropertyName("sub_return_message")]
    public string? SubReturnMessage { get; set; }

    [JsonPropertyName("zp_trans_token")]
    public string? ZpTransToken { get; set; }

    [JsonPropertyName("order_url")]
    public string? OrderUrl { get; set; }

    [JsonPropertyName("order_token")]
    public string? OrderToken { get; set; }

    [JsonPropertyName("qr_code")]
    public string? QrCode { get; set; }
}

internal sealed class ZaloPayQueryResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => ReturnCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [JsonRequired, JsonPropertyName("return_code")]
    public int ReturnCode { get; set; }

    [JsonPropertyName("return_message")]
    public string ReturnMessage { get; set; } = string.Empty;

    [JsonPropertyName("sub_return_code")]
    public int? SubReturnCode { get; set; }

    [JsonPropertyName("sub_return_message")]
    public string? SubReturnMessage { get; set; }

    [JsonPropertyName("is_processing")]
    public bool IsProcessing { get; set; }

    [JsonPropertyName("amount")]
    public long Amount { get; set; }

    [JsonPropertyName("zp_trans_id")]
    public long ZpTransId { get; set; }
}

internal sealed class ZaloPayRefundResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => ReturnCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [JsonRequired, JsonPropertyName("return_code")]
    public int ReturnCode { get; set; }

    [JsonPropertyName("return_message")]
    public string ReturnMessage { get; set; } = string.Empty;

    [JsonPropertyName("sub_return_code")]
    public int? SubReturnCode { get; set; }

    [JsonPropertyName("sub_return_message")]
    public string? SubReturnMessage { get; set; }

    [JsonPropertyName("refund_id")]
    public long? RefundId { get; set; }

    [JsonPropertyName("m_refund_id")]
    public string? MerchantRefundId { get; set; }

    [JsonPropertyName("amount")]
    public long? Amount { get; set; }
}

internal sealed class ZaloPayCallbackEnvelope
{
    [JsonPropertyName("data")]
    public string Data { get; set; } = string.Empty;

    [JsonPropertyName("mac")]
    public string Mac { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public int Type { get; set; }
}

internal sealed class ZaloPayCallbackInnerData
{
    [JsonPropertyName("app_id")]
    public int AppId { get; set; }

    [JsonPropertyName("app_trans_id")]
    public string AppTransId { get; set; } = string.Empty;

    [JsonPropertyName("app_time")]
    public long AppTime { get; set; }

    [JsonPropertyName("app_user")]
    public string AppUser { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public long Amount { get; set; }

    [JsonPropertyName("embed_data")]
    public string? EmbedData { get; set; }

    [JsonPropertyName("item")]
    public string? Item { get; set; }

    [JsonPropertyName("zp_trans_id")]
    public long ZpTransId { get; set; }

    [JsonPropertyName("server_time")]
    public long ServerTime { get; set; }

    [JsonPropertyName("channel")]
    public int Channel { get; set; }

    [JsonPropertyName("merchant_user_id")]
    public string? MerchantUserId { get; set; }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ZaloPayEmbedDataDto))]
[JsonSerializable(typeof(ZaloPayCreateResponse))]
[JsonSerializable(typeof(ZaloPayQueryResponse))]
[JsonSerializable(typeof(ZaloPayRefundResponse))]
[JsonSerializable(typeof(ZaloPayCallbackEnvelope))]
[JsonSerializable(typeof(ZaloPayCallbackInnerData))]
internal partial class ZaloPayJsonContext : JsonSerializerContext
{
}
