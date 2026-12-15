using System.Collections.Immutable;
using Alo.Client.Models;

namespace Alo.Client.Services;

public interface IAloBackend : IAloCommands
{
    Capabilities Capabilities { get; }
    Task<Bootstrap> GetBootstrapAsync(CancellationToken cancellationToken);
    Task<CommunitySnapshot> GetCommunityAsync(string spaceId, CancellationToken cancellationToken);
    Task<ImmutableArray<ContactSnapshot>> GetContactsAsync(CancellationToken cancellationToken);
    Task<ImmutableArray<MessageSnapshot>> GetHistoryAsync(ConversationKey key, CancellationToken cancellationToken);
}

public interface IPollingBackend : IAloBackend
{
    Task<PollResult> PollAsync(PollScope scope, CancellationToken cancellationToken);
}
