# GlobalPay SDK 2.0

**English** | [简体中文](README.zh-CN.md)

Inject **`IPaymentGateway`** to use Airwallex, MoMo and ZaloPay. Register merchants at startup, load configuration from a database on demand or combine both sources. The same gateway handles checkout, queries, refunds and notifications.

**Upgrading from 1.x requires source changes and recompilation.** See the [migration guide](MIGRATION.md), [architecture](docs/dynamic-multi-merchant.md) and [compatibility review](docs/payment-gateway-v2-impact.md) in Chinese. Supported targets are .NET Framework 4.6.2, .NET Standard 2.0 and .NET 8.

| NuGet package | Purpose |
| --- | --- |
| GlobalPay.Core | Money, merchant bindings, routing, versioned cache, HTTP transport and signature helpers |
| GlobalPay.Extensions.DependencyInjection | Optional DI integration, named HTTP clients and isolated scopes for store reads |
| GlobalPay.Providers.Airwallex | PaymentIntents, connected accounts, refunds, webhook subscriptions, payment methods and banks |
| GlobalPay.Providers.Momo | MoMo v2 payments, refunds and IPN verification |
| GlobalPay.Providers.ZaloPay | Orders, callbacks, refund validation and reconciliation |

Reference the channels you use and keep all GlobalPay packages at the same version. Subscription management requires a build containing the new Airwallex extensions. To keep the original 2.0.0 packages intact, use a distinct local version, e.g. `dotnet pack GlobalPay.sln -c Release -p:PackageVersion=2.1.0-preview.1 -o artifacts/sdk`. The seven C# snippets below compile together with all three channels and DI.

## Register several Airwallex merchants at startup

For configurations that change with deployments, call `AddAirwallex(options)` once per registration. Both sandbox registrations below belong to the `default` tenant. Supply each merchant's credentials from a server-side secret store.

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GlobalPay;
using GlobalPay.DependencyInjection;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;

public static partial class Examples
{
    public static void Fixed(IServiceCollection services, Func<string, string> secret)
    {
        AirwallexOptions Options(string shop) => new()
        {
            ProviderKey = new PaymentProviderKey(shop), UseSandbox = true,
            ClientId = secret(shop + "/client-id"), ApiKey = secret(shop + "/key"),
            EnableWebhooks = false
        };
        services.AddGlobalPay()
            .AddAirwallex(Options("awx-hk"))
            .AddAirwallex(Options("awx-sg"));
    }
}
```

Keys are trimmed and case-insensitive within a tenant and environment. The short form uses the normalized key as the stable registration ID. Use the explicit binding overload below for your own tenant, ID or state. Fixed registrations copy options at startup. Rebuild the gateway to rotate their credentials.

## Database and mixed registrations

**Register each channel factory once, regardless of the merchant count.** Implement `IPaymentConfigurationStore` in the host. Choose either DI with a scoped store or a standalone gateway with a host-owned, concurrency-safe store.

```csharp
public static partial class Examples
{
    public static void FromDatabase<TStore>(IServiceCollection services,
        Func<IServiceProvider, TStore> open) where TStore : class, IPaymentConfigurationStore
    {
        services.AddScoped(open);
        services.AddGlobalPay()
            .AddAirwallex()
            .AddMomo()
            .AddZaloPay()
            .UseConfigurationStore<TStore>();
    }

    public static IPaymentGateway Mixed(IPaymentConfigurationStore store, AirwallexOptions hk)
    {
        var binding = new PaymentBinding(new PaymentAddress("tenant-a", hk.UseSandbox, hk.ProviderKey),
            "reg-hk-001", PaymentProviders.Airwallex, hk.ClientId, hk.OnBehalfOfAccountId);
        return new PaymentGatewayBuilder()
            .AddAirwallex(binding, hk)
            .AddAirwallex()
            .UseConfigurationStore(store)
            .Build();
    }
}
```

Resolve the gateway and run `await gateway.ValidateConfigurationAsync(ct)` at startup. Mixed deployments check each fixed address for conflicts in the external store. Reserve these addresses on writes too. Fixed-only deployments never need database access.

| Store operation | Host responsibility |
| --- | --- |
| `GetRevisionAsync` | Read identity, state, revision and descriptor together by tenant, environment and key. Return `null` for absence and throw for a store failure. |
| `LoadAsync` | Match the full binding and expected revision. Return `null` when the revision changed. Resolve secret references here and create the typed configuration snapshot. |
| Optional `IPaymentRegistrationDirectory.GetPageAsync` | Supply authorized pages with a consistent snapshot ID for routing, listing and aggregation. Explicit keys work without a directory. |

See the [SQLite Airwallex store](samples/Host/SqliteAirwallexStore.cs) and [two-node test](tests/GlobalPay.UnitTests/SqliteMerchantStoreTests.cs). The sample stores versioned secret references and disables webhooks. By default, each external operation checks the current revision and reuses the provider and token for the same revision. Increment the revision on changes and call `IMerchantCacheInvalidator.Invalidate(address, revision)` on every node after commit. A positive `MetadataLifetime` permits temporary staleness. `Draining` stops new payments while keeping existing orders serviceable. `Revoked` blocks use of the credentials.

## Select, reserve, submit and query

Derive a `PaymentScope` from server-side authorization, for example `new PaymentScope(PaymentScope.DefaultTenant, true, new[] { new PaymentProviderKey("awx-hk") })`. An empty allowlist grants no keys. Omitting it allows the entire tenant and environment. Never accept executable bindings from clients.

Look up an existing attempt first and reconcile it using its original binding. For a new attempt, use a stable channel-compatible ID such as a UUID for Airwallex. The `tryReserve` callback must atomically persist the binding, revision, effective product, amount, currency, order and request IDs under a unique constraint. Return `true` only after committing a new reservation. For automatic routing, supply product or wallet criteria. Narrow the scope or specify a key if multiple merchants on the same channel match.

```csharp
public static partial class Examples
{
    public static async Task<PaymentResult> PayAsync(IPaymentGateway gateway, PaymentScope scope,
        PaymentProviderKey authorizedKey, string order, string savedAttempt, Money amount,
        Func<PaymentSelection, CancellationToken, Task<bool>> tryReserve, CancellationToken ct)
    {
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = savedAttempt, Amount = amount
        };
        var choice = await gateway.ResolveBindingAsync(scope,
            new PaymentRouteCriteria { ProviderKey = authorizedKey }, request, ct);

        if (choice.Binding.ChannelKey == PaymentProviders.ZaloPay)
        {
            var id = await gateway.GenerateZaloPayOrderIdAsync(choice.Binding, savedAttempt, ct);
            choice = choice with { Request = choice.Request with { ProviderOrderId = id } };
        }
        if (!await tryReserve(choice, ct))
            throw new InvalidOperationException("Reconcile the existing payment attempt.");
        return await gateway.CreatePaymentAsync(choice.Binding, choice.Request, ct);
    }

    public static Task<PaymentResult> QueryAsync(IPaymentGateway gateway, PaymentBinding saved,
        string order, PaymentIdentifiers ids, Money expected, CancellationToken ct) =>
        gateway.QueryPaymentAsync(saved, new QueryPaymentRequest
        {
            MerchantOrderId = order, Payment = ids, ExpectedAmount = expected
        }, ct);
}
```

Persist the returned `Identifiers`. Recover the original binding for queries and refunds. Keep the reservation after a timeout or cancellation and reconcile on that merchant. Store the Airwallex request ID separately from the PaymentIntent ID. For MoMo distinguish the business order, `orderId`, `requestId` and confirmed `transId`.

## Refunds and reconciliation across dates

First check for a prior reservation and verify ownership of the original payment. The Vietnamese channels require a confirmed transaction ID. The example assumes channel-compatible refund references. The reservation callback verifies currency, atomically reserves refundable funds and saves the request ID.

```csharp
public static partial class Examples
{
    public static async Task<RefundResult> RefundAsync(IPaymentGateway gateway, PaymentBinding saved,
        string order, PaymentIdentifiers paid, string refund, Money amount,
        Func<RefundRequest, CancellationToken, Task<bool>> tryReserve, CancellationToken ct)
    {
        bool zalo = saved.ChannelKey == PaymentProviders.ZaloPay;
        var request = new RefundRequest
        {
            Binding = saved, MerchantOrderId = order, MerchantRefundId = refund,
            Payment = paid, RefundAmount = amount,
            ProviderRefundRequestId = zalo
                ? await gateway.GenerateZaloPayRefundRequestIdAsync(saved, refund, ct)
                : refund
        };
        if (zalo) await gateway.ValidateZaloPayRefundAsync(saved, request, ct);
        if (!await tryReserve(request, ct))
            throw new InvalidOperationException("Reconcile the existing refund.");
        return await gateway.RefundAsync(saved, request, ct);
    }

    public static Task<RefundQueryResult> QueryZaloPayRefundAsync(IPaymentGateway gateway,
        PaymentBinding saved, string refund, string savedRequestId, CancellationToken ct) =>
        gateway.QueryRefundAsync(saved, new QueryRefundRequest
        {
            Binding = saved, MerchantRefundId = refund, ProviderRefundRequestId = savedRequestId
        }, ct);
}
```

An accepted ZaloPay refund stays `Pending`. Query using the original `m_refund_id` even after midnight in Vietnam. Keep unconfirmed amounts reserved. `ConfirmedAmount` is `null` if the channel does not confirm an amount. The [SQLite host](samples/Host/ZaloPayHost.cs) demonstrates reservations, restart recovery, deduplication and migration of legacy partitions.

## Notifications

Keep your existing HTTP endpoint. Your application selects the merchant and owns durable acceptance. See the [webhook integration guide](docs/webhook-architecture.md) and [compatibility review](docs/webhook-compatibility-review.md) in Chinese.

Map each endpoint to one trusted binding on the server. Supply the original bytes and headers. External Airwallex webhooks require a subscription secret, a bound account and a positive timestamp tolerance. Configure fixed HTTPS callback URLs for external MoMo and ZaloPay registrations before checkout.

```csharp
public static partial class Examples
{
    public static async Task ReceiveAsync(IPaymentGateway gateway, PaymentBinding endpoint,
        WebhookRawContext raw, Func<PaymentBinding, WebhookEvent, Task> recordPayment,
        Func<PaymentBinding, RefundNotification, Task> recordRefund,
        Func<PaymentBinding, WebhookNotification, Task> recordOther, CancellationToken ct)
    {
        var notification = await gateway.VerifyNotificationAsync(endpoint, raw, ct);
        switch (notification)
        {
            case PaymentNotification p: await recordPayment(endpoint, p.Payment); break;
            case RefundNotification r: await recordRefund(endpoint, r); break;
            default: await recordOther(endpoint, notification); break;
        }
    }
}
```

After verification, check the original order, account, amount and currency. Deduplicate by tenant, environment, registration ID and event ID. Record the state transition and fulfillment task in one transaction. Keep unknown events for audit only.

### Acknowledging a delivery

Acknowledge only after durable acceptance or confirmation of a duplicate. Payment events provide `RecommendedAckStatusCode` and `RecommendedAckBody`. The SDK never writes an HTTP response.

| Channel | Successful receipt |
| --- | --- |
| Airwallex | HTTP 200. The host also acknowledges refunds and archived unsupported events |
| MoMo | HTTP 204 with an empty body |
| ZaloPay | HTTP 200 with JSON containing `return_code` equal to `1` |

### Optional Airwallex subscription management

Existing subscriptions work without management access. In an authorized administrative host, supply a dedicated [scoped API key](https://www.airwallex.com/docs/developer-tools/api/manage-api-keys) using `new AirwallexWebhookCredentials(clientId, apiKey, loginAsAccountId)`. The optional last parameter sets `x-login-as` only on management login. Grant the required [Webhook and event scopes](https://www.airwallex.com/docs/api/webhooks/webhooks). Keep checkout credentials, management credentials and subscription signing secrets separate.

```csharp
public static partial class Examples
{
    public static void RegisterAdmin(IServiceCollection services, AirwallexOptions adminMerchant,
        AirwallexWebhookCredentials credentials)
    {
        // Register only in the authorized administrative host.
        adminMerchant.WebhookManagement = credentials;
        services.AddGlobalPay().AddAirwallex(adminMerchant).AddAirwallexWebhookManagement();
    }

    public static Task<AirwallexWebhook> CreateSubscriptionAsync(IPaymentGateway gateway,
        PaymentBinding binding, string savedRequestId, string approvedUrl, CancellationToken ct)
    {
        return gateway.CreateAirwallexWebhookAsync(binding, new AirwallexCreateWebhookRequest
        {
            RequestId = savedRequestId,
            Url = approvedUrl,
            Version = "2022-11-11",
            Events = new[] { "payment_intent.succeeded", "refund.settled" }
        }, ct);
    }
}
```

Management requires an `Active` binding. For database merchants, set `WebhookManagement` in the administrative host’s configuration snapshot and call `AddAirwallexWebhookManagement()` once after `AddAirwallex()`. Standalone and DI builders use the same extensions. Authorize the remote subscription ID and HTTPS destination in the host. Startup, payment and verification never provision a subscription.

- Save a stable request ID (up to 50 characters) before creation. Choose a supported payload version and events. Reconcile timeouts before trying again with the original request ID and parameters.
- Store the `Id` and protect any signing secret returned by `GetSigningSecret()`. Configure the receiver's `WebhookSecret`, expected account and timestamp tolerance separately. The SDK never replaces its verifier automatically.
- `GetAirwallexWebhookAsync` reads one subscription. `ListAirwallexWebhooksAsync` reads one page. Pass `PageAfter` or `PageBefore` as `page` to navigate.
- `UpdateAirwallexWebhookUrlAsync` changes only the URL. `DeleteAirwallexWebhookAsync` returns the provider's `deleted` flag. The host coordinates replacements for event or version changes.

## Checkout and channel extensions

```csharp
public static partial class Examples
{
    public static async Task<IReadOnlyList<AirwallexBankInfo>> BanksAsync(IPaymentGateway gateway,
        PaymentScope scope, PaymentProviderKey key, CancellationToken ct)
    {
        var registration = await gateway.GetRegistrationAsync(scope, key, ct);
        return await gateway.GetAirwallexBanksAsync(registration.Binding, "online_banking", "VN", ct);
    }

    public static Task<PaymentMethodReport> MethodsAsync(IPaymentGateway gateway,
        PaymentScope scope, Money amount, CancellationToken ct) =>
        gateway.GetPaymentMethodsReportAsync(scope, new AvailablePaymentMethodsQuery { Amount = amount }, ct);
}
```

Inspect `IsComplete` and `BindingFailures`. `GetAllAvailablePaymentMethodsAsync` stops at the first channel error. Use the selected registration's `Category` and `MethodCode` as `PreferredMethod` and `PaymentMethodCode`. Pass `NextAction.PaymentMethodCode` and the client secret to Airwallex checkout. Keep secrets and raw callbacks out of logs.

## Verify on Windows x64

Use a checkout with full history, the .NET SDK, .NET 8 runtime and Visual Studio C++ desktop tools. Run these commands in PowerShell 7 at the repository root.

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

See [engineering guidelines](AGENTS.md) for dependencies and AOT requirements. Offline checks use simulated channels. Verify real merchant sandbox transactions, notifications and rollback before production cutover.
