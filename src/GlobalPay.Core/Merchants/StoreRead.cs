using System.Diagnostics;

namespace GlobalPay;

internal sealed class StoreRead
{
    private readonly PaymentResolverOptions _options;
    private readonly SemaphoreSlim _metadata;
    private readonly SemaphoreSlim _loads;

    internal StoreRead(PaymentResolverOptions options)
    {
        _options = options;
        _metadata = new SemaphoreSlim(options.MaxConcurrentMetadataReads);
        _loads = new SemaphoreSlim(options.MaxConcurrentLoads);
    }

    // A store can own DB connections and secrets. Do not pass its exceptions into public logs or responses.
    internal async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> read,
        PaymentStoreReadKind kind, PaymentProviderKey? key, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(caller);
        lifetime.CancelAfter(_options.LoadTimeout);
        var gate = kind == PaymentStoreReadKind.Configuration ? _loads : _metadata;
        var timer = _options.OnStoreReadCompleted == null ? null : Stopwatch.StartNew();
        TimeSpan? queue = null;
        string? error = null;

        // An uncooperative store must keep its permit until the underlying I/O actually finishes.
        async Task<T> ReadWithPermitAsync(CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return await read(ct).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }

        try
        {
            await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            queue = timer?.Elapsed;
            var result = await WaitAsync(ReadWithPermitAsync(lifetime.Token), lifetime.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception) when (caller.IsCancellationRequested)
        {
            error = "CANCELLED";
            throw new OperationCanceledException(caller);
        }
        catch (Exception) when (lifetime.IsCancellationRequested)
        {
            error = "TIMEOUT";
            throw MerchantErrors.Unavailable(key);
        }
        catch (ArgumentException) when (key.HasValue)
        {
            error = "MERCHANT_CONFIG_INVALID";
            throw MerchantErrors.Invalid(key.Value);
        }
        catch (NotSupportedException) when (key == null)
        {
            error = "MERCHANT_DIRECTORY_REQUIRED";
            throw new GlobalPayException("This store only supports explicit keys.", providerErrorCode: "MERCHANT_DIRECTORY_REQUIRED");
        }
        catch (Exception)
        {
            error = "MERCHANT_STORE_UNAVAILABLE";
            throw MerchantErrors.Unavailable(key);
        }
        finally
        {
            if (timer != null)
            {
                var elapsed = timer.Elapsed;
                try { _options.OnStoreReadCompleted!(new PaymentStoreReadTrace(kind, queue.HasValue, queue ?? elapsed, elapsed, error)); }
                catch (Exception) { /* Diagnostics must not affect a financial operation. */ }
            }
        }
    }

    // Waiting does not own or cancel the shared load. Also works on net462.
    internal static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            ObserveFailure(task);
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (!task.IsCompleted && cancellationToken.CanBeCanceled)
        {
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => canceled.TrySetResult(true)))
            {
                if (await Task.WhenAny(task, canceled.Task).ConfigureAwait(false) != task)
                {
                    ObserveFailure(task);
                    throw new OperationCanceledException(cancellationToken);
                }
            }
        }
        return await task.ConfigureAwait(false);
    }

    internal static void ObserveFailure(Task task) =>
        _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
