namespace GlobalPay.Providers.Momo;

/// <summary>Immutable, verified identity of a manual hold and the one command chosen for it.</summary>
public sealed record MomoConfirmationDecision(
    PaymentIdentifiers Payment, string ProviderAuthorizationId, Money Amount,
    MomoConfirmationAction Action, string RequestId)
{
    public override string ToString() => nameof(MomoConfirmationDecision);
}

/// <summary>
/// Host-owned, durable across all workers and configuration revisions. Never release a reservation
/// on cancellation, timeout, uncertain response or restart. Reconcile by querying the original order.
/// </summary>
public interface IMomoConfirmationStore
{
    /// <summary>
    /// Atomically insert and commit a Pending decision before returning true. Return false on ANY replay
    /// or conflict, including a reused order, authorization or confirmation ID at the same partner/environment.
    /// A storage error must fail the call, never grant permission to send.
    /// </summary>
    Task<bool> TryReserveAsync(MomoConfirmationDecision decision, CancellationToken cancellationToken);

    /// <summary>Record only the matching terminal outcome. Never overwrite a conflicting result.</summary>
    Task CompleteAsync(MomoConfirmationDecision decision, PaymentStatus status, CancellationToken cancellationToken);
}
