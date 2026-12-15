using System.Diagnostics;
using Alo.Client.Models;
using Alo.Client.Services;
using Alo.Client.Services.Streaming;

internal static class M09NetworkTests
{
    internal static async Task Run(SessionCoordinator host, SessionCoordinator guest, VoiceRoom sender, VoiceRoom receiver,
        int hostId, ConversationKey chat, CancellationToken ct)
    {
        static async Task<UiResult> Send(SessionCoordinator target, UiRequest request, CancellationToken token)
        {
            var snapshot = target.Snapshot;
            return await target.ExecuteAsync(request with
            { VoiceScope = VoiceCommandScope.From(snapshot), StreamScope = StreamCommandScope.From(snapshot.Voice.Share) }, token);
        }
        static void Check(bool success, string check)
        {
            if (!success) throw new InvalidOperationException("M09 " + check);
        }
        async Task Until(Func<bool> done, string reason)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try { while (!done()) await Task.Delay(35, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                var h = host.Snapshot.Voice.Share;
                var g = guest.Snapshot.Voice.Share;
                throw new InvalidOperationException($"M09 {reason}: host {h.Phase}/{h.Error}, viewer {g.Viewer?.Phase}/{g.Viewer?.Error}");
            }
        }
        const int width = 320, height = 180;
        string hostKey = hostId.ToString();
        var red = new SolidSource(width, height, 0, 0, 190);
        var requested = new CaptureOptions("monitor-test", "720p", 30, true, 4);
        var initialVoice = VoiceCommandScope.From(host.Snapshot);
        await using var oldSource = new SourceLease(red);
        Check((await Send(host, new(UiAction.StartShare, Capture: requested) { Source = oldSource }, ct)).Success, "start");
        string initial = host.Snapshot.Voice.Share.BroadcastId!;
        Check(initial != null && sender.Broadcast == initial && !red.Disposed, "committed first VP8 frame");
        await Until(() => guest.Snapshot.Voice.Peers.Any(p => p.Id == hostKey &&
            p is { Sharing: true, WatchSupported: true } && p.BroadcastId == initial), "broadcast discovery");

        await host.ApplyVoicePreferences(initialVoice.Epoch, new SettingsState
        { Resolution = "1440p", Fps = 60, Bitrate = 32, OutputVolume = 10, NoiseSuppression = false });
        Check(sender.Broadcast == initial && host.Snapshot.Voice.Share.Options == requested,
            "M10 changing defaults does not restart an active share");
        var recordFolder = Environment.GetEnvironmentVariable("ALO_M09_TEST_RECORD_DIR");
        using var temp = recordFolder == null ? new TestFolder() : null;
        var folder = temp?.Path ?? recordFolder!;
        var recording = Send(host, new(UiAction.StartRecording, StreamId: initial) { RecordingFolder = folder }, ct);
        var silentPcmu = Enumerable.Repeat((byte)255, 160).ToArray();
        using var feedStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var feed = Task.Run(async () =>
        {
            while (!feedStop.IsCancellationRequested)
            {
                sender.SendGameAudio(silentPcmu);
                await Task.Delay(20, feedStop.Token);
            }
        });
        try
        {
            Check((await recording).Success, "record with no viewers");
            await Task.Delay(350, ct);
            Check((await Send(guest, new(UiAction.WatchShare, TargetId: hostKey, StreamId: initial), ct)).Success, "watch");
            RawFrame? Picture()
            {
                var state = guest.Snapshot;
                return guest.ReadStreamPicture(VoiceCommandScope.From(state), StreamCommandScope.From(state.Voice.Share), false);
            }
            await Until(() => Picture() is { } frame && frame.Bgra[2] > frame.Bgra[0], "fresh red VP8 frame");
            await Until(() => receiver.ReceivedStreamAudio > 0, "system audio PCMU through RTC");
            var remoteVoice = guest.Snapshot.Voice.Peers.Single(peer => peer.Id == hostKey).Levels!.Voice;
            Check((await Send(guest, new(UiAction.SetViewerVolume, TargetId: hostKey, StreamId: initial, Volume: 23), ct)).Success,
                "stream volume");
            await Until(() => guest.Snapshot.Voice.Peers.Any(peer => peer.Id == hostKey &&
                peer.Levels?.Stream == 23 && peer.Levels.Voice == remoteVoice), "independent stream volume");
            guest.SelectConversation(chat.SpaceId, chat);
            var priorPackets = receiver.ReceivedPackets;
            await Until(() =>
            {
                sender.SendAudio(new short[960]);
                return receiver.ReceivedPackets > priorPackets && Picture() != null;
            }, "voice and video while navigating");

            Check((await Send(host, new(UiAction.StopRecording, StreamId: initial), ct)).Success, "finalize recording");
            var recorded = host.Snapshot.Voice.Share.Recording;
            Check(recorded is { Phase: RecordingPhase.Off, FileName: { } file } &&
                File.Exists(Path.Combine(folder, file)) && !Directory.EnumerateFiles(folder, "*.part").Any(), "MKV finalized");
            Console.WriteLine("PASS M09 real VP8 + PCMU watch, independent volume and voice, MKV recorded before viewers joined");

            await using var rejected = new SourceLease(new InvalidSource());
            var invalid = await Send(host, new(UiAction.ChangeShare, Capture: requested, StreamId: initial) { Source = rejected }, ct);
            Check(!invalid.Success && sender.Broadcast == initial && Picture() != null, "failed candidate preserves original share");

            var blue = new SolidSource(width, height, 190, 0, 0);
            await using var next = new SourceLease(blue);
            var switchResult = await Send(host, new(UiAction.ChangeShare, Capture: requested, StreamId: initial) { Source = next }, ct);
            Check(switchResult.Success && red.Disposed && sender.Broadcast is { } id && id != initial, "new generation");
            var newId = sender.Broadcast!;
            await Until(() => guest.Snapshot.Voice.Share.WatchedBroadcastId == null &&
                guest.Snapshot.Voice.Peers.Any(p => p.Id == hostKey && p.BroadcastId == newId), "remote closes stale view");
            Check(Picture() == null, "stale frame removed");
            Check(!(await Send(guest, new(UiAction.WatchShare, TargetId: hostKey, StreamId: initial), ct)).Success, "old ID rejected");
            Check((await Send(guest, new(UiAction.WatchShare, TargetId: hostKey, StreamId: newId), ct)).Success, "watch current");
            await Until(() => Picture() is { } frame && frame.Bgra[0] > frame.Bgra[2], "fresh blue VP8 frame");
            Check((await Send(guest, new(UiAction.StopWatching, TargetId: hostKey, StreamId: newId), ct)).Success, "close viewer");
            Check(receiver.ReadStreamPicture(preview: false) == null, "picture removed on close");
            Check((await Send(host, new(UiAction.StopShare, StreamId: newId), ct)).Success && blue.Disposed &&
                VoiceCommandScope.From(host.Snapshot) == initialVoice, "share stop leaves voice intact");

            var stalled = new BlockingSource();
            await using var awaiting = new SourceLease(stalled);
            var pending = Send(host, new(UiAction.StartShare, Capture: requested) { Source = awaiting }, ct);
            await Until(() => host.Snapshot.Voice.Share.Phase == SharePhase.Starting, "blocked source preparing");
            Check(sender.Broadcast == null, "never announced unready source");
            Check((await Send(host, new(UiAction.StopShare), ct)).Success && !(await pending).Success && stalled.Disposed,
                "cancel in-flight start and release source");
            Console.WriteLine("PASS M09 safe source switch, stale frame barrier, async stop and cancellation before announce");
        }
        finally
        {
            await feedStop.CancelAsync();
            try { await feed; } catch (OperationCanceledException) { }
        }
    }

    internal static async Task Benchmark()
    {
        foreach (var target in new[] { 21_000u, 32_000u })
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var process = Process.GetCurrentProcess();
            var baseline = process.TotalProcessorTime;
            var clock = Stopwatch.StartNew();
            var live = new LiveStream(new MovingSource(2560, 1440),
                new(2560, 1440, 60, target, false), (_, _, _, _) => 0, (_, _) => { });
            try
            {
                await live.Ready.WaitAsync(timeout.Token);
                live.Enable();
                await Task.Delay(TimeSpan.FromSeconds(4), timeout.Token);
                var stats = live.Metrics ?? throw new InvalidOperationException("No benchmark samples");
                if (stats.FramesPerSecond <= 0) throw new InvalidOperationException("No encoded frames");
                process.Refresh();
                Console.WriteLine(FormattableString.Invariant(
                    $"MEASURE 2560x1440 @ 60, target {target / 1000} Mbps: {stats.FramesPerSecond:0.0} FPS, {stats.EncodedMbps:0.00} Mbps payload, CPU {(process.TotalProcessorTime - baseline).TotalSeconds / clock.Elapsed.TotalSeconds:0.00} core equivalents, WS {process.WorkingSet64 / 1048576} MiB"));
            }
            finally { await live.StopAsync(); }
        }
    }

    private sealed class MovingSource(int width, int height) : IStreamSource
    {
        private readonly byte[] pixels = new byte[width * height * 4];
        private int frame;
        public Task<RawFrame> ReadAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            frame++;
            for (int y = 0; y < height; y++)
            {
                int row = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int i = row + x * 4;
                    pixels[i] = (byte)(((x + frame * 12) ^ y) >> 3);
                    pixels[i + 1] = (byte)((x >> 3) + frame * 3);
                    pixels[i + 2] = (byte)((y >> 2) ^ (frame >> 1));
                    pixels[i + 3] = 255;
                }
            }
            return Task.FromResult(new RawFrame(width, height, pixels));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TestFolder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("alo-m09-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class SolidSource : IStreamSource
    {
        private readonly RawFrame frame;
        internal bool Disposed { get; private set; }

        internal SolidSource(int width, int height, byte b, byte g, byte r)
        {
            var pixels = new byte[width * height * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            { pixels[i] = b; pixels[i + 1] = g; pixels[i + 2] = r; pixels[i + 3] = 255; }
            frame = new(width, height, pixels);
        }
        public Task<RawFrame> ReadAsync(CancellationToken ct) => Task.FromResult(frame);
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class InvalidSource : IStreamSource
    {
        public Task<RawFrame> ReadAsync(CancellationToken ct) => Task.FromException<RawFrame>(new IOException("Synthetic source closed"));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingSource : IStreamSource
    {
        internal bool Disposed { get; private set; }
        public async Task<RawFrame> ReadAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
