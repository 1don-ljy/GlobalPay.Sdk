# GlobalPay SDK 2.0

Use the same major version of GlobalPay.Core, GlobalPay.Extensions.DependencyInjection and the channel packages you install.

## Migrating from 1.x

Recompile the host. The gateway now requires a trusted tenant and environment when selecting a merchant. Save the returned payment binding, selected product and original request IDs before sending a payment. Use that same binding for queries, refunds and notification verification.

Use `GetRegistrationAsync` for an explicit merchant and `ResolveBindingAsync` for routing. Map each callback endpoint to a trusted binding. Use `VerifyNotificationAsync` to distinguish payment, refund and unsupported events. Applications remain responsible for authorization, durable deduplication and reconciliation.

Fixed registrations work without a database. For external registrations, enable each channel's parameterless registration extension and supply an `IPaymentConfigurationStore`. Never include raw credentials in a binding, log, event or order record.

For explicit Airwallex subscription operations, use `AddAirwallexWebhookManagement()` in an authorized host and set `AirwallexOptions.WebhookManagement` to dedicated scoped credentials for that active registration. Checkout and notification verification work independently. Your application owns the HTTP endpoint, authorization, request IDs and signing secret storage.

This package targets .NET Framework 4.6.2, .NET Standard 2.0 and .NET 8.
