# GlobalPay SDK

**English** | [简体中文](README.zh-CN.md)

GlobalPay supports Airwallex, MoMo and ZaloPay on .NET Framework 4.6.2, .NET Standard 2.0 and .NET 8. Install the provider packages you need. The SDK keeps configuration snapshots, HTTP pools and per-registration bearer tokens. Your application owns transaction storage, reconciliation and fulfillment.

**Upgrading an existing integration?** Read the [migration notes](MIGRATION.md) before enabling ZaloPay refunds. An accepted submission now remains pending until a status query confirms the outcome.

For multiple merchants, see the [startup registration example and proposed 2.0 gateway design](docs/dynamic-multi-merchant.md) and the [compatibility and migration review](docs/payment-gateway-v2-impact.md), both in Chinese. Runtime configuration is still a proposal.

| Package | Responsibility |
| --- | --- |
| GlobalPay.Core | Money, payment contracts, registry, routing, transport and HMAC utilities |
| GlobalPay.Extensions.DependencyInjection | Named HTTP clients and DI registration |
| GlobalPay.Providers.Airwallex | PaymentIntents, connected accounts, refund events and checkout configuration |
| GlobalPay.Providers.Momo | MoMo v2 payments, refunds and signed IPNs |
| GlobalPay.Providers.ZaloPay | Orders, callbacks, refund submission and reconciliation |

## Registration

The C# blocks below compile together. Supply secrets from the host's secret store. Register a distinct key for each merchant and environment. Keys ignore case. Register new instances to rotate credentials. Resolve `IPaymentGateway` during startup to validate DI registrations.

```csharp
using GlobalPay;
using GlobalPay.DependencyInjection;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;

public static partial class Examples
{
    public static void Register(IServiceCollection services, Func<string, string> secret,
        TimeSpan deliveryTolerance, int zaloAppId)
    {
        services.AddGlobalPay(http => http.Timeout = TimeSpan.FromSeconds(30))
            .AddAirwallex(o =>
            {
                o.ClientId = secret("AWX_CLIENT");
                o.ApiKey = secret("AWX_API_KEY");
                o.EnableWebhooks = true;
                o.WebhookSecret = secret("AWX_WEBHOOK_SECRET");
                o.WebhookAccountId = secret("AWX_WEBHOOK_ACCOUNT");
                o.WebhookTimestampTolerance = deliveryTolerance;
                o.CheckoutMethodCodes = new[] { "card" };
            })
            .AddMomo(o =>
            {
                o.PartnerCode = secret("MOMO_PARTNER");
                o.AccessKey = secret("MOMO_ACCESS");
                o.SecretKey = secret("MOMO_SECRET");
            })
            .AddZaloPay(o =>
            {
                o.AppId = zaloAppId;
                o.Key1 = secret("ZALO_KEY1");
                o.Key2 = secret("ZALO_KEY2");
            });
    }

    public static IPaymentGateway Standalone(ZaloPayOptions merchant) =>
        new PaymentGatewayBuilder().AddZaloPay(merchant).Build();
}
```

Providers default to the sandbox. For a payment-only Airwallex instance omit the webhook secret or set `EnableWebhooks = false`. Set `OnBehalfOfAccountId` on the registration for platform payments. A host authorizing different connected accounts per request must persist the selected account and pass the saved identity to queries and refunds.

## Create and query

Persist the provider key, environment, merchant order, attempt, native request or order ID and original amount **before** sending. The example uses MoMo and a saved attempt ID as its channel order ID. For routing, resolve and persist the key before creating the order. Retry reconciliation against that same registration after a timeout.

```csharp
public static partial class Examples
{
    public static PaymentProviderKey ChooseMoMo(IPaymentGateway gateway, Money amount) =>
        gateway.ResolveProviderKey(new PaymentRouteCriteria
        {
            CountryCode = "VN", Amount = amount, UseSandbox = true,
            PaymentMethod = PaymentMethodType.Wallet, WalletBrand = "momo"
        });

    public static async Task<PaymentResult> SubmitAsync(IPaymentGateway gateway,
        PaymentProviderKey savedKey, string order, string attempt, decimal savedVnd,
        string returnUrl, string notifyUrl, Action<string> showCheckout)
    {
        var created = await gateway.CreatePaymentAsync(savedKey, new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = attempt, ProviderRequestId = attempt,
            Amount = Money.FromMajorExact(savedVnd, Currency.VND),
            PreferredMethod = PaymentMethodType.Wallet, ReturnUrl = returnUrl, NotifyUrl = notifyUrl
        });
        if (created.Status == PaymentStatus.RequiresAction &&
            created.NextAction.ActionType == NextActionType.RedirectUrl)
            showCheckout(created.NextAction.RedirectUrl!);
        return created;
    }

    public static Task<PaymentResult> QueryAsync(IPaymentGateway gateway, PaymentIdentifiers saved,
        string order, Money original) =>
        gateway.QueryPaymentAsync(saved.ProviderKey, new QueryPaymentRequest
        {
            MerchantOrderId = order, Payment = saved, ExpectedAmount = original
        });
}
```

Persist `created.Identifiers` when available. If the create response is lost, recover from the pre-saved record. With Airwallex, reuse the same UUID `ProviderRequestId` and identical payload if the PaymentIntent ID is still unknown. Keep `Authorized`, `Pending` and `RequiresAction` out of fulfillment.

## Webhook handling

Bind the URL to a server-side registration key. Preserve the unmodified request bytes. Automatic detection rejects ambiguous registrations. The following MoMo example takes an order from the host's store and an atomic persistence operation. Return the channel acknowledgement only after that operation commits.

```csharp
public static partial class Examples
{
    public static async Task<int> HandleMoMoAsync(IPaymentGateway gateway, PaymentProviderKey boundKey,
        ReadOnlyMemory<byte> bytes, IReadOnlyDictionary<string, string> headers,
        string savedOrderId, Money original, Func<WebhookEvent, Task> applyOnce)
    {
        var input = new WebhookRawContext { RawBody = bytes, Headers = headers };
        var evt = await gateway.VerifyAndParseWebhookAsync(boundKey, input);
        if (evt.ProviderKey != boundKey || evt.Identifiers?.ProviderOrderId != savedOrderId ||
            evt.Amount != original)
            throw new InvalidOperationException("Review the signed event against the saved order.");
        if (evt.PaymentStatus == PaymentStatus.Succeeded &&
            string.IsNullOrWhiteSpace(evt.Identifiers?.ProviderTransactionId))
            throw new InvalidOperationException("Missing settlement identity.");
        // In one transaction, deduplicate by environment, bound key and EventId,
        // enforce monotonic state and enqueue fulfillment once for a confirmed order.
        await applyOnce(evt);
        return evt.RecommendedAckStatusCode;
    }

    public static Task<WebhookNotification> VerifyAirwallexAsync(IPaymentGateway gateway,
        PaymentProviderKey boundKey, WebhookRawContext input) =>
        gateway.GetProvider<IWebhookNotificationProvider>(boundKey).VerifyNotificationAsync(input);
}
```

Dispatch Airwallex `PaymentNotification` and `RefundNotification` to separate records. A verified `UnsupportedNotification` can be logged and acknowledged without mutating either record. A signature error must follow the failure path. The payment-only API throws `NonPaymentWebhookException` for a verified non-payment event.

## ZaloPay refunds

The [SQLite host example](samples/Host/ZaloPayHost.cs) implements pre-send persistence, matching, event deduplication, a fulfillment outbox and concurrent refund reservations. Its [lifecycle tests](tests/GlobalPay.UnitTests/HostLifecycleTests.cs) use recorded HTTP responses. The host schedules pending work and handles manual review.

```csharp
public static partial class Examples
{
    public static async Task<RefundResult?> SubmitRefundAsync(IPaymentGateway gateway,
        PaymentIdentifiers confirmed, string order, string refund, Money amount,
        Func<RefundRequest, Task<bool>> reserveAndSaveOnce)
    {
        var provider = gateway.GetProvider<ZaloPayPaymentProvider>(confirmed.ProviderKey);
        var request = new RefundRequest
        {
            MerchantOrderId = order, MerchantRefundId = refund, Payment = confirmed,
            RefundAmount = amount, ProviderRefundRequestId = provider.GenerateRefundRequestId(refund)
        };
        // Only the first successful reservation can send. Reconcile duplicates using the saved ID.
        if (!await reserveAndSaveOnce(request)) return null;
        return await provider.RefundAsync(request);
    }

    public static Task<RefundQueryResult> ReconcileAsync(IPaymentGateway gateway,
        PaymentProviderKey savedKey, string merchantRefundId, string savedChannelId) =>
        gateway.GetProvider<IRefundQueryProvider>(savedKey).QueryRefundAsync(new QueryRefundRequest
        {
            MerchantRefundId = merchantRefundId, ProviderRefundRequestId = savedChannelId
        });
}
```

Use the original `m_refund_id` even after midnight in Vietnam. Preserve the reservation for pending, missing, contradictory or unverified results. Record the raw codes. A response without a confirmed amount leaves `ConfirmedAmount` null.

## Checkout and diagnostics

Select both `Category` and `MethodCode` from the same registration. Pass them as `PreferredMethod` and `PaymentMethodCode`. Airwallex's client checkout receives `NextAction.PaymentMethodCode` together with the client secret. Use `GetPaymentMethodsReportAsync` to inspect `IsComplete` and `Failures` before showing a partial list. The original aggregate fails on the first error.

```csharp
public static partial class Examples
{
    public static Task<IReadOnlyList<AirwallexBankInfo>> BanksAsync(IPaymentGateway gateway,
        PaymentProviderKey key) =>
        gateway.GetProvider<IAirwallexPaymentProvider>(key)
            .GetAvailableBanksAsync("online_banking", countryCode: "VN");
}
```

## Build and verify on Windows x64

Install the .NET SDK, .NET 8 runtime and Visual Studio C++ desktop tools. Run PowerShell 7 from the repository root. Each smoke executable must exit with code zero.

```powershell
dotnet build GlobalPay.sln -c Release
dotnet test tests/GlobalPay.UnitTests/GlobalPay.UnitTests.csproj -c Release
./eng/Verify-Readme.ps1
./eng/Verify-Packages.ps1
$smoke = "tests/GlobalPay.AotSmokeTest/GlobalPay.AotSmokeTest.csproj"
dotnet run --project $smoke -c Release
dotnet publish $smoke -c Release -r win-x64 --self-contained true -p:SmokePublishMode=Trimmed -o artifacts/smoke/trim
& ./artifacts/smoke/trim/GlobalPay.AotSmokeTest.exe
dotnet publish $smoke -c Release -r win-x64 --self-contained true -p:SmokePublishMode=NativeAot -o artifacts/smoke/aot
& ./artifacts/smoke/aot/GlobalPay.AotSmokeTest.exe
```

See [AGENTS.md](AGENTS.md) for dependency, serialization and contribution rules. The offline fixtures exercise SDK behavior. Merchant sandbox testing is a separate release gate.
