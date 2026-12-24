# GlobalPay SDK 2.1 Preview

Use one version across GlobalPay.Core, any installed channel packages and the optional GlobalPay.Extensions.DependencyInjection package. Inject `IPaymentGateway`. The host owns authorization, durable reservations, event deduplication and reconciliation.

## Upgrading from 2.0

Keep using `IPaymentGateway`. For a known merchant, call `ResolveBindingAsync(scope, key, request, ct)`, commit the returned binding, revision, identifiers, effective product and terms, then call `CreatePaymentAsync(choice, ct)`. Use each channel's `Describe` in the store projection. ZaloPay prepares the order ID during selection. Call `gateway.PrepareRefundAsync(binding, request, ct)` for any of the three channels. Persist the prepared request identifiers and reserve funds atomically before `RefundAsync`. The existing `PrepareZaloPayRefundAsync` is retained. Reconcile ambiguous outcomes under the original binding and IDs.

Use `gateway.GetCapabilitiesAsync(binding, ct)` to decide which actions to display for a server-authorized registration. Check flags with `Supports(PaymentCapability.QueryRefund)`. Discovery reads only metadata. An operation still requires authorization and execution-time checks. Draining retains reconciliation and revocation blocks discovery. Rebuild channel descriptors from the current role settings on each node. Custom gateways can implement `IPaymentCapabilityGateway` without changing the original gateway contract.

MoMo request errors carry the numeric provider code. Unknown transaction outcomes remain pending. Airwallex rejects order-level `NotifyUrl`. Administration-only and verification-only hosts can use their own credentials without a payment API key. Keep private response fields out of logs.

Airwallex reports `CapturedAmount` separately from `Amount`. Only a matching full capture maps a successful intent to `Succeeded`. Reconcile missing or different captures before fulfillment. Apply the reserved checkout method in the client. All enabled Airwallex verifiers need an expected account and a positive timestamp tolerance in addition to the subscription secret.

Import `GlobalPay` and call `gateway.FindPaymentAsync(binding, query, ct)` with the original binding, saved identifiers and expected amount in `QueryPaymentRequest`. Keep `QueryPaymentAsync` for existing known-order flows. Use the original MoMo `orderId` and ZaloPay `app_trans_id` in `ProviderOrderId`, even after midnight. The optional contracts for custom implementations are `IPaymentLookupGateway` and `IPaymentLookupProvider`.

Only a complete empty Airwallex page or an unambiguous ZaloPay `2/-101` returns `null`. MoMo `42` can mean an invalid ID and stays an error. Preserve reservations on missing results, pending status, ambiguity, cancellation and timeout. Never automatically create a replacement payment.

For a scoped payment login set `AirwallexOptions.LoginAsAccountId` and persist it with the original binding, separately from the connected account. Sandbox payment and administration requests use `https://api.sandbox.airwallex.com` by default. A known intent ID is queried directly. For a missing ID the gateway checks a merchant order search for a unique match. If you used the Airwallex-only lookup in an earlier preview, switch to `gateway.FindPaymentAsync(binding, query, ct)` and recompile. Check provider-reported `PaymentResult.Metadata` and verified `WebhookEvent.Metadata` in the host before fulfillment. Both are excluded from default System.Text.Json output.

For live MoMo manual confirmation, query the original bound order with its expected amount. Pass the unchanged authorized result to `ConfirmMomoPaymentAsync`. A numeric creation request ID or IPN cannot authorize the decision. Configure a shared durable `MomoOptions.ConfirmationStore`. Reserve one decision and a distinct request ID before dispatch. On conflict, timeout or restart, read the saved decision and reconcile the original order. The sandbox fallback is local to one provider instance.

Save the original description, metadata, statement descriptor and custom order details with the opaque fingerprint. The v4 and v5 formats check these fields. A scoped payment login uses v5. Reconcile old reservations before resubmitting. The default transport applies a 30-second timeout through body reads and caps success and error responses at 1 MiB. Configure `PaymentHttpOptions.MaxResponseBytes` as needed. A `RESPONSE_TOO_LARGE` error retains no response body.

All three channels support `QueryRefundAsync`. Supply the original payment and reserved refund amount. Airwallex also needs the provider refund ID. Keep unresolved amounts reserved. For MoMo, use the nullable refund transaction ID in `RefundResult.Identifiers`. Omit a legacy placeholder of `"0"`. For ZaloPay, keep the original dated `m_refund_id` across midnight.

Check the Airwallex event account and connected account separately. If these accounts differ, payment and refund events must identify the bound connected account. MoMo refund submission and matched lookup items, as well as ZaloPay refund queries, reject nonpositive or mismatched amounts. MoMo success also requires a positive refund transaction ID and an amount. On `PaymentProtocolException`, check `InnerException` for optional `IRefundConflictEvidence`. Preserve the original refund ID and reservation even when the observed status says success.

The SDK returns `Pending`, `Succeeded` or `Failed` for refunds. If a lookup times out, keep the previously saved state. The host compares each result with its saved records. On conflicting refund IDs, amounts or final outcomes, persist a review flag and block new refunds for that payment attempt until reconciled. The host owns this flag across restarts.

Use trusted HTTPS API endpoints. SDK clients disable automatic redirects and cookies. Apply the same settings to custom clients.

## Migrating from 1.x

Recompile the host. The gateway now requires a trusted tenant and environment when selecting a merchant. Save the returned payment binding, selected product and original request IDs before sending a payment. Use that same binding for queries, refunds and notification verification.

For new orders, select and reserve the effective request as described above. Map each callback endpoint to a trusted binding. Use `VerifyNotificationAsync` to distinguish payment, refund and unsupported events. During draining, recover the original binding from storage. Registration lookups return only active merchants.

Fixed registrations work without a database. For external registrations, enable each channel's parameterless registration extension and supply an `IPaymentConfigurationStore`. Never include raw credentials in a binding, log, event or order record. Implement `IPaymentRegistrationDirectory` for listing, routing without a key and aggregate method queries. External metadata is checked on every point operation by default. A positive `MetadataLifetime` permits staleness. Increment the revision on changes and invalidate every gateway after commit.

For explicit Airwallex subscription operations, use `AddAirwallexWebhookManagement()` in an authorized host and set `AirwallexOptions.WebhookManagement` to dedicated scoped credentials for that active registration. Checkout and notification verification work independently. Your application owns the HTTP endpoint, authorization, request IDs and signing secret storage.

This package targets .NET Framework 4.6.2, .NET Standard 2.0 and .NET 8. Windows x64 compatibility tests run .NET 6.0.36 against the .NET Standard 2.0 assemblies and .NET 10 against the .NET 8 assemblies. .NET 6 has reached [end of support](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core).
