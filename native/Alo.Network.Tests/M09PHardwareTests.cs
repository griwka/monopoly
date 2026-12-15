using System.Diagnostics;
using Alo.Client.Models;
using Alo.Client.Services;
using Alo.Client.Services.Streaming;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

internal static class M09PHardwareTests
{
    internal static async Task Run(VoiceRoom sender, VoiceRoom receiver, int hostId, string folder, CancellationToken ct)
    {
        static void Check(bool success, string message)
        {
            if (!success) throw new InvalidOperationException("M09P " + message);
        }
        async Task Until(Func<bool> ready, string message)
        {
            var start = Stopwatch.StartNew();
            while (!ready())
            {
                if (start.Elapsed.TotalSeconds > 8) throw new TimeoutException("M09P " + message);
                await Task.Delay(30, ct);
            }
        }
        var fixture = new byte[32 * 12];
        new Random(84).NextBytes(fixture);
        var reference = MfAvcDecoder.ToBgra(fixture, 26, 8, 32, useSimd: false);
        Check(reference.Bgra.SequenceEqual(MfAvcDecoder.ToBgra(fixture, 26, 8, 32).Bgra), "NV12 color conversion");
        Console.WriteLine("PASS SIMD and scalar NV12 agree including padded rows and tail pixels");
        Directory.CreateDirectory(folder);
        var noRepeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new LiveStream(new SingleFrameSource(noRepeat.Task),
            new(320, 180, 60, 4000, false, StreamEncoderMode.Software),
            (_, _, _, _) => throw new InvalidOperationException("Repeated a raw frame"), (_, _) => { });
        await idle.Ready.WaitAsync(ct);
        idle.Enable();
        await Task.Delay(400, ct);
        Check(idle.Error == null && idle.Metrics?.FramesPerSecond == 0, "stalled source duplicates");
        await idle.StopAsync();
        Console.WriteLine("PASS no repeated frames while capture is stalled");

        foreach (var rate in new[] { 21_000u, 32_000u })
        {
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var clock = Stopwatch.StartNew();
            var pattern = new GpuPattern();
            await sender.StartStream(pattern, new(2560, 1440, 60, rate, true, StreamEncoderMode.Hardware), ct);
            using var feedStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var audio = new byte[160];
            var voice = new short[960];
            var feed = Task.Run(async () =>
            {
                while (!feedStop.IsCancellationRequested)
                {
                    sender.SendAudio(voice);
                    sender.SendGameAudio(audio);
                    await Task.Delay(20, feedStop.Token);
                }
            });
            try
            {
                var id = sender.Broadcast!;
                Check(sender.ReadStream().Metrics?.Codec == "H.264", "hardware start");
                await Until(() => receiver.Streams.Contains(hostId), "H.264 discovery");
                Check(await receiver.WatchStream(hostId, id, 42), "H.264 subscribe");
                await sender.StartRecording(folder, rate, ct);
                await Until(() => receiver.ReadStreamPicture(preview: false) is { Width: 2560, Height: 1440 },
                    $"decoded 1440p H.264, viewer={receiver.ReadStream().Viewer?.Phase}");
                var initialVoice = receiver.ReceivedPackets;
                var initialAudio = receiver.ReceivedStreamAudio;
                var watch = Stopwatch.StartNew();
                var last = receiver.ReadStreamPicture(false);
                int viewed = 0;
                long lastAt = 0, longestGap = 0;
                while (watch.ElapsedMilliseconds < 3000)
                {
                    if (receiver.ReadStreamPicture(false) is { } picture && !ReferenceEquals(last, picture))
                    {
                        longestGap = Math.Max(longestGap, watch.ElapsedMilliseconds - lastAt);
                        lastAt = watch.ElapsedMilliseconds;
                        last = picture;
                        viewed++;
                    }
                    await Task.Delay(2, ct);
                }
                longestGap = Math.Max(longestGap, watch.ElapsedMilliseconds - lastAt);
                Console.WriteLine(FormattableString.Invariant($"MEASURE sampled receiver {viewed / watch.Elapsed.TotalSeconds:F2} fps, longest gap {longestGap} ms"));
                Check(viewed > 0, "viewer froze after first frame");
                Check(receiver.ReceivedPackets > initialVoice && receiver.ReceivedStreamAudio > initialAudio, "H.264 and both audio routes");
                Check(receiver.SetStreamVolume(hostId, id, 17), "H.264 independent volume");
                await sender.StopRecording();
                var recorded = sender.ReadStream().Recording;
                Check(recorded is { Phase: RecordingPhase.Off, FileName: { } path } && File.Exists(Path.Combine(folder, path)), "AVC MKV");
                var metrics = sender.ReadStream().Metrics!;
                Console.WriteLine(FormattableString.Invariant(
                    $"MEASURE GPU synthetic {metrics.Width}x{metrics.Height}, target={rate / 1000}, fps={metrics.FramesPerSecond:F2}, Mbps={metrics.EncodedMbps:F2}, CPU={((process.TotalProcessorTime - cpu).TotalSeconds / clock.Elapsed.TotalSeconds):F2} cores, source={pattern.Frames}, recording={recorded!.FileName}"));
            }
            finally
            {
                await feedStop.CancelAsync();
                try { await feed; } catch (OperationCanceledException) when (feedStop.IsCancellationRequested) { }
                await receiver.StopWatching();
                await sender.StopStream();
            }
            Check(pattern.Disposed && sender.Broadcast == null, "hardware resource release");
        }
    }

    private sealed class GpuPattern : IGpuStreamSource
    {
        private readonly ID3D11Device device = D3D11.D3D11CreateDevice(DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, [FeatureLevel.Level_11_0]);
        internal int Frames { get; private set; }
        internal bool Disposed { get; private set; }
        public Action<string>? Trace => Console.WriteLine;

        public Task<GpuCaptureFrame> ReadGpuAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int current = Frames++;
            var texture = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, 2560, 1440, 1, 1, BindFlags.RenderTarget));
            var context = device.ImmediateContext;
            using var view = device.CreateRenderTargetView(texture);
            context.ClearRenderTargetView(view, new Color4((current % 16) / 15f, ((current / 16) % 16) / 15f,
                ((current / 256) % 16) / 15f, 1f));
            return Task.FromResult(new GpuCaptureFrame(texture, EmptyLease.Instance));
        }

        public Task<RawFrame> ReadAsync(CancellationToken ct) => throw new InvalidOperationException("Unexpected full readback");
        public ValueTask DisposeAsync() { device.Dispose(); Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class EmptyLease : IDisposable
    {
        internal static readonly EmptyLease Instance = new();
        public void Dispose() { }
    }

    private sealed class SingleFrameSource(Task wait) : IStreamSource
    {
        private bool sent;
        public async Task<RawFrame> ReadAsync(CancellationToken ct)
        {
            if (sent) await wait.WaitAsync(ct);
            sent = true;
            return new(320, 180, new byte[320 * 180 * 4]);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
