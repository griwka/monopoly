using Alo.Client.Models;

namespace Alo.Client.Controls;

internal sealed class LatestSnapshotPump(
    Func<Action, bool> enqueue, Func<AppSnapshot, IEnumerable<VoiceCue>> collect,
    Action<AppSnapshot, VoiceCue[]> render) : IDisposable
{
    private readonly object gate = new();
    private readonly List<VoiceCue> cues = [];
    private AppSnapshot? pending;
    private bool scheduled, closed;
    private long highest = -1, epoch = -1;

    public void Offer(AppSnapshot value)
    {
        lock (gate)
        {
            if (closed || value.Revision <= highest) return;
            highest = value.Revision;
            if (epoch != value.AuthEpoch)
            {
                epoch = value.AuthEpoch;
                cues.Clear();
            }
            foreach (var cue in collect(value))
            {
                if (cues.Count == 32)
                {
                    int replace = cues.FindIndex(item => item.RingKey == null);
                    if (replace < 0 && cue.RingKey == null) continue;
                    cues.RemoveAt(Math.Max(0, replace));
                }
                cues.Add(cue);
            }
            pending = value;
            if (scheduled) return;
            scheduled = true;
        }
        if (!enqueue(Drain)) Dispose();
    }

    private void Drain()
    {
        AppSnapshot? next;
        VoiceCue[] accepted;
        lock (gate)
        {
            if (closed) return;
            next = pending;
            accepted = cues.ToArray();
            pending = null;
            cues.Clear();
            scheduled = false;
        }
        if (next != null) render(next, accepted);
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            pending = null;
            cues.Clear();
        }
    }
}
