# GlobalPay SDK 2.1 Preview

**English** | [简体中文](README.zh-CN.md)

[Quickstart](samples/MomoQuickstart/Checkout.cs) · [Merchant architecture](docs/dynamic-multi-merchant.md) · [Capabilities](#discover-merchant-capabilities) · [Select and reserve](#select-reserve-submit-and-query) · [Refunds](#refunds-and-reconciliation-across-dates) · [Webhooks](docs/webhook-architecture.md) · [Concurrency benchmarks](docs/benchmarks/README.md) · [Verification](#verify-on-windows-x64)

Inject **`IPaymentGateway`** to use Airwallex, MoMo and ZaloPay. Register merchants at startup, load configuration from a database on demand or combine both sources. The same gateway handles checkout, queries, refunds and notifications.

**Upgrading from 1.x requires source changes and recompilation.** From 2.0 or an earlier preview, first review unsent reservations, pending refunds and manual authorizations. See the [migration guide](MIGRATION.md) and [compatibility review](docs/payment-gateway-v2-impact.md) in Chinese. All five packages include assemblies for .NET Framework 4.6.2, .NET Standard 2.0 and .NET 8.

**.NET 6 and .NET 10 applications** can reference the same NuGet packages. The [Windows x64 tests](eng/Verify-PackageRuntimes.ps1) verify that .NET 6.0.36 uses `netstandard2.0` and .NET 10 uses `net8.0`, including Native AOT on .NET 10. Microsoft [ended support for .NET 6](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) on November 12, 2024. Choose a supported runtime for new deployments.

| NuGet package | Purpose |
| --- | --- |
| GlobalPay.Core | Money, merchant bindings, routing, versioned cache, HTTP transport and signature helpers |
| GlobalPay.Extensions.DependencyInjection | Optional DI integration, named HTTP clients and isolated scopes for store reads |
| GlobalPay.Providers.Airwallex | PaymentIntents, merchant order lookup, scoped logins, refunds, webhook subscriptions, payment methods and banks |
| GlobalPay.Providers.Momo | MoMo v2 payments, refunds and IPN verification |
| GlobalPay.Providers.ZaloPay | Orders, callbacks, refund validation and reconciliation |

Reference the channels you use and keep every GlobalPay package at the same version. This branch builds `2.1.0-preview` packages. Run `./eng/Verify-Packages.ps1 -OutputDirectory artifacts/sdk` with a fresh output directory to export the five verified packages at one unique version. CI also checks the single-merchant example with only the MoMo package installed.

## Start with one merchant

Reference only `GlobalPay.Providers.Momo` directly. NuGet brings in Core. Run the [.NET 8 offline sample](samples/MomoQuickstart) from the repository root. It uses mock HTTP and needs no credentials or network access to a payment provider.

```powershell
dotnet run --project samples/MomoQuickstart
dotnet run --project samples/MomoQuickstart
```

The first run saves a reservation before sending one simulated request and prints `CREATE RequiresAction`. A new process reads the same `attempt.json` and prints `QUERY Succeeded`. Later runs only query the original attempt. The file in the build output directory demonstrates reconciliation for one order. It cannot restore a submission or replace a production database transaction.

**For your own application**, copy [Checkout.cs](samples/MomoQuickstart/Checkout.cs) or put the next snippet and [SavedPayment](#recover-an-order-from-stored-fields) in one file. Call `Examples.SingleMomo` once at startup with server-side credentials, an IPN endpoint and a browser redirect URL. This example uses the default key and sandbox. Look up the authorized order and attempt before each checkout and pass the row as `existing`.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;

public static partial class Examples
{
    private const bool Sandbox = true;
    private static readonly PaymentProviderKey Key = PaymentProviders.Momo;
    private static readonly PaymentScope Scope = new(PaymentScope.DefaultTenant, Sandbox, new[] { Key });

    // Build once at startup and reuse the gateway.
    public static IPaymentGateway SingleMomo(Func<string, string> secret, string ipn, string redirect,
        IPaymentHttpTransport? transport = null)
    {
        var builder = new PaymentGatewayBuilder();
        if (transport != null) builder.UseHttpTransport(transport);
        return builder.AddMomo(new MomoOptions
        {
            ProviderKey = Key, UseSandbox = Sandbox, PartnerCode = secret("partner-code"),
            AccessKey = secret("access-key"), SecretKey = secret("secret-key"),
            DefaultIpnUrl = ipn, DefaultRedirectUrl = redirect, RequireCheckoutUrls = true
        }).Build();
    }

    public static async Task<PaymentResult> CheckoutAsync(IPaymentGateway gateway,
        string order, string attempt, Money amount, SavedPayment? existing,
        Func<PaymentSelection, SavedPayment, CancellationToken, Task<bool>> tryReserve,
        CancellationToken ct)
    {
        if (existing != null)
        {
            if (existing.Order != order || existing.Attempt != attempt || existing.OrderId != attempt ||
                existing.Amount != amount.Amount || existing.CurrencyCode != amount.Currency.Code ||
                existing.Digits != amount.Currency.DecimalDigits)
                throw new InvalidOperationException("Attempt does not match this order.");
            return await RecoverAsync(gateway, existing, ct);
        }

        var choice = await gateway.ResolveBindingAsync(Scope, Key, new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = attempt, Amount = amount,
            ProviderOptions = new MomoPaymentOptions { AutoCapture = true }
        }, ct);
        // Commit the unique attempt, terms and query fields in one host transaction.
        if (!await tryReserve(choice, SavedPayment.BeforeDispatch(choice), ct))
            throw new InvalidOperationException("Load the existing attempt and reconcile it.");
        return await gateway.CreatePaymentAsync(choice, ct);
    }

    public static Task<PaymentResult> RecoverAsync(IPaymentGateway gateway, SavedPayment saved,
        CancellationToken ct)
    {
        var query = saved.Restore();
        if (string.IsNullOrWhiteSpace(query.Payment!.ProviderOrderId))
            throw new InvalidOperationException("Reconcile the original request before querying.");
        return gateway.QueryPaymentAsync(query.Payment.Binding!, query, ct);
    }
}
```

See [Recover an order from stored fields](#recover-an-order-from-stored-fields) for `SavedPayment`. Return `true` from `tryReserve` only after a new reservation commits. On a unique key conflict, load and reconcile the existing reservation. On timeout or cancellation after dispatch, retain the reservation and use a fresh cancellation token with `RecoverAsync(gateway, saved, ct)`. Keep unknown outcomes open for reconciliation. After confirmed success, save the settlement ID from `Identifiers` before [reserving a refund](#refunds-and-reconciliation-across-dates).

For one merchant, skip the next two registration paths and continue with [reservations and queries](#select-reserve-submit-and-query) and [notifications](#notifications).

## Register several Airwallex merchants at startup

Place the remaining examples (except `SavedPayment`) in a second file with the imports below.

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

Authorize the registration key on the server. After a timeout, use `FindReservedPaymentAsync` below to restore the original `SavedPayment`. Save a recovered PaymentIntent ID as `ProviderOrderId` after verifying the attempt.

For an [API key covering multiple accounts](https://www.airwallex.com/docs/developer-tools/api/manage-api-keys), set `AirwallexOptions.LoginAsAccountId` to the payment login account when required. Single-account keys normally omit it. Each registration owns its bearer cache. Save the login identity separately from the delegated `OnBehalfOfAccountId`, event owner `WebhookAccountId` and webhook management credentials. Change registration when switching login accounts. Both APIs default to `https://api.sandbox.airwallex.com` in the sandbox.

## Database and mixed registrations

**Register each channel factory once, regardless of the merchant count.** Implement `IPaymentConfigurationStore` in the host. Choose either DI with a scoped store or a standalone gateway with a host-owned, concurrency-safe store.

```csharp
public static partial class Examples
{
    public static void FromDatabase<TStore>(IServiceCollection services,
        Func<IServiceProvider, TStore> open, Action<PaymentCacheTrace>? cache = null,
        Action<PaymentStoreReadTrace>? reads = null) where TStore : class, IPaymentConfigurationStore
    {
        services.AddScoped(open);
        services.AddGlobalPay()
            .AddAirwallex()
            .AddMomo()
            .AddZaloPay()
            .UseConfigurationStore<TStore>(new PaymentResolverOptions
            {
                // Opt in to five minutes of caching. Omit for independent reads on every operation.
                MetadataLifetime = TimeSpan.FromMinutes(5),
                MaxConcurrentMetadataReads = 16, MaxConcurrentLoads = 16,
                OnCacheResolved = cache, OnStoreReadCompleted = reads,
                LoadTimeout = TimeSpan.FromSeconds(10)
            });
    }

    public static IPaymentGateway Mixed(IPaymentConfigurationStore store, AirwallexOptions hk)
    {
        var binding = new PaymentBinding(new PaymentAddress("tenant-a", hk.UseSandbox, hk.ProviderKey),
            "reg-hk-001", PaymentProviders.Airwallex, hk.ClientId, hk.OnBehalfOfAccountId, hk.LoginAsAccountId);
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

See the [SQLite Airwallex store](samples/Host/SqliteAirwallexStore.cs) and [multi-process test](tests/GlobalPay.UnitTests/MerchantProcessTests.cs). The sample stores versioned secret references and disables webhooks. Increment the revision on changes and call `IMerchantCacheInvalidator.Invalidate(address, revision)` on every node after commit.

**Save the binding before draining a registration.** `GetRegistrationAsync` and `ListRegistrationsAsync` return only active registrations. Draining stops new orders, method queries and subscription administration. The original binding still supports queries, refunds, refund lookups, verification and decisions on existing MoMo holds. Revocation blocks use of those credentials.

Build each descriptor with the channel's `Describe(options)`. Project the effective products, limits and callback settings from non-secret data. Resolve credentials only inside `LoadAsync`. Migrate handwritten descriptors to `Describe` first. By-key reservation reports `MERCHANT_CONFIG_INVALID` if preparation rules are missing.

**The host sets the cache duration.** The DI example opts into five minutes. With a positive `MetadataLifetime`, concurrent point lookups on the same gateway, tenant, environment and registration key share one `GetRevisionAsync` on a cold start or refresh. Hits do not extend the interval. The next access after expiry checks the revision and reuses the cached provider if the revision is unchanged. Directory pages are read independently. Keep `TimeSpan.Zero` if revocation or key rotation must be visible immediately.

With the default `MetadataLifetime = 0`, an explicit key and no retries or concurrent changes, expect the following Store calls per gateway. The host determines how many SQL statements each call requires.

| Operation | Metadata reads | Full loads |
| --- | ---: | --- |
| Select and submit a MoMo or ZaloPay payment | 2 | 1 cold, 0 on a same-revision hit |
| Query by original binding or submit a MoMo refund | 1 | 0 on a hit |
| Prepare and submit a ZaloPay refund | 2 | 0 on a hit |

`MaxConcurrentMetadataReads` covers point reads and directory pages. `MaxConcurrentLoads` independently limits full reads. Each defaults to 16 per gateway. `LoadTimeout` defaults to 10 seconds including queue time. A store that ignores cancellation holds its permit until the underlying read finishes. Use `OnStoreReadCompleted` to track the read kind, whether it started, queue time, total elapsed time and error code.

Restore the original binding even if the active route changed. Immediate revocation requires both per-operation checks and authoritative reads. A cold or evicted entry cannot rely on a lagging replica. With a positive lifetime, deliver committed changes to every node. A missed event can leave the previous revision usable until expiry. See the [deployment checks](docs/dynamic-multi-merchant.md#部署与失效验收) in Chinese.

### Cache and checkout diagnostics

Explicit invalidations retain a separate revision floor for up to `MaxEntries` addresses across provider eviction. Always check the authoritative source after restart or when notification history rolls over. In the SQLite sample, give each gateway a unique stable node ID and call `ApplyPendingChanges` until the cursor stops advancing.

`MaxEntries` defaults to 1,024 distinct tenant, environment and registration key combinations per gateway. Each address has its own lock. At capacity the cache favors older idle entries among up to eight candidates and scans if sampling fails. Active users, refreshes and loads keep their entries. Access triggers idle sweeps at `IdleLifetime` intervals (15 minutes by default). Eviction can recreate a provider at the same revision.

The [offline comparison](docs/benchmarks/README.md) covers a global lock, per-address locks, 64 stripes and the main branch. With 16 workers spread across 256 warm merchants, the main build completed about 29.1 million local operations per second. With simulated HTTP latency the variants completed about 1,016–1,021 checkouts per second. Warm scenarios explicitly cache metadata for five minutes. Size your deployment using its revocation deadline, working set and store latency.

| Signal | How to use it |
| --- | --- |
| `MetadataHit`, `ProviderHit`, `MetadataJoined`, `LoadJoined` in `OnCacheResolved` | Count hits separately from requests waiting on a shared task. The callback runs once after each external resolution. Exclude metadata-only lookups from the provider hit rate |
| `Entries`, `IdleEvictions`, `CapacityEvictions`, `CapacityRejected` | A full cache with every entry busy still raises `MERCHANT_STORE_UNAVAILABLE`. Use `CapacityRejected` to distinguish this condition from a store outage |
| `Attempts`, `Elapsed`, `ErrorCode` | Track revision retries and resolution p95 and p99. Resolution time excludes payment HTTP. Count actual store reads and queue time with `OnStoreReadCompleted`. Keep both callbacks fast and thread safe |

`GetPaymentMethodsReportAsync` reports the number of active authorized registrations excluded by environment or invariant currency limits in `PrefilteredCount`. Directory validation and revision invalidation still run. MoMo and ZaloPay declare fixed currencies. Third parties should set `HasFixedPaymentCurrencies` only for exhaustive limits across products and revisions. Dynamic products still use the provider. Both bound and aggregate method queries reject conflicting amounts and currencies. Automatic routing now distinguishes `PAYMENT_ROUTE_NOT_FOUND` from `PAYMENT_ROUTE_AMBIGUOUS`.

## Discover merchant capabilities

Use the saved binding from a server-authorized order. For a new checkout, take the binding from an authorized active registration. [GetCapabilitiesAsync](src/GlobalPay.Core/Gateway/PaymentCapabilities.cs) reads registration metadata without loading credentials or calling the channel. It returns the binding, revision, state and available operations on this gateway.

```csharp
public static partial class Examples
{
    public static async Task<bool> ShowRefundActionAsync(IPaymentGateway gateway,
        PaymentBinding saved, CancellationToken ct)
    {
        var capabilities = await gateway.GetCapabilitiesAsync(saved, ct);
        return capabilities.Supports(PaymentCapability.PrepareRefund |
            PaymentCapability.Refund | PaymentCapability.QueryRefund);
    }
}
```

`Supports` requires every requested flag and returns false for `None`. Use the snapshot to decide which controls to show. The host must still authorize the action, verify the order and reserve the amount. The SDK checks the binding and operation again at execution. A flag cannot confirm remote entitlements or the eligibility of a particular payment.

| Registration | What affects the available operations |
| --- | --- |
| Airwallex | Payment access, verification of payment and refund events, and subscription administration are independent. Management needs its own credentials and `AddAirwallexWebhookManagement()` |
| MoMo | `ConfirmPayment` covers capture and cancellation. Live accounts require a shared `IMomoConfirmationStore`. The call still needs a verified hold |
| ZaloPay | Order ID generation requires an active registration. Refund numbering and validation can remain available while draining. Standard refund preparation works independently of the older channel extension |

`Draining` retains reconciliation on the original binding. `Revoked` raises `MERCHANT_DISABLED`. Discovery uses the normal metadata lifetime and invalidation policy. Rebuild descriptors from the current settings on every node. See the [capability matrix](docs/dynamic-multi-merchant.md#按原绑定发现渠道能力) and [migration steps](MIGRATION.md#接入渠道能力发现) for external stores and custom gateways.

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
        var choice = await gateway.ResolveBindingAsync(scope, authorizedKey, request, ct);
        if (!await tryReserve(choice, ct))
            throw new InvalidOperationException("Reconcile the existing payment attempt.");
        return await gateway.CreatePaymentAsync(choice, ct);
    }

    public static Task<PaymentResult?> FindReservedPaymentAsync(
        IPaymentGateway gateway, SavedPayment saved, CancellationToken ct)
    {
        var query = saved.Restore();
        return gateway.FindPaymentAsync(query.Payment!.Binding!, query, ct);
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

The prepared `choice.Request` contains the effective product and all IDs known before submission, including ZaloPay's `app_trans_id`. Persist the `SelectedRoute` criteria and `SelectionFingerprint` with the reservation. The fingerprint compares terms. Authorization stays on the server. The gateway checks the merchant, product, amount, IDs and configured endpoints before sending. Credential-only rotation is supported. Handle `PAYMENT_ROUTE_CHANGED` if the product is disabled or an endpoint changes. Never pay again under a new ID to resolve an uncertain outcome.

The default transport applies `PaymentHttpOptions.Timeout` (30 seconds) through body reads. A shorter `HttpClient.Timeout` takes precedence. For both success and error responses the byte limit after handler decompression is the smaller of `MaxResponseBytes` (1 MiB by default) and the client's `MaxResponseContentBufferSize`. `RESPONSE_TOO_LARGE` retains no raw body. Reconcile the original order after a timeout or limit error following dispatch.

### What to reserve

`SavedPayment.BeforeDispatch(choice)` supplies the fields needed for reconciliation. To recover an attempt known to be unsent, separately persist the binding, revision, original request fields, full route and opaque fingerprint. A digest cannot reconstruct missing values.

| Channel | Additional fields from the prepared `choice.Request` |
| --- | --- |
| MoMo | `((MomoPaymentOptions)r.ProviderOptions!).AutoCapture`. Preserve `false` for manual capture and keep the original `ExtraData` |
| ZaloPay | `r.ReturnUrl` includes the effective embedded redirect. Keep `(r.ProviderOptions as ZaloPayPaymentOptions)?.BankCode`, required extension fields, effective `app_user` and `app_trans_id` |
| Airwallex | Original login and connected accounts, stable request ID, `CustomerId`, product and, after creation, PaymentIntent ID |

Here `r` is the prepared request. Establish whether the attempt was sent. Keep the complete `PaymentSelection` for any unsent attempt. Airwallex with a supplied customer, MoMo with nonempty `ExtraData` and ZaloPay with its effective user require newer fingerprints. Pause submission if an old reservation cannot establish these values. Follow the [migration guide](MIGRATION.md). Never strip the fingerprint to resubmit. A nonblank `Description`, nonempty `Metadata`, Airwallex `StatementDescriptor` or custom ZaloPay order details trigger a v4 fingerprint. A non-null payment login uses v5, which also covers those fields. Preserve these fields. Metadata key insertion order may change. Log only approved fields and avoid expanding request objects.

**Original payments.** MoMo and ZaloPay queries with `Payment.PaymentAttemptId` require the original channel order ID in `Payment.ProviderOrderId` or top-level `ProviderOrderId`. They must agree when both are present. Missing IDs raise `ArgumentException` before HTTP. The legacy scalar query retains its merchant order fallback.

**Channel recovery.**

- Airwallex success, cancellation and failure carry no payment action. A 401 invalidates only the rejected bearer. The next call logs in again. No request is automatically replayed. See [authentication errors](https://www.airwallex.com/docs/api/errors).
- For a missing Airwallex intent ID, `FindPaymentAsync` uses the [merchant order search](src/GlobalPay.Providers.Airwallex/AirwallexPaymentLookup.cs). Multiple candidates or more pages raise `AIRWALLEX_PAYMENT_AMBIGUOUS`. A mismatch, missing evidence for the saved request or invalid page raises `INVALID_RESPONSE`. Review both outcomes before fulfillment.
- The MoMo quickstart enables `RequireCheckoutUrls` to check that order overrides and defaults supply both URLs. The default is off for existing integrations. External merchants still need a trusted notification endpoint. Do not fulfill on `Authorized`. The host handles confirmation or cancellation for manual capture.
- ZaloPay checks the [current date in Vietnam](https://docs.zalopay.vn/docs/specs/order-create/) for new orders. Inject `UtcNow` for tests. `ExplicitAppTimeMs` cannot backdate an order.

### Find a payment after an interrupted submission

Use `gateway.FindPaymentAsync(binding, query, ct)` for all three channels. Import `GlobalPay` and supply the original binding and `QueryPaymentRequest` from your server-side reservation. `QueryPaymentAsync` retains its existing known-order behavior. Both accept the original active or draining registration. Revocation blocks both.

If you used the Airwallex-only lookup in an earlier preview, switch to `FindPaymentAsync` and recompile. Custom gateways that only forwarded `ExecuteAsync` must also forward `IPaymentLookupGateway`. See the [migration guide](MIGRATION.md#接入三渠道统一补查) and the [API comparison diagram](docs/public-api-review.md) (Chinese).

| Channel | How the lookup works | When the order is missing |
| --- | --- | --- |
| Airwallex | A known intent ID goes directly to the ID endpoint. Without it the SDK searches the merchant order under that account and verifies any saved request ID | Only a complete empty page returns `null`. A failed ID read never starts a list search |
| MoMo | Use the original `orderId` saved as `ProviderOrderId` | [Code 42](https://developers.momo.vn/v3/docs/payment/api/result-handling/resultcode/) can also mean an invalid ID. It stays an error |
| ZaloPay | Use the original `app_trans_id` including its Vietnam date, even after midnight | [Code 2 with subcode -101](https://docs.zalopay.vn/docs/developer-tools/knowledge-base/status-codes/) returns `null` only without processing, amount or transaction evidence |

A bare `MerchantOrderId` on MoMo or ZaloPay must be the exact reference sent to the channel. If you supply `Payment` or a legacy transaction reference, supply the original provider order ID too. Never derive it from a request ID, settlement ID or today's date.

`null` means no match on this read. `Pending` is a returned payment status. Timeouts, cancellation, rejected requests and ambiguous evidence are separate outcomes. Keep your reservation and never automatically create again. Verify identifiers, amount and business ownership before posting credit. Custom gateways and providers must opt into [payment lookup](src/GlobalPay.Core/Gateway/PaymentLookup.cs) or the call fails with `UNSUPPORTED_OPERATION`.

### Recover an order from stored fields

This example saves `PaymentIdentifiers` linked to the business order and the expected amount as scalar fields. After restart, the `FindReservedPaymentAsync` example above works across channels. The MoMo quickstart uses `RecoverAsync` for a known order. Retain the original reservation. Preserve known IDs when a query or notification omits one. Save `RefundIdentifiers` for refunds in the same way. Avoid serializing entire SDK objects and log only explicitly approved fields.

```csharp
public sealed record SavedPayment(
    string Tenant, bool Sandbox, string Key, string Registration, string Channel,
    string Merchant, string? Account, string Order, string? Attempt, string? Product,
    string? OrderId, string? RequestId, string? TransactionId, decimal Amount, string CurrencyCode, int Digits,
    string? LoginAsAccountId = null)
{
    public static SavedPayment BeforeDispatch(PaymentSelection choice)
    {
        var b = choice.Binding;
        var r = choice.Request;
        return Save(new PaymentIdentifiers
        {
            Binding = b, ProviderKey = b.ProviderKey, AccountId = b.AccountId,
            MerchantOrderId = r.MerchantOrderId, PaymentAttemptId = r.PaymentAttemptId,
            PaymentMethodCode = r.PaymentMethodCode, ProviderOrderId = r.ProviderOrderId,
            ProviderRequestId = r.ProviderRequestId
        }, r.Amount);
    }

    public static SavedPayment Save(PaymentIdentifiers ids, Money expected)
    {
        var b = ids.Binding ?? throw new InvalidOperationException("Missing payment binding.");
        return new SavedPayment(b.Address.TenantId, b.Address.UseSandbox, b.ProviderKey.Value,
            b.RegistrationId, b.ChannelKey.Value, b.MerchantId, b.AccountId,
            ids.MerchantOrderId ?? throw new InvalidOperationException("Missing order."),
            ids.PaymentAttemptId, ids.PaymentMethodCode, ids.ProviderOrderId, ids.ProviderRequestId,
            ids.ProviderTransactionId, expected.Amount, expected.Currency.Code, expected.Currency.DecimalDigits,
            b.LoginAsAccountId);
    }

    public QueryPaymentRequest Restore()
    {
        var address = new PaymentAddress(Tenant, Sandbox, new PaymentProviderKey(Key));
        var b = new PaymentBinding(address, Registration, new PaymentProviderKey(Channel), Merchant, Account, LoginAsAccountId);
        return new QueryPaymentRequest
        {
            MerchantOrderId = Order, ExpectedAmount = Money.FromMajorExact(Amount, new Currency(CurrencyCode, Digits)),
            Payment = new PaymentIdentifiers
            {
                Binding = b, ProviderKey = b.ProviderKey, AccountId = Account,
                MerchantOrderId = Order, PaymentAttemptId = Attempt, PaymentMethodCode = Product,
                ProviderOrderId = OrderId, ProviderRequestId = RequestId, ProviderTransactionId = TransactionId
            }
        };
    }
}
```

## Capture and authorization

Airwallex keeps the order value in `Amount` and reports actual capture in `CapturedAmount` on creation, query and verified payment events. A `SUCCEEDED` intent for EUR 100 with EUR 80 captured returns `Pending`, with `RawStatusCode` preserved. Only a matching full capture maps to `Succeeded`. Zero, missing or different amounts require reconciliation under the original binding. Keep the reservation and hold fulfillment. Never submit another charge solely because the normalized result is pending.

For creation, both query paths and verified payment notifications, read `PaymentResult.Metadata` or `PaymentNotification.Payment.Metadata`. These read-only snapshots contain only observed provider values. Missing metadata stays null. An empty object stays empty. Both properties are excluded from default System.Text.Json output. Check business type, order number and ownership before posting credit. Deduplicate fulfillment across polling and notifications in the host transaction. The [list API](https://www.airwallex.com/docs/api/payments/payment_intents/list) reports the latest operation's request ID. If the original attempt cannot be confirmed, retain it for review. See the [recovery walkthrough](docs/airwallex-recovery.md) in Chinese.

MoMo accepts `AutoCapture = false` for `captureWallet` and `payWithCC`. Query with the saved `PaymentIdentifiers` (including `Binding` and the original provider order ID) and `ExpectedAmount`. Confirmation requires `Authorized` (code `9000`) and the provider-issued `PaymentResult.Authorization`. A creation request ID cannot authorize capture or cancellation, even when numeric.

Set `options.ConfirmationStore = store` before building the gateway or creating a configuration snapshot. Live manual confirmation requires a shared `IMomoConfirmationStore`. Missing configuration raises `MOMO_CONFIRMATION_STORE_REQUIRED`. The sandbox fallback holds up to 4,096 decisions per provider instance. Use a shared store for process and restart tests. See the [single-host SQLite sample](samples/Host/SqliteMomoConfirmationStore.cs) and [migration guide](MIGRATION.md#升级-momo-手动确认).

Persist the original order fields and decision record. The provider issues `Authorization` in memory after verifying the hold. Query again after restart. Neither an IPN nor a reconstructed result supplies that authority.

Pass the unchanged query result, one decision (`Capture` or `Cancel`) and a distinct request ID to `ConfirmMomoPaymentAsync`. The SDK calls `TryReserveAsync` before dispatch. On `MOMO_CONFIRMATION_RESERVED`, read the original record. After restart, timeout or uncertain response, query the original order. The sample exposes `Find` and `ReconcileAsync`. A continuing hold stays pending without a resend. Only a successful capture establishes a settlement.

```csharp
public static partial class Examples
{
    public static Task<PaymentResult> ConfirmHoldAsync(IPaymentGateway gateway, PaymentBinding saved,
        PaymentResult authorized, MomoConfirmationAction action, string reservedId, CancellationToken ct) =>
        gateway.ConfirmMomoPaymentAsync(saved, new MomoConfirmationRequest
        {
            Authorization = authorized, Action = action, RequestId = reservedId
        }, ct);
}
```

## Refunds and reconciliation across dates

**Compatibility**　MoMo and ZaloPay query by channel order ID. The top-level `ProviderTransactionId` alone does not check the returned settlement. Supply `Payment.ProviderTransactionId` when known and include `ExpectedAmount`. Legacy refunds without `Payment` treat a numeric legacy value as a settlement ID. Verify the source first. New integrations should pass the original `PaymentIdentifiers` and keep request IDs and checkout tokens out of settlement fields.

All three channels support [PrepareRefundAsync](src/GlobalPay.Core/Gateway/RefundPreparation.cs). Check for an existing reservation and verify ownership first. Preparation resolves the original registration, validates the refund and returns a copy with `Binding` and `ProviderRefundRequestId`. It makes no payment API calls and reserves no funds. Existing submission, query and `PrepareZaloPayRefundAsync` calls still work.

In one transaction, `tryReserve` verifies the original currency, enforces uniqueness per merchant and refund, reserves available funds and stores the identifiers. Only the caller that commits a new reservation can submit. After a timeout or cancellation keep the reservation and reconcile with a fresh cancellation token. Never automatically resend. See [refund recovery](docs/refund-recovery.md) (Chinese).

Airwallex and MoMo use `ProviderRefundRequestId ?? IdempotencyKey ?? MerchantRefundId`. ZaloPay generates a dated ID with the app ID when both explicit keys are absent. A supplied ID is never replaced. For MoMo, check the final value against the [50-character limit](https://developers.momo.vn/v3/docs/payment/api/payment-api/refund/) before reservation. The SDK currently leaves that length check to the host. Save `RefundResult.Identifiers` for lookup. If the legacy top-level `ProviderRefundId` is the placeholder `"0"`, the structured field is null. Omit the placeholder from queries.

```csharp
public static partial class Examples
{
    public static async Task<RefundResult> RefundAsync(IPaymentGateway gateway, PaymentBinding saved,
        string order, PaymentIdentifiers paid, string refund, Money amount,
        Func<RefundRequest, CancellationToken, Task<bool>> tryReserve, CancellationToken ct)
    {
        var request = await gateway.PrepareRefundAsync(saved, new RefundRequest
        {
            MerchantOrderId = order, MerchantRefundId = refund,
            Payment = paid, RefundAmount = amount
        }, ct);
        if (!await tryReserve(request, ct))
            throw new InvalidOperationException("Reconcile the existing refund.");
        return await gateway.RefundAsync(saved, request, ct);
    }

    public static IRefundConflictEvidence? ReadRefundConflict(PaymentProtocolException error) =>
        error.InnerException as IRefundConflictEvidence;
}
```

**A lookup timeout leaves the prior state intact.** The SDK's [RefundStatus](src/GlobalPay.Core/Models/PaymentEnumsAndActions.cs) has three values, `Pending`, `Succeeded` and `Failed`. The host persists a separate review state or flag such as `Review`. If a new final result contradicts a saved final result, block further refunds for that payment attempt even when the SDK call returns normally.

If submission or lookup throws `PaymentProtocolException`, use `ReadRefundConflict` above to inspect [IRefundConflictEvidence](src/GlobalPay.Core/Models/TransactionIdentifiers.cs). For example, a successful response for refund ID `101` cannot settle a reservation for ID `100`. Keep the original ID and reservation and record the observation separately. Missing evidence cannot establish failure or justify another submission. See the [decision table in Chinese](docs/refund-recovery.md#如何区分重复请求超时和退款冲突).

For all three channels, pass the saved payment and reserved **refund** amount. The SDK compares the amount when the channel supplies it. Airwallex needs the returned `ProviderRefundId`. If a timeout left that ID unknown, reconcile through a verified refund event or the merchant account. MoMo looks up the merchant refund ID and checks the matching `refundTrans` entry. A successful lookup with no matching entry stays `Pending`.

```csharp
public static partial class Examples
{
    public static Task<RefundQueryResult> ReconcileRefundAsync(IPaymentGateway gateway,
        RefundIdentifiers refund, Money reserved, CancellationToken ct)
    {
        var binding = refund.Binding ?? throw new InvalidOperationException("Restore the original binding.");
        var paid = refund.Payment ?? throw new InvalidOperationException("Restore the original payment.");
        return gateway.QueryRefundAsync(binding, new QueryRefundRequest
        {
            Binding = binding, Payment = paid, ExpectedAmount = reserved,
            MerchantRefundId = refund.MerchantRefundId, ProviderRefundRequestId = refund.ProviderRefundRequestId,
            ProviderRefundId = refund.ProviderRefundId
        }, ct);
    }
}
```

Airwallex validates the payment intent, amount and currency on creation and lookup. An echoed request ID, merchant refund ID, merchant order ID or connected account must match the saved values. Metadata is optional. A lookup also requires a matching request ID or merchant refund ID in the response.

Airwallex keeps the event account in `RefundNotification.AccountId`. Any `connected_account_id` on a refund or payment intent must match the original connected account. When the event and connected accounts differ, a payment notification must include the matching `connected_account_id`. A refund notification may also identify the account with `data.object.account_id`. Missing ownership evidence raises `PaymentProtocolException`. Keep the reservation and query the original payment or refund under its saved binding.

MoMo rejects explicit nonpositive or mismatched amounts on refund submission and matching lookup entries. Use the inner `MomoRefundConflictException` of `PaymentProtocolException` for reconciliation only. Failed or pending refunds may omit the amount or send null. Success requires a positive amount and a valid refund transaction ID.

An accepted ZaloPay refund stays `Pending`. Query using the original `m_refund_id` even after midnight in Vietnam. Keep unconfirmed amounts reserved. Missing or null amounts leave `ConfirmedAmount` null. A nonpositive amount or a mismatch with `ExpectedAmount` raises `PaymentProtocolException`. The [SQLite host](samples/Host/ZaloPayHost.cs) demonstrates reservations, restart recovery, deduplication and migration of legacy partitions.

The SQLite host ignores weaker observations after success, failure or expiry and removes stale payment actions. Verified success can still settle an attempt. Two successful attempts for one business order create one fulfillment entry and a `duplicate_payments` record for the host to review. If two attempts claim one settlement in the same scope, the second claim goes to `settlement_conflicts` and cannot trigger fulfillment. Check for existing conflicts before upgrading the sample database.

The [SQLite host](docs/refund-recovery.md#宿主怎样保留待复核记录) saves the first conflict and marks the refund `Review` in one transaction, then throws `InvalidOperationException` after commit. Neither a restart nor another lookup clears the flag. Reconcile any other requests already sent for the same payment.

Each outstanding query has a `refund_checks` row. A failed refund cannot release funds for reuse while a check is outstanding. If a process stops mid-query, [review the interrupted check](MIGRATION.md) before clearing its row.

## Notifications

Keep your existing HTTP endpoint. Your application selects the merchant and owns durable acceptance. See the [webhook integration guide](docs/webhook-architecture.md) and [compatibility review](docs/webhook-compatibility-review.md) in Chinese.

Map each endpoint to one trusted binding on the server. Supply the original bytes and headers. Fixed and external Airwallex verifiers require a subscription secret, an expected account (`WebhookAccountId` or `OnBehalfOfAccountId`) and a positive `WebhookTimestampTolerance`. A secret enables verification unless `EnableWebhooks = false`. Configure fixed HTTPS callback URLs for external MoMo and ZaloPay registrations before checkout.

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

After verification, check the original order, account, amount and currency. Deduplicate by tenant, environment, registration ID and event ID. Independently enforce one fulfillment per business order. Compare partial refunds to the refund reservation. Record each transition and any resulting work in one transaction. Keep unknown events for audit only.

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
    public static void RegisterAdmin(IServiceCollection services, PaymentBinding binding,
        AirwallexWebhookCredentials credentials)
    {
        var options = new AirwallexOptions
        {
            ProviderKey = binding.ProviderKey, UseSandbox = binding.Address.UseSandbox,
            OnBehalfOfAccountId = binding.AccountId, WebhookManagement = credentials
        };
        services.AddGlobalPay().AddAirwallex(binding, options).AddAirwallexWebhookManagement();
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

An administrative host can omit the payment `ApiKey`. A verification-only host can also omit payment credentials. Supply the original binding, `EnableWebhooks = true`, signing secret, expected account and a positive timestamp tolerance. The example uses an explicit binding for identity. Shorthand registration still requires `ClientId`. Both roles are excluded from checkout routing when payment credentials are absent.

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

With an external store, routing without a key, listing and cross-merchant aggregation require `IPaymentRegistrationDirectory`. Otherwise they fail with `MERCHANT_DIRECTORY_REQUIRED`. Defaults are 100 entries per page and 1,000 authorized candidates including inactive registrations. Reports query up to four merchants per batch. Strict aggregation queries one at a time. Both default to a limit of 10,000 methods.

For `Any`, the router checks MoMo's default product limits before ranking merchants. With no Airwallex `CheckoutMethodCodes` configured, the static catalog advertises cards and an unspecified checkout can remain open. With an allowlist, a single matching product is saved automatically. Specify a product code when several match. Apply `NextAction.PaymentMethodCode` in the client checkout. For live products marked `RequiresExplicitProvider`, specify the registration key and product code. The provider checks current availability before creating the intent. An explicit allowlist remains binding. Order-level `NotifyUrl` is rejected before login. MoMo request errors such as `10` and `42` surface through `GlobalPayException.ProviderErrorCode`. Reconcile codes `40`, `41`, `43` and unknown outcomes against the original order.

## Verify on Windows x64

Use a checkout with full history, the .NET 10 SDK, .NET 8 runtime and Visual Studio C++ desktop tools. Run these commands in PowerShell 7 at the repository root. The self-contained .NET 6 test does not need a global .NET 6 installation.

```powershell
dotnet restore GlobalPay.sln --force-evaluate -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -warnaserror
dotnet build GlobalPay.sln -c Release
dotnet test tests/GlobalPay.UnitTests/GlobalPay.UnitTests.csproj -c Release
./eng/Verify-Readme.ps1
$feed = "artifacts/sdk-$([guid]::NewGuid().ToString('N'))"
./eng/Verify-Packages.ps1 -OutputDirectory $feed
./eng/Verify-PackageRuntimes.ps1 -PackageSource $feed
$smoke = "tests/GlobalPay.AotSmokeTest/GlobalPay.AotSmokeTest.csproj"
dotnet run --project $smoke -c Release
dotnet publish $smoke -c Release -r win-x64 --self-contained false
& ./tests/GlobalPay.AotSmokeTest/bin/Release/net8.0/win-x64/publish/GlobalPay.AotSmokeTest.exe
dotnet publish $smoke -c Release -r win-x64 --self-contained true -p:SmokePublishMode=Trimmed -o artifacts/smoke/trim
& ./artifacts/smoke/trim/GlobalPay.AotSmokeTest.exe
dotnet publish $smoke -c Release -r win-x64 --self-contained true -p:SmokePublishMode=NativeAot -o artifacts/smoke/aot
& ./artifacts/smoke/aot/GlobalPay.AotSmokeTest.exe
```

See [engineering guidelines](AGENTS.md) for dependencies and AOT requirements. Offline checks use simulated channels. Verify real merchant sandbox transactions, notifications and rollback before production cutover.
