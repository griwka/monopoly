using System.Collections.Immutable;

namespace Alo.Client.Models;

public sealed record PollResult(
    PollScope Scope, ConnectionPhase Connection, CommunitySnapshot? Community,
    ImmutableArray<MessageSnapshot>? History, CallSnapshot? Call,
    ImmutableArray<string>? FriendRequests, int? Unread,
    string? LatestDirectId, long? Declined, bool LatestDirectIdPresent = false,
    Bootstrap? Bootstrap = null, ImmutableArray<ContactSnapshot>? Contacts = null, ImmutableArray<string>? TypingNames = null,
    ImmutableArray<MemberSummary>? Members = null, bool NavigationRejected = false, bool SpaceRejected = false);
