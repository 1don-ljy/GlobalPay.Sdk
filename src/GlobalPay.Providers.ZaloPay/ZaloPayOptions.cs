namespace GlobalPay.Providers.ZaloPay;

/// <summary>
/// Configuration options for Vietnam ZaloPay v2 payment gateway.
/// </summary>
public sealed class ZaloPayOptions
{
    public const string ProductionBaseUrl = "https://openapi.zalopay.vn";
    public const string SandboxBaseUrl = "https://sb-openapi.zalopay.vn";

    public PaymentProviderKey ProviderKey { get; set; } = PaymentProviders.ZaloPay;

    /// <summary>
    /// ZaloPay numeric App ID assigned to the merchant.
    /// </summary>
    public int AppId { get; set; }

    /// <summary>
    /// Key1 used for signing API requests (CreateOrder, Query, Refund).
    /// </summary>
    public string Key1 { get; set; } = string.Empty;

    /// <summary>
    /// Key2 used for verifying asynchronous webhook callbacks from ZaloPay server.
    /// </summary>
    public string Key2 { get; set; } = string.Empty;

    /// <summary>
    /// Default app_user when <see cref="CreatePaymentRequest.CustomerId"/> is not provided.
    /// </summary>
    public string DefaultAppUser { get; set; } = "GlobalPayUser";

    /// <summary>
    /// Default bank_code (e.g. "zalopayapp", "" for gateway QR/VietQR, "CC", "ATM").
    /// </summary>
    public string DefaultBankCode { get; set; } = "zalopayapp";

    /// <summary>
    /// Default callback URL when <see cref="CreatePaymentRequest.NotifyUrl"/> is not specified.
    /// </summary>
    public string DefaultCallbackUrl { get; set; } = string.Empty;

    public Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    public bool EnableInternationalCard { get; set; }
    public bool EnableDomesticCard { get; set; }
    /// <summary>Enable only after confirming legacy CC/ATM products with the merchant.</summary>
    public bool EnableLegacyCardBankCodes { get; set; }
    public long MinimumPaymentVnd { get; set; } = 1;
    public long MaximumPaymentVnd { get; set; } = long.MaxValue;
    public long MinimumRefundVnd { get; set; } = 1;
    public long MaximumRefundVnd { get; set; } = long.MaxValue;

    public bool UseSandbox { get; set; } = true;
    public string? CustomBaseUrl { get; set; }
    public int Priority { get; set; } = 20;

    public string GetEffectiveBaseUrl() =>
        !string.IsNullOrWhiteSpace(CustomBaseUrl)
            ? CustomBaseUrl!.TrimEnd('/')
            : (UseSandbox ? SandboxBaseUrl : ProductionBaseUrl);

    internal bool BindNotificationUrl { get; set; }

    internal ZaloPayOptions Snapshot() => (ZaloPayOptions)MemberwiseClone();

    public void Validate()
    {
        GlobalPay.Http.PaymentHttpOptions.ValidateCustomBaseUrl(CustomBaseUrl);
        if (MinimumPaymentVnd < 1 || MaximumPaymentVnd < MinimumPaymentVnd ||
            MinimumRefundVnd < 1 || MaximumRefundVnd < MinimumRefundVnd)
            throw new ArgumentException("Invalid ZaloPay amount limits.");
        if (DefaultBankCode is not ("zalopayapp" or "" or "CC" or "ATM") ||
            (DefaultBankCode == "CC" && !(EnableLegacyCardBankCodes && EnableInternationalCard)) ||
            (DefaultBankCode == "ATM" && !(EnableLegacyCardBankCodes && EnableDomesticCard)))
            throw new ArgumentException("Unsupported default ZaloPay bank code.");
        if (UtcNow is null) throw new ArgumentNullException(nameof(UtcNow));
        if (AppId <= 0)
            throw new ArgumentException("ZaloPay AppId must be a positive integer.", nameof(AppId));
        if (string.IsNullOrWhiteSpace(Key1))
            throw new ArgumentException("ZaloPay Key1 is required for signing requests.", nameof(Key1));
        if (string.IsNullOrWhiteSpace(Key2))
            throw new ArgumentException("ZaloPay Key2 is required for verifying webhooks.", nameof(Key2));
    }
}

/// <summary>
/// ZaloPay-specific per-request options (Escape Hatch).
/// </summary>
public sealed record ZaloPayPaymentOptions : IProviderPaymentOptions
{
    public override string ToString() => nameof(ZaloPayPaymentOptions);

    public PaymentProviderKey ProviderKey => PaymentProviders.ZaloPay;

    /// <summary>
    /// Override ZaloPay bank_code (e.g. "zalopayapp", "CC", "").
    /// </summary>
    public string? BankCode { get; init; }

    /// <summary>
    /// Custom JSON string for ZaloPay embed_data field (e.g. {"redirecturl":"https://..."}).
    /// </summary>
    public string? EmbedDataJson { get; init; }

    /// <summary>
    /// Custom JSON array string for ZaloPay item field (defaults to "[]").
    /// </summary>
    public string? ItemsJson { get; init; }

    /// <summary>
    /// Optional Unix milliseconds within the current Vietnam day. Set UtcNow to control the day in tests.
    /// </summary>
    public long? ExplicitAppTimeMs { get; init; }
}
