using System.Collections.Immutable;
using System.Collections.Specialized;
using Alo.Client.Controls;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M08Tests
{
    internal static async Task Run(Func<string, Func<Task>, Task> check)
    {
        await check("M08 100 peers, one speaking change, stable rows and images", () =>
        {
            var state = Snapshot();
            var roster = new VoiceRowsProjection();
            roster.Apply(state);
            Require(roster.Items.Count == 101 && roster.Items[0].Visual.Self);
            roster.ApplyActivity(state, [state.Account!.SelfId]);
            Require(roster.Items[0].Visual is { Speaking: true, BrushKey: "AloGreen" });
            roster.ApplyActivity(state, []);
            Require(!roster.Items[0].Visual.Speaking);
            var original = roster.Items.ToArray();
            int structure = 0, rows = 0;
            ((INotifyCollectionChanged)roster.Items).CollectionChanged += (_, _) => structure++;
            foreach (var item in original) item.PropertyChanged += (_, _) => rows++;

            var peers = state.Voice.Peers.SetItem(42, state.Voice.Peers[42] with { Speaking = true });
            var next = state with { Voice = state.Voice with { Peers = peers } };
            roster.Apply(next);
            roster.Apply(next);
            Require(structure == 0 && rows == 1 && roster.Items.SequenceEqual(original));
            Require(original[43].Visual is { Speaking: true, Avatar: "astronaut", Frame: "comet", CanSetVolume: true });
            var unavailable = next with { Voice = next.Voice with
            { Peers = peers.SetItem(42, peers[42] with { Connection = "connecting", Avatar = "../other" }) } };
            roster.Apply(unavailable);
            Require(original[43].Visual is { Speaking: false, Avatar: null, CanSetVolume: false });
            Require(VoiceUiPolicy.SetLevel(next, original[43].Visual, 35) == null);
            return Task.CompletedTask;
        });

        await check("M08 coalesced snapshots preserve call and control cues once", () =>
        {
            var state = Snapshot();
            var edges = new VoiceSoundEdges();
            var dispatched = new Queue<Action>();
            AppSnapshot? rendered = null;
            VoiceCue[] accepted = [];
            using var pump = new LatestSnapshotPump(action => { dispatched.Enqueue(action); return true; }, edges.Accept,
                (snapshot, cues) => { rendered = snapshot; accepted = cues; });
            pump.Offer(state);
            var incoming = state with { Revision = 2, Call = new(-42, null, "Peer", CallPhase.Incoming, true) };
            pump.Offer(incoming);
            pump.Offer(incoming);
            var ended = state with { Revision = 3 };
            pump.Offer(ended);
            pump.Offer(state with { Revision = 4, Voice = state.Voice with { Muted = true } });
            Require(dispatched.Count == 1);
            dispatched.Dequeue()();
            Require(rendered?.Revision == 4 && accepted.Select(c => c.Id).SequenceEqual(["incoming-call", "call-ended", "mic-off"]));
            pump.Offer(state with { Revision = 5, AuthEpoch = 2 });
            pump.Dispose();
            dispatched.Dequeue()();
            Require(rendered?.Revision == 4);
            var longSession = new VoiceSoundEdges();
            longSession.Accept(state);
            for (int i = 1; i <= 270; i++)
            {
                long revision = i * 2;
                var ring = state with { Revision = revision, Call = new(-i, null, "Peer", CallPhase.Incoming, true) };
                Require(longSession.Accept(ring).Single().Id == "incoming-call");
                Require(longSession.Accept(state with { Revision = revision + 1 }).Single().Id == "call-ended");
            }
            return Task.CompletedTask;
        });
    }

    private static AppSnapshot Snapshot()
    {
        var peers = Enumerable.Range(1, 100).Select(n => new PeerSnapshot(n.ToString(), "Peer " + n,
            "astronaut", "comet", false, false, false, null, null, new(100, 100), "connected")).ToImmutableArray();
        return new(1, 1, AuthPhase.SignedIn, ConnectionPhase.Online,
            new("101", new("Self", null, null, null, null, null), true, null, null), [], [], null,
            ImmutableDictionary<ConversationKey, ImmutableArray<MessageSnapshot>>.Empty,
            new(VoicePhase.Connected, 1, new("1", "2"), false, false, peers,
                new(SharePhase.Off, null, null, null, null, null)),
            new(null, null, null, CallPhase.None, null), new(false, false, false, false, false, false, false, false, 100));
    }

    private static void Require(bool expected)
    {
        if (!expected) throw new InvalidOperationException("M08 projection or snapshot assertion failed.");
    }
}
