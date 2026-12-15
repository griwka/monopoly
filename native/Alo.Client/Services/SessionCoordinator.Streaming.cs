using Alo.Client.Models;
using Alo.Client.Services.Streaming;

namespace Alo.Client.Services;

internal sealed partial class SessionCoordinator
{
    private static bool IsStreamAction(UiAction action) => action is UiAction.StartShare or UiAction.StopShare
        or UiAction.ChangeShare or UiAction.WatchShare or UiAction.StopWatching or UiAction.SetViewerVolume
        or UiAction.StartRecording or UiAction.StopRecording;

    private static bool StreamExit(UiAction action) => action is UiAction.StopShare or UiAction.StopWatching or UiAction.StopRecording;

    private static UiResult StaleStream() => VoiceError("Трансляция или голосовой канал уже изменились.", "stale_stream");

    private bool CurrentStreamRequest(UiRequest request) =>
        request.VoiceScope is { } voice && voice.Matches(snapshot) &&
        request.StreamScope is { } expected && MatchesStreamOperation(request.Action, expected, StreamCommandScope.From(snapshot.Voice.Share));

    private static bool MatchesStreamOperation(UiAction action, StreamCommandScope expected, StreamCommandScope current) =>
        action switch
        {
            UiAction.WatchShare or UiAction.StopWatching or UiAction.SetViewerVolume => expected.View == current.View,
            UiAction.StartRecording or UiAction.StopRecording => expected.Share == current.Share && expected.Record == current.Record,
            _ => expected.Share == current.Share
        };

    private async Task<UiResult> ExecuteStreamAsync(UiRequest request, CancellationToken cancellationToken)
    {
        Session owner;
        VoiceAttempt attempt;
        IStreamMedia media;
        CancellationToken sessionToken;
        lock (sync)
        {
            if (session is not { } current || current.Voice.Attempt is not { Media: IStreamMedia active } candidate ||
                !CurrentAttempt(current, candidate) || !CurrentStreamRequest(request)) return StaleStream();
            if (!StreamExit(request.Action) && (snapshot.Connection != ConnectionPhase.Online ||
                snapshot.Voice.Phase != VoicePhase.Connected))
                return VoiceError("Сначала подключитесь к голосу.");
            owner = current;
            attempt = candidate;
            media = active;
            sessionToken = attempt.Stop.Token;
            if (request.Action == UiAction.StopShare && attempt.StreamPreparation is { } preparation)
                _ = preparation.CancelAsync();
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, cancellationToken);
        var ct = operation.Token;
        try { await attempt.StreamLane.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return StaleStream(); }
        ShareSnapshot before;
        try
        {
            lock (sync)
            {
                if (!CurrentAttempt(owner, attempt) || !CurrentStreamRequest(request)) return StaleStream();
                before = snapshot.Voice.Share;
            }
            switch (request.Action)
            {
                case UiAction.StartShare:
                case UiAction.ChangeShare:
                    return await StartStream(owner, attempt, media, request, before, operation).ConfigureAwait(false);
                case UiAction.StopShare:
                    if (before.BroadcastId != request.StreamId && before.Phase != SharePhase.Starting) return StaleStream();
                    SetShare(owner, attempt, before with { Phase = SharePhase.Stopping });
                    await media.StopStream().ConfigureAwait(false);
                    SetShare(owner, attempt, MergeStream(before with { Phase = SharePhase.Off, Options = null,
                        Generation = before.Generation + 1, Error = null, BroadcastId = null }, media.ReadStream()));
                    break;
                case UiAction.WatchShare:
                    if (!PeerTarget(request, out var peer, out var broadcast) ||
                        !await media.WatchStream(peer, broadcast, (before.Viewer?.Generation ?? 0) + 1).ConfigureAwait(false))
                        return VoiceError("Показ пока недоступен. Убедитесь, что у собеседника актуальная версия Alo.", "watch_unavailable");
                    SetShare(owner, attempt, MergeStream(before, media.ReadStream()));
                    break;
                case UiAction.StopWatching:
                    if (before.WatchedPeerId != request.TargetId || before.WatchedBroadcastId != request.StreamId) return StaleStream();
                    await media.StopWatching().ConfigureAwait(false);
                    var viewer = new WatchState(WatchPhase.Closed, (before.Viewer?.Generation ?? 0) + 1);
                    SetShare(owner, attempt, before with { Viewer = viewer, WatchedPeerId = null, WatchedBroadcastId = null });
                    break;
                case UiAction.SetViewerVolume:
                    if (!PeerTarget(request, out peer, out broadcast) || before.WatchedPeerId != request.TargetId ||
                        before.WatchedBroadcastId != broadcast || request.Volume is not { } volume ||
                        !media.SetStreamVolume(peer, broadcast, volume))
                        return VoiceError("Звук трансляции пока недоступен.", "stream_volume_unavailable");
                    break;
                case UiAction.StartRecording:
                    if (before.Phase != SharePhase.Live || before.BroadcastId != request.StreamId ||
                        string.IsNullOrEmpty(request.RecordingFolder)) return StaleStream();
                    var generation = (before.Recording?.Generation ?? 0) + 1;
                    SetShare(owner, attempt, before with { Recording = new(RecordingPhase.Starting, generation, TimeSpan.Zero) });
                    try { await media.StartRecording(request.RecordingFolder, generation, ct).ConfigureAwait(false); }
                    catch (Exception ex) when (IsStreamFailure(ex))
                    {
                        var state = media.ReadStream().Recording ?? new(RecordingPhase.Faulted, generation, TimeSpan.Zero,
                            Error: "Не удалось открыть выбранную папку для записи.");
                        SetShare(owner, attempt, before with { Recording = state });
                        return VoiceError(state.Error ?? "Не удалось начать запись.", "record_failed");
                    }
                    SetShare(owner, attempt, MergeStream(before, media.ReadStream()));
                    break;
                case UiAction.StopRecording:
                    if (before.BroadcastId != request.StreamId) return StaleStream();
                    if (before.Recording is { } recording)
                        SetShare(owner, attempt, before with { Recording = recording with { Phase = RecordingPhase.Finalizing } });
                    await media.StopRecording().ConfigureAwait(false);
                    SetShare(owner, attempt, MergeStream(before, media.ReadStream()));
                    break;
            }
            return VoiceOk();
        }
        catch (OperationCanceledException) { return StaleStream(); }
        catch (Exception ex) when (IsStreamFailure(ex)) { return VoiceError("Не удалось выполнить действие с трансляцией.", "stream_failed"); }
        finally { attempt.StreamLane.Release(); }
    }

    private static bool PeerTarget(UiRequest request, out int peer, out string broadcast)
    {
        broadcast = request.StreamId ?? "";
        return int.TryParse(request.TargetId, out peer) && peer > 0 && broadcast.Length != 0;
    }

    private async Task<UiResult> StartStream(Session owner, VoiceAttempt attempt, IStreamMedia media, UiRequest request,
        ShareSnapshot before, CancellationTokenSource preparation)
    {
        bool changing = request.Action == UiAction.ChangeShare;
        if (request.Capture is not { } options || request.Source == null ||
            changing && (before.Phase != SharePhase.Live || before.BroadcastId != request.StreamId) ||
            !changing && before.BroadcastId != null) return StaleStream();
        var profile = StreamPolicy.Profile(options);
        if (request.Source.Take() is not { } source) return StaleStream();
        var pending = before with { Generation = before.Generation + 1,
            Phase = changing ? SharePhase.Changing : SharePhase.Starting, Error = null };
        lock (sync)
        {
            attempt.StreamPreparation = preparation;
            SetShare(owner, attempt, pending);
        }
        try
        {
            await media.StartStream(source, profile, preparation.Token).ConfigureAwait(false);
            SetShare(owner, attempt, MergeStream(pending with { Options = options }, media.ReadStream()));
            return VoiceOk();
        }
        catch (Exception ex) when (IsStreamFailure(ex) || ex is OperationCanceledException)
        {
            var state = media.ReadStream();
            string? notice = ex switch
            {
                OperationCanceledException => null,
                HardwareStreamException hardware => hardware.Message,
                _ => "Не удалось начать показ выбранного источника."
            };
            SetShare(owner, attempt, MergeStream(pending with
            {
                Phase = state.BroadcastId != null ? SharePhase.Live : notice == null ? SharePhase.Off : SharePhase.Faulted,
                Options = state.BroadcastId != null ? before.Options : null,
                Error = notice
            }, state));
            return VoiceError(notice ?? "Запуск отменён.", notice == null ? "cancelled" : "stream_failed");
        }
        finally
        {
            lock (sync)
                if (ReferenceEquals(attempt.StreamPreparation, preparation)) attempt.StreamPreparation = null;
        }
    }

    private static bool IsStreamFailure(Exception ex) => ex is IOException or ArgumentException or InvalidOperationException
        or UnauthorizedAccessException or TimeoutException or System.Runtime.InteropServices.COMException;

    private void SetShare(Session owner, VoiceAttempt attempt, ShareSnapshot view)
    {
        lock (sync)
            if (CurrentAttempt(owner, attempt)) Publish(snapshot with { Voice = snapshot.Voice with { Share = view } });
    }

    private static ShareSnapshot MergeStream(ShareSnapshot before, StreamMediaState current)
    {
        var phase = current.BroadcastId != null ? SharePhase.Live :
            current.Error != null || before.Phase == SharePhase.Faulted ? SharePhase.Faulted : SharePhase.Off;
        var viewer = current.Viewer;
        if ((viewer?.Generation ?? 0) < (before.Viewer?.Generation ?? 0)) viewer = before.Viewer;
        var recording = current.Recording;
        if ((recording?.Generation ?? 0) < (before.Recording?.Generation ?? 0)) recording = before.Recording;
        return before with
        {
            Phase = phase, BroadcastId = current.BroadcastId, Viewer = viewer, Recording = recording,
            WatchedBroadcastId = current.WatchedId, WatchedPeerId = current.PeerId,
            Metrics = current.BroadcastId != null ? current.Metrics : null,
            Error = current.Error ?? (phase == SharePhase.Faulted || phase == SharePhase.Live ? before.Error : null)
        };
    }

    internal RawFrame? ReadStreamPicture(VoiceCommandScope voice, StreamCommandScope stream, bool preview)
    {
        lock (sync)
        {
            if (!voice.Matches(snapshot) || stream != StreamCommandScope.From(snapshot.Voice.Share) ||
                session?.Voice.Attempt?.Media is not IStreamMedia media ||
                (preview ? snapshot.Voice.Share.BroadcastId == null : snapshot.Voice.Share.WatchedBroadcastId == null))
                return null;
            return media.ReadStreamPicture(preview);
        }
    }
}
