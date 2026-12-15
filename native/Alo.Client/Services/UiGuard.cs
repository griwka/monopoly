// Captures the navigation intent associated with an asynchronous UI result.
using Alo.Client.Models;
namespace Alo.Client.Services;
internal readonly record struct UiIntent(long Epoch, ConversationKey? Conversation, string? Space, long Generation)
{
    internal bool IsCurrent(AppSnapshot s,long currentGeneration) =>
        s.Auth==AuthPhase.SignedIn && s.AuthEpoch==Epoch && s.Selected==Conversation &&
        s.SelectedSpaceId==Space && Generation==currentGeneration;
}
