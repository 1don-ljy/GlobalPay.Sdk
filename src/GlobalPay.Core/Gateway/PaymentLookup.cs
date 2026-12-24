namespace GlobalPay;

/// <summary>Optional recovery capability. Use only the original order or explicitly supported
/// alternative identifiers. Null requires affirmative evidence that the lookup has no match.</summary>
public interface IPaymentLookupProvider : IPaymentProvider
{
    Task<PaymentResult?> FindPaymentAsync(QueryPaymentRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Optional gateway contract for hosts and decorators supporting bound payment recovery.</summary>
public interface IPaymentLookupGateway : IPaymentGateway
{
    Task<PaymentResult?> FindPaymentAsync(PaymentBinding binding, QueryPaymentRequest request,
        CancellationToken cancellationToken = default);
}

public static class PaymentLookupExtensions
{
    /// <summary>
    /// Look up a reserved payment under its original binding, without creating or rerouting it.
    /// Null means no match for this read. Keep the reservation. Ambiguity and errors are exceptions.
    /// </summary>
    public static Task<PaymentResult?> FindPaymentAsync(this IPaymentGateway gateway, PaymentBinding binding,
        QueryPaymentRequest request, CancellationToken cancellationToken = default)
    {
        if (gateway == null) throw new ArgumentNullException(nameof(gateway));
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (gateway is not IPaymentLookupGateway lookup)
            throw new GlobalPayException("This gateway does not support payment lookup.", binding.ProviderKey, "UNSUPPORTED_OPERATION");
        return lookup.FindPaymentAsync(binding, request, cancellationToken);
    }
}

public sealed partial class PaymentGateway : IPaymentLookupGateway
{
    public async Task<PaymentResult?> FindPaymentAsync(PaymentBinding binding, QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        ValidateIdentity(binding, request.ProviderOptions, request.Payment);
        var order = request.ResolveOrderId(binding.ProviderKey);
        if (string.IsNullOrWhiteSpace(request.MerchantOrderId) || Blank(order) || Blank(request.ProviderTransactionId) ||
            Blank(request.Payment?.PaymentAttemptId) || Blank(request.Payment?.ProviderRequestId) ||
            Blank(request.Payment?.ProviderTransactionId))
            throw new ArgumentException("A merchant order and nonblank saved identifiers are required.", nameof(request));
        request.ExpectedAmount?.EnsurePositive();

        var provider = await RequireAsync<IPaymentLookupProvider>(binding, false, cancellationToken).ConfigureAwait(false);
        var result = await provider.FindPaymentAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (result == null) return null;

        // The legacy top-level merchant order can be a channel reference. Check the typed identifiers.
        var ids = result.Identifiers;
        if (ids == null || string.IsNullOrWhiteSpace(ids.ProviderOrderId) || ids.MerchantOrderId != request.MerchantOrderId ||
            (order != null && ids.ProviderOrderId != order) ||
            (request.Payment?.PaymentAttemptId is { } attempt && ids.PaymentAttemptId != attempt) ||
            (request.Payment?.ProviderRequestId is { } original && ids.ProviderRequestId != null && ids.ProviderRequestId != original) ||
            (request.Payment?.ProviderTransactionId is { } settlement && ids.ProviderTransactionId != null &&
                ids.ProviderTransactionId != settlement) ||
            (request.ExpectedAmount is { } expected && (result.Amount.Amount != 0 ||
                result.Status is PaymentStatus.Authorized or PaymentStatus.Succeeded) && result.Amount != expected))
            throw new PaymentProtocolException("Lookup result does not match the reserved payment.", binding.ProviderKey);
        return Bind(binding, result);

        static bool Blank(string? value) => value != null && string.IsNullOrWhiteSpace(value);
    }
}
