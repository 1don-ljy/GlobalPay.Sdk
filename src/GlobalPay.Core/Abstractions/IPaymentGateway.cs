namespace GlobalPay;

/// <summary>Pure routing over authorized, credential-free descriptors.</summary>
public interface IPaymentRouter
{
    PaymentProviderKey ResolveProviderKey(PaymentRouteCriteria criteria,
        IReadOnlyCollection<PaymentProviderDescriptor> registeredProviders);
}

/// <summary>One asynchronous entry point for all registrations, regardless of configuration source.</summary>
public interface IPaymentGateway
{
    Task ValidateConfigurationAsync(CancellationToken cancellationToken = default);

    Task<PaymentRegistration> GetRegistrationAsync(PaymentScope scope, PaymentProviderKey key,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PaymentRegistration>> ListRegistrationsAsync(PaymentScope scope,
        CancellationToken cancellationToken = default);
    Task<PaymentSelection> ResolveBindingAsync(PaymentScope scope, PaymentRouteCriteria criteria,
        CreatePaymentRequest request, CancellationToken cancellationToken = default);

    Task<PaymentResult> CreatePaymentAsync(PaymentBinding binding, CreatePaymentRequest request,
        CancellationToken cancellationToken = default);
    Task<PaymentResult> QueryPaymentAsync(PaymentBinding binding, QueryPaymentRequest request,
        CancellationToken cancellationToken = default);
    Task<RefundResult> RefundAsync(PaymentBinding binding, RefundRequest request,
        CancellationToken cancellationToken = default);
    Task<RefundQueryResult> QueryRefundAsync(PaymentBinding binding, QueryRefundRequest request,
        CancellationToken cancellationToken = default);
    Task<WebhookNotification> VerifyNotificationAsync(PaymentBinding binding, WebhookRawContext context,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(PaymentBinding binding,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AvailablePaymentMethod>> GetAllAvailablePaymentMethodsAsync(PaymentScope scope,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default);
    Task<PaymentMethodReport> GetPaymentMethodsReportAsync(PaymentScope scope,
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default);
    Task<TResult> ExecuteAsync<TRequest, TResult>(PaymentBinding binding,
        PaymentOperation<TRequest, TResult> operation, TRequest request, CancellationToken cancellationToken = default);
}
