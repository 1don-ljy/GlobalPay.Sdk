using System.Text.Json.Serialization;

namespace GlobalPay.Providers.Momo.Models;

internal sealed class MomoCreatePaymentRequest
{
    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public long Amount { get; set; }

    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;

    [JsonPropertyName("orderInfo")]
    public string OrderInfo { get; set; } = string.Empty;

    [JsonPropertyName("redirectUrl")]
    public string RedirectUrl { get; set; } = string.Empty;

    [JsonPropertyName("ipnUrl")]
    public string IpnUrl { get; set; } = string.Empty;

    [JsonPropertyName("requestType")]
    public string RequestType { get; set; } = "captureWallet";

    [JsonPropertyName("extraData")]
    public string ExtraData { get; set; } = string.Empty;

    [JsonPropertyName("lang")]
    public string Lang { get; set; } = "vi";

    [JsonPropertyName("autoCapture")]
    public bool AutoCapture { get; set; } = true;

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

internal sealed class MomoCreatePaymentResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => ResultCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;

    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public long Amount { get; set; }

    [JsonPropertyName("responseTime")]
    public long ResponseTime { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("resultCode")]
    public int ResultCode { get; set; }

    [JsonPropertyName("payUrl")]
    public string? PayUrl { get; set; }

    [JsonPropertyName("deeplink")]
    public string? Deeplink { get; set; }

    [JsonPropertyName("qrCodeUrl")]
    public string? QrCodeUrl { get; set; }
}

internal sealed class MomoQueryRequest
{
    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;

    [JsonPropertyName("lang")]
    public string Lang { get; set; } = "vi";

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

internal sealed class MomoQueryResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => ResultCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;

    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("extraData")]
    public string? ExtraData { get; set; }

    [JsonPropertyName("amount")]
    public long Amount { get; set; }

    [JsonPropertyName("transId")]
    public long TransId { get; set; }

    [JsonPropertyName("payType")]
    public string? PayType { get; set; }

    [JsonRequired, JsonPropertyName("resultCode")]
    public int ResultCode { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("responseTime")]
    public long ResponseTime { get; set; }
}

internal sealed class MomoRefundRequest
{
    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;

    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public long Amount { get; set; }

    [JsonPropertyName("transId")]
    public long TransId { get; set; }

    [JsonPropertyName("lang")]
    public string Lang { get; set; } = "vi";

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

internal sealed class MomoRefundResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => ResultCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;

    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public long? Amount { get; set; }

    [JsonPropertyName("transId")]
    public long TransId { get; set; }

    [JsonRequired, JsonPropertyName("resultCode")]
    public int ResultCode { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("responseTime")]
    public long ResponseTime { get; set; }
}

internal sealed class MomoConfirmRequest
{
    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;
    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;
    [JsonPropertyName("requestType")]
    public string RequestType { get; set; } = string.Empty;
    [JsonPropertyName("amount")]
    public long Amount { get; set; }
    [JsonPropertyName("lang")]
    public string Lang { get; set; } = string.Empty;
    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;
    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

internal sealed class MomoConfirmResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => ResultCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;
    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;
    [JsonPropertyName("requestType")]
    public string RequestType { get; set; } = string.Empty;
    [JsonPropertyName("amount")]
    public long? Amount { get; set; }
    [JsonPropertyName("transId")]
    public long? TransId { get; set; }
    [JsonRequired, JsonPropertyName("resultCode")]
    public int ResultCode { get; set; }
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

internal sealed class MomoRefundQueryResponse : GlobalPay.Http.IPaymentResponseDiagnostics
{
    string GlobalPay.Http.IPaymentResponseDiagnostics.ProviderCode => ResultCode.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;
    [JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;
    [JsonRequired, JsonPropertyName("resultCode")]
    public int ResultCode { get; set; }
    [JsonPropertyName("message")]
    public string? Message { get; set; }
    [JsonPropertyName("refundTrans")]
    public List<MomoRefundTransaction>? Refunds { get; set; }
}

internal sealed class MomoRefundTransaction
{
    [JsonRequired, JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;
    [JsonRequired, JsonPropertyName("resultCode")]
    public int ResultCode { get; set; }
    [JsonPropertyName("amount")]
    public long? Amount { get; set; }
    [JsonPropertyName("transId")]
    public long? TransId { get; set; }
}

internal sealed class MomoIpnPayload
{
    [JsonRequired, JsonPropertyName("partnerCode")]
    public string PartnerCode { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("orderId")]
    public string OrderId { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("amount")]
    public long Amount { get; set; }

    [JsonRequired, JsonPropertyName("orderInfo")]
    public string OrderInfo { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("orderType")]
    public string OrderType { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("transId")]
    public long TransId { get; set; }

    [JsonRequired, JsonPropertyName("resultCode")]
    public int ResultCode { get; set; }

    [JsonRequired, JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("payType")]
    public string PayType { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("responseTime")]
    public long ResponseTime { get; set; }

    [JsonRequired, JsonPropertyName("extraData")]
    public string ExtraData { get; set; } = string.Empty;

    [JsonRequired, JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(MomoCreatePaymentRequest))]
[JsonSerializable(typeof(MomoCreatePaymentResponse))]
[JsonSerializable(typeof(MomoQueryRequest))]
[JsonSerializable(typeof(MomoQueryResponse))]
[JsonSerializable(typeof(MomoRefundRequest))]
[JsonSerializable(typeof(MomoRefundResponse))]
[JsonSerializable(typeof(MomoConfirmRequest))]
[JsonSerializable(typeof(MomoConfirmResponse))]
[JsonSerializable(typeof(MomoRefundQueryResponse))]
[JsonSerializable(typeof(MomoRefundTransaction))]
[JsonSerializable(typeof(MomoIpnPayload))]
internal partial class MomoJsonContext : JsonSerializerContext
{
}
