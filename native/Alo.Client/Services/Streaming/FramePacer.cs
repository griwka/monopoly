using System.Diagnostics;
namespace Alo.Client.Services.Streaming;
internal sealed class FramePacer(int fps)
{
    private readonly long origin=Stopwatch.GetTimestamp();
    private long index;
    private long? lastRtp;
    internal async Task WaitNextAsync(CancellationToken ct)
    {
        if(fps is not (30 or 60))throw new ArgumentOutOfRangeException(nameof(fps));
        while(true){ct.ThrowIfCancellationRequested();long elapsed=Stopwatch.GetTimestamp()-origin;
            long due=(long)Math.Ceiling(index*(double)Stopwatch.Frequency/fps);
            if(elapsed>=due){index=Math.Max(index+1,(long)(elapsed*(double)fps/Stopwatch.Frequency)+1);return;}
            await Task.Delay(TimeSpan.FromSeconds((due-elapsed)/(double)Stopwatch.Frequency),ct).ConfigureAwait(false);
        }
    }
    // Call once per frame actually sent; library SendVideo duration semantics must be checked.
    internal uint RtpDelta(long timestamp)
    {
        long ticks=(long)Math.Round((timestamp-origin)*90000d/Stopwatch.Frequency);
        long delta=lastRtp is long old? Math.Max(1,ticks-old):90000/fps;
        lastRtp=ticks;return checked((uint)delta);
    }
}
