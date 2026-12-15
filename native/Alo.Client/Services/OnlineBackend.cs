using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Alo.Client.Models;

namespace Alo.Client.Services;

// Owned by one authorized session. The token is copied when ownership is transferred.
internal sealed partial class OnlineBackend : IPollingBackend, IAsyncDisposable
{
    private readonly SessionGate gate = new();
    private readonly Func<string, object?, CancellationToken, Task<JsonElement>> transport;
    private readonly AloApi? ownedApi;
    internal UploadWire? UploadFile { get; }
    internal DownloadWire? DownloadFile { get; }
    private readonly TimeSpan requestTimeout;
    private readonly object voiceSync = new();
    private readonly Queue<long> declined = new();
    private string? selfId;
    private VoiceRoute? voice;
    private bool closing;
    private Task? disposal;

    private sealed record VoiceRoute(VoiceRoomKey Room, long Generation, Channel<VoiceTransportUpdate> Updates, bool Strict)
    {
        internal bool Faulted { get; set; }
    }

    private static VoiceRoute NewVoiceRoute(VoiceRoomKey room, long generation, bool strict) =>
        new(room, generation, Channel.CreateBounded<VoiceTransportUpdate>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true
        }), strict);

    internal OnlineBackend(AloApi api, TimeSpan? requestTimeout = null)
        : this(PinTransport(api), requestTimeout)
    {
        ownedApi = api;
        if (!api.HasFileTransport) return;
        var token = api.Token!;
        UploadFile = (action, prefix, source, length, dispatched, progress, ct) =>
            api.UploadFileAsync(action, prefix, source, length, token, dispatched, progress, ct);
        DownloadFile = (action, data, length, destination, progress, ct) =>
            api.DownloadFileAsync(action, data, length, destination, token, progress, ct);
    }

    private static Func<string, object?, CancellationToken, Task<JsonElement>> PinTransport(AloApi api)
    {
        var token = api.Token ?? throw new ArgumentException("Для сессии Alo нужен токен.", nameof(api));
        return (action, data, ct) => api.CallWithToken(action, data, token, ct);
    }

    internal OnlineBackend(Func<string, object?, CancellationToken, Task<JsonElement>> transport,
        TimeSpan? requestTimeout = null)
    {
        this.transport = transport;
        this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(3);
        if (this.requestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(requestTimeout));
    }

    public Capabilities Capabilities { get; } = new(
        ChannelSearch: true, DirectSearch: false, RichStickers: true, DirectDelete: false,
        ChannelAttachmentReply: false, WindowCapture: false, CameraCapture: false,
        Recording: false, MaxPeerVolume: VoicePolicy.MaxPeerVolume);

    public Task<Bootstrap> GetBootstrapAsync(CancellationToken cancellationToken)
        => gate.RunAsync(ReadBootstrap, cancellationToken);

    internal Task BindLoginAsync(string login, string password, CancellationToken cancellationToken)
        => AuthMutation("bind_login", new { login, password }, cancellationToken);

    internal Task LogoutAsync(CancellationToken cancellationToken)
        => AuthMutation("logout", null, cancellationToken);

    private Task AuthMutation(string action, object? data, CancellationToken cancellationToken)
        => gate.RunAsync(async ct =>
        {
            var response = await Call(action, data, ct).ConfigureAwait(false);
            if (response.ValueKind != JsonValueKind.Object || response.EnumerateObject().Any())
                throw new JsonException("Invalid authorization response.");
            return true;
        }, cancellationToken);

    private async Task<Bootstrap> ReadBootstrap(CancellationToken ct)
    {
        var value = ApiProjection.ReadBootstrap(await Call("spaces", null, ct).ConfigureAwait(false));
        selfId = value.Account!.SelfId;
        return value;
    }

    public Task<CommunitySnapshot> GetCommunityAsync(string spaceId, CancellationToken cancellationToken)
        => gate.RunAsync(async ct =>
        {
            _ = PositiveId(spaceId);
            var ownerId = selfId ?? (await ReadBootstrap(ct).ConfigureAwait(false)).Account!.SelfId;
            var result = ApiProjection.ReadCommunity(spaceId, ownerId,
                (await ReadState(spaceId, null, ct).ConfigureAwait(false))!.Value);
            return result;
        }, cancellationToken);

    public Task<ImmutableArray<ContactSnapshot>> GetContactsAsync(CancellationToken cancellationToken)
        => gate.RunAsync(async ct => ApiProjection.ReadContacts(
            await Call("contacts", null, ct).ConfigureAwait(false)), cancellationToken);

    public Task<ImmutableArray<MessageSnapshot>> GetHistoryAsync(ConversationKey key, CancellationToken cancellationToken)
        => gate.RunAsync(ct => ReadHistory(key, ct), cancellationToken);

    private async Task<ImmutableArray<MessageSnapshot>> ReadHistory(ConversationKey key, CancellationToken ct)
    {
        JsonElement response;
        if (key.Kind == ConversationKind.Direct && key.SpaceId == null)
            response = await Call("direct", new { peer = PositiveId(key.Id) }, ct).ConfigureAwait(false);
        else if (key.Kind == ConversationKind.Channel && key.SpaceId != null)
        {
            _ = PositiveId(key.SpaceId);
            response = (await ReadState(key.SpaceId, key.Id, ct).ConfigureAwait(false))!.Value;
        }
        else
            throw new ArgumentException("Некорректный ключ переписки.", nameof(key));
        return ApiProjection.ReadHistory(key, response);
    }

    public Task<PollResult> PollAsync(PollScope scope, CancellationToken cancellationToken)
        => PollAsync(scope, static () => true, cancellationToken);

    internal Task<PollResult> PollAsync(PollScope scope, Func<bool> isNavigationCurrent,
        CancellationToken cancellationToken, bool refreshBootstrap = false, bool refreshMembers = false, bool voiceLifecycle = false)
        => gate.RunAsync(async ct =>
        {
            var channel = scope.Conversation is { Kind: ConversationKind.Channel } key ? key : (ConversationKey?)null;
            if (channel is { } selected && (scope.SpaceId == null || scope.SpaceId != selected.SpaceId))
                throw new ArgumentException("Канал не принадлежит выбранному сообществу.", nameof(scope));
            var merge = scope.VoiceRoom is { } room && room.SpaceId == scope.SpaceId;
            JsonElement? sharedState = null;
            bool voiceUnavailable = false;
            if (scope.VoiceRoom is { } voiceRoom)
            {
                try
                {
                    sharedState = await ReadState(voiceRoom.SpaceId, merge && isNavigationCurrent() ? channel?.Id : null,
                        ct, requiredVoiceGeneration: scope.VoiceGeneration).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    // A stale private room must not block confirmation that the ring ended.
                }
                catch (Exception ex) when (voiceLifecycle && VoicePolicy.IsWireFailure(ex) && !VoicePolicy.IsUnauthorized(ex))
                { voiceUnavailable = true; }
            }

            PollResult ring;
            try
            {
                ring = ApiProjection.ReadRing(scope, await Call("ring", null, ct).ConfigureAwait(false));
                if (voiceUnavailable) ring = ring with { Connection = ConnectionPhase.Offline };
            }
            catch (Exception ex) when (voiceLifecycle && VoicePolicy.IsWireFailure(ex) && !VoicePolicy.IsUnauthorized(ex))
            {
                ring = new(scope, ConnectionPhase.Offline, null, null, null, null, null, null, null);
            }
            if (ring.Declined is long declinedId)
            {
                if (declined.Count == 16) declined.Dequeue();
                declined.Enqueue(declinedId);
            }

            try
            {
                return await PollSocial(scope, ring, channel, merge, sharedState, isNavigationCurrent,
                    refreshBootstrap, refreshMembers, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (voiceLifecycle && VoicePolicy.IsWireFailure(ex) && !VoicePolicy.IsUnauthorized(ex))
            {
                return ring with { Declined = declined.TryDequeue(out var pending) ? pending : null };
            }
        }, cancellationToken);

    private async Task<PollResult> PollSocial(PollScope scope, PollResult ring, ConversationKey? channel,
        bool merge, JsonElement? sharedState, Func<bool> isNavigationCurrent, bool refreshBootstrap,
        bool refreshMembers, CancellationToken ct)
    {

        Bootstrap? bootstrap = null;
        ImmutableArray<ContactSnapshot>? contacts = null;
        if (refreshBootstrap)
        {
            bootstrap = await ReadBootstrap(ct).ConfigureAwait(false);
            contacts = ApiProjection.ReadContacts(await Call("contacts", null, ct).ConfigureAwait(false));
        }

        CommunitySnapshot? community = null;
        ImmutableArray<MessageSnapshot>? history = null;
        ImmutableArray<string>? typing = null;
        ImmutableArray<MemberSummary>? members = null;
        bool spaceRejected = scope.SpaceId is { } selectedSpace && bootstrap is not null
            && !bootstrap.Communities.Any(item => item.Id == selectedSpace);
        bool conversationRejected = (scope.Conversation is { Kind: ConversationKind.Direct } dm &&
            contacts is { } people && !people.Any(person => person.Id == dm.Id && person.Relationship == Relationship.Friend))
            || (spaceRejected && channel != null);

        if (isNavigationCurrent() && !spaceRejected && scope.SpaceId is { } spaceId)
        {
            try
            {
                _ = PositiveId(spaceId);
                JsonElement? state = merge ? sharedState :
                    await ReadState(spaceId, channel?.Id, ct).ConfigureAwait(false);
                if (state.HasValue)
                {
                    var ownerId = selfId ?? (await ReadBootstrap(ct).ConfigureAwait(false)).Account!.SelfId;
                    community = ApiProjection.ReadCommunity(spaceId, ownerId, state.Value);
                    if (channel is { } currentChannel)
                    {
                        conversationRejected = !community.Rooms.Any(room => room.Id == currentChannel.Id && !room.Voice);
                        if (!conversationRejected)
                        {
                            history = ApiProjection.ReadHistory(currentChannel, state.Value);
                            typing = ApiProjection.ReadTyping(state.Value);
                        }
                    }
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                spaceRejected = true;
                conversationRejected |= channel != null;
            }
            if (!spaceRejected && isNavigationCurrent() && (refreshBootstrap || refreshMembers))
            {
                try
                {
                    members = ApiProjection.ReadMembers(await Call("members", new { sid = PositiveId(spaceId) }, ct)
                        .ConfigureAwait(false));
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    spaceRejected = true;
                    conversationRejected |= channel != null;
                }
            }
        }

        if (!conversationRejected && isNavigationCurrent() && scope.Conversation is { Kind: ConversationKind.Direct } direct)
        {
            try { history = await ReadHistory(direct, ct).ConfigureAwait(false); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            { conversationRejected = true; }
        }

        ct.ThrowIfCancellationRequested();
        return ring with { Community = community, History = history,
            Declined = declined.TryDequeue(out var pending) ? pending : null,
            Bootstrap = bootstrap, Contacts = contacts, TypingNames = typing, Members = members,
            NavigationRejected = conversationRejected, SpaceRejected = spaceRejected };
    }

    // Every state path passes here, including explicit history and community reads.
    private async Task<JsonElement?> ReadState(string spaceId, string? roomId, CancellationToken ct,
        long? requiredVoiceGeneration = null)
    {
        VoiceRoute? target;
        lock (voiceSync)
        {
            target = voice?.Room.SpaceId == spaceId ? voice : null;
            if (requiredVoiceGeneration.HasValue &&
                (target?.Generation != requiredVoiceGeneration || target.Faulted)) return null;
        }
        var sid = ApiProjection.ParseId(spaceId);
        object body = roomId == null ? new { sid } : new { sid, rid = PositiveId(roomId) };
        try
        {
            var state = await Call("state", body, ct).ConfigureAwait(false);
            if (target != null)
            {
                var packet = state;
                if (target.Strict) packet = ProjectVoiceState(state, spaceId);
                else ApiProjection.ValidateVoiceState(state);
                Deliver(target, new(target.Room, target.Generation, packet, RecoveryRequired: false));
            }
            return state;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or OperationCanceledException)
        {
            if (target != null) Deliver(target, new(target.Room, target.Generation, null, RecoveryRequired: true));
            throw;
        }
    }

    internal ChannelReader<VoiceTransportUpdate>? SelectVoice(VoiceRoomKey? room, long generation)
    {
        lock (voiceSync)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            CompleteVoice();
            voiceReservation = null;
            voice = room is { } key ? NewVoiceRoute(key, generation, strict: false) : null;
            return voice?.Updates.Reader;
        }
    }

    private void Deliver(VoiceRoute target, VoiceTransportUpdate update)
    {
        lock (voiceSync)
        {
            if (!ReferenceEquals(voice, target) || closing || target.Faulted) return;
            if ((target.Strict && update.RecoveryRequired) || !target.Updates.Writer.TryWrite(update))
            {
                target.Faulted = true;
                target.Updates.Writer.TryComplete(new JsonException("Voice state lost."));
            }
        }
    }

    private void CompleteVoice()
    {
        if (voice is not { } target) return;
        target.Updates.Writer.TryComplete();
        if (!target.Strict) while (target.Updates.Reader.TryRead(out _)) { }
        voice = null;
    }

    private async Task<JsonElement> Call(string action, object? data, CancellationToken ct, Action? dispatch = null)
    {
        ct.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(requestTimeout);
        dispatch?.Invoke();
        try { return await transport(action, data, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Время ожидания ответа Alo истекло.", ex); }
    }

    private static long PositiveId(string? value) =>
        ApiProjection.ParseId(value) is > 0 and var id ? id : throw new ArgumentException("Некорректный идентификатор.");

    public ValueTask DisposeAsync()
    {
        lock (voiceSync)
        {
            if (disposal != null) return new(disposal);
            closing = true;
            CompleteVoice();
            disposal = CloseAsync();
            return new(disposal);
        }
    }

    private async Task CloseAsync()
    {
        await gate.DisposeAsync().ConfigureAwait(false);
        ownedApi?.Dispose();
    }
}

internal sealed record VoiceTransportUpdate(
    VoiceRoomKey Room, long Generation, JsonElement? State, bool RecoveryRequired);
