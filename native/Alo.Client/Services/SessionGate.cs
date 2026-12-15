namespace Alo.Client.Services;

// Serialize the wire operations, including destructive reads. Never put UI work in this gate.
internal sealed class SessionGate : IAsyncDisposable
{
    private readonly SemaphoreSlim semaphore = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object sync = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? disposal;
    private int users;

    internal async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        CancellationTokenSource linked;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposal != null, this);
            linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            users++;
        }

        try
        {
            await semaphore.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                return await work(linked.Token).ConfigureAwait(false);
            }
            finally { semaphore.Release(); }
        }
        finally
        {
            linked.Dispose();
            lock (sync)
            {
                users--;
                if (disposal != null && users == 0) drained.TrySetResult();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (sync)
        {
            if (disposal != null) return new(disposal);
            disposal = Task.Run(async () =>
            {
                try { await lifetime.CancelAsync().ConfigureAwait(false); }
                finally
                {
                    await drained.Task.ConfigureAwait(false);
                    lifetime.Dispose();
                    semaphore.Dispose();
                }
            });
            if (users == 0) drained.TrySetResult();
            return new(disposal);
        }
    }
}
