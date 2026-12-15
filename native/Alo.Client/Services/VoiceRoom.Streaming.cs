using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Alo.Client.Models;
using Alo.Client.Services.Streaming;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Alo.Client.Services;

internal sealed partial class VoiceRoom
{
    private readonly ConcurrentDictionary<int, double> streamLevels = new();
    private readonly SemaphoreSlim publisherLane = new(1, 1);
    private LiveStream? activeShare;
    private LiveStream? candidate;
    private ViewerSession? activeViewer;
    private WatchState? lastWatch;
    private int streamsClosed;
    private bool StreamAdmissionOpen => Volatile.Read(ref streamsClosed) == 0 && !IsDisposed;
    private Task viewerDrain = Task.CompletedTask;
    private StreamMediaState endedStream = new(null, null, null, null, null, null, null);

    public string? Broadcast => StreamAdmissionOpen && Volatile.Read(ref activeShare) is { IsComplete: false } stream ? stream.Id : null;
    public IEnumerable<int> Streams => links.Where(x => x.Value.RemoteStream != null).Select(x => x.Key);
    public event Action<int, VideoSample>? Frame;
    internal int ReceivedStreamAudio => links.Values.Sum(link => Volatile.Read(ref link.StreamAudioPackets));

    public async Task StartStream(IStreamSource source, StreamProfile profile, CancellationToken ct)
    {
        bool acquired = false;
        LiveStream? next = null;
        bool workerOwnsSource = false;
        try
        {
            await publisherLane.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            ObjectDisposedException.ThrowIf(!StreamAdmissionOpen, this);
            var active = Volatile.Read(ref activeShare);
            if (profile.Encoder != StreamEncoderMode.Software &&
                links.Values.Any(link => AvcTrack.Get(link.Pc) == null))
            {
                if (profile.Encoder == StreamEncoderMode.Hardware)
                    throw new HardwareStreamException("У участника звонка дорожка H.264 недоступна. Выберите Auto или Software.");
                profile = profile with { Encoder = StreamEncoderMode.Software,
                    EncoderNotice = "Используется VP8 для совместимости с участником звонка." };
            }
            next = new(source, profile, SendVideoFrame, SendStreamAudio, captureAudio: useDevices);
            workerOwnsSource = true;
            Volatile.Write(ref candidate, next);
            await next.Ready.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (active != null)
            {
                await active.StopRecording().ConfigureAwait(false);
                if (active.IsComplete) throw new InvalidOperationException("Старый источник уже отключился.");
            }
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(!StreamAdmissionOpen, this);
            ResetSubscriptions();
            var recording = active?.Recording ?? Volatile.Read(ref endedStream).Recording;
            Volatile.Write(ref endedStream, new(null, null, null, null, null, null, recording));
            Volatile.Write(ref activeShare, next);
            AnnounceAll();
            next.Enable();
            next = null; // ownership transferred to activeShare
            if (active != null) await active.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref candidate, null);
            try
            {
                if (next != null) await next.StopAsync().ConfigureAwait(false);
                if (!workerOwnsSource) await source.DisposeAsync().ConfigureAwait(false);
            }
            finally { if (acquired) publisherLane.Release(); }
        }
    }

    public Task StopStream() => StopStream(expected: null);

    private async Task StopStream(LiveStream? expected)
    {
        var pending = Volatile.Read(ref candidate);
        if (expected == null && pending != null) _ = pending.StopAsync();
        await publisherLane.WaitAsync().ConfigureAwait(false);
        try
        {
            var stream = Volatile.Read(ref activeShare);
            if (stream == null || expected != null && !ReferenceEquals(expected, stream)) return;
            Volatile.Write(ref activeShare, null);
            ResetSubscriptions();
            AnnounceAll();
            await stream.StopAsync().ConfigureAwait(false);
            Volatile.Write(ref endedStream, new(null, null, stream.Error, null, null, null, stream.Recording ?? Volatile.Read(ref endedStream).Recording));
        }
        finally { publisherLane.Release(); }
    }

    public void CloseStreamAdmission()
    {
        if (Interlocked.Exchange(ref streamsClosed, 1) != 0) return;
        Volatile.Read(ref candidate)?.Cancel();
        Volatile.Read(ref activeShare)?.Cancel();
    }

    public async Task StopStreamsAsync()
    {
        await Task.WhenAll(StopStream(), StopWatching()).ConfigureAwait(false);
        await Volatile.Read(ref viewerDrain).ConfigureAwait(false);
    }

    internal Task StartShareAsync(MonitorCapture.Monitor monitor, int height, int fps, uint kbps, bool withAudio, CancellationToken ct) =>
        StartStream(new LegacyFrames(new MonitorCapture(monitor, height)), new(4096, height, fps, kbps, withAudio), ct);

    internal void StartShare(Func<IScreenFrames> open, int fps, uint kbps) =>
        ObserveLegacy(StartStream(new LegacyFrames(open()), new(4096, 2160, fps, kbps, false), CancellationToken.None));

    public void StopShare() => ObserveLegacy(StopStream());

    public void CheckCapture()
    {
        if (Volatile.Read(ref activeShare) is { IsComplete: true } failed) ObserveLegacy(StopStream(failed));
    }

    private static async void ObserveLegacy(Task operation)
    {
        try { await operation.ConfigureAwait(false); } catch { }
    }

    public Task StartRecording(string path, long generation, CancellationToken ct) =>
        Volatile.Read(ref activeShare) is { IsComplete: false } live
            ? live.StartRecording(path, generation, ct)
            : Task.FromException(new InvalidOperationException("Сначала запустите собственную трансляцию."));

    public Task StopRecording() => Volatile.Read(ref activeShare)?.StopRecording() ?? Task.CompletedTask;

    public StreamMediaState ReadStream()
    {
        var share = Volatile.Read(ref activeShare);
        var viewer = Volatile.Read(ref activeViewer);
        if (viewer?.Failed == true)
        {
            var fault = viewer.State;
            _ = StopWatching(viewer);
            Volatile.Write(ref lastWatch, fault);
            viewer = null;
        }
        if (share?.IsComplete == true) ObserveLegacy(StopStream(share));
        var ended = Volatile.Read(ref endedStream);
        var metrics = share?.Metrics;
        if (share is { IsAvc: true } && metrics != null &&
            links.Values.Any(link => link.Pc.connectionState == RTCPeerConnectionState.connected && AvcTrack.Get(link.Pc) == null))
            metrics = metrics with { EncoderNotice = "Участники со старым клиентом не видят H.264. Для общего просмотра выберите Software · VP8." };
        return new(share is { IsComplete: false } ? share.Id : null, metrics,
            share != null ? share.Error : ended.Error, viewer?.Peer.ToString(CultureInfo.InvariantCulture), viewer?.Broadcast,
            viewer?.State ?? Volatile.Read(ref lastWatch), share?.Recording ?? ended.Recording);
    }

    public RawFrame? ReadStreamPicture(bool preview)
    {
        if (!StreamAdmissionOpen) return null;
        return preview ? Volatile.Read(ref activeShare)?.Preview : Volatile.Read(ref activeViewer)?.Frame;
    }

    private void AnnounceAll()
    {
        foreach (var link in links.Values) link.Use(() => Announce(link));
    }

    private void Announce(Link link)
    {
        var stream = Volatile.Read(ref activeShare);
        var id = StreamAdmissionOpen && stream is { IsComplete: false } &&
            (!stream.IsAvc || AvcTrack.Get(link.Pc) != null) ? stream.Id : null;
        SendChannel(link, new { sharing = id != null, broadcastId = id, muted = Muted, deaf = Deaf, streamProtocol = 2,
            codec = id != null && stream!.IsAvc ? "h264" : "vp8" });
    }

    private static bool SendChannel(Link link, object payload)
    {
        if (link.Channel is not { readyState: RTCDataChannelState.open } channel) return false;
        try { channel.send(JsonSerializer.Serialize(payload)); return true; }
        catch (InvalidOperationException) when (channel.readyState != RTCDataChannelState.open) { return false; }
    }

    private void ResetSubscriptions()
    {
        foreach (var link in links.Values)
            link.Use(() => { link.SubscribedBroadcast = null; link.WatchRequest = null; });
    }

    private void Channel(Link link, RTCDataChannel channel)
    {
        link.Channel = channel;
        channel.onopen += () => link.Use(() => Announce(link));
        channel.onclose += () => link.Use(() =>
        {
            link.SubscribedBroadcast = null;
            link.WatchRequest = null;
            link.RemoteStream = null;
            DetachViewer(link);
        });
        channel.onmessage += (_, _, bytes) => link.Use(() =>
        {
            switch (StreamWire.Parse(bytes))
            {
                case WireStatus status:
                    link.RemoteMuted = status.Muted;
                    link.RemoteDeaf = status.Deaf;
                    link.StreamVersion = status.Version;
                    var broadcast = status.IsAvc && AvcTrack.Get(link.Pc) == null ? null : status.BroadcastId;
                    if (link.RemoteStream != broadcast || link.RemoteAvc != status.IsAvc) DetachViewer(link);
                    link.RemoteAvc = status.IsAvc;
                    link.RemoteStream = broadcast;
                    break;
                case WireWatch watch when Volatile.Read(ref activeShare) is { IsComplete: false } stream &&
                    stream.Id == watch.BroadcastId && (!stream.IsAvc || AvcTrack.Get(link.Pc) != null):
                    link.SubscribedBroadcast = watch.On ? watch.BroadcastId : null;
                    link.WatchRequest = watch.On ? watch.Request : null;
                    if (watch.On) stream.RequestKeyFrame();
                    break;
                case WireReady ready when link.Viewer is { } viewer && viewer.Broadcast == ready.BroadcastId &&
                    viewer.RequestId == ready.Request:
                    viewer.Authorize(ready.Video, ready.Audio);
                    break;
            }
        });
        Announce(link);
    }

    public void Watch(int peer, bool on)
    {
        if (on && links.TryGetValue(peer, out var link) && link.RemoteStream is { } broadcast)
            ObserveLegacy(TryWatch(peer, broadcast, 0, legacy: true));
        else if (!on) ObserveLegacy(StopWatching());
    }

    public Task<bool> WatchStream(int peer, string broadcast, long generation) => TryWatch(peer, broadcast, generation, legacy: false);

    private async Task<bool> TryWatch(int peer, string broadcast, long generation, bool legacy)
    {
        await StopWatching().ConfigureAwait(false);
        await Volatile.Read(ref viewerDrain).ConfigureAwait(false);
        if (!links.TryGetValue(peer, out var link)) return false;
        bool sent = false;
        link.Use(() =>
        {
            if (!StreamAdmissionOpen || link.RemoteStream != broadcast || !legacy && link.StreamVersion < 2 ||
                link.Pc.connectionState != RTCPeerConnectionState.connected) return;
            var viewer = new ViewerSession(peer, broadcast, generation, link.StreamVersion >= 2,
                legacy ? sample => Frame?.Invoke(peer, sample) : null, link.RemoteAvc);
            if (!SendChannel(link, new { type = "watch", broadcastId = broadcast, on = true,
                request = viewer.Strict ? viewer.RequestId : null })) return;
            link.Viewer = viewer;
            Volatile.Write(ref activeViewer, viewer);
            Volatile.Write(ref lastWatch, null);
            sent = true;
        });
        return sent;
    }

    private void DetachViewer(Link link)
    {
        var viewer = link.Viewer;
        if (viewer == null) return;
        link.Viewer = null;
        link.GameBuffer.ClearBuffer();
        Interlocked.CompareExchange(ref activeViewer, null, viewer);
        Volatile.Write(ref lastWatch, new(WatchPhase.Closed, viewer.Generation));
        Volatile.Write(ref viewerDrain, viewer.StopAsync());
    }

    public Task StopWatching() => StopWatching(Volatile.Read(ref activeViewer));

    private Task StopWatching(ViewerSession? viewer)
    {
        if (viewer == null) return Task.CompletedTask;
        if (links.TryGetValue(viewer.Peer, out var link))
            link.Use(() =>
            {
                if (!ReferenceEquals(link.Viewer, viewer)) return;
                link.Viewer = null;
                link.GameBuffer.ClearBuffer();
                SendChannel(link, new { type = "watch", broadcastId = viewer.Broadcast, on = false, request = viewer.RequestId });
            });
        Interlocked.CompareExchange(ref activeViewer, null, viewer);
        Volatile.Write(ref lastWatch, new(WatchPhase.Closed, viewer.Generation));
        return viewer.StopAsync();
    }

    public bool SetStreamVolume(int peer, string broadcast, double percent)
    {
        if (!StreamPolicy.ValidVolume(percent, VoicePolicy.MaxPeerVolume) || !links.TryGetValue(peer, out var link)) return false;
        bool applied = false;
        link.Use(() =>
        {
            if (link.Viewer is not { } viewer || viewer.Broadcast != broadcast || viewer.Frame == null ||
                link.Pc.connectionState != RTCPeerConnectionState.connected) return;
            streamLevels[peer] = percent;
            link.StreamVolume = percent / 100;
            ApplyLevel(link);
            applied = true;
        });
        return applied;
    }

    private int SendVideoFrame(LiveStream media, byte[] payload, uint ticks, bool key)
    {
        int sent = 0;
        foreach (var link in links.Values)
            link.Use(() =>
            {
                if (!StreamAdmissionOpen || !ReferenceEquals(Volatile.Read(ref activeShare), media) || link.SubscribedBroadcast != media.Id ||
                    link.Pc.connectionState != RTCPeerConnectionState.connected) return;
                var lane = media.IsAvc ? AvcTrack.Get(link.Pc) : null;
                if (media.IsAvc && lane == null) return;
                if (link.WatchRequest is { } request)
                {
                    if (!key || (lane?.LocalTrack ?? link.Pc.VideoLocalTrack) is not { } track) return;
                    uint? audio = media.IncludeAudio && link.Pc.AudioStreamList.Count > 1
                        ? link.Pc.AudioStreamList[1].LocalTrack?.Timestamp : null;
                    if (!SendChannel(link, new { type = "stream-ready", broadcastId = media.Id, request, video = track.Timestamp, audio }))
                        return;
                    link.WatchRequest = null;
                }
                if (lane == null) link.Pc.SendVideo(ticks, payload);
                else lane.SendH264Frame(ticks, lane.GetSendingFormat().ID, payload);
                sent++;
            });
        return sent;
    }

    public void SendGameAudio(byte[] packet)
    {
        if (Volatile.Read(ref activeShare) is { IncludeAudio: true } media) media.SubmitAudio(packet);
    }

    private void SendStreamAudio(LiveStream media, byte[] packet)
    {
        foreach (var link in links.Values)
            link.Use(() =>
            {
                if (StreamAdmissionOpen && ReferenceEquals(Volatile.Read(ref activeShare), media) && link.SubscribedBroadcast == media.Id && link.WatchRequest == null &&
                    link.Pc.connectionState == RTCPeerConnectionState.connected && link.Pc.AudioStreamList.Count > 1)
                    link.Pc.AudioStreamList[1].SendAudio((uint)packet.Length, packet);
            });
    }
}

internal sealed class LegacyFrames(IScreenFrames source) : IStreamSource
{
    public Task<RawFrame> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new RawFrame(source.Width, source.Height, source.Read()));
    }
    public ValueTask DisposeAsync() { source.Dispose(); return ValueTask.CompletedTask; }
}
