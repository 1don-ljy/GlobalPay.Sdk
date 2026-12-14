# GlobalPay SDK 2.1 Preview

Use the same package version of GlobalPay.Core, GlobalPay.Extensions.DependencyInjection and the channel packages you install.

## Upgrading from 2.0

Keep using `IPaymentGateway`. For a known merchant, call `ResolveBindingAsync(scope, key, request, ct)`, commit the returned binding, revision, identifiers, effective product and terms, then call `CreatePaymentAsync(choice, ct)`. Use each channel's `Describe` in the store projection. ZaloPay prepares the order ID during selection. Call `PrepareZaloPayRefundAsync` before reserving a refund. Reconcile ambiguous outcomes under the original binding and IDs.

MoMo request errors carry the numeric provider code. Unknown transaction outcomes remain pending. Airwallex rejects order-level `NotifyUrl`. Administration-only and verification-only hosts can use their own credentials without a payment API key. Keep private response fields out of logs.

## Migrating from 1.x

Recompile the host. The gateway now requires a trusted tenant and environment when selecting a merchant. Save the returned payment binding, selected product and original request IDs before sending a payment. Use that same binding for queries, refunds and notification verification.

Use `GetRegistrationAsync` for an explicit merchant and `ResolveBindingAsync` for routing. Map each callback endpoint to a trusted binding. Use `VerifyNotificationAsync` to distinguish payment, refund and unsupported events. Applications remain responsible for authorization, durable deduplication and reconciliation.

Fixed registrations work without a database. For external registrations, enable each channel's parameterless registration extension and supply an `IPaymentConfigurationStore`. Never include raw credentials in a binding, log, event or order record.

For explicit Airwallex subscription operations, use `AddAirwallexWebhookManagement()` in an authorized host and set `AirwallexOptions.WebhookManagement` to dedicated scoped credentials for that active registration. Checkout and notification verification work independently. Your application owns the HTTP endpoint, authorization, request IDs and signing secret storage.

This package targets .NET Framework 4.6.2, .NET Standard 2.0 and .NET 8.
