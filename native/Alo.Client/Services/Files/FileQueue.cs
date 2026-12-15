using System.Threading.Channels;

namespace Alo.Client.Services;

// One instance per existing Session, replaced only after verified resume.
// This queue does not own auth state or publish AppSnapshot.
internal sealed class FileQueue : IAsyncDisposable
{
    private sealed record Work(Guid Id, long Epoch, FileOperation Kind, CancellationToken Caller,
        Func<Guid,CancellationToken,Task<TransferResult>> Run,
        TaskCompletionSource<TransferResult> Completion)
    {
        private int state;
        internal CancellationTokenRegistration Registration { get; set; }
        internal bool Start() => Interlocked.CompareExchange(ref state, 1, 0) == 0;
        internal void CancelWhileQueued()
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                Completion.TrySetResult(Cancelled(this));
        }
    }
    private readonly object sync = new();
    private readonly Channel<Work> items = Channel.CreateBounded<Work>(new BoundedChannelOptions(FilePolicy.MaxOutstanding)
    { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private int outstanding;
    private bool closed;
    private Task? disposal;
    internal FileQueue() { worker = Task.Run(ConsumeAsync); }

    // Reserve the entire batch or none. Each descriptor/closure owns no open file.
    // Returns a task for each job, or null on full/closed. A cancelled queued job
    // retains its slot until dequeued (bounded tombstones), no unbounded waiters.
    internal IReadOnlyList<Task<TransferResult>>? TryEnqueue(long epoch,
        IReadOnlyList<FileJob> batch)
    {
        if (batch.Count is < 1 or > FilePolicy.MaxOutstanding) throw new ArgumentOutOfRangeException(nameof(batch));
        lock (sync)
        {
            if (closed || batch.Count > FilePolicy.MaxOutstanding - outstanding) return null;
            var results = new List<Task<TransferResult>>(batch.Count);
            foreach (var (id, caller, run, kind) in batch)
            {
                var tcs = new TaskCompletionSource<TransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var item = new Work(id, epoch, kind, caller, run, tcs);
                item.Registration = caller.Register(item.CancelWhileQueued);
                outstanding++;
                if (!items.Writer.TryWrite(item)) throw new InvalidOperationException("Queue invariant violated.");
                results.Add(tcs.Task);
            }
            return results;
        }
    }

    private async Task ConsumeAsync()
    {
        // No cancellation on enumeration: drain tombstones and settle every TCS.
        await foreach (var item in items.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            TransferResult result;
            try
            {
                using var ct = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, item.Caller);
                ct.CancelAfter(TimeSpan.FromSeconds(120));
                if (!item.Start() || ct.IsCancellationRequested) result = Cancelled(item);
                else
                {
                    // Run MUST classify any post-dispatch upload cancellation/timeout as OutcomeUnknown.
                    // Do not infer it from ct here; successful commit may win cancellation race.
                    result = await item.Run(item.Id, ct.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Unexpected programmer/transport exception: cannot prove no mutation occurred.
                // Conservative unknown; actual per-job wrapper MUST handle expected errors itself.
                result = item.Kind == FileOperation.Upload
                    ? new(item.Id, item.Epoch, FileOutcome.OutcomeUnknown, "outcome_unknown", "Результат отправки не подтверждён.")
                    : new(item.Id, item.Epoch, FileOutcome.Failed, "internal_error", "Не удалось получить вложение.");
            }
            finally
            {
                item.Registration.Dispose();
                lock (sync) outstanding--;
            }
            item.Completion.TrySetResult(result);
        }
    }
    private static TransferResult Cancelled(Work item) => new(item.Id, item.Epoch, FileOutcome.Cancelled, "cancelled", "Отменено до начала.");

    // Close admission synchronously when owner is suspended or retired, without waiting under coordinator sync.
    internal void StopAdmission()
    {
        lock (sync) { closed = true; items.Writer.TryComplete(); }
    }
    public ValueTask DisposeAsync()
    {
        lock (sync)
        {
            if (disposal != null) return new(disposal);
            closed = true; items.Writer.TryComplete();
            disposal = Task.Run(async () =>
            {
                try { await stop.CancelAsync().ConfigureAwait(false); }
                finally { try { await worker.ConfigureAwait(false); } finally { stop.Dispose(); } }
            });
            return new(disposal);
        }
    }
}
