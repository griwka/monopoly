namespace Alo.Client.Models;

public sealed record PollScope(
    long AuthEpoch, long NavigationGeneration, long VoiceGeneration,
    string? SpaceId, ConversationKey? Conversation, VoiceRoomKey? VoiceRoom, long CallVersion = 0);
