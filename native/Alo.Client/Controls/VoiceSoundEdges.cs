using Alo.Client.Services.Streaming;
// One owner in existing M05/M07 sound path, not an additional subscription. Not compiled.
using Alo.Client.Models;
namespace Alo.Client.Controls;
internal sealed record VoiceCue(long Epoch, long Revision, string Id, long? RingKey = null);
internal sealed class VoiceSoundEdges
{
    private AppSnapshot? previous;
    private readonly HashSet<(long Key,string Cue)> callSeen = [];
    private bool groupConnected, groupRecovering;
    private readonly Queue<long> recentCalls = new();
    private const int MaxRecentCalls = 64;
    internal IReadOnlyList<VoiceCue> Accept(AppSnapshot next)
    {
        if (previous is { } p && next.Revision <= p.Revision) return [];
        var old = previous; previous = next;
        var output = new List<VoiceCue>(3);
        void Add(string id, long? key = null) => output.Add(new(next.AuthEpoch,next.Revision,id,key));
        void Call(string id,long key)
        {
            if (!recentCalls.Contains(key))
            {
                if (recentCalls.Count == MaxRecentCalls)
                {
                    var oldest = recentCalls.Dequeue();
                    callSeen.RemoveWhere(seen => seen.Key == oldest);
                }
                recentCalls.Enqueue(key);
            }
            if (callSeen.Add((key,id))) Add(id,key);
        }
        bool baseline = old == null || old.AuthEpoch != next.AuthEpoch || old.Auth != AuthPhase.SignedIn;
        if (baseline || next.Auth != AuthPhase.SignedIn)
        {
            callSeen.Clear(); recentCalls.Clear(); groupConnected = Group(next) && next.Voice.Phase == VoicePhase.Connected; groupRecovering = false;
            if (next.Auth == AuthPhase.SignedIn && next.Call.Phase == CallPhase.Incoming && next.Call.RingKey is < 0 and var incoming)
                Call("incoming-call",incoming);
            return output;
        }
        // Declined and terminal are mutually exclusive for a key on a single update.
        if (next.Declined is < 0 and var declined && !callSeen.Contains((declined,"call-ended"))) Call("call-declined",declined);
        if (old!.Call.RingKey is < 0 and var oldKey && old.Call.Phase is not (CallPhase.None or CallPhase.Ended) &&
            (next.Call.RingKey != oldKey || next.Call.Phase is CallPhase.None or CallPhase.Ended) &&
            !callSeen.Contains((oldKey,"call-declined")))
            Call("call-ended",oldKey); // M07 must guarantee authoritative terminal, not transient omission.
        if (next.Call.RingKey is < 0 and var key)
        {
            if (next.Call.Phase == CallPhase.Incoming) Call("incoming-call",key);
            if (next.Call.Phase == CallPhase.Outgoing) Call("outgoing-call",key);
            if (next.Call.Phase == CallPhase.Active) Call("call-connected",key);
        }
        if (Group(next) && next.Voice.Phase == VoicePhase.Reconnecting) groupRecovering = true;
        if (Group(next) && next.Voice.Phase == VoicePhase.Connected)
        {
            if (groupRecovering) Add("reconnected"); // shared arbiter suppress duplicate M05 network cue
            else if (!groupConnected || old.Voice.Room != next.Voice.Room) Add("voice-join");
            groupConnected = true; groupRecovering = false;
        }
        if (next.Voice.Phase == VoicePhase.Idle && groupConnected)
        { Add("voice-leave"); groupConnected = groupRecovering = false; }
        if (next.Voice.Room is { } && !Group(next)) groupConnected = groupRecovering = false;
        if (old.Voice.Generation == next.Voice.Generation && old.Voice.Room == next.Voice.Room &&
            old.Voice.Phase == VoicePhase.Connected && next.Voice.Phase == VoicePhase.Connected)
        {
            if (old.Voice.Muted is bool m && next.Voice.Muted is bool n && m != n) Add(n ? "mic-off" : "mic-on");
            if (old.Voice.Deafened is bool d && next.Voice.Deafened is bool e && d != e) Add(e ? "deafen-on" : "deafen-off");
        }
        var oldShare = old.Voice.Share;
        var share = next.Voice.Share;
        if (oldShare.BroadcastId == null && share.BroadcastId != null) Add("stream-start");
        if (oldShare.BroadcastId != null && share.BroadcastId == null) Add("stream-stop");
        if (oldShare.Recording?.Phase != RecordingPhase.Recording && share.Recording?.Phase == RecordingPhase.Recording)
            Add("record-start");
        if (oldShare.Recording is { Phase: RecordingPhase.Recording or RecordingPhase.Finalizing } &&
            share.Recording is { Phase: RecordingPhase.Off, FileName: not null }) Add("record-stop");
        if ((oldShare.Phase != SharePhase.Faulted && share.Phase == SharePhase.Faulted) ||
            (oldShare.Recording?.Phase != RecordingPhase.Faulted && share.Recording?.Phase == RecordingPhase.Faulted) ||
            (oldShare.Viewer?.Phase != WatchPhase.Faulted && share.Viewer?.Phase == WatchPhase.Faulted)) Add("error");
        return output;
    }
    private static bool Group(AppSnapshot s) => s.Voice.Room is { } room && long.TryParse(room.SpaceId,out var id) && id > 0;
}
