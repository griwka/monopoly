using System.Net;
using Alo.Client.Models;

namespace Alo.Client.Services;

internal sealed partial class SessionCoordinator
{
    internal Task<TransferResult> QueueUpload(Guid id, UploadSpec spec, Action<TransferProgress>? progress,
        CancellationToken ct)
    {
        try
        {
            FilePolicy.Size(spec.Bytes);
            _ = FilePolicy.UploadRoute(spec.Conversation, spec.Reply, spec.Name);
        }
        catch (ArgumentException error)
        {
            return Task.FromResult(new TransferResult(id, spec.AuthEpoch, FileOutcome.Rejected, "invalid_file", error.Message));
        }
        lock (sync)
        {
            if (session is not { Backend.UploadFile: { } wire } owner || !FileAccess(owner, spec.AuthEpoch, spec.Conversation) ||
                snapshot.Selected != spec.Conversation)
                return Unavailable(id, spec.AuthEpoch);
            return QueueFile(owner, spec.AuthEpoch, new(id, ct, async (job, token) =>
            {
                var result = await TransferWorker.UploadAsync(job, spec, wire, progress,
                    () => FileAccessCurrent(owner, spec.AuthEpoch, spec.Conversation),
                    error => HandleReadFailure(owner, error), token).ConfigureAwait(false);
                if (result.Outcome is FileOutcome.Success or FileOutcome.OutcomeUnknown)
                {
                    lock (sync)
                    {
                        if (IsCurrent(owner))
                        {
                            owner.SocialGeneration++;
                            QueueReconciliation(owner);
                        }
                    }
                }
                return result;
            }, FileOperation.Upload));
        }
    }

    internal Task<TransferResult> QueueDownload(Guid id, DownloadSpec spec, Action<TransferProgress>? progress,
        CancellationToken ct, Func<Stream, CancellationToken, Task<PreviewPixels>>? decode = null)
    {
        var key = spec.Message.Conversation;
        lock (sync)
        {
            if (session is not { Backend.DownloadFile: { } wire } owner || !FileAccess(owner, spec.AuthEpoch, key) ||
                snapshot.Selected != key || !snapshot.Histories.TryGetValue(key, out var history) ||
                history.FirstOrDefault(row => row.Key == spec.Message)?.Attachment != spec.Attachment)
                return Unavailable(id, spec.AuthEpoch);
            return QueueFile(owner, spec.AuthEpoch, new(id, ct, (job, token) =>
                TransferWorker.SaveAsync(job, spec, wire,
                    () => FileAccessCurrent(owner, spec.AuthEpoch, key),
                    commit =>
                    {
                        lock (sync)
                        {
                            if (!FileAccess(owner, spec.AuthEpoch, key)) throw new OperationCanceledException();
                            return commit();
                        }
                    }, progress, error => HandleReadFailure(owner, error), token, decode),
                spec.Preview ? FileOperation.Preview : FileOperation.Download));
        }
    }

    private bool FileAccessCurrent(Session owner, long epoch, ConversationKey key)
    {
        lock (sync) return FileAccess(owner, epoch, key);
    }

    private bool FileAccess(Session owner, long epoch, ConversationKey key) =>
        IsCurrent(owner) && snapshot.AuthEpoch == epoch && snapshot.Auth == AuthPhase.SignedIn &&
        !owner.NeedsVerification && !owner.FilesPaused && !owner.FileLogoutPending &&
        (key.Kind == ConversationKind.Direct
            ? snapshot.Contacts.Any(contact => contact.Id == key.Id && contact.Relationship == Relationship.Friend)
            : snapshot.Communities.Any(space => space.Id == key.SpaceId && space.Rooms.Any(room => room.Id == key.Id && !room.Voice)));

    private static Task<TransferResult> Unavailable(Guid id, long epoch) =>
        Task.FromResult(new TransferResult(id, epoch, FileOutcome.Stale, "stale", "Сеанс или доступ к переписке изменился."));

    private static Task<TransferResult> QueueFile(Session owner, long epoch, FileJob job)
    {
        if (owner.FileDrain is { IsCompleted: false }) return Unavailable(job.Id, epoch);
        var queue = owner.Files ??= new FileQueue();
        return queue.TryEnqueue(epoch, [job])?.Single() ??
            Task.FromResult(new TransferResult(job.Id, epoch, FileOutcome.QueueFull, "queue_full",
                "Очередь заполнена. Одновременно доступно до восьми заданий."));
    }

    private static Task PauseFiles(Session owner)
    {
        owner.FilesPaused = true;
        if (owner.Files is not { } queue) return owner.FileDrain ?? Task.CompletedTask;
        owner.Files = null;
        return owner.FileDrain = queue.DisposeAsync().AsTask();
    }

    internal Task PauseFilesForLogout(long epoch)
    {
        lock (sync)
        {
            if (session is not { } owner || snapshot.AuthEpoch != epoch) return Task.CompletedTask;
            owner.FileLogoutPending = true;
            return PauseFiles(owner);
        }
    }

    internal void ResumeFilesAfterLogoutAttempt(long epoch)
    {
        lock (sync)
        {
            if (session is not { } owner || snapshot.AuthEpoch != epoch) return;
            owner.FileLogoutPending = false;
            if (!owner.NeedsVerification) owner.FilesPaused = false;
        }
    }

    internal Task StopFilesForClose()
    {
        lock (sync)
        {
            if (session is not { } owner) return Task.CompletedTask;
            owner.FileLogoutPending = true;
            return PauseFiles(owner);
        }
    }
}
