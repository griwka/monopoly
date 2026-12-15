using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Alo.Client.Models;

namespace Alo.Client.Services;

internal readonly record struct VoiceStamp(long Epoch, long Generation, VoiceRoomKey Room);
internal sealed record OutboundVoiceSignal(int Peer, string Source, string Target, object Payload);
internal sealed record VoiceJoinOptions(int Self, long Space, long Room, JsonElement Ice);

internal interface IVoiceMedia : IDisposable
{
    Task Sync(JsonElement state, CancellationToken ct);
    ImmutableArray<PeerSnapshot> ReadPeers();
    bool IsSpeaking(int peer) => false;
    void SetMuted(bool muted);
    void SetDeaf(bool deaf);
    bool TrySetLevel(int peer, double percent);
    bool NeedsRecovery { get; }
    void ApplyPreferences(double gain, double output, bool noise) { }
}

internal static class VoicePolicy
{
    internal const double MaxPeerVolume = 100;
    internal static long ParseId(string? value) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id)
        && id != 0 && id.ToString(CultureInfo.InvariantCulture) == value
            ? id : throw new ArgumentException("Некорректный идентификатор.");

    internal static (long Sid, long Rid) ParseRoom(VoiceRoomKey room)
    {
        var sid = ParseId(room.SpaceId);
        var rid = ParseId(room.RoomId);
        if (sid > 0 && rid > 0 || sid < 0 && sid == rid) return (sid, rid);
        throw new ArgumentException("Некорректный голосовой канал.");
    }

    internal static (long Room, string Source)? FindSelf(JsonElement state, int self, long sid)
    {
        (long, string)? found = null;
        foreach (var person in state.GetProperty("people").EnumerateArray())
        {
            if (person.GetProperty("id").GetInt64() != self) continue;
            var source = person.GetProperty("session").GetString();
            if (found != null || person.GetProperty("sid").GetInt64() != sid || source is not { Length: > 0 and <= 128 })
                throw new JsonException("Invalid voice membership.");
            found = (person.GetProperty("rid").GetInt64(), source);
        }
        return found;
    }

    internal static bool IsWireFailure(Exception error) =>
        error is HttpRequestException or TimeoutException or JsonException;

    internal static bool IsUnauthorized(Exception error) =>
        error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized };
}
