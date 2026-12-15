using System.Net;
using System.Text.Json;
using Alo.Client.Models;

namespace Alo.Client.Services;

// Only the bounded file HTTP error parser may construct this after a verified
// server-shaped HTTP 400. A malformed/proxy 400 remains an ordinary HTTP error.
internal sealed class FileRejectedException(string message) : HttpRequestException(message, null, HttpStatusCode.BadRequest) { }

internal delegate Task UploadWire(string action, byte[] prefix, Stream source, long length,
    Action markDispatched, Action<long>? onWritten, CancellationToken ct);
internal delegate Task DownloadWire(string action, object data, long expectedBytes, Stream destination,
    Action<long,long?>? onRead, CancellationToken ct);

// Scoped worker methods. Coordinator creates these delegates from a pinned backend;
// only the coordinator is allowed to handle auth errors and publish state.
internal static class TransferWorker
{
    internal static async Task<TransferResult> UploadAsync(Guid id, UploadSpec spec, UploadWire wire,
        Action<TransferProgress>? progress, Func<bool> canDispatch,
        Action<HttpRequestException> authFailure, CancellationToken ct)
    {
        bool dispatched = false;
        Stream? source = null;
        TransferResult Result(FileOutcome outcome, string code, string message) => new(id, spec.AuthEpoch, outcome, code, message);
        var report = Reporter(id, spec.AuthEpoch, "raw_written", progress);
        try
        {
            FilePolicy.Size(spec.Bytes);
            var (action, prefix) = FilePolicy.UploadRoute(spec.Conversation, spec.Reply, spec.Name);
            if (!canDispatch()) return Result(FileOutcome.Stale,"stale","Сеанс или доступ изменился.");
            report(FilePhase.Preparing, 0, spec.Bytes);
            source = await spec.OpenRead(ct).ConfigureAwait(false);
            if (!source.CanRead || source.CanSeek && source.Length - source.Position != spec.Bytes)
                throw new IOException("Размер файла изменился.");
            ct.ThrowIfCancellationRequested();
            if (!canDispatch()) return Result(FileOutcome.Stale,"stale","Сеанс или доступ изменился.");
            await wire(action, prefix, source, spec.Bytes, () => { dispatched = true; }, bytes =>
                report(bytes == spec.Bytes ? FilePhase.Confirming : FilePhase.Sending, bytes, spec.Bytes), ct).ConfigureAwait(false);
            // A confirmed HTTP success wins a late cancel; no fake DataId. Stale UI results filtered by coordinator.
            return Result(FileOutcome.Success,"ok","Сервер подтвердил отправку.");
        }
        catch (FileRejectedException) { return Result(FileOutcome.Rejected,"server_rejected","Сервер отклонил файл. Проверьте доступ, размер и квоту."); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            authFailure(ex);
            return ex is AloApiException { InvalidToken: true }
                ? Result(FileOutcome.Rejected,"unauthorized","Требуется авторизация.")
                : Result(dispatched ? FileOutcome.OutcomeUnknown : FileOutcome.Rejected,
                    dispatched ? "outcome_unknown" : "verification_required","Проверьте сеанс. Отправка не подтверждена.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            HttpRequestException or JsonException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            return dispatched
                ? Result(FileOutcome.OutcomeUnknown,"outcome_unknown","Файл мог быть отправлен. Проверьте историю перед повтором.")
                : ex is OperationCanceledException
                    ? Result(FileOutcome.Cancelled,"cancelled","Отменено до отправки.")
                    : Result(FileOutcome.Failed,"local_error","Не удалось подготовить файл.");
        }
        finally
        {
            if (source != null)
                try { await source.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { /* safe diagnostic in integration; do not downgrade confirmed commit */ }
        }
    }

    internal static async Task<TransferResult> SaveAsync(Guid id, DownloadSpec spec, DownloadWire wire,
        Func<bool> canDispatch, Func<Func<string>,string> commitIfCurrent,
        Action<TransferProgress>? progress, Action<HttpRequestException> authFailure, CancellationToken ct,
        Func<Stream, CancellationToken, Task<PreviewPixels>>? decode = null)
    {
        TransferResult Result(FileOutcome outcome, string code, string message, string? path = null) =>
            new(id, spec.AuthEpoch, outcome, code, message, path);
        var report = Reporter(id, spec.AuthEpoch, "http_body_read", progress);
        try
        {
            FilePolicy.Size(spec.Attachment.Bytes);
            if (!canDispatch()) return Result(FileOutcome.Stale,"stale","Сеанс или доступ изменился.");
            var (action, body) = FilePolicy.DownloadRoute(spec.Message);
            async Task Receive(Stream stream, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (!canDispatch()) throw new OperationCanceledException("Сеанс изменился.");
                report(FilePhase.Receiving, 0, null);
                await wire(action, body, spec.Attachment.Bytes, stream,
                    (n,total) => report(FilePhase.Receiving,n,total), token).ConfigureAwait(false);
                report(FilePhase.Saving, 0, null);
            }
            if (spec.Preview)
            {
                if (decode == null) throw new ArgumentException("Предпросмотр недоступен.");
                using var buffer = new MemoryStream(checked((int)spec.Attachment.Bytes));
                try
                {
                    await Receive(buffer, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    buffer.Position = 0;
                    var pixels = await decode(buffer, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    return Result(FileOutcome.Success, "ok", "Изображение проверено.") with { Preview = pixels };
                }
                finally { Array.Clear(buffer.GetBuffer()); }
            }
            string saved = await SafeSave.WriteAsync(spec.Folder, spec.Attachment.Name, Receive, commitIfCurrent, ct).ConfigureAwait(false);
            return Result(FileOutcome.Success,"ok","Файл сохранён.",saved);
        }
        catch (FileRejectedException) { return Result(FileOutcome.Rejected,"server_rejected","Вложение недоступно."); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        { authFailure(ex); return Result(FileOutcome.Rejected,"verification_required","Проверьте сеанс."); }
        catch (OperationCanceledException) { return Result(FileOutcome.Cancelled,"cancelled","Скачивание отменено."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            HttpRequestException or JsonException or TimeoutException or InvalidOperationException)
        { return spec.Preview
            ? Result(FileOutcome.Failed,"preview_failed","Не удалось открыть изображение. Поддерживаются PNG и JPEG до 4096 пикселей на сторону.")
            : Result(FileOutcome.Failed,"download_failed","Не удалось проверить или сохранить файл. Проверьте место и доступ."); }
    }

    private static Action<FilePhase, long, long?> Reporter(Guid id, long epoch, string unit, Action<TransferProgress>? observer)
    {
        var lastPhase = FilePhase.Queued;
        long last = 0;
        return (phase, bytes, total) =>
        {
            long now = Environment.TickCount64;
            if (phase == lastPhase && now - last < 100) return;
            lastPhase = phase;
            last = now;
            try { observer?.Invoke(new(id, epoch, phase, bytes, total, unit)); }
            catch (Exception) { /* Progress does not affect the transfer outcome. */ }
        };
    }
}
