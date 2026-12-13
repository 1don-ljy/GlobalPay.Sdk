using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using GlobalPay.Providers.Airwallex.Models;

namespace GlobalPay.Providers.Airwallex;

public sealed partial class AirwallexPaymentProvider
{
    private const string WebhooksPath = "/api/v1/webhooks";

    internal async Task<AirwallexWebhook> CreateWebhookAsync(AirwallexWebhookWriteDto request, CancellationToken ct)
    {
        if (request.RequestId == null || string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 50 ||
            request.RequestId.Any(char.IsControl))
            throw new ArgumentException("A stable request ID of up to 50 characters is required.", nameof(request));
        if (!IsWebhookVersion(request.Version) || !ValidEvents(request.Events))
            throw new ArgumentException("Expected a YYYY-MM-DD version and distinct nonempty events.", nameof(request));

        RequireHttps(request.Url);
        var item = await SendWebhookAsync(HttpMethod.Post, WebhooksPath + "/create", request,
            AirwallexJsonContext.Default.AirwallexWebhookDto, ct).ConfigureAwait(false);

        var result = ReadWebhook(item);
        if (result.RequestId != request.RequestId || result.Version != request.Version || result.Url != request.Url ||
            !new HashSet<string>(result.Events, StringComparer.Ordinal).SetEquals(request.Events!))
            throw InvalidWebhookResponse();
        return result;
    }

    internal async Task<AirwallexWebhook> GetWebhookAsync(string id, CancellationToken ct)
    {
        var item = await SendWebhookAsync(HttpMethod.Get, WebhookPath(id), null,
            AirwallexJsonContext.Default.AirwallexWebhookDto, ct).ConfigureAwait(false);
        return ReadWebhook(item, id);
    }

    internal async Task<AirwallexWebhookPage> ListWebhooksAsync(string? page, int? size, CancellationToken ct)
    {
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        if (page != null && string.IsNullOrWhiteSpace(page))
            throw new ArgumentException("Provide a nonempty page bookmark.", nameof(page));

        var path = WebhooksPath;
        if (page != null) path += "?page=" + Uri.EscapeDataString(page);
        if (size.HasValue)
            path += (page == null ? "?" : "&") + "page_size=" + size.Value.ToString(CultureInfo.InvariantCulture);
        var response = await SendWebhookAsync(HttpMethod.Get, path, null,
            AirwallexJsonContext.Default.AirwallexWebhookPageDto, ct).ConfigureAwait(false);
        if (response.Items == null) throw InvalidWebhookResponse();
        var items = response.Items.Select(item => ReadWebhook(item)).ToArray();
        return new AirwallexWebhookPage(items, response.PageAfter, response.PageBefore);
    }

    internal async Task<AirwallexWebhook> UpdateWebhookUrlAsync(string id, string url, CancellationToken ct)
    {
        var body = new AirwallexWebhookWriteDto { Url = RequireHttps(url) };
        var item = await SendWebhookAsync(HttpMethod.Post, WebhookPath(id) + "/update", body,
            AirwallexJsonContext.Default.AirwallexWebhookDto, ct).ConfigureAwait(false);
        var result = ReadWebhook(item, id);
        if (result.Url != url) throw InvalidWebhookResponse();
        return result;
    }

    internal async Task<bool> DeleteWebhookAsync(string id, CancellationToken ct)
    {
        var result = await SendWebhookAsync(HttpMethod.Post, WebhookPath(id) + "/delete", null,
            AirwallexJsonContext.Default.AirwallexWebhookDeletionDto, ct).ConfigureAwait(false);
        if (result.Id != id || !result.Deleted.HasValue) throw InvalidWebhookResponse();
        return result.Deleted.Value;
    }

    private async Task<T> SendWebhookAsync<T>(HttpMethod method, string path, AirwallexWebhookWriteDto? body,
        JsonTypeInfo<T> responseType, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var credentials = _options.WebhookManagement;
        if (credentials == null || _managementTokens == null)
            throw new GlobalPayException("No webhook management credentials for this registration.",
                ProviderKey, "WEBHOOK_MANAGEMENT_DISABLED");

        // The management login and bearer are isolated from all checkout and refund requests.
        string origin = _options.UseSandbox ? "https://api.sandbox.airwallex.com" : AirwallexOptions.ProductionBaseUrl;
        try
        {
            string token = await GetValidBearerTokenAsync(_managementTokens, origin, credentials.ClientId,
                credentials.ApiKey, credentials.LoginAsAccountId, ct).ConfigureAwait(false);
            return await _transport.SendJsonAsync(ProviderKey, method, new Uri(origin + path), body,
                AirwallexJsonContext.Default.AirwallexWebhookWriteDto, responseType,
                BuildAuthHeaders(token, _options.OnBehalfOfAccountId), ct).ConfigureAwait(false);
        }
        catch (PaymentProtocolException ex)
        {
            // Subscription and login payloads may contain secrets, including malformed responses.
            throw new PaymentProtocolException("Invalid Airwallex management response.", ProviderKey,
                httpStatusCode: ex.HttpStatusCode);
        }
        catch (PaymentApiException ex)
        {
            throw new PaymentApiException("Airwallex webhook management request failed.", ProviderKey,
                ex.HttpStatusCode, ManagementError(ex));
        }
    }

    private static string? ManagementError(PaymentApiException error)
    {
        if (error.ProviderErrorCode == "HTTP_ERROR" && !string.IsNullOrEmpty(error.RawResponseBody))
        {
            try
            {
                using var json = JsonDocument.Parse(error.RawResponseBody!);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                    code.GetString() is "already_exists" or "field_required" or "invalid_argument" or
                        "unauthorized" or "credentials_invalid" or "credentials_expired")
                    return code.GetString();
            }
            catch (JsonException) { /* Preserve the HTTP status for non-JSON errors. */ }
        }
        return error.ProviderErrorCode;
    }

    private AirwallexWebhook ReadWebhook(AirwallexWebhookDto? item, string? id = null)
    {
        if (item == null || !IsWebhookId(item.Id) || (id != null && item.Id != id) ||
            string.IsNullOrWhiteSpace(item.Url) || !IsWebhookVersion(item.Version) || !ValidEvents(item.Events))
            throw InvalidWebhookResponse();
        return new AirwallexWebhook(item);
    }

    private PaymentProtocolException InvalidWebhookResponse() =>
        new("Incomplete or inconsistent Airwallex webhook response. Reconcile before retrying.", ProviderKey);

    private static bool IsWebhookVersion(string? value) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static bool ValidEvents(IReadOnlyList<string>? events) =>
        events != null && events.Count > 0 && events.All(e => !string.IsNullOrWhiteSpace(e) &&
            !e.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) &&
        events.Distinct(StringComparer.Ordinal).Count() == events.Count;

    private static string RequireHttps(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("A secure HTTPS webhook URL without credentials or fragment is required.", nameof(url));
        return url;
    }

    private static bool IsWebhookId(string id) => !string.IsNullOrEmpty(id) && id.All(c =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-');

    private static string WebhookPath(string id) => IsWebhookId(id)
        ? WebhooksPath + "/" + id : throw new ArgumentException("Invalid Airwallex webhook ID.", nameof(id));
}
