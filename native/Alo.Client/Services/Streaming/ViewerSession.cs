using System.Diagnostics;
using System.Threading.Channels;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace Alo.Client.Services.Streaming;

internal sealed class ViewerSession(int peer, string broadcast, long generation, bool strict,
    Action<VideoSample>? legacy = null, bool avc = false)
{
    private readonly Channel<byte[]> queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
    { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true });
    private readonly Stopwatch started = Stopwatch.StartNew();
    private Task? worker;
    private RawFrame? frame;
    private bool keyRequired = true;
    private long nextRequest = 250;

    // Data-channel authorization can arrive just after the first video packet.
    // Ask for another key frame instead of freezing until the next regular one.
    internal bool RetryKeyFrame()
    {
        long now = started.ElapsedMilliseconds;
        if (!strict || !videoFloor.HasValue || closed || Failed || !keyRequired || now < nextRequest) return false;
        nextRequest = now + 800;
        return true;
    }
    private uint? videoFloor, audioFloor;
    private volatile bool closed, failed;

    internal int Peer { get; } = peer;
    internal string Broadcast { get; } = broadcast;
    internal long Generation { get; } = generation;
    internal string RequestId { get; } = Guid.NewGuid().ToString("N");
    internal RawFrame? Frame => Volatile.Read(ref frame);
    internal bool Strict => strict;
    internal bool IsAvc => avc;
    internal bool Failed => failed || !closed && Frame == null && started.Elapsed > TimeSpan.FromSeconds(12);
    internal bool CanHear(uint timestamp) => !closed && !failed && Frame != null && (!strict || AtOrAfter(timestamp, audioFloor));
    internal WatchState State => new(Failed ? WatchPhase.Faulted : closed ? WatchPhase.Closed :
        Frame == null ? WatchPhase.WaitingFrame : WatchPhase.Playing, Generation,
        Failed ? "Кадры трансляции не поступают. Откройте просмотр снова." : null);

    internal static bool AtOrAfter(uint timestamp, uint? floor) => floor is uint value && unchecked((int)(timestamp - value)) >= 0;

    // These ingress methods run under the link's callback fence.
    internal void Authorize(uint video, uint? audio)
    {
        if (closed || videoFloor.HasValue) return;
        videoFloor = video;
        audioFloor = audio;
    }

    internal void Add(uint timestamp, byte[] payload)
    {
        if (closed || Failed || payload.Length == 0 || payload.Length > 8 * 1024 * 1024 ||
            strict && !AtOrAfter(timestamp, videoFloor)) return;
        if (strict) videoFloor = timestamp;
        bool key;
        if (avc)
        {
            try { key = AvcFraming.IsIdr(AvcFraming.SplitAnnexB(payload)); }
            catch (InvalidDataException) { return; }
        }
        else key = StreamPolicy.IsVp8KeyFrame(payload);
        if (!avc && key && (((payload[7] << 8 | payload[6]) & 0x3fff) > 4096 ||
            ((payload[9] << 8 | payload[8]) & 0x3fff) > 2160)) return;
        if (keyRequired && !key) return;
        if (!queue.Writer.TryWrite(payload))
        {
            keyRequired = true;
            return;
        }
        keyRequired = false;
        worker ??= Task.Run(Decode);
    }

    internal Task StopAsync()
    {
        closed = true;
        queue.Writer.TryComplete();
        Volatile.Write(ref frame, null);
        return worker ?? Task.CompletedTask;
    }

    private async Task Decode()
    {
        try
        {
            using var mediaWorker = avc ? new MediaWorker() : null;
            int skipped = 0;
            var avcDecoder = mediaWorker?.Run(() => new MfAvcDecoder());
            using var decoder = avc ? null : new VpxVideoEncoder();
            try
            {
                await foreach (var payload in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    if (closed) break;
                    if (avcDecoder != null)
                    {
                        // Keep decoder references in order. Skip stale color conversions, never all presentation.
                        bool present = Frame == null || skipped >= 2 || !queue.Reader.TryPeek(out _);
                        skipped = present ? 0 : skipped + 1;
                        if (mediaWorker!.Run(() => avcDecoder.Decode(payload, present)) is not { } decoded || closed) continue;
                        if (legacy == null) Volatile.Write(ref frame, decoded);
                        else
                        {
                            var bgr = new byte[decoded.Width * decoded.Height * 3];
                            for (int src = 0, dest = 0; dest < bgr.Length; src += 4, dest += 3)
                                decoded.Bgra.AsSpan(src, 3).CopyTo(bgr.AsSpan(dest, 3));
                            legacy(new VideoSample { Width = (uint)decoded.Width, Height = (uint)decoded.Height, Sample = bgr });
                            if (!closed && Frame == null) Volatile.Write(ref frame, new(decoded.Width, decoded.Height, []));
                        }
                        continue;
                    }
                    foreach (var decoded in decoder!.DecodeVideo(payload, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP8))
                    {
                        if (closed) return;
                        if (decoded.Width is 0 or > 4096 || decoded.Height is 0 or > 2160) continue;
                        if (legacy != null)
                        {
                            legacy(decoded);
                            if (!closed && Frame == null)
                                Volatile.Write(ref frame, new((int)decoded.Width, (int)decoded.Height, []));
                            continue;
                        }
                        int width = (int)decoded.Width, height = (int)decoded.Height;
                        var pixels = new byte[width * height * 4];
                        int stride = decoded.Sample.Length / height;
                        if (stride < width * 3) continue;
                        for (int y = 0; y < height; y++)
                        for (int x = 0; x < width; x++)
                        {
                            int src = y * stride + x * 3, dst = (y * width + x) * 4;
                            pixels[dst] = decoded.Sample[src];
                            pixels[dst + 1] = decoded.Sample[src + 1];
                            pixels[dst + 2] = decoded.Sample[src + 2];
                            pixels[dst + 3] = 255;
                        }
                        if (!closed) Volatile.Write(ref frame, new(width, height, pixels));
                    }
                }
            }
            finally
            {
                if (avcDecoder != null) mediaWorker!.Run(() => { avcDecoder.Dispose(); return true; });
            }
        }
        catch (Exception error)
        {
            if (Environment.GetEnvironmentVariable("ALO_M09P_TEST_DIR") != null) Console.Error.WriteLine(error);
            failed = true;
            Volatile.Write(ref frame, null);
        }
    }
}
