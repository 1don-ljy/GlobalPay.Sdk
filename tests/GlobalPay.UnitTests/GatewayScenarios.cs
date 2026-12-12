namespace GlobalPay.UnitTests;

internal static class GatewayScenarios
{
    internal static PaymentScope Sandbox { get; } = new(PaymentScope.DefaultTenant, true);

    internal static async Task<PaymentBinding> BindingAsync(this IPaymentGateway gateway, PaymentProviderKey key) =>
        (await gateway.GetRegistrationAsync(Sandbox, key)).Binding;

    internal static async Task<PaymentProviderKey> SelectKeyAsync(this IPaymentGateway gateway, PaymentRouteCriteria criteria)
    {
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = "order", PaymentAttemptId = "attempt",
            Amount = criteria.Amount ?? (criteria.Currency == Currency.USD ? Money.Usd(10) : Money.Vnd(50000))
        };
        return (await gateway.ResolveBindingAsync(Sandbox, criteria, request)).Binding.ProviderKey;
    }

    internal static async Task<PaymentResult> SubmitRoutedAsync(this IPaymentGateway gateway, PaymentRouteCriteria criteria,
        CreatePaymentRequest request)
    {
        var selection = await gateway.ResolveBindingAsync(Sandbox, criteria, request);
        return await gateway.CreatePaymentAsync(selection.Binding, selection.Request);
    }

    internal static async Task<WebhookEvent> VerifyPaymentAsync(this IPaymentGateway gateway, PaymentProviderKey key,
        WebhookRawContext context)
    {
        var verified = await gateway.VerifyNotificationAsync(await gateway.BindingAsync(key), context);
        return verified is PaymentNotification p ? p.Payment : throw new NonPaymentWebhookException(verified);
    }
}
