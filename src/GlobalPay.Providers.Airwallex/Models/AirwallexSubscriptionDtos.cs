using System.Text.Json.Serialization;

namespace GlobalPay.Providers.Airwallex.Models;

internal sealed class AirwallexWebhookWriteDto
{
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("request_id")] public string? RequestId { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("events")] public string[]? Events { get; set; }
}

internal sealed class AirwallexWebhookDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("events")] public string[] Events { get; set; } = Array.Empty<string>();
    [JsonPropertyName("request_id")] public string? RequestId { get; set; }
    [JsonPropertyName("secret")] public string? Secret { get; set; }
    [JsonPropertyName("created_at")] public string? CreatedAt { get; set; }
    [JsonPropertyName("updated_at")] public string? UpdatedAt { get; set; }
}

internal sealed class AirwallexWebhookPageDto
{
    [JsonPropertyName("items")] public AirwallexWebhookDto[]? Items { get; set; }
    [JsonPropertyName("page_after")] public string? PageAfter { get; set; }
    [JsonPropertyName("page_before")] public string? PageBefore { get; set; }
}

internal sealed class AirwallexWebhookDeletionDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("deleted")] public bool? Deleted { get; set; }
}
