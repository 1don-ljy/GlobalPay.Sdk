using GlobalPay.Http;

namespace GlobalPay;

/// <summary>Optional registration capabilities for hosts that support versioned merchant configurations.</summary>
public interface IPaymentRegistrationBuilder : IPaymentGatewayBuilder
{
    void AddFixedProvider(PaymentBinding binding, Func<IPaymentHttpTransport, IPaymentProvider> factory,
        MerchantState state = MerchantState.Active, long revision = 1);
    void AddProviderFactory(IPaymentProviderFactory factory);
    void AddOperation(PaymentOperation operation);
}

/// <summary>A channel-owned operation must be explicitly registered by the host before it can run.</summary>
public abstract class PaymentOperation
{
    public PaymentProviderKey ChannelKey { get; }
    public bool ActiveOnly { get; }

    private protected PaymentOperation(PaymentProviderKey channelKey, bool activeOnly)
    {
        if (channelKey.IsEmpty) throw new ArgumentException("A channel is required.", nameof(channelKey));
        ChannelKey = channelKey;
        ActiveOnly = activeOnly;
    }
}

public sealed class PaymentOperation<TRequest, TResult> : PaymentOperation
{
    internal Func<IPaymentProvider, TRequest, CancellationToken, Task<TResult>> Handler { get; }

    public PaymentOperation(PaymentProviderKey channelKey, bool activeOnly,
        Func<IPaymentProvider, TRequest, CancellationToken, Task<TResult>> handler) : base(channelKey, activeOnly)
        => Handler = handler ?? throw new ArgumentNullException(nameof(handler));
}

public partial interface IPaymentGateway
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
