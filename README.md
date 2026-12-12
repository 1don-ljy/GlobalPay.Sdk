# GlobalPay SDK

**GlobalPay** is a lightweight, high-performance, multi-channel international payment SDK for .NET. It provides a unified abstraction over global and regional payment gateways (such as **Airwallex**, **MoMo**, and **ZaloPay**) while preserving type-safe access to channel-exclusive capabilities.

## Key Features

- **Wide Runtime Support**: Targets `.NET 8.0`, `.NET Standard 2.0`, and `.NET Framework 4.6.2`.
- **100% Native AOT & Trimming Ready**: Zero reflection. Uses `System.Text.Json` Source Generators (`JsonSerializerContext`) across all providers.
- **Modular Provider Packages**: Install only the payment channels you need (`GlobalPay.Providers.Airwallex`, `GlobalPay.Providers.Momo`, `GlobalPay.Providers.ZaloPay`).
- **Dual Dispatch Modes**:
  - **Explicit Provider Key**: Dispatch directly to `PaymentProviders.Airwallex`, `PaymentProviders.Momo`, `PaymentProviders.ZaloPay`, or multi-merchant custom keys.
  - **Rule-Based Smart Routing**: Resolve the optimal provider automatically by `Currency`, `CountryCode`, `PaymentMethodType`, and `WalletBrand`.
- **Dual-Mode Webhook Engine**: Verify webhooks explicitly by provider key, or let `DetectAndVerifyWebhookAsync` automatically sniff the originating provider from headers/payload and verify its HMAC signature in constant time.
- **ISO 4217 Financial Primitives**: Built-in `Money` and `Currency` value objects prevent floating-point rounding errors and enforce currency decimal scales (e.g., `VND`/`JPY` 0 decimals, `USD` 2 decimals).
- **Zero-Reflection Escape Hatches**: Downcast via `gateway.GetProvider<IAirwallexPaymentProvider>(...)` or pass `IProviderPaymentOptions` without polluting the core contract.

---

## Packages

| Package | Description |
| :--- | :--- |
| `GlobalPay.Core` | Core abstractions (`IPaymentGateway`, `IPaymentProvider`), `Money`, router, HTTP transport, and constant-time crypto helpers. |
| `GlobalPay.Extensions.DependencyInjection` | `IServiceCollection` and `IHttpClientFactory` integration (`services.AddGlobalPay()`). |
| `GlobalPay.Providers.Airwallex` | Airwallex international gateway (OAuth2 token caching, PaymentIntents, Refunds, Webhooks, dynamic payment methods & bank lists). |
| `GlobalPay.Providers.Momo` | Vietnam MoMo v2 e-wallet provider (create, query, refund, IPN webhook verification). |
| `GlobalPay.Providers.ZaloPay` | Vietnam ZaloPay v2 provider (create, query, refund, MAC callback verification). |

---

## Quick Start

### 1. Register with Dependency Injection (.NET Core / .NET 8)

```csharp
using GlobalPay;
using GlobalPay.DependencyInjection;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;

services.AddGlobalPay(http =>
{
    http.Timeout = TimeSpan.FromSeconds(30);
})
.AddAirwallex(o =>
{
    o.ClientId = configuration["Airwallex:ClientId"]!;
    o.ApiKey = configuration["Airwallex:ApiKey"]!;
    o.WebhookSecret = configuration["Airwallex:WebhookSecret"]!;
    o.UseSandbox = true;
})
.AddMomo(o =>
{
    o.PartnerCode = configuration["Momo:PartnerCode"]!;
    o.AccessKey = configuration["Momo:AccessKey"]!;
    o.SecretKey = configuration["Momo:SecretKey"]!;
    o.UseSandbox = true;
})
.AddZaloPay(o =>
{
    o.AppId = 2553;
    o.Key1 = configuration["ZaloPay:Key1"]!;
    o.Key2 = configuration["ZaloPay:Key2"]!;
    o.UseSandbox = true;
});
```

### 2. Standalone Builder (.NET Framework 4.6.2 / Non-DI Apps)

```csharp
IPaymentGateway gateway = new PaymentGatewayBuilder()
    .AddAirwallex(o => { o.ClientId = "..."; o.ApiKey = "..."; })
    .AddMomo(o => { o.PartnerCode = "..."; o.AccessKey = "..."; o.SecretKey = "..."; })
    .AddZaloPay(o => { o.AppId = 2553; o.Key1 = "..."; o.Key2 = "..."; })
    .Build();
```

---

## Usage Examples

### Create Payment (Explicit Provider or Smart Routing)

```csharp
var request = new CreatePaymentRequest
{
    MerchantOrderId = "ORD_20261212_001",
    Amount = Money.Vnd(50_000),
    Description = "VIP Subscription",
    ReturnUrl = "https://merchant.example.com/return",
    NotifyUrl = "https://merchant.example.com/webhooks/payment"
};

// Mode A: Explicit Provider Key
PaymentResult explicitResult = await gateway.CreatePaymentAsync(PaymentProviders.Momo, request);

// Mode B: Automatic Rule-Based Routing (resolves MoMo for VN + VND + momo wallet)
PaymentResult routedResult = await gateway.CreatePaymentByRouteAsync(
    new PaymentRouteCriteria
    {
        CountryCode = "VN",
        Currency = Currency.VND,
        PaymentMethod = PaymentMethodType.Wallet,
        WalletBrand = "momo"
    },
    request);

// Inspect NextAction (RedirectUrl, QrCode, DeepLink, or ClientSecret)
if (routedResult.NextAction.Type == PaymentNextActionType.RedirectUrl)
{
    string checkoutUrl = routedResult.NextAction.RedirectUrl!;
}
```

### Unified Webhook Verification (Explicit & Auto-Sniffing)

```csharp
var rawContext = new WebhookRawContext
{
    RawBodyBytes = requestBodyBytes,
    Headers = requestHeadersDictionary
};

// Auto-detects whether Airwallex, MoMo, or ZaloPay sent the callback and verifies its signature
WebhookEvent webhookEvent = await gateway.DetectAndVerifyWebhookAsync(rawContext);

if (webhookEvent.Status == PaymentStatus.Succeeded)
{
    // Fulfill order using webhookEvent.MerchantOrderId and webhookEvent.Amount
}
```

### Accessing Provider-Exclusive Capabilities

```csharp
// Downcast to IAirwallexPaymentProvider with zero reflection
var airwallex = gateway.GetProvider<IAirwallexPaymentProvider>(PaymentProviders.Airwallex);

IReadOnlyList<AirwallexBankInfo> banks = await airwallex.GetAvailableBanksAsync(
    paymentMethodType: "online_banking",
    countryCode: "VN");
```

---

## Building & Running Tests

```powershell
# Build all target frameworks (net462, netstandard2.0, net8.0)
dotnet build GlobalPay.sln -c Release

# Run unit tests
dotnet test tests/GlobalPay.UnitTests/GlobalPay.UnitTests.csproj -c Release

# Run Trimming / Native AOT verification
dotnet run --project tests/GlobalPay.AotSmokeTest/GlobalPay.AotSmokeTest.csproj -c Release
```

## Contributing & Architecture Guidelines

Please read [AGENTS.md](./AGENTS.md) before contributing or adding a new payment provider. It documents the strict architectural invariants (zero reflection, source-generated JSON contexts, multi-targeting polyfills, constant-time signature checks, and capability interfaces).
