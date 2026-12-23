namespace GlobalPay.Providers.Momo;

/// <summary>
/// Configuration options for Vietnam MoMo E-Wallet v2 API.
/// </summary>
public sealed class MomoOptions
{
    public const string ProductionBaseUrl = "https://payment.momo.vn";
    public const string SandboxBaseUrl = "https://test-payment.momo.vn";

    public PaymentProviderKey ProviderKey { get; set; } = PaymentProviders.Momo;

    /// <summary>
    /// MoMo Partner Code assigned by MoMo Business (M4B).
    /// </summary>
    public string PartnerCode { get; set; } = string.Empty;

    /// <summary>
    /// MoMo Access Key.
    /// </summary>
    public string AccessKey { get; set; } = string.Empty;

    /// <summary>
    /// MoMo Secret Key used for HMAC-SHA256 signing and IPN verification.
    /// </summary>
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>
    /// Default requestType (e.g. "captureWallet", "payWithMethod", "payWithATM").
    /// </summary>
    public string DefaultRequestType { get; set; } = "captureWallet";

    /// <summary>
    /// Default language ("vi" or "en").
    /// </summary>
    public string Language { get; set; } = "vi";

    /// <summary>
    /// Default Redirect URL if not specified in <see cref="CreatePaymentRequest.ReturnUrl"/>.
    /// </summary>
    public string DefaultRedirectUrl { get; set; } = string.Empty;

    /// <summary>
    /// Default IPN Webhook URL if not specified in <see cref="CreatePaymentRequest.NotifyUrl"/>.
    /// </summary>
    public string DefaultIpnUrl { get; set; } = string.Empty;

    /// <summary>Require both IPN and redirect URLs for this merchant's checkout products.
    /// The default is false for compatibility. External registrations always require a trusted IPN endpoint.</summary>
    public bool RequireCheckoutUrls { get; set; }

    public bool EnableDomesticCard { get; set; }
    public bool EnableInternationalCard { get; set; }
    public bool EnablePayWithMethod { get; set; }

    /// <summary>
    /// Shared decision journal required for live manual capture/cancel. Register the same durable
    /// store for every worker and configuration snapshot. Sandbox-only fallback is instance-local.
    /// </summary>
    public IMomoConfirmationStore? ConfirmationStore { get; set; }

    public bool UseSandbox { get; set; } = true;
    public string? CustomBaseUrl { get; set; }
    public int Priority { get; set; } = 10;

    public string GetEffectiveBaseUrl() =>
        !string.IsNullOrWhiteSpace(CustomBaseUrl)
            ? CustomBaseUrl!.TrimEnd('/')
            : (UseSandbox ? SandboxBaseUrl : ProductionBaseUrl);

    internal bool BindNotificationUrl { get; set; }

    internal MomoOptions Snapshot() => (MomoOptions)MemberwiseClone();

    public void Validate()
    {
        GlobalPay.Http.PaymentHttpOptions.ValidateCustomBaseUrl(CustomBaseUrl);
        if (DefaultRequestType is not ("captureWallet" or "payWithMethod" or "payWithATM" or "payWithCC"))
            throw new ArgumentException("Unsupported default MoMo product.", nameof(DefaultRequestType));
        if (string.IsNullOrWhiteSpace(PartnerCode))
            throw new ArgumentException("MoMo PartnerCode is required.", nameof(PartnerCode));
        if (string.IsNullOrWhiteSpace(AccessKey))
            throw new ArgumentException("MoMo AccessKey is required.", nameof(AccessKey));
        if (string.IsNullOrWhiteSpace(SecretKey))
            throw new ArgumentException("MoMo SecretKey is required.", nameof(SecretKey));
    }
}

/// <summary>
/// MoMo-specific per-request options (Escape Hatch).
/// </summary>
public sealed record MomoPaymentOptions : IPaymentProductOptions
{
    public override string ToString() => nameof(MomoPaymentOptions);

    string? IPaymentProductOptions.PaymentMethodCode => RequestType;
    public PaymentProviderKey ProviderKey => PaymentProviders.Momo;

    /// <summary>
    /// Override MoMo requestType (e.g. "captureWallet", "payWithMethod", "payWithATM").
    /// </summary>
    public string? RequestType { get; init; }

    /// <summary>
    /// Base64-encoded JSON string or custom extraData value.
    /// </summary>
    public string? ExtraData { get; init; }

    /// <summary>
    /// Whether to auto-capture immediately (default true).
    /// </summary>
    public bool AutoCapture { get; init; } = true;
}
