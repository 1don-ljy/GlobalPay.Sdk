using GlobalPay.Http;

namespace GlobalPay.Providers.ZaloPay;

public sealed class ZaloPayConfiguration : PaymentConfiguration
{
    private readonly ZaloPayOptions _options;

    public ZaloPayConfiguration(PaymentBinding binding, long revision, ZaloPayOptions options)
        : base(binding, revision)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Snapshot();
        _options.Validate();
        if (binding.ChannelKey != PaymentProviders.ZaloPay || binding.ProviderKey != _options.ProviderKey ||
            binding.Address.UseSandbox != _options.UseSandbox || binding.MerchantId != _options.AppId.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            binding.AccountId != null || _options.CustomBaseUrl != null)
            throw new ArgumentException("ZaloPay identity or environment does not match the binding.");
        if (!string.IsNullOrEmpty(_options.DefaultCallbackUrl) &&
            (!Uri.TryCreate(_options.DefaultCallbackUrl, UriKind.Absolute, out var uri) ||
             uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)))
            throw new ArgumentException("A trusted HTTPS callback endpoint is required.");
        _options.BindNotificationUrl = true;
        _options.UtcNow = () => DateTimeOffset.UtcNow;
    }

    internal sealed class Factory : IPaymentProviderFactory
    {
        internal static readonly Factory Instance = new();
        public PaymentProviderKey ChannelKey => PaymentProviders.ZaloPay;
        public IPaymentProvider Create(PaymentConfiguration configuration, IPaymentHttpTransport transport) =>
            new ZaloPayPaymentProvider(transport, ((ZaloPayConfiguration)configuration)._options);
    }
}

public static partial class ZaloPayGatewayBuilderExtensions
{
    public static TBuilder AddZaloPay<TBuilder>(this TBuilder builder) where TBuilder : IPaymentRegistrationBuilder
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        RegisterOperations(builder);
        builder.AddProviderFactory(ZaloPayConfiguration.Factory.Instance);
        return builder;
    }

    public static TBuilder AddZaloPay<TBuilder>(this TBuilder builder, PaymentBinding binding, ZaloPayOptions options,
        MerchantState state = MerchantState.Active, long revision = 1) where TBuilder : IPaymentRegistrationBuilder
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        RegisterOperations(builder);
        var snapshot = (options ?? throw new ArgumentNullException(nameof(options))).Snapshot();
        builder.AddFixedProvider(binding, transport => new ZaloPayPaymentProvider(transport, snapshot), state, revision);
        return builder;
    }

    private static readonly PaymentOperation<string, string> OrderId =
        new(PaymentProviders.ZaloPay, true, (provider, id, _) =>
            Task.FromResult(((ZaloPayPaymentProvider)provider).GenerateOrderId(id)));
    private static readonly PaymentOperation<string, string> RefundId =
        new(PaymentProviders.ZaloPay, false, (provider, id, _) =>
            Task.FromResult(((ZaloPayPaymentProvider)provider).GenerateRefundRequestId(id)));
    private static readonly PaymentOperation<RefundRequest, bool> ValidateRefund =
        new(PaymentProviders.ZaloPay, false, (provider, request, _) =>
        {
            ((ZaloPayPaymentProvider)provider).ValidateRefundRequest(request);
            return Task.FromResult(true);
        });
    private static readonly PaymentOperation<RefundRequest, RefundRequest> PrepareRefund =
        new(PaymentProviders.ZaloPay, false, (provider, request, _) =>
        {
            // Keep ExecuteAsync for existing gateways that forward channel operations only.
            var id = ((IRefundPreparationProvider)provider).PrepareRefundRequestId(request);
            return Task.FromResult(request with { ProviderRefundRequestId = id });
        });

    // Unified preparation needs no registered operation. The legacy alias still uses ExecuteAsync.
    internal static PaymentProviderDescriptor DescribeOperations(PaymentProviderDescriptor descriptor) => descriptor
        .WithOperation(PaymentCapability.GenerateOrderId, OrderId)
        .WithOperation(PaymentCapability.GenerateRefundRequestId, RefundId)
        .WithOperation(PaymentCapability.ValidateRefund, ValidateRefund);

    private static void RegisterOperations(IPaymentRegistrationBuilder builder)
    {
        builder.AddOperation(OrderId);
        builder.AddOperation(RefundId);
        builder.AddOperation(ValidateRefund);
        builder.AddOperation(PrepareRefund);
    }

    public static Task<string> GenerateZaloPayOrderIdAsync(this IPaymentGateway gateway, PaymentBinding binding,
        string paymentAttemptId, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, OrderId, paymentAttemptId, cancellationToken);

    public static Task<string> GenerateZaloPayRefundRequestIdAsync(this IPaymentGateway gateway, PaymentBinding binding,
        string merchantRefundId, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, RefundId, merchantRefundId, cancellationToken);

    /// <summary>Generate or retain m_refund_id and validate the reservation with a single merchant read.</summary>
    public static Task<RefundRequest> PrepareZaloPayRefundAsync(this IPaymentGateway gateway, PaymentBinding binding,
        RefundRequest request, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, PrepareRefund, BindRefund(binding, request), cancellationToken);

    public static Task ValidateZaloPayRefundAsync(this IPaymentGateway gateway, PaymentBinding binding,
        RefundRequest request, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, ValidateRefund, BindRefund(binding, request), cancellationToken);

    private static RefundRequest BindRefund(PaymentBinding binding, RefundRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if ((request.Binding != null && request.Binding != binding) ||
            (request.Payment?.Binding is { } original && original != binding))
            throw new ArgumentException("The payment belongs to another registration.", nameof(request));
        return request with { Binding = binding };
    }
}
