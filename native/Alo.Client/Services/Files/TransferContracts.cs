using Alo.Client.Models;
namespace Alo.Client.Services;

// Transient job state, owned by a signed-in session.
internal enum FileOperation { Upload, Download, Preview }
internal enum FilePhase { Queued, Preparing, Sending, Receiving, Confirming, Saving, Finished }
internal enum FileOutcome { Success, Rejected, Cancelled, OutcomeUnknown, Failed, Stale, QueueFull }
internal sealed record UploadSpec(long AuthEpoch, ConversationKey Conversation, MessageKey? Reply,
    string Name, long Bytes, Func<CancellationToken,Task<Stream>> OpenRead);
internal sealed record DownloadSpec(long AuthEpoch, MessageKey Message, AttachmentInfo Attachment,
    string Folder, bool Preview = false);
internal sealed record FileJob(Guid Id, CancellationToken Cancellation,
    Func<Guid, CancellationToken, Task<TransferResult>> Run, FileOperation Kind);
internal sealed record PreviewPixels(int Width, int Height, byte[] Bytes);
internal sealed record TransferProgress(Guid OperationId, long AuthEpoch, FilePhase Phase,
    long Bytes, long? Total, string Unit); // units raw_written / http_body_read; no fictitious percentages
internal sealed record TransferResult(Guid OperationId, long AuthEpoch, FileOutcome Outcome,
    string Code, string Message, string? SavedPath = null, PreviewPixels? Preview = null);
// IDs generated locally for transfer tasks only; NEVER treated as a server MessageKey.
