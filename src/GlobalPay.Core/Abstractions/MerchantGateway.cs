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

    // A descriptor can identify the exact operation without retaining its handler or captured services.
    internal object Identity { get; } = new();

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
