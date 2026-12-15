using System.Diagnostics;
using Alo.Client.Models;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace Alo.Client.Services.Streaming;

internal sealed class LiveStream
{
    private readonly IStreamSource source;
    private readonly StreamProfile profile;
    private readonly Func<LiveStream, byte[], uint, bool, int> sendVideo;
    private readonly Action<LiveStream, byte[]> sendAudio;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task run;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly object recordSync = new();
    private readonly bool captureAudio;
    private RecordingSession? recorder;
    private RawFrame? dimensions;
    private RawFrame? preview;
    private byte[]? avcConfiguration;
    private byte[]? sps, pps;
    private StreamMetrics? metrics;
    private long lastFrameAt = -1;
    private string? error;
    private int keyFrame = 1;
    private long audioNext;

    internal LiveStream(IStreamSource source, StreamProfile profile, Func<LiveStream, byte[], uint, bool, int> sendVideo,
        Action<LiveStream, byte[]> sendAudio, bool captureAudio = true)
    {
        this.source = source;
        this.profile = profile;
        this.sendVideo = sendVideo;
        this.sendAudio = sendAudio;
        this.captureAudio = captureAudio;
        run = Task.Run(Run);
    }

    internal string Id { get; } = Guid.NewGuid().ToString("N");
    internal Task Ready => prepared.Task;
    internal StreamMetrics? Metrics
    {
        get
        {
            var value = Volatile.Read(ref metrics);
            return value != null && elapsed.ElapsedMilliseconds - Interlocked.Read(ref lastFrameAt) >= 1500
                ? value with { FramesPerSecond = 0, EncodedMbps = 0, EgressMbps = 0 }
                : value;
        }
    }
    internal RawFrame? Preview => Volatile.Read(ref preview);
    internal string? Error => Volatile.Read(ref error);
    internal bool IsComplete => run.IsCompleted;
    internal bool IncludeAudio => profile.IncludeAudio;
    internal bool IsAvc => Volatile.Read(ref avcConfiguration) != null;
    internal RecordState? Recording => Volatile.Read(ref recorder)?.ReadState();

    internal void Enable() => committed.TrySetResult();
    internal void RequestKeyFrame() => Interlocked.Exchange(ref keyFrame, 1);
    internal void Cancel()
    {
        if (!run.IsCompleted) _ = stop.CancelAsync();
    }

    internal Task StopAsync()
    {
        Cancel();
        return run;
    }

    internal async Task StartRecording(string folder, long generation, CancellationToken ct)
    {
        RecordingSession writer;
        lock (recordSync)
        {
            if (!committed.Task.IsCompletedSuccessfully || stop.IsCancellationRequested || dimensions is not { } frame ||
                recorder is { IsComplete: false }) throw new InvalidOperationException("Запись сейчас недоступна.");
            Volatile.Write(ref recorder, writer = new(folder, frame, profile.IncludeAudio, generation, avcConfiguration));
            RequestKeyFrame();
        }
        try { await writer.Ready.WaitAsync(TimeSpan.FromSeconds(6), ct).ConfigureAwait(false); }
        catch
        {
            await writer.StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal Task StopRecording() => Volatile.Read(ref recorder)?.StopAsync() ?? Task.CompletedTask;

    private async Task Run()
    {
        var ct = stop.Token;
        GameAudio? audio = null;
        MediaWorker? mediaWorker = null;
        HardwareStreamEncoder? hardware = null;
        VpxVideoEncoder? software = null;
        Task<GpuCaptureFrame>? pendingGpu = null;
        Task<RawFrame>? pendingRaw = null;
        string? notice = profile.EncoderNotice;
        try
        {
            var gpu = source as IGpuStreamSource;
            if (profile.Encoder != StreamEncoderMode.Software && gpu != null)
            {
                try
                {
                    using var frame = await gpu.ReadGpuAsync(ct).ConfigureAwait(false);
                    mediaWorker = new();
                    hardware = mediaWorker.Run(() => new HardwareStreamEncoder(frame.Texture, profile, gpu.Trace));
                    var first = AvcFraming.SplitAnnexB(mediaWorker.Run(() => hardware.Encode(frame.Texture, true, ct)));
                    sps = first.FirstOrDefault(nal => (nal[0] & 31) == 7);
                    pps = first.FirstOrDefault(nal => (nal[0] & 31) == 8);
                    if (sps == null || pps == null || !AvcFraming.IsIdr(first))
                        throw new InvalidDataException("Кодировщик H.264 не отдал стартовый кадр с параметрами.");
                    Volatile.Write(ref preview, mediaWorker.Run(() => hardware.Preview(frame.Texture)));
                    dimensions = new(hardware.Width, hardware.Height, []);
                    Volatile.Write(ref avcConfiguration, AvcFraming.BuildAvcC(sps, pps));
                }
                catch (Exception ex) when (profile.Encoder == StreamEncoderMode.Auto && !ct.IsCancellationRequested &&
                    ex is not OutOfMemoryException)
                {
                    DisposeHardware(mediaWorker, hardware);
                    hardware = null;
                    mediaWorker = null;
                    notice = $"Аппаратный H.264 недоступен (0x{ex.HResult:X8}). Используется VP8.";
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    throw new HardwareStreamException($"H.264 не запустился (0x{ex.HResult:X8}). Проверьте драйвер или выберите Software · VP8.", ex);
                }
            }
            else if (profile.Encoder == StreamEncoderMode.Hardware)
                throw new HardwareStreamException("Для этого источника аппаратное кодирование недоступно. Выберите Auto или Software.");
            else if (profile.Encoder == StreamEncoderMode.Auto)
                notice ??= "Этот источник использует программный VP8.";

            if (hardware == null)
            {
                var input = await source.ReadAsync(ct).ConfigureAwait(false);
                var (w, h) = StreamPolicy.FitEven(input.Width, input.Height, profile.Width, profile.Height);
                dimensions = new(w, h, new byte[checked(w * h * 4)]);
                software = new VpxVideoEncoder { TargetKbps = profile.TargetKbps };
                var first = Encode(software, input, dimensions, force: true);
                if (first == null || !StreamPolicy.IsVp8KeyFrame(first))
                    throw new InvalidOperationException("Не удалось подготовить первый кадр VP8.");
                Volatile.Write(ref preview, Thumbnail(input));
            }
            int width = dimensions!.Width, height = dimensions.Height;
            string codec = hardware == null ? "VP8" : "H.264";
            if (profile.IncludeAudio && captureAudio) audio = new GameAudio(SubmitAudio, AudioFailed);
            Volatile.Write(ref metrics, new StreamMetrics(width, height, 0, 0, 0, 0, codec, notice));
            prepared.TrySetResult();
            await committed.Task.WaitAsync(ct).ConfigureAwait(false);

            var pace = new FramePacer(profile.Fps);
            long lastStats = elapsed.ElapsedMilliseconds, lastPreview = lastStats, lastKey = lastStats;
            int frames = 0, viewers = 0;
            long total = 0, egress = 0;
            while (!ct.IsCancellationRequested)
            {
                if (hardware != null) pendingGpu = gpu!.ReadGpuAsync(ct);
                else pendingRaw = source.ReadAsync(ct);
                await pace.WaitNextAsync(ct).ConfigureAwait(false);
                byte[]? encoded;
                bool isKey;
                long now;
                List<byte[]>? nals = null;
                if (hardware != null)
                {
                    using var frame = await pendingGpu!.ConfigureAwait(false);
                    pendingGpu = null;
                    now = elapsed.ElapsedMilliseconds;
                    bool force = TakeKey(now, lastKey);
                    nals = AvcFraming.SplitAnnexB(mediaWorker!.Run(() => hardware.Encode(frame.Texture, force, ct)));
                    isKey = AvcFraming.IsIdr(nals);
                    if (isKey)
                    {
                        if (!nals.Any(nal => (nal[0] & 31) == 8)) nals.Insert(0, pps!);
                        if (!nals.Any(nal => (nal[0] & 31) == 7)) nals.Insert(0, sps!);
                    }
                    encoded = AvcFraming.ToAnnexB(nals);
                    if (now - lastPreview >= 60)
                    {
                        Volatile.Write(ref preview, mediaWorker.Run(() => hardware.Preview(frame.Texture)));
                        lastPreview = now;
                    }
                }
                else
                {
                    var raw = await pendingRaw!.ConfigureAwait(false);
                    pendingRaw = null;
                    now = elapsed.ElapsedMilliseconds;
                    encoded = Encode(software!, raw, dimensions, TakeKey(now, lastKey));
                    isKey = encoded != null && StreamPolicy.IsVp8KeyFrame(encoded);
                    if (now - lastPreview >= 60)
                    {
                        Volatile.Write(ref preview, Thumbnail(raw));
                        lastPreview = now;
                    }
                }
                if (encoded is { Length: > 0 })
                {
                    Interlocked.Exchange(ref lastFrameAt, now);
                    if (isKey) lastKey = now;
                    viewers = sendVideo(this, encoded, pace.RtpDelta(Stopwatch.GetTimestamp()), isKey);
                    if (Volatile.Read(ref recorder) is { } recording && !recording.IsComplete)
                        recording.Add(new(true, isKey, Timestamp(), nals == null ? encoded : AvcFraming.ToLengthPrefixed(nals)));
                    frames++;
                    total += encoded.Length;
                    egress += (long)encoded.Length * viewers;
                }
                if (now - lastStats >= 1000)
                {
                    var seconds = (now - lastStats) / 1000d;
                    Volatile.Write(ref metrics, new StreamMetrics(width, height, frames / seconds,
                        StreamPolicy.PayloadMbps(total, seconds), StreamPolicy.PayloadMbps(egress, seconds), viewers, codec, notice));
                    lastStats = now;
                    frames = 0;
                    total = egress = 0;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { prepared.TrySetCanceled(ct); }
        catch (Exception ex)
        {
            if (IsAvc && Environment.GetEnvironmentVariable("ALO_M09P_TEST_DIR") != null) Console.Error.WriteLine(ex);
            Volatile.Write(ref error, IsAvc ? $"Трансляция H.264 прервана (0x{ex.HResult:X8}). Можно выбрать Software · VP8."
                : "Трансляция прервана. Проверьте выбранный источник или звук.");
            prepared.TrySetException(ex);
        }
        finally
        {
            stop.Cancel();
            if (pendingGpu != null)
                try { (await pendingGpu.ConfigureAwait(false)).Dispose(); } catch { }
            if (pendingRaw != null)
                try { await pendingRaw.ConfigureAwait(false); } catch { }
            try { audio?.Dispose(); } catch { }
            software?.Dispose();
            DisposeHardware(mediaWorker, hardware);
            await StopRecording().ConfigureAwait(false);
            try { await source.DisposeAsync().ConfigureAwait(false); }
            catch { Volatile.Write(ref error, "Не удалось освободить источник трансляции."); }
            Volatile.Write(ref preview, null);
        }
    }

    private bool TakeKey(long now, long lastKey) => Interlocked.Exchange(ref keyFrame, 0) != 0 || now - lastKey >= 2000;

    private static void DisposeHardware(MediaWorker? worker, HardwareStreamEncoder? encoder)
    {
        if (worker == null) return;
        try { if (encoder != null) worker.Run(() => { encoder.Dispose(); return true; }); }
        catch (SharpGen.Runtime.SharpGenException) { }
        finally { worker.Dispose(); }
    }

    private long Timestamp() => (long)(elapsed.ElapsedTicks * (1_000_000d / Stopwatch.Frequency));

    internal void SubmitAudio(byte[] packet)
    {
        if (!committed.Task.IsCompletedSuccessfully || stop.IsCancellationRequested) return;
        long now = Timestamp();
        if (audioNext == 0 || Math.Abs(audioNext - now) > 200_000) audioNext = now;
        Volatile.Read(ref recorder)?.Add(new(false, true, audioNext, packet));
        audioNext += 20_000;
        sendAudio(this, packet);
    }

    private void AudioFailed()
    {
        Volatile.Write(ref error, "Устройство системного звука отключилось.");
        stop.Cancel();
    }

    private static byte[]? Encode(VpxVideoEncoder encoder, RawFrame input, RawFrame output, bool force)
    {
        if (force) encoder.ForceKeyFrame();
        byte[] pixels = input.Bgra;
        if (input.Width != output.Width || input.Height != output.Height)
        {
            Scale(input, output);
            pixels = output.Bgra;
        }
        return encoder.EncodeVideo(output.Width, output.Height, pixels, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP8);
    }

    internal static RawFrame Thumbnail(RawFrame input)
    {
        var (w, h) = StreamPolicy.FitEven(input.Width, input.Height, 480, 270);
        var thumbnail = new RawFrame(w, h, new byte[w * h * 4]);
        Scale(input, thumbnail);
        for (int i = 3; i < thumbnail.Bgra.Length; i += 4) thumbnail.Bgra[i] = 255;
        return thumbnail;
    }

    private static void Scale(RawFrame input, RawFrame output)
    {
        if (input.Width == output.Width && input.Height == output.Height)
        {
            input.Bgra.AsSpan().CopyTo(output.Bgra);
            return;
        }

        var source = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(input.Bgra);
        var target = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(output.Bgra);
        for (int y = 0; y < output.Height; y++)
        {
            int row = y * input.Height / output.Height * input.Width;
            int offset = y * output.Width;
            for (int x = 0; x < output.Width; x++)
                target[offset + x] = source[row + x * input.Width / output.Width];
        }
    }
}
