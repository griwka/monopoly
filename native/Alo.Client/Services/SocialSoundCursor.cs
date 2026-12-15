using Alo.Client.Models;

namespace Alo.Client.Services;

internal sealed class SocialSoundCursor
{
    private long epoch = -1;
    private long revision = -1;
    private long? newestDirect;
    private readonly HashSet<string> requests = new(StringComparer.Ordinal);
    private bool requestsLoaded;
    private readonly Dictionary<ConversationKey, long> channelHighs = new();
    private ConversationKey? channel;
    private bool channelConfirmed;
    private bool hadOnline;
    private bool lost;

    internal string? Observe(AppSnapshot snapshot)
    {
        if (snapshot.AuthEpoch < epoch || (snapshot.AuthEpoch == epoch && snapshot.Revision <= revision))
            return null;
        if (snapshot.AuthEpoch != epoch)
        {
            epoch = snapshot.AuthEpoch;
            newestDirect = null;
            requests.Clear();
            requestsLoaded = false;
            channelHighs.Clear();
            channel = null;
            channelConfirmed = false;
            hadOnline = lost = false;
        }
        revision = snapshot.Revision;
        if (snapshot.Auth != AuthPhase.SignedIn) return null;
        var selected = snapshot.Selected is { Kind: ConversationKind.Channel } key ? key : (ConversationKey?)null;
        if (selected != channel || !snapshot.SelectedHistoryConfirmed) channelConfirmed = false;
        channel = selected;
        if (snapshot.Connection != ConnectionPhase.Online)
        {
            if (!hadOnline || snapshot.Connection != ConnectionPhase.Offline || lost) return null;
            lost = true;
            return "connection-lost";
        }

        bool restored = lost;
        lost = false;
        hadOnline = true;
        bool friend = false, dm = false, incoming = false;
        if (snapshot.FriendRequests is { } ids)
        {
            foreach (var id in ids)
                if (requests.Add(id) && requestsLoaded) friend = true;
            requestsLoaded = true;
        }
        if (snapshot.UnreadDirect.HasValue)
        {
            long latest = Number(snapshot.LatestDirectId);
            dm = newestDirect.HasValue && latest > newestDirect.Value;
            newestDirect = Math.Max(newestDirect ?? 0, latest);
        }
        if (snapshot.SelectedHistoryConfirmed && channel is { } conversation &&
            snapshot.Histories.TryGetValue(conversation, out var history))
        {
            bool known = channelHighs.TryGetValue(conversation, out long high);
            // Deletion and SQLite ID reuse cannot lower the cursor or replay an old event.
            foreach (var message in history)
            {
                long id = Number(message.Key.Id);
                if (known && channelConfirmed && id > high && message.AuthorId != snapshot.Account?.SelfId)
                    incoming = true;
            }
            channelHighs[conversation] = Math.Max(high, history.Select(message => Number(message.Key.Id)).DefaultIfEmpty().Max());
            channelConfirmed = true;
        }
        if (restored) return "reconnected";
        if (snapshot.Account?.ServerStatus == "Не беспокоить") return null;
        return friend ? "friend-request" : dm ? "dm" : incoming ? "message-in" : null;
    }

    private static long Number(string? id) => long.TryParse(id, out long value) && value > 0 ? value : 0;
}
