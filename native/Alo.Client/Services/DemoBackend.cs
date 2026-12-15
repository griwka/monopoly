using System.Collections.Immutable;
using Alo.Client.Models;

namespace Alo.Client.Services;

public sealed class DemoBackend(DemoCommands commands) : IAloBackend
{
    private SocialState State => commands.Social;

    public Capabilities Capabilities { get; } = new(
        ChannelSearch: false, DirectSearch: false, RichStickers: true, DirectDelete: true,
        ChannelAttachmentReply: true, WindowCapture: false, CameraCapture: false,
        Recording: false, MaxPeerVolume: 0);

    public Task<Bootstrap> GetBootstrapAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AccountSnapshot? account = State.SignedIn
            ? new(SocialState.Self, Project(State.Profile), Bound: null, Private: null, ServerStatus: null)
            : null;
        return Task.FromResult(new Bootstrap(account, State.Communities.Select(Project).ToImmutableArray()));
    }

    public Task<CommunitySnapshot> GetCommunityAsync(string spaceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var community = State.Communities.FirstOrDefault(item => item.Id == spaceId)
            ?? throw new KeyNotFoundException("Сообщество не найдено.");
        return Task.FromResult(Project(community));
    }

    public Task<ImmutableArray<ContactSnapshot>> GetContactsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(State.Friends.Select(contact => Project(contact, Relationship.Friend))
            .Concat(State.Incoming.Select(contact => Project(contact, Relationship.Received)))
            .Concat(State.Outgoing.Select(contact => Project(contact, Relationship.Sent)))
            .ToImmutableArray());
    }

    public Task<ImmutableArray<MessageSnapshot>> GetHistoryAsync(
        ConversationKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var exists = key.Kind switch
        {
            ConversationKind.Channel => State.Communities.Any(community =>
                community.Id == key.SpaceId && community.Rooms.Any(room => room.Id == key.Id && !room.Voice)),
            ConversationKind.Direct => key.SpaceId == null && State.Friends.Any(friend => friend.Id == key.Id),
            _ => false
        };
        if (!exists) throw new KeyNotFoundException("Переписка не найдена.");

        var legacyRoom = key.Kind == ConversationKind.Direct ? SocialState.Dm(key.Id) : key.Id;
        // Legacy messages without a scope can only be assigned to an unambiguous room.
        var legacyKey = State.ResolveConversation(legacyRoom);
        return Task.FromResult(State.Messages
            .Where(message => message.Conversation == key ||
                (message.Conversation == null && message.RoomId == legacyRoom && legacyKey == key))
            .Select(message => Project(message, key))
            .ToImmutableArray());
    }

    public Task<UiResult> ExecuteAsync(UiRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Action is UiAction.SendMessage or UiAction.SendSticker or UiAction.UploadAttachment
            && request.TargetId is { } room && State.HasRoom(room) && State.ResolveConversation(room) == null)
            return Task.FromResult(new UiResult(false, "Укажите однозначную переписку.", "ambiguous_target"));

        if (request.Action is UiAction.React or UiAction.DeleteMessage or UiAction.DownloadAttachment
            && State.Messages.Count(message => message.Id == request.TargetId) > 1)
            return Task.FromResult(new UiResult(false, "Идентификатор сообщения неоднозначен.", "ambiguous_target"));

        return request.Action switch
        {
            UiAction.SignInNickname or UiAction.SignInPassword or UiAction.SignOut
                or UiAction.CreateCommunity or UiAction.JoinCommunity or UiAction.Invite
                or UiAction.UpdateCommunity or UiAction.CreateChannel or UiAction.RenameChannel
                or UiAction.SendFriendRequest or UiAction.AcceptFriend or UiAction.DeclineFriend or UiAction.OpenDm
                or UiAction.SendMessage or UiAction.SendSticker or UiAction.React or UiAction.DeleteMessage
                or UiAction.UploadAttachment or UiAction.DownloadAttachment or UiAction.UpdateProfile
                or UiAction.StartCall or UiAction.SimulateIncomingCall or UiAction.AcceptCall
                or UiAction.DeclineCall or UiAction.EndCall
                => commands.ExecuteAsync(request, cancellationToken),
            _ => Task.FromResult(new UiResult(false, "Операция пока не поддерживается.", "not_supported"))
        };
    }

    private static CommunitySnapshot Project(Community community) =>
        new(community.Id, community.Name, community.Owner, community.InviteCode, community.Rooms.ToImmutableArray());

    private static ContactSnapshot Project(Contact contact, Relationship relationship) =>
        new(contact.Id, contact.Name, relationship, contact.Online);

    private static ProfileSnapshot Project(ProfileData profile) =>
        new(profile.Name, profile.Bio, profile.Status, profile.Avatar, profile.Banner, profile.Frame);

    private static MessageSnapshot Project(ChatMessage message, ConversationKey key) =>
        new(new MessageKey(key, message.Id), message.AuthorId, message.Who, message.Text,
            TimestampUtc: null, QuoteText: null, ReplyId: message.ReplyTo, Attachment: message.Attachment,
            Liked: message.Reaction != null, Likes: message.Reaction == null ? 0 : 1,
            Emoji: message.Emoji, Sticker: message.Sticker, DisplayTime: message.Time);
}
