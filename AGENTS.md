# AGENTS.md — GlobalPay SDK Engineering & Architecture Guide

This document defines the architectural invariants, multi-targeting rules, Native AOT requirements, and extension patterns for the **GlobalPay Multi-Channel International Payment SDK**. Both AI coding agents and human contributors **must** follow these rules when modifying existing code or adding new payment providers.

---

## 1. Solution Structure & Package Responsibilities

```text
GlobalPay.sln
├── Directory.Build.props                        # Global MSBuild settings (TreatWarningsAsErrors, AOT/Trimming analyzers)
├── Directory.Packages.props                     # Central Package Management (CPM)
├── src/
│   ├── GlobalPay.Core                           # Zero-provider-coupling core abstractions, router, primitives, HTTP & crypto
│   ├── GlobalPay.Extensions.DependencyInjection # Microsoft.Extensions.DependencyInjection & IHttpClientFactory integration
│   ├── GlobalPay.Providers.Airwallex            # Airwallex provider (OAuth2, PaymentIntents, Refunds, Webhooks, dynamic methods/banks)
│   ├── GlobalPay.Providers.Momo                 # Vietnam MoMo v2 provider
│   └── GlobalPay.Providers.ZaloPay              # Vietnam ZaloPay v2 provider
└── tests/
    ├── GlobalPay.UnitTests                      # xUnit test suite (official crypto vectors, routing, bound notifications, HTTP mocks, store lifecycle)
    ├── GlobalPay.PackageConsumer                # NuGet-only application compiled by eng/Verify-Packages.ps1
    └── GlobalPay.AotSmokeTest                   # Trimming & Native AOT verification executable
```

### Dependency Direction Rule
- Both the standalone builder and DI implement `IPaymentRegistrationBuilder`, which extends `IPaymentGatewayBuilder`. Host database integrations belong in the application or `samples/Host`.
- `GlobalPay.Core` **must never** reference any `GlobalPay.Providers.*` or `Microsoft.Extensions.*` (except polyfill packages for `net462`/`netstandard2.0`).
- `GlobalPay.Extensions.DependencyInjection` references **only** `GlobalPay.Core` and `Microsoft.Extensions.*`. It **must never** reference specific provider packages.
- Each `GlobalPay.Providers.<Channel>` package references **only** `GlobalPay.Core` and exposes its registration extension on `IPaymentGatewayBuilder` (which works for both `PaymentGatewayBuilder` and `GlobalPayServiceBuilder`).

---

## 2. Hard Architectural Invariants (Non-Negotiable)

### 2.1 Multi-Targeting (`net462;netstandard2.0;net8.0`)
- Every library under `src/` **must** target `net462;netstandard2.0;net8.0`.
- When using modern C# features (`record`, `init`, `required`) in a new project, include `Internal/Polyfills.cs` (`IsExternalInit`, `RequiredMemberAttribute`, `CompilerFeatureRequiredAttribute`, `SetsRequiredMembersAttribute` guarded by `#if !NET8_0_OR_GREATER`).
- Avoid APIs unavailable in `netstandard2.0` / `net462` without `#if NET8_0_OR_GREATER` guards and a safe fallback.

### 2.2 100% Native AOT & Trimming Compatibility (Zero Reflection)
- `TreatWarningsAsErrors`, `IsAotCompatible`, `EnableTrimAnalyzer`, and `EnableSingleFileAnalyzer` are enabled on `net8.0`. **Any `IL2xxx` or `IL3xxx` warning will fail the build.**
- **JSON Serialization**: Never call reflection-based `JsonSerializer.Serialize<T>(value)` or `JsonSerializer.Deserialize<T>(json)`.
  - Always define an `internal partial class <Provider>JsonContext : JsonSerializerContext` decorated with `[JsonSerializable(typeof(...))]` for every request/response/webhook DTO.
  - Pass `JsonTypeInfo<T>` from `<Provider>JsonContext.Default.<Type>` into `IPaymentHttpTransport.SendJsonAsync(...)` or `JsonSerializer`.
- **DI Registration**: Never use reflection-heavy registration methods if an explicit factory lambda (`sp => ...` or `_ => new T()`) can be used.

### 2.3 Financial Precision (`Money` & `Currency`)
- Never pass raw `double` or `float` for monetary amounts.
- Always use `Money` (`src/GlobalPay.Core/Primitives/Money.cs`), which enforces ISO 4217 decimal scale rules (e.g., `VND` and `JPY` enforce `0` decimal places; `USD` enforces `2`).
- Use `money.ToMinorUnits()` when a provider expects integer minor units or zero-decimal integer amounts (such as MoMo/ZaloPay `long` VND amounts).

### 2.4 Cryptographic Security & Webhook Verification
- All HMAC-SHA256 computations must use `CryptoHelper` (`src/GlobalPay.Core/Security/CryptoHelper.cs`).
- Signature comparisons **must** use constant-time comparison (`CryptoHelper.FixedTimeEqualsHex` or `CryptoHelper.FixedTimeEqualsAscii`) to prevent timing side-channel attacks. Never use `string.Equals` or `==` to compare signatures/MACs.
- Always verify signatures against `WebhookRawContext.RawBodyBytes` / `RawBody` **before** trusting parsed webhook fields.
- Throw `WebhookSignatureException` on missing or invalid signatures.

### 2.5 Shared HTTP Connection Pool
- Providers **must never** instantiate `new HttpClient()` internally per request.
- Providers must accept `IPaymentHttpTransport` via constructor injection and execute all HTTP calls through it (`SendJsonAsync`, `SendFormUrlEncodedAsync`, etc.).

---

## 3. Gateway and Provider Capabilities

Use `IPaymentGateway` as the business entry point. Derive `PaymentScope` from server authorization. Persist the selected `PaymentBinding`, identifiers and effective product before dispatch. Reuse the original binding for queries, refunds and endpoint verification. Configuration credentials are confined to store snapshots and provider factories.

To keep `GlobalPay.Core` clean while supporting rich channel-specific features, capabilities are layered:

1. **Core Contract** (`IPaymentProvider`):
   - `ProviderKey`, `Descriptor`, `CreatePaymentAsync`, `QueryPaymentAsync`.
2. **Optional Standard Capabilities** (`src/GlobalPay.Core/Abstractions/IPaymentProvider.cs`):
   - `IRefundablePaymentProvider`: `RefundAsync`
   - `IWebhookPaymentProvider`: `CanHandleWebhook` (fast, non-throwing header/payload sniffer) + `VerifyAndParseWebhookAsync`
   - `IPaymentMethodQueryProvider`: `GetAvailablePaymentMethodsAsync`
3. **Per-Request Escape Hatch** (`CreatePaymentRequest.ProviderOptions`):
   - Implement `IProviderPaymentOptions` (e.g., `AirwallexPaymentOptions`, `MomoPaymentOptions`, `ZaloPayPaymentOptions`) for channel-specific request fields without polluting `CreatePaymentRequest`.
4. **Channel-specific operations** (`PaymentOperation<TRequest, TResult>`)
   - Provide typed gateway extensions and register their operation objects explicitly with `IPaymentRegistrationBuilder.AddOperation`. Choose whether each operation requires an active registration. Channel packages can use their own provider interfaces internally. Gateway results must never expose a provider or an arbitrary authenticated HTTP client.
   - Keep payment, refund and unsupported notifications distinct in `VerifyNotificationAsync`. A server-side endpoint determines the binding before signature verification.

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
   - Implement `IPaymentProvider` and applicable capability interfaces (`IRefundablePaymentProvider`, `IWebhookPaymentProvider`, `IPaymentMethodQueryProvider`, plus any `I<Channel>PaymentProvider`).
   - Populate `PaymentProviderDescriptor` accurately (`SupportedCountries`, `SupportedCurrencies`, `SupportedMethods`, `SupportedWalletBrands`, `Priority`) so `DefaultPaymentRouter` can route to it automatically.
   - Implement `IPaymentMerchantIdentity` and provide secret-free descriptors with the registration key, channel key and environment. Check the original identity and any pinned callback endpoint before I/O.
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

# 3. Verify Trimming & Native AOT analyzer compliance
dotnet publish tests/GlobalPay.AotSmokeTest/GlobalPay.AotSmokeTest.csproj -c Release -r win-x64 --self-contained false
```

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
