using GlobalPay.Providers.Airwallex.Models;

namespace GlobalPay.Providers.Airwallex;

/// <summary>Immutable scoped credentials for the administrative host. The signing secret is separate.</summary>
public sealed class AirwallexWebhookCredentials
{
    internal string ClientId { get; }
    internal string ApiKey { get; }
    internal string? LoginAsAccountId { get; }

    /// <param name="clientId">Client ID of the dedicated scoped key.</param>
    /// <param name="apiKey">Key with the required Webhooks and event scopes.</param>
    /// <param name="loginAsAccountId">Optional x-login-as account for multi-account scoped keys.</param>
    public AirwallexWebhookCredentials(string clientId, string apiKey, string? loginAsAccountId = null)
    {
        ClientId = Header(clientId, nameof(clientId));
        ApiKey = Header(apiKey, nameof(apiKey));
        LoginAsAccountId = loginAsAccountId == null ? null : Header(loginAsAccountId, nameof(loginAsAccountId));
    }

    private static string Header(string value, string name) =>
        !string.IsNullOrEmpty(value) && value.All(c => c >= '!' && c <= '~')
            ? value : throw new ArgumentException("Invalid scoped credential header.", name);
}

/// <summary>Use the same request ID and identical parameters to reconcile an uncertain creation.</summary>
public sealed class AirwallexCreateWebhookRequest
{
    public required string RequestId { get; init; }
    public required string Url { get; init; }
    public required string Version { get; init; }
    public required IReadOnlyList<string> Events { get; init; }
}

/// <summary>Remote subscription metadata. URLs may contain private endpoint identifiers.</summary>
public sealed class AirwallexWebhook
{
    private readonly string? _secret;
    public string Id { get; }
    public string Url { get; }
    public string Version { get; }
    public IReadOnlyList<string> Events { get; }
    public string? RequestId { get; }
    public string? CreatedAt { get; }
    public string? UpdatedAt { get; }

    internal AirwallexWebhook(AirwallexWebhookDto item)
    {
        Id = item.Id;
        Url = item.Url;
        Version = item.Version;
        Events = Array.AsReadOnly(item.Events);
        RequestId = item.RequestId;
        CreatedAt = item.CreatedAt;
        UpdatedAt = item.UpdatedAt;
        _secret = item.Secret;
    }

    /// <summary>Explicit access keeps the secret out of ordinary property dumps. Never log the result.</summary>
    public string? GetSigningSecret() => _secret;
}

/// <summary>One page. Pass either returned bookmark as the page parameter of the next call.</summary>
public sealed class AirwallexWebhookPage
{
    public IReadOnlyList<AirwallexWebhook> Items { get; }
    public string? PageAfter { get; }
    public string? PageBefore { get; }

    internal AirwallexWebhookPage(AirwallexWebhook[] items, string? after, string? before)
    {
        Items = Array.AsReadOnly(items);
        PageAfter = after;
        PageBefore = before;
    }
}
