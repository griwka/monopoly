// Social responses share the existing strict JSON readers and asset whitelists.
using System.Collections.Immutable;
using System.Text.Json;
using Alo.Client.Models;
namespace Alo.Client.Services;
internal static partial class ApiProjection
{
    internal static ImmutableArray<SearchHit> ReadSearch(string sid, JsonElement response) =>
        Array(response, "messages").Select(m => new SearchHit(
            new(new(ConversationKind.Channel, ReadId(m,"rid"),sid), ReadId(m,"id")),
            ReadString(m,"channel"),ReadString(m,"name"),ReadString(m,"body"))).ToImmutableArray();
    internal static ImmutableArray<ContextLine> ReadContext(ConversationKey key, JsonElement response) =>
        Array(response,"messages").Select(m => new ContextLine(new(key,ReadId(m,"id")),
            ReadString(m,"name"),ReadString(m,"body"))).ToImmutableArray();
    internal static ImmutableArray<string>? ReadTyping(JsonElement response) =>
        Optional(response, "typing") is not { } items ? null
            : AsArray(items, "typing").Select(n => n.ValueKind == JsonValueKind.String
                ? n.GetString()! : throw Invalid("typing")).ToImmutableArray();
    internal static ImmutableArray<MemberSummary> ReadMembers(JsonElement response) =>
        Array(response,"people").Select(m => new MemberSummary(ReadId(m,"id"),ReadString(m,"name"),
            Asset(OptionalString(m,"avatar"),SocialState.AvatarIds),
            Asset(OptionalString(m,"frame"),SocialState.FrameIds),OptionalString(m,"bio"),
            OptionalString(m,"status"),OptionalBool(m,"friend"),OptionalBool(m,"online"))).ToImmutableArray();
    internal static string ReadInvite(JsonElement response) => ReadString(response,"invite");
    internal static void RequireEmptyAck(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || response.EnumerateObject().Any())
            throw Invalid("ack");
    }
}
