using Microsoft.Extensions.DependencyInjection;

namespace GlobalPay.DependencyInjection;

internal sealed class ScopedConfigurationStore<TStore> : IPaymentConfigurationStore, IPaymentRegistrationDirectory
    where TStore : class, IPaymentConfigurationStore
{
    private readonly IServiceScopeFactory _scopes;

    internal ScopedConfigurationStore(IServiceScopeFactory scopes) => _scopes = scopes;

    public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken cancellationToken) =>
        ReadAsync(store => store.GetRevisionAsync(address, cancellationToken));

    public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision,
        CancellationToken cancellationToken) =>
        ReadAsync(store => store.LoadAsync(binding, expectedRevision, cancellationToken));

    public Task<PaymentRegistrationPage> GetPageAsync(PaymentScope scope, string? cursor, int pageSize,
        CancellationToken cancellationToken) =>
        ReadAsync(store => store is IPaymentRegistrationDirectory directory
            ? directory.GetPageAsync(scope, cursor, pageSize, cancellationToken)
            : throw new NotSupportedException("Explicit merchant keys are required."));

    private async Task<TResult> ReadAsync<TResult>(Func<TStore, Task<TResult>> read)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<TStore>();
        return await read(store).ConfigureAwait(false);
    }
}
