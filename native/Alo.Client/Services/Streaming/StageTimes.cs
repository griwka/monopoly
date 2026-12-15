using System.Diagnostics;

namespace Alo.Client.Services.Streaming;

// Single writer. Read after the corresponding capture or media worker has stopped.
internal sealed class StageTimes
{
    private readonly double[] recent = new double[512];
    private int count;
    private double sum;

    internal void End(long start)
    {
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        recent[count % recent.Length] = ms;
        count++;
        sum += ms;
    }

    public override string ToString()
    {
        int samples = Math.Min(count, recent.Length);
        if (samples == 0) return "samples=0";
        var sorted = recent[..samples];
        Array.Sort(sorted);
        return FormattableString.Invariant($"samples={count} avg={sum / count:F2}ms p95={sorted[(int)Math.Ceiling(samples * .95) - 1]:F2}ms");
    }
}
