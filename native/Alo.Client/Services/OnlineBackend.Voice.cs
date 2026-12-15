using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Alo.Client.Models;

namespace Alo.Client.Services;

internal sealed partial class OnlineBackend
{
    private VoiceStamp? voiceReservation;

    internal void ReserveVoice(VoiceStamp stamp)
    {
        lock (voiceSync)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            CompleteVoice();
            voiceReservation = stamp;
        }
    }

    internal void RetireVoice(VoiceStamp stamp)
    {
        lock (voiceSync)
        {
            if (voiceReservation != stamp) return;
            voiceReservation = null;
            CompleteVoice();
        }
    }

    internal sealed record JoinedVoice(JsonElement Ice, ChannelReader<VoiceTransportUpdate> Reader);

    internal Task<JoinedVoice> JoinVoiceAsync(VoiceStamp stamp, int self, string? expectedSource,
        Action<string> confirmSource, CancellationToken ct)
        => gate.RunAsync(async token =>
        {
            var (sid, rid) = VoicePolicy.ParseRoom(stamp.Room);
            CheckReservation(stamp);
            if (expectedSource != null)
            {
                var state = (await ReadState(stamp.Room.SpaceId, null, token).ConfigureAwait(false))!.Value;
                var presence = VoicePolicy.FindSelf(ProjectVoiceState(state, stamp.Room.SpaceId), self, sid);
                if (presence == null || presence.Value.Room != rid || presence.Value.Source != expectedSource)
                    throw new VoiceOwnershipException();
            }
            CheckReservation(stamp);
            var response = await Call("voice", new { sid, rid }, token).ConfigureAwait(false);
            if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("iceServers", out var ice) || !ValidIce(ice))
                throw new JsonException("Invalid ICE configuration.");
            // The voice response contains ICE configuration only. Confirm and retain the new
            // server session before returning so an immediate close can clean up its own join.
            var stateAfterJoin = (await ReadState(stamp.Room.SpaceId, null, token).ConfigureAwait(false))!.Value;
            var packet = ProjectVoiceState(stateAfterJoin, stamp.Room.SpaceId);
            var own = VoicePolicy.FindSelf(packet, self, sid);
            if (own is not { } joined || joined.Room != rid || joined.Source == expectedSource)
                throw new VoiceOwnershipException();
            confirmSource(joined.Source);
            lock (voiceSync)
            {
                CheckReservation(stamp);
                voice = NewVoiceRoute(stamp.Room, stamp.Generation, strict: true);
                voice.Updates.Writer.TryWrite(new(stamp.Room, stamp.Generation, packet, RecoveryRequired: false));
                return new JoinedVoice(ice, voice.Updates.Reader);
            }
        }, ct);

    // Use the existing serialized state route: reading /state drains pending signals.
    internal Task RefreshVoiceAsync(VoiceStamp stamp, CancellationToken ct) =>
        gate.RunAsync(async token =>
        {
            CheckVoiceRoute(stamp);
            return await ReadState(stamp.Room.SpaceId, null, token, stamp.Generation).ConfigureAwait(false);
        }, ct);

    private void CheckReservation(VoiceStamp stamp)
    {
        lock (voiceSync)
            if (closing || voiceReservation != stamp) throw new OperationCanceledException("Voice route changed.");
    }

    internal void CheckVoiceRoute(VoiceStamp stamp)
    {
        lock (voiceSync)
        {
            CheckReservation(stamp);
            if (voice is not { Faulted: false }) throw new JsonException("Voice route lost its state.");
        }
    }

    internal Task SendVoiceSignalAsync(VoiceStamp stamp, OutboundVoiceSignal signal, Func<bool> isCurrentLink, CancellationToken ct)
        => gate.RunAsync(async token =>
        {
            var (sid, _) = VoicePolicy.ParseRoom(stamp.Room);
            CheckVoiceRoute(stamp);
            if (!isCurrentLink()) return false;
            if (signal.Peer <= 0 || signal.Source.Length is 0 or > 128 || signal.Target.Length is 0 or > 128)
                throw new JsonException("Invalid voice endpoint.");
            var body = JsonSerializer.SerializeToElement(new
            {
                sid, peer = signal.Peer, source = signal.Source, target = signal.Target, payload = signal.Payload
            });
            if (Encoding.UTF8.GetByteCount(body.GetRawText()) > 65_536) throw new JsonException("Voice signal too large.");
            await Call("signal", body, token).ConfigureAwait(false);
            return true;
        }, ct);

    internal Task ReleaseVoiceAsync(VoiceStamp stamp, int self, string source, CancellationToken ct)
        => gate.RunAsync(async token =>
        {
            var (sid, rid) = VoicePolicy.ParseRoom(stamp.Room);
            var state = (await ReadState(stamp.Room.SpaceId, null, token).ConfigureAwait(false))!.Value;
            if (VoicePolicy.FindSelf(ProjectVoiceState(state, stamp.Room.SpaceId), self, sid) != (rid, source)) return false;
            await Call("voice", new { sid, rid = (long?)null }, token).ConfigureAwait(false);
            return true;
        }, ct);

    internal Task<CallSnapshot> CallControlAsync(string action, long value, CancellationToken ct)
        => gate.RunAsync(async token =>
        {
            if (action == "dial" ? value <= 0 : action is not ("answer" or "hangup") || value >= 0)
                throw new ArgumentException("Некорректный вызов.");
            object data = action == "dial" ? new { peer = value } : new { key = value };
            var response = await Call(action, data, token).ConfigureAwait(false);
            var result = ApiProjection.ReadRing(new(0, 0, 0, null, null, null), response).Call!;
            if (action == "dial" && result.Phase != CallPhase.Outgoing ||
                action == "answer" && (result.RingKey != value || result.Phase != CallPhase.Connecting) ||
                action == "hangup" && result.Phase != CallPhase.None)
                throw new JsonException("Invalid call control response.");
            return result;
        }, ct);

    private static JsonElement ProjectVoiceState(JsonElement state, string spaceId)
    {
        long sid = VoicePolicy.ParseId(spaceId);
        ApiProjection.ValidateVoiceState(state);
        var people = state.GetProperty("people");
        var signals = state.GetProperty("signals");
        if (people.GetArrayLength() > 256 || signals.GetArrayLength() > 256 ||
            Encoding.UTF8.GetByteCount(people.GetRawText()) + Encoding.UTF8.GetByteCount(signals.GetRawText()) > 512 * 1024)
            throw new JsonException("Voice packet exceeds its size limit.");

        var ids = new HashSet<int>();
        foreach (var person in people.EnumerateArray())
        {
            if (person.ValueKind != JsonValueKind.Object || !person.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int peer) || peer <= 0 || !ids.Add(peer)
                || !person.TryGetProperty("sid", out var space) || space.ValueKind != JsonValueKind.Number
                || !space.TryGetInt64(out long actual) || actual != sid
                || !person.TryGetProperty("rid", out var room) || room.ValueKind != JsonValueKind.Number
                || !room.TryGetInt64(out long rid) || (sid > 0 ? rid <= 0 : rid != sid)
                || !HasString(person, "session", 128) || !HasString(person, "name", 256))
                throw new JsonException("Invalid voice participant.");
        }
        foreach (var signal in signals.EnumerateArray())
        {
            if (signal.ValueKind != JsonValueKind.Object || !signal.TryGetProperty("peer", out var id)
                || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int peer) || peer <= 0
                || !HasString(signal, "source", 128)
                || !signal.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                throw new JsonException("Invalid voice signal.");
            var hasDescription = payload.TryGetProperty("description", out var description);
            var hasCandidate = payload.TryGetProperty("candidate", out var candidate);
            if (hasDescription == hasCandidate || (hasDescription ?
                description.ValueKind != JsonValueKind.Object || !HasString(description, "type", 6)
                    || description.GetProperty("type").GetString() is not ("offer" or "answer")
                    || !HasString(description, "sdp", 60_000)
                : candidate.ValueKind != JsonValueKind.Object || !HasString(candidate, "candidate", 4096)
                    || candidate.TryGetProperty("sdpMid", out var mid)
                        && mid.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
                    || candidate.TryGetProperty("sdpMLineIndex", out var index)
                        && (index.ValueKind != JsonValueKind.Number || !index.TryGetUInt16(out _))))
                throw new JsonException("Invalid voice payload.");
        }
        // Detach voice traffic from message history carried by the same state response.
        return JsonSerializer.SerializeToElement(new { people, signals });
    }

    private static bool HasString(JsonElement obj, string field, int maximum) =>
        obj.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text && text.Length <= maximum;

    private static bool ValidIce(JsonElement ice)
    {
        if (ice.ValueKind != JsonValueKind.Array || ice.GetArrayLength() > 16 ||
            Encoding.UTF8.GetByteCount(ice.GetRawText()) > 16_384) return false;
        foreach (var entry in ice.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("urls", out var urls)) return false;
            if (urls.ValueKind == JsonValueKind.Array)
            {
                if (urls.GetArrayLength() is 0 or > 16 || urls.EnumerateArray().Any(url => !ValidIceUrl(url))) return false;
            }
            else if (!ValidIceUrl(urls)) return false;
            if (entry.TryGetProperty("username", out var user) && user.ValueKind != JsonValueKind.String ||
                entry.TryGetProperty("credential", out var credential) && credential.ValueKind != JsonValueKind.String) return false;
        }
        return true;
    }

    private static bool ValidIceUrl(JsonElement url) => url.ValueKind == JsonValueKind.String &&
        url.GetString() is { Length: > 0 and <= 1024 } value &&
        (value.StartsWith("stun:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("stuns:", StringComparison.OrdinalIgnoreCase)
         || value.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("turns:", StringComparison.OrdinalIgnoreCase));
}

internal sealed class VoiceOwnershipException : Exception;
