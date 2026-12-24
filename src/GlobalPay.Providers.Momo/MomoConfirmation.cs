using System.Globalization;
using System.Net.Http;
using GlobalPay.Providers.Momo.Models;
using GlobalPay.Security;

namespace GlobalPay.Providers.Momo;

public enum MomoConfirmationAction { Capture = 1, Cancel = 2 }

/// <summary>Use an authorized query result under the original binding. Persist a distinct operation ID before dispatch.</summary>
public sealed record MomoConfirmationRequest
{
    public required PaymentResult Authorization { get; init; }
    public required MomoConfirmationAction Action { get; init; }
    public required string RequestId { get; init; }
    public string? Description { get; init; }
}

// Only the provider's validated order query issues this snapshot. Rebinding or editing a result invalidates it.
internal sealed class MomoAuthorization : IPaymentAuthorization
{
    public string ProviderAuthorizationId { get; }
    internal PaymentIdentifiers Payment { get; }
    internal Money Amount { get; }
    private int _claimed;

    // A copied PaymentResult still references the same evidence, even across gateway instances.
    internal bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;

    internal MomoAuthorization(PaymentIdentifiers payment, Money amount, string transaction)
    {
        Payment = payment;
        Amount = amount;
        ProviderAuthorizationId = transaction;
    }
}

public static partial class MomoGatewayBuilderExtensions
{
    // Finishing an existing hold is permitted while draining. Revoked registrations are always blocked.
    internal static readonly PaymentOperation<MomoConfirmationRequest, PaymentResult> ConfirmPayment =
        new(PaymentProviders.Momo, false, (provider, request, ct) =>
            provider is MomoPaymentProvider momo ? momo.ConfirmAsync(request, ct)
                : throw new GlobalPayException("MoMo confirmation unavailable.", provider.ProviderKey, "UNSUPPORTED_OPERATION"));

    public static Task<PaymentResult> ConfirmMomoPaymentAsync(this IPaymentGateway gateway, PaymentBinding binding,
        MomoConfirmationRequest request, CancellationToken cancellationToken = default)
    {
        if (gateway == null) throw new ArgumentNullException(nameof(gateway));
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (request == null) throw new ArgumentNullException(nameof(request));
        var authorization = request.Authorization;
        if (authorization?.Authorization is not MomoAuthorization hold || authorization.Identifiers is not { } ids ||
            authorization.Status != PaymentStatus.Authorized || authorization.RawStatusCode != "9000" ||
            authorization.ProviderKey != binding.ProviderKey || ids.Binding != binding || ids != hold.Payment ||
            authorization.Amount != hold.Amount || authorization.MerchantOrderId != ids.ProviderOrderId ||
            authorization.ProviderTransactionId != hold.ProviderAuthorizationId)
            throw new ArgumentException("A bound MoMo authorization from the original order query is required.");
        if (string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId == ids.ProviderRequestId ||
            request.Action is not (MomoConfirmationAction.Capture or MomoConfirmationAction.Cancel))
            throw new ArgumentException("Specify capture or cancel and a distinct confirmation request ID.");
        authorization.Amount.EnsurePositive();
        if (authorization.Amount.Currency != Currency.VND) throw new ArgumentException("MoMo requires VND.");
        return gateway.ExecuteAsync(binding, ConfirmPayment, request, cancellationToken);
    }
}

public sealed partial class MomoPaymentProvider
{
    // The sandbox fallback is for isolated tests. Never evict an uncertain decision to make room.
    private HashSet<string>? _sandboxClaims;
    private readonly object _claimLock = new();

    private bool TryReserveSandbox(MomoConfirmationDecision decision)
    {
        if (!_options.UseSandbox)
            throw new GlobalPayException("Configure a durable MoMo confirmation store before manual confirmation.",
                ProviderKey, "MOMO_CONFIRMATION_STORE_REQUIRED");

        lock (_claimLock)
        {
            var claims = _sandboxClaims ??= new HashSet<string>(StringComparer.Ordinal);
            string order = "order:" + decision.Payment.ProviderOrderId;
            string authorization = "hold:" + decision.ProviderAuthorizationId;
            string request = "request:" + decision.RequestId;
            if (claims.Contains(order) || claims.Contains(authorization) || claims.Contains(request)) return false;
            if (claims.Count >= 3 * 4096)
                throw new GlobalPayException("Configure a durable store for more sandbox confirmations.",
                    ProviderKey, "MOMO_CONFIRMATION_STORE_REQUIRED");
            claims.Add(order);
            claims.Add(authorization);
            claims.Add(request);
            return true;
        }
    }

    internal async Task<PaymentResult> ConfirmAsync(MomoConfirmationRequest request, CancellationToken cancellationToken)
    {
        var authorization = request.Authorization;
        var hold = (MomoAuthorization)authorization.Authorization!;
        var ids = hold.Payment;
        string order = ids.ProviderOrderId!;
        string action = request.Action == MomoConfirmationAction.Capture ? "capture" : "cancel";
        long amount = hold.Amount.ToMinorUnits();
        string description = request.Description ?? string.Empty;
        var signed = $"accessKey={_options.AccessKey}&amount={amount.ToString(CultureInfo.InvariantCulture)}" +
            $"&description={description}&orderId={order}&partnerCode={_options.PartnerCode}" +
            $"&requestId={request.RequestId}&requestType={action}";
        var payload = new MomoConfirmRequest
        {
            PartnerCode = _options.PartnerCode, RequestId = request.RequestId, OrderId = order,
            RequestType = action, Amount = amount, Lang = _options.Language, Description = description,
            Signature = CryptoHelper.ComputeHmacSha256Hex(_options.SecretKey, signed)
        };
        // Merchant resolution, revocation and evidence validation precede the durable claim.
        // Commit before HTTP. A failed write, lost response or cancellation must never enable another command.
        cancellationToken.ThrowIfCancellationRequested();
        var decision = new MomoConfirmationDecision(ids, hold.ProviderAuthorizationId, hold.Amount, request.Action, request.RequestId);
        var store = _options.ConfirmationStore;
        if (!hold.TryClaim() || !(store == null
            ? TryReserveSandbox(decision)
            : await store.TryReserveAsync(decision, cancellationToken).ConfigureAwait(false)))
            throw new GlobalPayException("A MoMo confirmation is already reserved. Reconcile the original payment.",
                ProviderKey, "MOMO_CONFIRMATION_RESERVED");
        cancellationToken.ThrowIfCancellationRequested();
        var response = await _transport.SendJsonAsync(ProviderKey, HttpMethod.Post,
            new Uri($"{_options.GetEffectiveBaseUrl()}/v2/gateway/api/confirm"), payload,
            MomoJsonContext.Default.MomoConfirmRequest, MomoJsonContext.Default.MomoConfirmResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        ValidateEcho(response.PartnerCode, response.OrderId, order, response.RequestId, request.RequestId);
        CheckRequestResult(response.ResultCode);
        var transaction = response.TransId?.ToString(CultureInfo.InvariantCulture);
        if ((response.ResultCode == 0 && (response.PartnerCode != _options.PartnerCode ||
                response.OrderId != order || response.RequestId != request.RequestId || response.RequestType != action ||
                response.Amount != amount || transaction != hold.ProviderAuthorizationId)) ||
            (!string.IsNullOrEmpty(response.RequestType) && response.RequestType != action) ||
            (response.Amount is > 0 && response.Amount != amount) ||
            (response.TransId is > 0 && transaction != hold.ProviderAuthorizationId))
            throw new PaymentProtocolException("MoMo confirmation does not match the authorization.", ProviderKey);

        // A declined or duplicate command cannot establish the final state of the original hold.
        var status = response.ResultCode != 0 ? PaymentStatus.Pending :
            request.Action == MomoConfirmationAction.Capture ? PaymentStatus.Succeeded : PaymentStatus.Cancelled;
        if (store != null && status != PaymentStatus.Pending)
            await store.CompleteAsync(decision, status, cancellationToken).ConfigureAwait(false);
        return new PaymentResult
        {
            ProviderKey = ProviderKey, MerchantOrderId = order, Amount = hold.Amount, Status = status,
            Identifiers = ids with { ProviderTransactionId = status == PaymentStatus.Succeeded ? transaction : null },
            ProviderTransactionId = status == PaymentStatus.Succeeded ? transaction! : string.Empty,
            RawStatusCode = response.ResultCode.ToString(CultureInfo.InvariantCulture), StatusMessage = response.Message
        };
    }
}
