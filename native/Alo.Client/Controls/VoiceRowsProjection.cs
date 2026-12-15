using System.Collections.ObjectModel;
using System.Collections.Immutable;
using System.ComponentModel;
using Alo.Client.Models;
namespace Alo.Client.Controls;
public sealed class VoiceRowItem(VoiceRowVisual visual) : INotifyPropertyChanged
{
    public VoiceRowVisual Visual { get; private set; } = visual;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Update(VoiceRowVisual value)
    {
        if (Visual == value) return;
        Visual = value;
        PropertyChanged?.Invoke(this, new(nameof(Visual)));
    }
}
internal sealed class VoiceRowsProjection
{
    private readonly Dictionary<string,VoiceRowItem> byId = new(StringComparer.Ordinal);
    private readonly ObservableCollection<VoiceRowItem> items = [];
    internal ReadOnlyObservableCollection<VoiceRowItem> Items { get; }
    private VoiceRowStamp? stamp;
    private ImmutableArray<PeerSnapshot> rows;
    private AccountSnapshot? account;
    private (VoicePhase Phase, ConnectionPhase Network, double Max, bool? Mic, bool? Deaf, bool Sharing) state;
    private readonly Dictionary<string, PeerSnapshot> peers = new(StringComparer.Ordinal);
    internal VoiceRowsProjection() => Items = new(items);
    internal void Clear()
    {
        stamp = null;
        byId.Clear();
        peers.Clear();
        rows = default;
        account = null;
        if (items.Count != 0) items.Clear();
    }
    internal void ApplyActivity(AppSnapshot s, HashSet<string> speakers)
    {
        if (stamp is not { } key || key.Epoch != s.AuthEpoch || key.Generation != s.Voice.Generation ||
            key.Room != s.Voice.Room || s.Voice.Phase != VoicePhase.Connected) return;
        foreach (var item in items)
        {
            var row = item.Visual;
            bool speaking = speakers.Contains(row.Id) && row.Muted != true;
            if (row.Speaking == speaking) continue;
            var peer = peers[row.Id] with { Speaking = speaking };
            item.Update(VoiceRowVisual.From(s, peer, key));
        }
    }
    internal void Apply(AppSnapshot s)
    {
        if (s.Auth != AuthPhase.SignedIn || s.Voice.Room is not { } room || s.Voice.Phase == VoicePhase.Idle)
        { Clear(); return; }
        var key = new VoiceRowStamp(s.AuthEpoch, s.Voice.Generation, room);
        if (stamp != key) { Clear(); stamp = key; }
        var context = (s.Voice.Phase, s.Connection, s.Capabilities.MaxPeerVolume, s.Voice.Muted, s.Voice.Deafened, s.Voice.Share.BroadcastId != null);
        bool refresh = state != context || account != s.Account;
        if (!refresh && rows == s.Voice.Peers) return;
        rows = s.Voice.Peers;
        state = context;
        account = s.Account;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void ApplyPeer(PeerSnapshot peer)
        {
            if (string.IsNullOrEmpty(peer.Id) || !seen.Add(peer.Id)) return;
            if (!refresh && peers.TryGetValue(peer.Id, out var previous) && previous == peer) return;
            peers[peer.Id] = peer;
            var visual = VoiceRowVisual.From(s, peer, key);
            if (byId.TryGetValue(peer.Id, out var item)) item.Update(visual);
            else
            {
                item = new(visual);
                byId.Add(peer.Id, item);
                if (visual.Self) items.Insert(0, item);
                else items.Add(item);
            }
        }
        if (s.Voice.Phase == VoicePhase.Connected && s.Account is { } self)
            ApplyPeer(new(self.SelfId, self.Profile.Name, self.Profile.Avatar, self.Profile.Frame,
                s.Voice.Muted, s.Voice.Deafened, null, s.Voice.Share.BroadcastId != null, s.Voice.Share.BroadcastId, null, "connected"));
        foreach (var peer in s.Voice.Peers) ApplyPeer(peer);
        for (int i = items.Count - 1; i >= 0; --i)
            if (!seen.Contains(items[i].Visual.Id)) { byId.Remove(items[i].Visual.Id); peers.Remove(items[i].Visual.Id); items.RemoveAt(i); }
    }
}
