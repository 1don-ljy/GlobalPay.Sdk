# AGENTS.md — GlobalPay SDK Engineering & Architecture Guide

This guide covers the GlobalPay 2.1 preview. Preserve the contracts below when changing the SDK, adding a channel or updating examples. Start with the [integration guide](README.md), [migration notes](MIGRATION.md) and [multi-merchant design](docs/dynamic-multi-merchant.md).

---

## 1. Solution Structure & Package Responsibilities

```text
GlobalPay.sln
├── Directory.Build.props                         # Compiler, warnings, trimming and AOT analyzers
├── Directory.Packages.props                      # Central package versions
├── src/
│   ├── Directory.Build.props                     # Package version, assembly version, PACKAGE.md
│   ├── GlobalPay.Core                            # Gateway, resolver, router, contracts, HTTP and crypto
│   ├── GlobalPay.Extensions.DependencyInjection   # DI scopes and IHttpClientFactory
│   ├── GlobalPay.Providers.Airwallex             # Intents, refunds, verification and optional administration
│   ├── GlobalPay.Providers.Momo                  # MoMo v2, manual confirmation and IPN
│   └── GlobalPay.Providers.ZaloPay               # Orders, callbacks and cross-day refunds
├── tests/
│   ├── GlobalPay.UnitTests                       # xUnit regressions and sample host tests
│   ├── GlobalPay.CacheNode                       # Worker for multi-process merchant tests
│   ├── GlobalPay.AotSmokeTest                    # Managed, trimmed and Native AOT smoke runs
│   ├── GlobalPay.PackageConsumer                 # Isolated package checks outside the solution
│   └── GlobalPay.PackageSmokeTest                # .NET 6 and .NET 10 package checks outside the solution
├── samples/Host                                 # Host-owned SQLite examples
├── eng                                          # README, package, API and runtime verification
└── docs/benchmarks                              # Optional offline experiments outside the solution
```

The solution builds the five libraries and the first three test projects above. The [package readme](src/PACKAGE.md) ships in all five packages. Keep it self-contained. Local builds default to `2.1.0-preview.local` with assembly version `2.0.0.0`. Keep the two root READMEs and the migration guide in sync when changing a public contract.

### Dependency Direction Rule
- Both the standalone builder and DI implement `IPaymentRegistrationBuilder`, which extends `IPaymentGatewayBuilder`. Host database integrations belong in the application or `samples/Host`.
- `GlobalPay.Core` **must never** reference any `GlobalPay.Providers.*` or `Microsoft.Extensions.*` (except polyfill packages for `net462`/`netstandard2.0`).
- `GlobalPay.Extensions.DependencyInjection` references **only** `GlobalPay.Core` and `Microsoft.Extensions.*`. It **must never** reference specific provider packages.
- Each channel has one SDK project dependency, `GlobalPay.Core`. Keep fixed options overloads usable on `IPaymentGatewayBuilder`. Use `IPaymentRegistrationBuilder` for explicit bindings, external factories and registered operations.

---

## 2. Hard Architectural Invariants (Non-Negotiable)

### 2.1 Multi-Targeting (`net462;netstandard2.0;net8.0`)
- Every library under `src/` **must** target `net462;netstandard2.0;net8.0`.
- When using modern C# features (`record`, `init`, `required`) in a new project, include `Internal/Polyfills.cs` (`IsExternalInit`, `RequiredMemberAttribute`, `CompilerFeatureRequiredAttribute`, `SetsRequiredMembersAttribute` guarded by `#if !NET8_0_OR_GREATER`). Existing providers use `!NET7_0_OR_GREATER`, equivalent across the three current targets. Core keeps its compatibility types in `Internal/IsExternalInit.cs`. The .NET 6 consumer loads `netstandard2.0` and the .NET 10 consumer loads `net8.0`.
- Avoid APIs unavailable in `netstandard2.0` / `net462` without `#if NET8_0_OR_GREATER` guards and a safe fallback.

### 2.2 100% Native AOT & Trimming Compatibility (Zero Reflection)
- `TreatWarningsAsErrors`, `IsAotCompatible`, `EnableTrimAnalyzer`, and `EnableSingleFileAnalyzer` are enabled on `net8.0`. **Any `IL2xxx` or `IL3xxx` warning will fail the build.**
- **JSON Serialization**: Never call reflection-based `JsonSerializer.Serialize<T>(value)` or `JsonSerializer.Deserialize<T>(json)`.
  - Always define an `internal partial class <Provider>JsonContext : JsonSerializerContext` decorated with `[JsonSerializable(typeof(...))]` for every request/response/webhook DTO.
  - Pass `JsonTypeInfo<T>` from `<Provider>JsonContext.Default.<Type>` into `IPaymentHttpTransport.SendJsonAsync(...)` or `JsonSerializer`.
- **DI Registration**: Never use reflection-heavy registration methods if an explicit factory lambda (`sp => ...` or `_ => new T()`) can be used.

### 2.3 Financial Precision (`Money` & `Currency`)
- Never pass raw `double` or `float` for monetary amounts.
- Use [Money](src/GlobalPay.Core/Primitives/Money.cs) and the correct currency scale. Built-in VND and JPY have zero decimal places, USD has two. Use `Money.FromMajorExact` when fractional minor units must fail. The legacy constructor rounds ties away from zero. Enforce positivity separately for charges and refunds.
- Use `money.ToMinorUnits()` when a provider expects integer minor units or zero-decimal integer amounts (such as MoMo/ZaloPay `long` VND amounts).

### 2.4 Cryptographic Security & Webhook Verification
- All HMAC-SHA256 computations must use `CryptoHelper` (`src/GlobalPay.Core/Security/CryptoHelper.cs`).
- Compare the current channels' hexadecimal MACs with `CryptoHelper.FixedTimeEqualsAsciiCaseInsensitive`. Require a constant-time comparison that preserves the encoding for any future case-sensitive signature. Never use `string.Equals` or `==` for a signature or MAC.
- Preserve the original bytes in `WebhookRawContext.RawBody` and choose the binding from a trusted endpoint. Airwallex signs the timestamp and raw payload. MoMo uses canonical fields and ZaloPay signs the exact inner `data` string. Treat anything parsed to reconstruct the signed input as untrusted until verification succeeds.
- Throw `WebhookSignatureException` for missing or invalid signatures. Also enforce account ownership, currency and amount checks. See the [webhook design](docs/webhook-architecture.md).

### 2.5 Shared HTTP Connection Pool
- Providers **must never** instantiate `new HttpClient()` internally per request.
- Providers must accept `IPaymentHttpTransport` via constructor injection and execute all HTTP calls through it (`SendJsonAsync`, `SendFormUrlEncodedAsync`, etc.).
- Keep credentials on trusted HTTPS endpoints. Preserve the default transport's redirect, cookie, cancellation, deadline and response-size protections. The 30-second timeout covers body reads. The default limit is 1 MiB for success and error bodies. Reconcile uncertain writes under their original identifiers.

---

## 3. Gateway and Provider Capabilities

Use `IPaymentGateway` as the business entry point. Derive `PaymentScope` from server authorization. For a known key, use [PaymentSelectionExtensions](src/GlobalPay.Core/Merchants/PaymentPreparation.cs). Persist the selected binding, revision, prepared request, effective product, route, identifiers and opaque fingerprint before calling `CreatePaymentAsync(choice, ct)`. Persist returned identifiers and reuse the original binding for queries, refunds and verification. Store secrets only in protected configuration.

- Persist the optional payment login identity with the binding. Implement `IPaymentLoginIdentity` when the login account affects merchant identity. Keep login, delegation, event ownership and administrative credentials separate. Preserve prior fingerprint layouts when login is absent.
- Channel operations return their own results. Validate saved identifiers and stamp recovered payment identifiers with the original binding. See [Airwallex recovery](docs/airwallex-recovery.md). Cover post-timeout reads, ambiguous results, multiple accounts and process restarts.
- Expose only observed payment metadata on results and verified events. Preserve missing versus empty values. Keep business routing, ledger updates and fulfillment deduplication in the host.

1. **Core contract** in [IPaymentProvider.cs](src/GlobalPay.Core/Abstractions/IPaymentProvider.cs)
   - `IPaymentProvider` exposes `ProviderKey`, `Descriptor`, `CreatePaymentAsync` and `QueryPaymentAsync`.
2. **Optional capabilities**
   - [GetCapabilitiesAsync](src/GlobalPay.Core/Gateway/PaymentCapabilities.cs) uses optional `IPaymentCapabilityGateway`. Read metadata for the full original binding, allow draining reconciliation and reject revocation. Never load credentials, probe remote endpoints or use flags to authorize execution. Match the exact registered operations. Keep the [matrix](docs/dynamic-multi-merchant.md#按原绑定发现渠道能力), DI and standalone behavior aligned. Test rotation, cancellation, concurrent invalidation and process restart.
   - [FindPaymentAsync](src/GlobalPay.Core/Gateway/PaymentLookup.cs) uses optional `IPaymentLookupGateway` and `IPaymentLookupProvider` contracts. Keep `QueryPaymentAsync` compatible. Resolve the original binding once, allow draining, reject revocation, and verify typed identifiers before returning. Never reconstruct an attempt, reroute or replay a create. Reserve null for clear absence. Keep channel codes and search rules in their providers. Use this single gateway extension for payment recovery, including Airwallex merchant order searches. [Compare the public entry points](docs/public-api-review.md).
   - [PrepareRefundAsync](src/GlobalPay.Core/Gateway/RefundPreparation.cs) uses the optional `IRefundPreparationGateway` and `IRefundPreparationProvider` contracts. Resolve the original binding once, permit draining and reject revocation. Keep provider preparation local and preserve any supplied request ID. Only the host reserves funds. Revalidate on submission through `IRefundablePaymentProvider` and reconcile through `IRefundQueryProvider`. Keep [IRefundConflictEvidence](src/GlobalPay.Core/Models/TransactionIdentifiers.cs) on the inner exception for review only. Cover [lost refund responses and independent restarts](tests/GlobalPay.AotSmokeTest/RefundRecoverySmoke.cs).
   - `IWebhookPaymentProvider` exposes `CanHandleWebhook` and `VerifyAndParseWebhookAsync`. A match from the sniffer grants no authority. [IWebhookNotificationProvider](src/GlobalPay.Core/Models/WebhookNotification.cs) adds `VerifyNotificationAsync`.
   - `IPaymentMethodQueryProvider` exposes `GetAvailablePaymentMethodsAsync`.
3. **Per-request options** in `CreatePaymentRequest.ProviderOptions`
   - Implement `IProviderPaymentOptions` (e.g., `AirwallexPaymentOptions`, `MomoPaymentOptions`, `ZaloPayPaymentOptions`) for channel-specific request fields without polluting `CreatePaymentRequest`.
4. **Channel-specific operations** (`PaymentOperation<TRequest, TResult>`)
   - Provide typed gateway extensions and register their operation objects explicitly with `IPaymentRegistrationBuilder.AddOperation`. Choose whether each operation requires an active registration. Channel packages can use their own provider interfaces internally. Gateway results must never expose a provider or an arbitrary authenticated HTTP client.
   - Keep payment, refund and unsupported notifications distinct in `VerifyNotificationAsync`. A server-side endpoint determines the binding before signature verification.
   - Require active registrations for new orders, method queries, bank lookups and subscription administration. Draining permits reconciliation with saved bindings, including MoMo confirmation. Revoked credentials cannot run operations.

For a live MoMo manual decision, obtain the opaque authorization by querying the bound original order with the expected amount. Reserve capture or cancellation once in a shared `IMomoConfirmationStore` before dispatch. Test concurrent attempts, timeouts and restart recovery. Keep request IDs distinct from confirmed transactions. Preserve refund evidence and reservations on ambiguous outcomes.

For cache changes, cover cold loads, version races, cancellation, invalidation and capacity under contention. The [offline benchmark](docs/benchmarks/README.md) measures local operations and simulated checkout separately. Record the SDK revision, scenario, cache lifetime and concurrency for new measurements.

---

## 4. Step-by-Step Guide: Adding a New Payment Provider

When adding a new provider (e.g., `GlobalPay.Providers.Stripe`):

1. **Create Project**:
   - Create `src/GlobalPay.Providers.<Channel>/GlobalPay.Providers.<Channel>.csproj` targeting `net462;netstandard2.0;net8.0` and referencing `GlobalPay.Core`.
   - Copy `Internal/Polyfills.cs` from an existing provider project.
2. **Register Well-Known Key (Optional)**:
   - Add a `public static readonly PaymentProviderKey <Channel> = new("<channel>");` constant in `src/GlobalPay.Core/Primitives/PaymentProviderKey.cs` (`PaymentProviders`), or expose it on the provider's options class.
3. **Define Options & Per-Request Options**:
   - Create `<Channel>Options.cs` with `ProviderKey`, credentials, `UseSandbox`, `CustomBaseUrl`, `Priority`, and a `Validate()` method.
   - Optionally define `<Channel>PaymentOptions : IProviderPaymentOptions`.
4. **Define DTOs & Source-Generated JSON Context**:
   - Create `Models/<Channel>Dtos.cs` with all wire DTOs and `internal partial class <Channel>JsonContext : JsonSerializerContext`.
5. **Implement Provider**:
   - Implement `IPaymentProvider` and each applicable capability from section 3. Register channel-specific operations through both builders.
   - Populate `PaymentProviderDescriptor` accurately (`SupportedCountries`, `SupportedCurrencies`, `SupportedMethods`, `SupportedWalletBrands`, `Priority`) so `DefaultPaymentRouter` can route to it automatically.
   - Implement `IPaymentMerchantIdentity` and provide secret-free descriptors with the registration key, channel key and environment. Check the original identity and any pinned callback endpoint before I/O.
   - Expose `Describe(options)` with immutable `PaymentPreparation` rules. Set `HasFixedPaymentCurrencies` only for an exhaustive restriction across every product and revision. Keep credentials out of the directory projection.
   - Declare standard `PaymentProviderDescriptor.Capabilities` from immutable settings. Use `WithOperation` for channel flags with the same operation instances registered by both builders. Rebuild descriptors on each node from the committed non-secret roles. An undeclared capability must never change legacy execution.
   - Provide fixed options and explicit binding overloads. The parameterless overload registers the external configuration factory. Both builders must register the same operations. Use the existing Airwallex, MoMo and ZaloPay extensions as examples.
6. **Add Tests & AOT Verification**:
   - Add unit tests in `tests/GlobalPay.UnitTests/` using `RecordedHttpMessageHandler` and official signature test vectors.
   - Exercise fixed and dynamic registrations in `tests/GlobalPay.AotSmokeTest/Program.cs`. Verify same-key tenant and environment isolation, credential rotation, missing registrations and revoked access.

---

## 5. Build, Test & Verification Commands

Before completing any task, making a commit, or opening a PR, run the following commands from the workspace root and ensure **0 warnings and 0 errors**:

```powershell
# 1. Build all target frameworks (net462, netstandard2.0, net8.0)
dotnet build GlobalPay.sln -c Release

# 2. Run all unit tests
dotnet test tests/GlobalPay.UnitTests/GlobalPay.UnitTests.csproj -c Release

# 3. Publish and run the framework-dependent smoke application
dotnet publish tests/GlobalPay.AotSmokeTest/GlobalPay.AotSmokeTest.csproj -c Release -r win-x64 --self-contained false
& ./tests/GlobalPay.AotSmokeTest/bin/Release/net8.0/win-x64/publish/GlobalPay.AotSmokeTest.exe
```

The framework-dependent publish exercises the managed build and analyzers. Actual trimming and Native AOT require separate self-contained publishes with `SmokePublishMode=Trimmed` and `SmokePublishMode=NativeAot`, followed by running each executable. Follow the [full Windows verification sequence](README.md#verify-on-windows-x64) and [CI workflow](.github/workflows/verify.yml) for release checks. Verify README snippets with `eng/Verify-Readme.ps1`. Verify packaged assets and API compatibility with `eng/Verify-Packages.ps1`, then pass that same local feed to `eng/Verify-PackageRuntimes.ps1`. The package check uses [Get-PublicApi.ps1](eng/Get-PublicApi.ps1) to inventory public declarations on each target and check for duplicate bound payment lookup extensions.

---

## 6. Git Commit Discipline & Atomic Checkpoints

**Never accumulate a massive batch of unrelated changes into a single commit.** Both AI coding agents and human contributors must commit incrementally at clear, verifiable boundaries so every commit in `git log` compiles cleanly, passes tests, and is easy to review or revert.

### 6.1 When to Commit (Mandatory Checkpoints)
Commit immediately after completing and verifying **one** logical unit of work:
1. **Core Contract / Primitive Change**: Adding or updating an interface, model, or primitive in `GlobalPay.Core` (with its unit tests).
2. **Single Provider Implementation or Feature**: Implementing a new provider (`GlobalPay.Providers.<Channel>`) or adding a distinct capability (e.g., refund support, webhook verification, or a new endpoint) to an existing provider.
3. **Bug Fix or Security Hardening**: Fixing a specific defect or AOT/trimming warning, paired with a regression test.
4. **Tests & Verification Suites**: Adding standalone test suites, official cryptographic test vectors, or AOT smoke test cases.
5. **Build / Documentation / Tooling**: Updating MSBuild props, package versions, `README.md`, or `AGENTS.md` (keep separate from functional code changes).

### 6.2 Pre-Commit Gate
Every single commit **must** leave the repository in a green state:
- `dotnet build GlobalPay.sln -c Release` succeeds with **0 warnings and 0 errors**.
- `dotnet test tests/GlobalPay.UnitTests/GlobalPay.UnitTests.csproj -c Release` passes 100%.
- No build artifacts (`bin/`, `obj/`) or temporary files are staged.

### 6.3 Conventional Commit Format
Use concise Conventional Commits (`<type>(<scope>): <summary>`):
- **Types**: `feat`, `fix`, `refactor`, `test`, `docs`, `build`, `chore`
- **Scopes**: `core`, `di`, `airwallex`, `momo`, `zalopay`, `routing`, `webhooks`, `aot`, `all`
- **Examples**:
  - `feat(core): add IPaymentMethodQueryProvider capability interface`
  - `feat(airwallex): implement GetAvailableBanksAsync and OAuth2 token caching`
  - `fix(di): use zero-reflection factory delegate in UseRouter for Native AOT`
  - `test(momo): add official HMAC-SHA256 signature verification vectors`
  - `docs(agents): define atomic git commit checkpoints and conventions`
