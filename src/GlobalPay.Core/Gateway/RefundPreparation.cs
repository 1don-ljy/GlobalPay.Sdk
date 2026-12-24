namespace GlobalPay;

/// <summary>Optional local validation for a bound refund. Implementations must preserve a supplied
/// request ID or idempotency key. Do not perform I/O, reserve funds or submit a refund here.</summary>
public interface IRefundPreparationProvider : IRefundablePaymentProvider
{
    /// <summary>Validate the original payment, amount and channel terms, then return the provider request ID.</summary>
    string PrepareRefundRequestId(RefundRequest request);
}

/// <summary>Optional gateway contract for hosts and decorators that support refund preparation.</summary>
public interface IRefundPreparationGateway : IPaymentGateway
{
    Task<RefundRequest> PrepareRefundAsync(PaymentBinding binding, RefundRequest request,
        CancellationToken cancellationToken = default);
}

public static class RefundPreparationExtensions
{
    /// <summary>Prepare under the original registration. Persist the result with a unique reservation
    /// before calling RefundAsync. Preparation alone does not grant permission to submit twice.</summary>
    public static Task<RefundRequest> PrepareRefundAsync(this IPaymentGateway gateway, PaymentBinding binding,
        RefundRequest request, CancellationToken cancellationToken = default)
    {
        if (gateway == null) throw new ArgumentNullException(nameof(gateway));
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (gateway is not IRefundPreparationGateway preparation)
            throw new GlobalPayException("This gateway does not support refund preparation.", binding.ProviderKey, "UNSUPPORTED_OPERATION");
        return preparation.PrepareRefundAsync(binding, request, cancellationToken);
    }
}

public sealed partial class PaymentGateway : IRefundPreparationGateway
{
    public async Task<RefundRequest> PrepareRefundAsync(PaymentBinding binding, RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        var bound = BindRefundRequest(binding, request);
        bound.RefundAmount.EnsurePositive();
        var provider = await RequireAsync<IRefundPreparationProvider>(binding, false, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        string id = provider.PrepareRefundRequestId(bound);
        cancellationToken.ThrowIfCancellationRequested();
        var saved = bound.ProviderRefundRequestId ?? bound.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(id) || (saved != null && saved != id))
            throw new PaymentProtocolException("Invalid or changed refund request ID.", binding.ProviderKey);

        // Only the gateway builds the result. A provider cannot replace the payment, amount or account.
        return bound with { ProviderRefundRequestId = id };
    }

    private static RefundRequest BindRefundRequest(PaymentBinding binding, RefundRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        ValidateIdentity(binding, request.ProviderOptions, request.Payment);
        if (request.Binding != null && request.Binding != binding) throw MerchantErrors.Mismatch(binding.ProviderKey);
        request.ValidateFor(binding.ProviderKey);
        return request with { Binding = binding };
    }
}
