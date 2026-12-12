using System.Net.Http;
using System.Text.Json.Serialization.Metadata;

namespace GlobalPay.Providers.Airwallex;

/// <summary>
/// Airwallex-specific bank item returned by <c>GET /api/v1/pa/config/banks</c>.
/// </summary>
public sealed record AirwallexBankInfo
{
    public required string BankName { get; init; }
    public required string DisplayName { get; init; }
    public string? LogoUrl { get; init; }
}

/// <summary>
/// Airwallex-specific extended provider interface accessible via
/// <c>gateway.GetProvider&lt;IAirwallexPaymentProvider&gt;(PaymentProviders.Airwallex)</c>.
/// Demonstrates how channel-exclusive capabilities and raw authenticated calls are exposed without polluting <c>GlobalPay.Core</c>.
/// </summary>
public interface IAirwallexPaymentProvider :
    IPaymentProvider,
    IRefundablePaymentProvider,
    IWebhookPaymentProvider,
    IPaymentMethodQueryProvider
{
    /// <summary>
    /// Queries available banks for a bank-based payment method (e.g. "online_banking", "fpx", "vn_bank_transfer")
    /// via <c>GET /api/v1/pa/config/banks</c>.
    /// </summary>
    Task<IReadOnlyList<AirwallexBankInfo>> GetAvailableBanksAsync(
        string paymentMethodType,
        string? countryCode = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Escape hatch: sends an authenticated HTTP request to any Airwallex API endpoint
    /// (automatically injecting the cached OAuth2 Bearer token and sharing the unified HTTP connection pool).
    /// </summary>
    Task<TResponse> SendAuthenticatedAsync<TRequest, TResponse>(
        HttpMethod method,
        string relativePathAndQuery,
        TRequest? requestBody,
        JsonTypeInfo<TRequest>? requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        string? onBehalfOfAccountId = null,
        CancellationToken cancellationToken = default);
}
