using System.Threading.Channels;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace Alo.Client.Services.Streaming;

internal sealed class CameraFrameSource(MediaCapture capture, MediaFrameReader reader) : IStreamSource
{
    private readonly Channel<byte> ready = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private int stopped;

    internal static async Task<IStreamSource> OpenAsync(MediaFrameSourceGroup group, CancellationToken ct)
    {
        var capture = new MediaCapture();
        CameraFrameSource? source = null;
        try
        {
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                SourceGroup = group,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly
            }).AsTask(ct);
            ct.ThrowIfCancellationRequested();
            var color = capture.FrameSources.Values.Where(value => value.Info.SourceKind == MediaFrameSourceKind.Color)
                .OrderBy(value => value.Info.MediaStreamType == MediaStreamType.VideoRecord ? 0 : 1)
                .FirstOrDefault() ?? throw new InvalidOperationException("Камера не предоставляет цветное видео.");
            var reader = await capture.CreateFrameReaderAsync(color, MediaEncodingSubtypes.Bgra8);
            source = new(capture, reader);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            reader.FrameArrived += source.FrameArrived;
            capture.Failed += source.CaptureFailed;
            if (await reader.StartAsync().AsTask(ct) != MediaFrameReaderStartStatus.Success)
                throw new InvalidOperationException("Не удалось запустить камеру.");
            ct.ThrowIfCancellationRequested();
            return source;
        }
        catch
        {
            if (source != null) await source.DisposeAsync();
            else capture.Dispose();
            throw;
        }
    }

    private void FrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args) => ready.Writer.TryWrite(0);
    private void CaptureFailed(MediaCapture sender, MediaCaptureFailedEventArgs args) => ready.Writer.TryComplete();

    public async Task<RawFrame> ReadAsync(CancellationToken ct)
    {
        while (await ready.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            ready.Reader.TryRead(out _);
            using var frame = reader.TryAcquireLatestFrame();
            using var bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (bitmap != null) return BitmapFrame.Copy(bitmap);
        }
        throw new InvalidOperationException("Камера отключилась.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        capture.Failed -= CaptureFailed;
        reader.FrameArrived -= FrameArrived;
        ready.Writer.TryComplete();
        try { await reader.StopAsync().AsTask().ConfigureAwait(false); }
        finally
        {
            try { reader.Dispose(); }
            finally { capture.Dispose(); }
        }
    }
}
