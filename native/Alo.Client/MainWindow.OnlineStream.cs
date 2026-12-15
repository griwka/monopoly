using System.Diagnostics;
using Alo.Client.Controls;
using Alo.Client.Models;
using Alo.Client.Services;
using Alo.Client.Services.Streaming;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private bool renderingStream;
    private StreamImage? streamImage, shareImage;
    private SourcePicker? activeSourcePicker;
    private bool streamDialog, onlineFullscreen;
    private AppWindowPresenter? previousPresenter;
    private long knownViewer = -1;
    private RawFrame? lastViewFrame;
    private readonly Stopwatch viewerClock = new();
    private int framesRendered;

    private void InitializeOnlineStream()
    {
        streamImage = new(OnlineStreamImage);
        shareImage = new(OnlineShareImage);
        Closed += (_, _) => SetStreamRendering(false);
    }

    private void SetStreamRendering(bool enabled)
    {
        if (renderingStream == enabled) return;
        renderingStream = enabled;
        if (enabled) CompositionTarget.Rendering += RenderStreamFrames;
        else CompositionTarget.Rendering -= RenderStreamFrames;
    }

    private Task StopStreamUiForClose()
    {
        SetStreamRendering(false);
        return activeSourcePicker?.DrainForClose() ?? Task.CompletedTask;
    }

    private void ResetOnlineStream()
    {
        SetStreamRendering(false);
        streamImage?.Paint(null);
        shareImage?.Paint(null);
        lastViewFrame = null;
        knownViewer = -1;
        activeSourcePicker?.Hide();
        if (!closed) RestoreOnlineFullscreen();
    }

    private void RenderOnlineStream(AppSnapshot snapshot, bool canStart)
    {
        var share = snapshot.Voice.Share;
        bool sharing = share.BroadcastId != null;
        bool pending = share.Phase is SharePhase.Starting or SharePhase.Stopping or SharePhase.Changing;
        Show(ShareMini, snapshot.Voice.Room != null);
        ShareMini.BorderBrush = B(sharing ? "AloGreen" : "AloLine");
        ShareMini.BorderThickness = new Thickness(sharing ? 2 : 1);
        Show(VoiceFooterShare, snapshot.Voice.Room != null);
        var shareLabel = sharing || share.Phase == SharePhase.Starting ? "Остановить показ" : "Показать экран";
        SetButton(ShareMini, shareLabel, !streamDialog &&
            (sharing || share.Phase == SharePhase.Starting || canStart && !pending));
        SetButton(VoiceFooterShare, shareLabel, ShareMini.IsEnabled, text: true);
        Show(OnlineShareDetails, sharing || pending || share.Error != null);
        Show(OnlineShareImage, sharing);
        OnlineShareImage.Height = Root.ActualHeight is > 0 and < 660 ? 82 : 128;
        Show(OnlineChangeSource, sharing);
        Show(OnlineRecord, sharing);
        OnlineChangeSource.IsEnabled = sharing && !pending &&
            share.Recording?.Phase is not (RecordingPhase.Starting or RecordingPhase.Finalizing);
        OnlineRecord.IsEnabled = sharing && !pending && share.Recording?.Phase is not (RecordingPhase.Starting or RecordingPhase.Finalizing);
        OnlineRecord.Content = share.Recording?.Phase == RecordingPhase.Recording ? "Завершить запись" : "Записать";
        string measured = share.Metrics is { } info
            ? $"{info.Width} × {info.Height} · {info.FramesPerSecond:0.#} FPS · {info.Codec} {info.EncodedMbps:0.00} Мбит/с · Исходящий {info.EgressMbps:0.00} Мбит/с · Подписок {info.Subscriptions}"
            : pending ? "Подготавливаем трансляцию…" : "";
        if (sharing && share.Options is { } profile)
            measured = $"Профиль {profile.Resolution} · {profile.Fps} FPS · цель {profile.BitrateMbps} Мбит/с\n" + measured;
        if (share.Metrics?.EncoderNotice is { } notice) measured += "\n" + notice;
        Text(OnlineShareMetrics, share.Error ?? measured);
        Text(OnlineRecordState, share.Recording switch
        {
            { Error: { } error, FileName: { } partial } => error + " " + partial,
            { Error: { } error } => error,
            { Phase: RecordingPhase.Recording, Duration: var duration } => "● Запись " + duration.ToString(@"hh\:mm\:ss"),
            { Phase: RecordingPhase.Starting } => "Подготавливаем запись…",
            { Phase: RecordingPhase.Finalizing } => "Сохраняем запись…",
            { Phase: RecordingPhase.Off, FileName: { } file } => "Запись сохранена · " + file,
            _ => ""
        });

        bool viewer = share.WatchedBroadcastId != null || share.Viewer?.Phase == WatchPhase.Faulted &&
            socialPage == SocialPage.Stream;
        if (!viewer && onlineFullscreen) RestoreOnlineFullscreen();
        Show(OnlineStreamDock, viewer);
        bool focused = socialPage == SocialPage.Stream || onlineFullscreen;
        Grid.SetColumn(OnlineStreamDock, onlineFullscreen ? 0 : 2);
        Grid.SetColumnSpan(OnlineStreamDock, onlineFullscreen ? 4 : 1);
        OnlineStreamDock.HorizontalAlignment = focused ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        OnlineStreamDock.VerticalAlignment = focused ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
        OnlineStreamDock.Margin = onlineFullscreen ? new Thickness(0) : focused ? new Thickness(12, 72, 12, 12) : new Thickness(8, 8, 12, 92);
        OnlineStreamDock.Width = focused ? double.NaN : 300;
        OnlineStreamDock.Height = focused ? double.NaN : 252;
        SetButton(OnlineToggleDock, focused ? "Свернуть плеер" : "Развернуть плеер", true);
        var peer = snapshot.Voice.Peers.FirstOrDefault(person => person.Id == share.WatchedPeerId);
        Text(OnlineViewerTitle, peer?.Name ?? "Просмотр трансляции");
        Text(OnlineViewerState, share.Viewer?.Error ?? (share.Viewer?.Phase == WatchPhase.WaitingFrame ? "Ожидаем первый кадр…" : ""));
        OnlineViewerLevel.IsEnabled = OnlineApplyViewerLevel.IsEnabled = share.Viewer?.Phase == WatchPhase.Playing;
        if (knownViewer != (share.Viewer?.Generation ?? -1))
        {
            knownViewer = share.Viewer?.Generation ?? -1;
            OnlineViewerLevel.Value = peer?.Levels?.Stream ?? 100;
            Text(OnlineViewerStats, "");
            streamImage?.Paint(null);
            lastViewFrame = null;
            viewerClock.Reset();
            framesRendered = 0;
        }
        SetStreamRendering(!closed && (viewer || sharing && OnlineVoiceView.Visibility == Visibility.Visible));
        if (!renderingStream)
        {
            streamImage?.Paint(null);
            shareImage?.Paint(null);
        }
        if (!viewer && socialPage == SocialPage.Stream)
        {
            socialPage = SocialPage.Chat;
            DispatcherQueue.TryEnqueue(() => { if (!closed) ApplyAuthorization(OnlineState); });
        }
    }

    private void RenderStreamFrames(object? sender, object args)
    {
        if (closed || voiceSurface is not { } surface || authorization == null) return;
        var scope = VoiceCommandScope.From(surface);
        var stream = StreamCommandScope.From(surface.Voice.Share);
        var coordinator = authorization.Coordinator;
        if (OnlineStreamDock.Visibility == Visibility.Visible)
        {
            var frame = coordinator.ReadStreamPicture(scope, stream, preview: false);
            streamImage?.Paint(frame);
            if (frame != null && !ReferenceEquals(frame, lastViewFrame))
            {
                if (lastViewFrame == null) viewerClock.Restart();
                else framesRendered++;
                lastViewFrame = frame;
            }
            if (frame != null && viewerClock.ElapsedMilliseconds >= 1000)
            {
                Text(OnlineViewerStats, $"{frame.Width} × {frame.Height} · Показ кадров {framesRendered / viewerClock.Elapsed.TotalSeconds:0.#} FPS");
                viewerClock.Restart();
                framesRendered = 0;
            }
        }
        if (OnlineShareImage.Visibility == Visibility.Visible && OnlineVoiceView.Visibility == Visibility.Visible)
            shareImage?.Paint(coordinator.ReadStreamPicture(scope, stream, preview: true));
    }

    private async Task<UiResult> RunStream(AppSnapshot expected, UiRequest request, bool notify = true,
        CancellationToken ct = default)
    {
        if (closed || authorization == null || !IsRenderedVoiceCurrent(expected))
            return new(false, "Голосовой сеанс уже изменился.", "stale_stream");
        try
        {
            var result = await authorization.ExecuteVoiceAsync(request with
            {
                VoiceScope = VoiceCommandScope.From(expected),
                StreamScope = StreamCommandScope.From(expected.Voice.Share)
            }, ct);
            if (notify && !closed && expected.AuthEpoch == OnlineState.AuthEpoch && !result.Success) Notify(result.Message, true);
            return result;
        }
        catch (OperationCanceledException) { return new(false, "Действие отменено.", "cancelled"); }
        catch (ObjectDisposedException) { return new(false, "Голосовой сеанс завершён.", "stale_stream"); }
    }

    private async Task ToggleOnlineShare()
    {
        if (voiceSurface is not { } expected) return;
        if (expected.Voice.Share is { Phase: SharePhase.Starting } || expected.Voice.Share.BroadcastId is { })
            await RunStream(expected, new(UiAction.StopShare, StreamId: expected.Voice.Share.BroadcastId));
        else await PickOnlineSource(expected, change: false);
    }

    private async void ChangeOnlineSourceClick(object sender, RoutedEventArgs args)
    {
        if (voiceSurface is { } expected) await PickOnlineSource(expected, change: true);
    }

    private async Task PickOnlineSource(AppSnapshot expected, bool change)
    {
        if (streamDialog || expected.Voice.Phase != VoicePhase.Connected || !IsRenderedVoiceCurrent(expected)) return;
        streamDialog = true;
        UpdateStreamControls();
        try
        {
            if (change && expected.Voice.Share.Recording?.Phase == RecordingPhase.Recording &&
                await ShowOnlineDialog(Dialog("Сменить источник?", Label("Alo завершит текущую запись перед сменой источника."), "Продолжить"))
                    != ContentDialogResult.Primary) return;
            var catalog = await CaptureCatalog.EnumerateAsync(CancellationToken.None);
            if (closed || !IsRenderedVoiceCurrent(expected)) return;
            var picker = new SourcePicker(change ? expected.Voice.Share.Options : null, settings, catalog,
                (options, source, token) => RunStream(expected, new(change ? UiAction.ChangeShare : UiAction.StartShare,
                    Capture: options, StreamId: expected.Voice.Share.BroadcastId) { Source = source }, notify: false, token))
                { XamlRoot = Root.XamlRoot };
            activeSourcePicker = picker;
            ContentDialogResult answer;
            try { answer = await ShowOnlineDialog(picker); }
            finally { activeSourcePicker = null; await picker.StopPreview(); }
            if (answer != ContentDialogResult.Primary || closed || picker.Result is not { } selected ||
                expected.AuthEpoch != OnlineState.AuthEpoch) return;
            Persist(settings.Copy() with
            {
                Resolution = selected.Resolution, Fps = selected.Fps, Bitrate = selected.BitrateMbps, ShareAudio = selected.IncludeAudio
            });
            if (socialPage is SocialPage.Voice or SocialPage.Call) ShowVoicePage(SocialPage.Voice);
        }
        catch (Exception) { if (!closed) Notify("Не удалось открыть список источников.", true); }
        finally
        {
            streamDialog = false;
            UpdateStreamControls();
        }
    }

    private void UpdateStreamControls()
    {
        if (!closed && authorization != null)
            ApplyAuthorization(OnlineState);
    }

    private async Task WatchOnline(AppSnapshot expected, string peer, string broadcast)
    {
        var result = await RunStream(expected, new(UiAction.WatchShare, TargetId: peer, StreamId: broadcast));
        if (result.Success && !closed && IsRenderedVoiceCurrent(expected)) ShowVoicePage(SocialPage.Stream);
    }

    private async void CloseOnlineWatchClick(object sender, RoutedEventArgs args)
    {
        RestoreOnlineFullscreen();
        if (voiceSurface is not { } expected) return;
        if (expected.Voice.Share.WatchedBroadcastId is { } broadcast)
            await RunStream(expected, new(UiAction.StopWatching, TargetId: expected.Voice.Share.WatchedPeerId, StreamId: broadcast));
        if (socialPage == SocialPage.Stream) BackFromVoiceClick(sender, args);
    }

    private void ToggleOnlineDockClick(object sender, RoutedEventArgs args)
    {
        if (onlineFullscreen) RestoreOnlineFullscreen();
        if (socialPage == SocialPage.Stream) BackFromVoiceClick(sender, args);
        else ShowVoicePage(SocialPage.Stream);
    }

    private void FullscreenOnlineClick(object sender, RoutedEventArgs args)
    {
        if (onlineFullscreen) { RestoreOnlineFullscreen(); return; }
        if (voiceSurface?.Voice.Share.WatchedBroadcastId == null) return;
        previousPresenter = AppWindow.Presenter;
        AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        onlineFullscreen = true;
        ShowVoicePage(SocialPage.Stream);
    }

    private void RestoreOnlineFullscreen()
    {
        if (!onlineFullscreen) return;
        onlineFullscreen = false;
        if (previousPresenter != null) AppWindow.SetPresenter(previousPresenter);
        previousPresenter = null;
        if (!closed && voiceSurface is { } current) RenderOnlineStream(current, current.Voice.Phase == VoicePhase.Connected);
    }

    private async void ApplyOnlineViewerLevelClick(object sender, RoutedEventArgs args)
    {
        if (voiceSurface is not { } expected || expected.Voice.Share.WatchedPeerId is not { } peer) return;
        double level = OnlineViewerLevel.Value;
        var result = await RunStream(expected, new(UiAction.SetViewerVolume, TargetId: peer,
            StreamId: expected.Voice.Share.WatchedBroadcastId, Volume: level));
        if (result.Success && !closed && IsRenderedVoiceCurrent(expected))
        {
            var next = settings.Copy();
            next.Peers[peer] = next.Levels(peer) with { Stream = level };
            Persist(next);
        }
    }

    private async void RecordOnlineClick(object sender, RoutedEventArgs args)
    {
        if (streamDialog || voiceSurface is not { Voice.Share.BroadcastId: { } broadcast } expected) return;
        if (expected.Voice.Share.Recording?.Phase == RecordingPhase.Recording)
        {
            await RunStream(expected, new(UiAction.StopRecording, StreamId: broadcast));
            return;
        }
        streamDialog = true;
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null && !closed)
                await RunStream(expected, new(UiAction.StartRecording, StreamId: broadcast) { RecordingFolder = folder.Path });
        }
        catch (Exception) { if (!closed) Notify("Папка для записи недоступна.", true); }
        finally { streamDialog = false; }
    }
}
