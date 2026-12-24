namespace GlobalPay;

/// <summary>Local SDK support. No flag authorizes a request or attests to remote entitlements.</summary>
[Flags]
public enum PaymentCapability
{
    None = 0,
    CreatePayment = 1 << 0,
    QueryPayment = 1 << 1,
    FindPayment = 1 << 2,
    PrepareRefund = 1 << 3,
    Refund = 1 << 4,
    QueryRefund = 1 << 5,
    QueryPaymentMethods = 1 << 6,
    VerifyPaymentNotification = 1 << 7,
    VerifyRefundNotification = 1 << 8,
    ConfirmPayment = 1 << 9,
    QueryBanks = 1 << 10,
    ManageWebhooks = 1 << 11,
    GenerateOrderId = 1 << 12,
    GenerateRefundRequestId = 1 << 13,
    ValidateRefund = 1 << 14
}

/// <summary>Advisory snapshot for one binding and revision on this gateway. Recheck on execution.</summary>
public sealed record PaymentCapabilities(PaymentBinding Binding, long Revision, MerchantState State,
    PaymentCapability Available)
{
    /// <summary>True when every requested flag is available. An empty request always returns false.</summary>
    public bool Supports(PaymentCapability required) =>
        required != PaymentCapability.None && (Available & required) == required;

    public override string ToString() => $"PaymentCapabilities(Revision={Revision}, State={State}, Available={Available})";
}

public sealed partial record PaymentProviderDescriptor
{
    private const PaymentCapability Standard = PaymentCapability.CreatePayment | PaymentCapability.QueryPayment |
        PaymentCapability.FindPayment | PaymentCapability.PrepareRefund | PaymentCapability.Refund |
        PaymentCapability.QueryRefund | PaymentCapability.QueryPaymentMethods |
        PaymentCapability.VerifyPaymentNotification | PaymentCapability.VerifyRefundNotification;

    private const PaymentCapability Extensions = PaymentCapability.ConfirmPayment | PaymentCapability.QueryBanks |
        PaymentCapability.ManageWebhooks | PaymentCapability.GenerateOrderId |
        PaymentCapability.GenerateRefundRequestId | PaymentCapability.ValidateRefund;

    /// <summary>Configured local support before gateway and lifecycle checks. Defaults to no declarations.
    /// Use WithOperation for capabilities that require registered channel operations.</summary>
    public PaymentCapability Capabilities { get; init; }

    private sealed record Requirement(PaymentCapability Capability, object Identity, Requirement? Next);
    private Requirement? Requirements { get; init; }

    /// <summary>Declare one channel capability. All supplied operation instances must be registered on
    /// the gateway. Descriptors retain only opaque identities. Rebuild them locally from committed settings.</summary>
    public PaymentProviderDescriptor WithOperation(PaymentCapability capability, params PaymentOperation[] operations)
    {
        int flag = (int)capability;
        if ((capability & Extensions) == 0 || (flag & (flag - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(capability));
        if (operations == null || operations.Length == 0)
            throw new ArgumentException("Provide at least one operation.", nameof(operations));
        var requirements = Requirements;
        foreach (var operation in operations)
        {
            if (operation == null || operation.ChannelKey != ChannelKey)
                throw new ArgumentException("Operations must belong to this channel.", nameof(operations));
            requirements = new Requirement(capability, operation.Identity, requirements);
        }
        return this with { Capabilities = Capabilities | capability, Requirements = requirements };
    }

    internal PaymentCapability AvailableOn(HashSet<PaymentOperation> registered, MerchantState state, bool external)
    {
        bool active = state == MerchantState.Active;
        var available = Capabilities & Standard;
        var missing = PaymentCapability.None;
        for (var rule = Requirements; rule != null; rule = rule.Next)
        {
            available |= Capabilities & rule.Capability;
            if (!IsRegistered(rule.Identity)) missing |= rule.Capability;
        }
        available &= ~missing;
        if (!SupportsPayments)
            available &= PaymentCapability.VerifyPaymentNotification | PaymentCapability.VerifyRefundNotification |
                         PaymentCapability.ManageWebhooks;
        if (!active)
            available &= ~(PaymentCapability.CreatePayment | PaymentCapability.QueryPaymentMethods);
        if (external && Preparation is { HasExternalCallback: false })
            available &= ~PaymentCapability.CreatePayment;
        return available;

        bool IsRegistered(object identity)
        {
            foreach (var op in registered)
                if (op.Identity == identity && op.ChannelKey == ChannelKey && (active || !op.ActiveOnly)) return true;
            return false;
        }
    }
}

/// <summary>Optional metadata-only capability discovery for gateways and decorators.</summary>
public interface IPaymentCapabilityGateway : IPaymentGateway
{
    Task<PaymentCapabilities> GetCapabilitiesAsync(PaymentBinding binding, CancellationToken cancellationToken = default);
}

public static class PaymentCapabilityExtensions
{
    /// <summary>Read one trusted, saved binding. Does not load credentials, enumerate accounts or contact the channel.</summary>
    public static Task<PaymentCapabilities> GetCapabilitiesAsync(this IPaymentGateway gateway, PaymentBinding binding,
        CancellationToken cancellationToken = default)
    {
        if (gateway == null) throw new ArgumentNullException(nameof(gateway));
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (gateway is not IPaymentCapabilityGateway source)
            throw new GlobalPayException("This gateway does not support capability discovery.", binding.ProviderKey, "UNSUPPORTED_OPERATION");
        return source.GetCapabilitiesAsync(binding, cancellationToken);
    }
}

public sealed partial class PaymentGateway : IPaymentCapabilityGateway
{
    public async Task<PaymentCapabilities> GetCapabilitiesAsync(PaymentBinding binding,
        CancellationToken cancellationToken = default)
    {
        var registration = await _resolver.ReadBoundAsync(binding, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var available = registration.Descriptor.AvailableOn(_operations, registration.State, _resolver.IsExternal(binding.Address));
        return new PaymentCapabilities(registration.Binding, registration.Revision, registration.State, available);
    }
}
