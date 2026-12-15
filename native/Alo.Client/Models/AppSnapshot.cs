using Alo.Client.Services.Streaming;
using System.Collections.Immutable;

namespace Alo.Client.Models;

public enum ConversationKind { Channel, Direct }

public readonly record struct ConversationKey(ConversationKind Kind, string Id, string? SpaceId = null);
public readonly record struct MessageKey(ConversationKey Conversation, string Id);
public readonly record struct VoiceRoomKey(string SpaceId, string RoomId);

public enum AuthPhase { SignedOut, Restoring, Authenticating, SignedIn }
public enum ConnectionPhase { Unknown, Offline, Connecting, Online, Reconnecting }
public enum VoicePhase { Unknown, Idle, Joining, Connected, Reconnecting, Leaving, Faulted }
public enum SharePhase { Unknown, Off, Starting, Live, Changing, Stopping, Faulted }
public enum Relationship { Unknown, New, Sent, Received, Friend }

public sealed record ProfileSnapshot(
    string Name, string? Bio, string? Status, string? Avatar, string? Banner, string? Frame);

public sealed record AccountSnapshot(
    string SelfId, ProfileSnapshot Profile, bool? Bound, bool? Private, string? ServerStatus);

public sealed record CommunitySnapshot(
    string Id, string Name, bool? Owner, string? Invite, ImmutableArray<ChatRoom> Rooms);

public sealed record ContactSnapshot(string Id, string Name, Relationship Relationship, bool? Online);

public sealed record MessageSnapshot(
    MessageKey Key, string AuthorId, string Who, string Text, DateTimeOffset? TimestampUtc,
    string? QuoteText, string? ReplyId, AttachmentInfo? Attachment, bool? Liked, int? Likes,
    string? Avatar = null, string? Frame = null, string? Emoji = null, string? Sticker = null,
    string? DisplayTime = null);

public sealed record PeerSnapshot(
    string Id, string Name, string? Avatar, string? Frame, bool? Muted, bool? Deafened,
    bool? Speaking, bool? Sharing, string? BroadcastId, PeerLevels? Levels, string? Connection, bool WatchSupported = false);

public sealed record ShareSnapshot(
    SharePhase Phase, CaptureOptions? Options, string? BroadcastId,
    string? WatchedPeerId, string? WatchedBroadcastId, string? Error,
    long Generation = 0, WatchState? Viewer = null, RecordState? Recording = null, StreamMetrics? Metrics = null);

public sealed record VoiceSnapshot(
    VoicePhase Phase, long Generation, VoiceRoomKey? Room, bool? Muted, bool? Deafened,
    ImmutableArray<PeerSnapshot> Peers, ShareSnapshot Share, string? Error = null);

public sealed record CallSnapshot(
    long? RingKey, string? PeerId, string? Name, CallPhase Phase, bool? Incoming);

public sealed record Capabilities(
    bool ChannelSearch, bool DirectSearch, bool RichStickers, bool DirectDelete,
    bool ChannelAttachmentReply, bool WindowCapture, bool CameraCapture,
    bool Recording, double MaxPeerVolume);

public sealed record Bootstrap(AccountSnapshot? Account, ImmutableArray<CommunitySnapshot> Communities);

public sealed record AppSnapshot(
    long Revision, long AuthEpoch, AuthPhase Auth, ConnectionPhase Connection, AccountSnapshot? Account,
    ImmutableArray<CommunitySnapshot> Communities, ImmutableArray<ContactSnapshot> Contacts,
    ConversationKey? Selected, ImmutableDictionary<ConversationKey, ImmutableArray<MessageSnapshot>> Histories,
    VoiceSnapshot Voice, CallSnapshot Call, Capabilities Capabilities,
    string? SelectedSpaceId = null, ImmutableArray<string>? FriendRequests = null,
    int? UnreadDirect = null, string? LatestDirectId = null, long? Declined = null, ImmutableArray<string>? TypingNames = null,
    ImmutableArray<MemberSummary>? SelectedMembers = null, bool SelectedHistoryConfirmed = false);
