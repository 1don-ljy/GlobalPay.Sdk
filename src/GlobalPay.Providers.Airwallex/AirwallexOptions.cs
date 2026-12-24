namespace GlobalPay.Providers.Airwallex;

/// <summary>
/// Configuration options for Airwallex international payment gateway.
/// </summary>
public sealed class AirwallexOptions
{
    public const string ProductionBaseUrl = "https://api.airwallex.com";
    public const string SandboxBaseUrl = "https://api.sandbox.airwallex.com";

    /// <summary>
    /// Optional custom provider key if multiple Airwallex merchant accounts are registered.
    /// Defaults to <see cref="PaymentProviders.Airwallex"/> ("airwallex").
    /// </summary>
    public PaymentProviderKey ProviderKey { get; set; } = PaymentProviders.Airwallex;

    /// <summary>
    /// Airwallex API Client ID (sent as x-client-id during authentication).
    /// </summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>
    /// Airwallex API Key (sent as x-api-key during authentication).
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Webhook secret key configured in Airwallex dashboard for verifying x-signature.
    /// </summary>
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>Optional independent scoped credentials for explicit subscription operations only.</summary>
    public AirwallexWebhookCredentials? WebhookManagement { get; set; }

    /// <summary>Null enables verification when a secret is present. All verifiers require an account and tolerance.</summary>
    public bool? EnableWebhooks { get; set; }
    /// <summary>Configured connected account for all authorized requests, including payment configuration.</summary>
    public string? OnBehalfOfAccountId { get; set; }

    /// <summary>Optional x-login-as sent only when obtaining the payment bearer for this registration.</summary>
    public string? LoginAsAccountId { get; set; }
    public string? WebhookAccountId { get; set; }
    public TimeSpan? WebhookTimestampTolerance { get; set; }
    public Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    internal bool CanVerify => EnableWebhooks != false && !string.IsNullOrWhiteSpace(WebhookSecret);
    internal bool WebhookOnly => string.IsNullOrWhiteSpace(ApiKey) && (CanVerify || WebhookManagement != null);

    /// <summary>
    /// Whether to use the sandbox environment (api.sandbox.airwallex.com).
    /// </summary>
    public bool UseSandbox { get; set; } = true;

    /// <summary>
    /// Optional override for API base URL.
    /// </summary>
    public string? CustomBaseUrl { get; set; }

    /// <summary>
    /// Routing priority when multiple providers match a route criteria (lower value = higher priority).
    /// </summary>
    public int Priority { get; set; } = 100;
    /// <summary>Contracted client checkout methods. If omitted, only card is automatically routed.</summary>
    public IReadOnlyList<string>? CheckoutMethodCodes { get; set; }

    public int MaxConfigurationPages { get; set; } = 100;

    public string GetEffectiveBaseUrl() =>
        !string.IsNullOrWhiteSpace(CustomBaseUrl)
            ? CustomBaseUrl!.TrimEnd('/')
            : (UseSandbox ? SandboxBaseUrl : ProductionBaseUrl);

    internal AirwallexOptions Snapshot()
    {
        var copy = (AirwallexOptions)MemberwiseClone();
        copy.CheckoutMethodCodes = CheckoutMethodCodes?.ToArray();
        return copy;
    }

    internal AirwallexOptions Snapshot(PaymentBinding binding)
    {
        var copy = Snapshot();
        if (copy.WebhookOnly)
        {
            if (string.IsNullOrEmpty(copy.ClientId)) copy.ClientId = binding.MerchantId;
            // Verification and administration still serve the original binding, using independent credentials.
            copy.LoginAsAccountId ??= binding.LoginAsAccountId;
        }
        return copy;
    }

    public void Validate()
    {
        GlobalPay.Http.PaymentHttpOptions.ValidateCustomBaseUrl(CustomBaseUrl);
        if (CheckoutMethodCodes != null && (CheckoutMethodCodes.Count == 0 ||
            CheckoutMethodCodes.Any(string.IsNullOrWhiteSpace) ||
            CheckoutMethodCodes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != CheckoutMethodCodes.Count))
            throw new ArgumentException("Specify distinct, nonempty checkout products.");
        if (MaxConfigurationPages <= 0) throw new ArgumentOutOfRangeException(nameof(MaxConfigurationPages));
        if (UtcNow is null) throw new ArgumentNullException(nameof(UtcNow));
        if (EnableWebhooks == true && !CanVerify)
            throw new ArgumentException("Enabled webhooks require a subscription secret.", nameof(WebhookSecret));
        if (WebhookTimestampTolerance <= TimeSpan.Zero || (CanVerify && !WebhookTimestampTolerance.HasValue))
            throw new ArgumentException("Choose a positive webhook timestamp tolerance for this subscription.", nameof(WebhookTimestampTolerance));
        if (LoginAsAccountId != null && (LoginAsAccountId.Length == 0 ||
            LoginAsAccountId.Any(c => c < '!' || c > '~' || c == ',')))
            throw new ArgumentException("Invalid Airwallex payment login account.", nameof(LoginAsAccountId));
        if (OnBehalfOfAccountId != null && (string.IsNullOrWhiteSpace(OnBehalfOfAccountId) ||
            OnBehalfOfAccountId.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))))
            throw new ArgumentException("Invalid connected account.", nameof(OnBehalfOfAccountId));
        if (WebhookAccountId != null && string.IsNullOrWhiteSpace(WebhookAccountId))
            throw new ArgumentException("Webhook account cannot be blank.", nameof(WebhookAccountId));
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new ArgumentException("Airwallex ClientId is required.", nameof(ClientId));
        if (string.IsNullOrWhiteSpace(ApiKey) && !WebhookOnly)
            throw new ArgumentException("Airwallex ApiKey is required.", nameof(ApiKey));
        if (CanVerify && (WebhookAccountId ?? OnBehalfOfAccountId) == null)
            throw new ArgumentException("Airwallex webhooks require a bound account.", nameof(WebhookAccountId));
        if (WebhookManagement != null)
        {
            if (WebhookManagement.ClientId == ClientId || WebhookManagement.ApiKey == ApiKey)
                throw new ArgumentException("Use a separate scoped key for webhook management.", nameof(WebhookManagement));
            if (CustomBaseUrl != null)
                throw new ArgumentException("Webhook management requires a standard Airwallex environment.", nameof(CustomBaseUrl));
        }
    }
}

/// <summary>
/// Airwallex-specific per-request options (Escape Hatch).
/// </summary>
public sealed record AirwallexPaymentOptions : IPaymentAccountOptions
{
    public override string ToString() => nameof(AirwallexPaymentOptions);

    string? IPaymentAccountOptions.AccountId => OnBehalfOfAccountId;
    public PaymentProviderKey ProviderKey => PaymentProviders.Airwallex;

    /// <summary>
    /// Optional Airwallex connected account ID (x-on-behalf-of).
    /// </summary>
    public string? OnBehalfOfAccountId { get; init; }

    /// <summary>
    /// Optional descriptor shown on customer bank statement.
    /// </summary>
    public string? StatementDescriptor { get; init; }
}
