namespace GlobalPay;

/// <summary>
/// Normalized lifecycle status of a payment across all channels.
/// </summary>
public enum PaymentStatus
{
    Pending = 0,
    RequiresAction = 1,
    Authorized = 2,
    Succeeded = 3,
    Failed = 4,
    Cancelled = 5,
    Expired = 6,
    Refunded = 7
}

/// <summary>
/// Normalized lifecycle status of a refund request.
/// </summary>
public enum RefundStatus
{
    Pending = 0,
    Succeeded = 1,
    Failed = 2
}

/// <summary>
/// High-level payment method category for routing and provider capability matching.
/// </summary>
public enum PaymentMethodType
{
    Any = 0,
    Card = 1,
    Wallet = 2,
    QrCode = 3,
    BankTransfer = 4,
    RedirectGateway = 5
}

/// <summary>
/// Type of next action required from the client/front-end to complete payment.
/// </summary>
public enum NextActionType
{
    None = 0,
    RedirectUrl = 1,
    QrCode = 2,
    DeepLink = 3,
    ClientSdk = 4
}

/// <summary>
/// Unified client instruction returned after creating a payment intent/order.
/// Supports web redirects, QR codes (VietQR/MoMo/ZaloPay), mobile App-to-App deep links, and client SDK secrets (Airwallex).
/// </summary>
public sealed record PaymentNextAction
{
    // Payment actions can contain tokens in every flow, including QR codes and redirect URLs.
    public override string ToString() => $"PaymentNextAction({ActionType})";

    /// <summary>Native method to pass to the client checkout when selection happens after intent creation.</summary>
    public string? PaymentMethodCode { get; init; }
    public NextActionType ActionType { get; init; } = NextActionType.None;
    public string? RedirectUrl { get; init; }
    public string? QrCodeContent { get; init; }
    public string? DeepLinkUrl { get; init; }
    public string? ClientSecret { get; init; }

    public static PaymentNextAction None { get; } = new() { ActionType = NextActionType.None };

    public static PaymentNextAction FromRedirect(string url, string? qrCode = null, string? deepLink = null) =>
        new()
        {
            ActionType = NextActionType.RedirectUrl,
            RedirectUrl = url,
            QrCodeContent = qrCode,
            DeepLinkUrl = deepLink
        };

    public static PaymentNextAction FromClientSdk(string clientSecret, string? redirectUrl = null) =>
        new()
        {
            ActionType = NextActionType.ClientSdk,
            ClientSecret = clientSecret,
            RedirectUrl = redirectUrl
        };
}
