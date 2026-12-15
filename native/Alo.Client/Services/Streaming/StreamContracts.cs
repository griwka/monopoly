using Alo.Client.Models;

namespace Alo.Client.Services.Streaming;

public enum WatchPhase { Closed, WaitingFrame, Playing, Faulted }
public enum RecordingPhase { Off, Starting, Recording, Finalizing, Faulted }

public sealed record StreamMetrics(int Width, int Height, double FramesPerSecond, double EncodedMbps, double EgressMbps,
    int Subscriptions, string Codec = "VP8", string? EncoderNotice = null);
public sealed record WatchState(WatchPhase Phase, long Generation, string? Error = null);
public sealed record RecordState(RecordingPhase Phase, long Generation, TimeSpan Duration, string? FileName = null, string? Error = null);
internal sealed record StreamProfile(int Width, int Height, int Fps, uint TargetKbps, bool IncludeAudio,
    StreamEncoderMode Encoder = StreamEncoderMode.Auto, string? EncoderNotice = null);
internal sealed record RawFrame(int Width, int Height, byte[] Bgra);
internal sealed record EncodedUnit(bool Video, bool KeyFrame, long PtsMicroseconds, ReadOnlyMemory<byte> Payload);
internal sealed class HardwareStreamException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

internal interface IStreamSource : IAsyncDisposable
{
    Task<RawFrame> ReadAsync(CancellationToken ct);
}

// Command and picker share one lease. A rejected or obsolete command leaves it with the picker.
internal sealed class SourceLease(IStreamSource source) : IAsyncDisposable
{
    private IStreamSource? available = source;
    internal IStreamSource? Take() => Interlocked.Exchange(ref available, null);
    public ValueTask DisposeAsync() => Take()?.DisposeAsync() ?? ValueTask.CompletedTask;
}

