namespace GlobalPay;

internal static class StoreRead
{
    // A store can own DB connections and secrets. Do not pass its exceptions into public logs or responses.
    internal static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> read,
        TimeSpan timeout, PaymentProviderKey? key, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(caller);
        lifetime.CancelAfter(timeout);
        try
        {
            var result = await WaitAsync(read(lifetime.Token), lifetime.Token).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception) when (caller.IsCancellationRequested)
        {
            throw new OperationCanceledException(caller);
        }
        catch (ArgumentException) when (key.HasValue)
        {
            throw MerchantErrors.Invalid(key.Value);
        }
        catch (NotSupportedException) when (key == null)
        {
            throw new GlobalPayException("This store only supports explicit keys.", providerErrorCode: "MERCHANT_DIRECTORY_REQUIRED");
        }
        catch (Exception)
        {
            throw MerchantErrors.Unavailable(key);
        }
    }

    // Waiting does not own or cancel the shared load. Also works on net462.
    internal static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
