using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Alo.Client.Models;

namespace Alo.Client.Services;

internal static partial class ApiProjection
{
    internal static long ParseId(string? value) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long id) &&
        id != 0 && id.ToString(CultureInfo.InvariantCulture) == value
            ? id : throw new ArgumentException("Некорректный идентификатор.");

    internal static string ReadId(JsonElement obj, string name) =>
        AsId(Require(OptionalNumber(obj, name), name), name);

    internal static Bootstrap ReadBootstrap(JsonElement response)
    {
        var user = Required(response, "user", JsonValueKind.Object);
        var status = OptionalString(user, "status");
        var profile = new ProfileSnapshot(ReadString(user, "name"), OptionalString(user, "bio"), status,
            Asset(OptionalString(user, "avatar"), SocialState.AvatarIds), null,
            Asset(OptionalString(user, "frame"), SocialState.FrameIds));
        var account = new AccountSnapshot(ReadId(user, "id"), profile,
            OptionalBool(user, "bound", allowInteger: false), OptionalBool(user, "private"), status);
        var spaces = Array(response, "spaces").Select(item => new CommunitySnapshot(
            ReadId(item, "id"), ReadString(item, "name"), null, null, [])).ToImmutableArray();
        return new(account, spaces);
    }

    internal static CommunitySnapshot ReadCommunity(string spaceId, string selfId, JsonElement response)
    {
        var rooms = Array(response, "rooms").Select(item =>
        {
            var isVoice = ReadString(item, "kind") switch
            {
                "text" => false,
                "voice" => true,
                _ => throw Invalid("kind")
            };
            return new ChatRoom(ReadId(item, "id"), ReadString(item, "name"), isVoice);
        }).ToImmutableArray();
        long? owner = OptionalNumber(response, "owner");
        bool? isOwner = owner is long id ? AsId(id, "owner") == selfId : null;
        return new(spaceId, ReadString(response, "spaceName"), isOwner, null, rooms);
    }

    internal static ImmutableArray<ContactSnapshot> ReadContacts(JsonElement response) =>
        Array(response, "people").Select(item => new ContactSnapshot(
            ReadId(item, "id"), ReadString(item, "name"), OptionalString(item, "status") switch
            {
                "new" => Relationship.New, "sent" => Relationship.Sent,
                "received" => Relationship.Received, "friend" => Relationship.Friend, _ => Relationship.Unknown
            }, OptionalBool(item, "online"))).ToImmutableArray();

    internal static ImmutableArray<MessageSnapshot> ReadHistory(ConversationKey key, JsonElement response) =>
        Array(response, "messages").Select(item => ReadMessage(key, item)).ToImmutableArray();

    private static MessageSnapshot ReadMessage(ConversationKey key, JsonElement item)
    {
        var body = ReadString(item, "body");
        var file = OptionalString(item, "filename");
        var bytes = OptionalNumber(item, "bytes");
        var attachment = !string.IsNullOrWhiteSpace(file) && bytes is >= 1 and <= FilePolicy.MaxRaw
            ? new AttachmentInfo(file, bytes.Value) : null;
        long? stamp = OptionalNumber(item, "stamp");
        if (stamp is < -62135596800L or > 253402300799L) throw Invalid("stamp");
        DateTimeOffset? time = stamp.HasValue ? DateTimeOffset.FromUnixTimeSeconds(stamp.Value) : null;

        var emoji = attachment == null ? SocialState.EmojiIds.FirstOrDefault(id => body == $":emoji/{id}:") : null;
        var sticker = attachment == null ? SocialState.StickerIds.FirstOrDefault(id => body == $":stickers/{id}:") : null;
        return new(new(key, ReadId(item, "id")), ReadId(item, "uid"), ReadString(item, "name"), body,
            time, OptionalString(item, "quote"), null, attachment, OptionalBool(item, "liked"),
            OptionalCount(item, "likes"), Asset(OptionalString(item, "avatar"), SocialState.AvatarIds),
            Asset(OptionalString(item, "frame"), SocialState.FrameIds), emoji, sticker);
    }

    internal static PollResult ReadRing(PollScope scope, JsonElement response)
    {
        var key = OptionalRingKey(response, "key");
        CallSnapshot call;
        if (key == null)
            call = new(null, null, null, CallPhase.None, null);
        else
        {
            var incoming = Require(OptionalBool(response, "incoming"), "incoming");
            var accepted = Require(OptionalBool(response, "accepted"), "accepted");
            call = new(key, null, ReadString(response, "name"),
                accepted ? CallPhase.Connecting : incoming ? CallPhase.Incoming : CallPhase.Outgoing, incoming);
        }

        ImmutableArray<string>? requests = Optional(response, "requests") is { } entries
            ? AsArray(entries, "requests").Select(item => AsId(ReadNumber(item, "requests"), "requests"))
                .ToImmutableArray()
            : null;
        var latest = OptionalNumber(response, "latest");
        return new(scope, ConnectionPhase.Online, null, null, call, requests, OptionalCount(response, "unread"),
            latest is long id ? AsId(id, "latest") : null, OptionalRingKey(response, "declined"),
            response.TryGetProperty("latest", out _));
    }

    // Voice transport receives the complete response, but only after its routing shape is valid.
    internal static void ValidateVoiceState(JsonElement response)
    {
        _ = Required(response, "signals", JsonValueKind.Array);
        _ = Required(response, "people", JsonValueKind.Array);
    }

    private static string? Asset(string? value, string[] allowed) =>
        value != null && allowed.Contains(value, StringComparer.Ordinal) ? value : null;

    private static string AsId(long number, string name) =>
        number > 0 ? number.ToString(CultureInfo.InvariantCulture) : throw Invalid(name);

    private static long? OptionalRingKey(JsonElement obj, string name) =>
        OptionalNumber(obj, name) is { } id ? id < 0 ? id : throw Invalid(name) : null;

    private static JsonException Invalid(string name) => new($"Invalid API field: {name}.");

    private static T Require<T>(T? value, string name) where T : struct => value ?? throw Invalid(name);

    private static JsonElement? Optional(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw Invalid(name);
        return obj.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;
    }

    private static JsonElement Required(JsonElement obj, string name, JsonValueKind kind) =>
        Optional(obj, name) is { } value && value.ValueKind == kind ? value : throw Invalid(name);

    private static JsonElement.ArrayEnumerator Array(JsonElement obj, string name) =>
        Required(obj, name, JsonValueKind.Array).EnumerateArray();

    private static JsonElement.ArrayEnumerator AsArray(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw Invalid(name);

    private static string ReadString(JsonElement obj, string name) =>
        Required(obj, name, JsonValueKind.String).GetString()!;

    private static string? OptionalString(JsonElement obj, string name) =>
        Optional(obj, name) is { } value
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : throw Invalid(name)
            : null;

    private static long ReadNumber(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : throw Invalid(name);

    private static long? OptionalNumber(JsonElement obj, string name) =>
        Optional(obj, name) is { } value ? ReadNumber(value, name) : null;

    private static int? OptionalCount(JsonElement obj, string name) => OptionalNumber(obj, name) switch
    {
        null => null,
        >= 0 and <= int.MaxValue and var count => (int)count,
        _ => throw Invalid(name)
    };

    private static bool? OptionalBool(JsonElement obj, string name, bool allowInteger = true) => Optional(obj, name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.Number } number when allowInteger && number.TryGetInt32(out int flag) && flag is 0 or 1 => flag == 1,
        _ => throw Invalid(name)
    };
}
