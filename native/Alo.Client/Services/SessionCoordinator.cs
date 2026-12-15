using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Alo.Client.Models;

namespace Alo.Client.Services;

internal enum AuthCheck { Verified, InvalidToken, Retry, Stale }

internal sealed partial class SessionCoordinator : IAsyncDisposable
{
    private sealed class Session(OnlineBackend backend)
    {
        internal readonly OnlineBackend Backend = backend;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly VoiceState Voice = new();
        internal long RefreshRequested;
        internal long RefreshCompleted;
        internal DateTimeOffset? LastGlobalRefreshUtc;
        internal long SocialGeneration;
        internal long AuthorizationGeneration;
        internal volatile bool NeedsVerification;
        internal bool FilesPaused;
        internal bool FileLogoutPending;
        internal FileQueue? Files;
        internal Task? FileDrain;
        internal readonly HashSet<long> Declines = [];
    }

    private readonly object sync = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly TimeSpan interval;
    private readonly TimeProvider clock;
    private readonly List<Task> retired = [];
    private Task? reconciliation;
    private TaskCompletionSource? activePoll;
    private Session? session;
    private long navigationGeneration;
    private Task? loop;
    private Task? disposal;
    private bool closed;
    private bool notifying;
    private readonly Queue<AppSnapshot> notifications = new();
    private AppSnapshot snapshot = Empty(0, 0, AuthPhase.SignedOut, ConnectionPhase.Offline);

    internal SessionCoordinator(TimeSpan? pollInterval = null, TimeProvider? timeProvider = null,
        Func<VoiceJoinOptions, Func<OutboundVoiceSignal, Func<bool>, CancellationToken, Task>, IVoiceMedia>? mediaFactory = null)
    {
        interval = pollInterval ?? TimeSpan.FromSeconds(2);
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(pollInterval));
        clock = timeProvider ?? TimeProvider.System;
        this.mediaFactory = mediaFactory;
    }

    internal AppSnapshot Snapshot { get { lock (sync) return snapshot; } }

    // Consumers enqueue UI work and return synchronously. Subscriptions are never invoked inside the wire gate.
    internal event Action<AppSnapshot>? SnapshotChanged;
    internal event Action<long>? TokenInvalidated;

    internal Task StartSessionAsync(OnlineBackend backend, CancellationToken cancellationToken = default)
        => StartSessionAsync(backend, loadContacts: true, cancellationToken);

    internal async Task<AuthCheck> StartSessionAsync(OnlineBackend backend, bool loadContacts, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Session current;
        CancellationTokenSource operation;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (ReferenceEquals(backend, session?.Backend))
                throw new ArgumentException("Сетевой backend уже принадлежит этой сессии.", nameof(backend));

            RetireSession();
            current = new Session(backend);
            session = current;
            operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, current.Lifetime.Token, cancellationToken);
            Interlocked.Increment(ref navigationGeneration);
            Publish(Empty(snapshot.Revision, snapshot.AuthEpoch + 1, AuthPhase.Restoring, ConnectionPhase.Connecting)
                with { Capabilities = backend.Capabilities });
        }

        using (operation)
        {
            try
            {
                var result = await Verify(current, operation.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!loadContacts || result != AuthCheck.Verified) return result;
                try
                {
                    var contacts = await backend.GetContactsAsync(operation.Token).ConfigureAwait(false);
                    lock (sync)
                    {
                        if (IsCurrent(current) && !operation.IsCancellationRequested)
                        {
                            current.LastGlobalRefreshUtc = clock.GetUtcNow();
                            Publish(snapshot with { Contacts = contacts, Declined = null });
                        }
                    }
                }
                catch (AloApiException ex) when (ex.InvalidToken) { return HandleReadFailure(current, ex); }
                catch (Exception ex) when (IsReadFailure(ex)) { /* Contacts are secondary to the confirmed account. */ }
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    lock (sync) if (IsCurrent(current)) RequireAuthorization();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return AuthCheck.Stale;
            }
        }
    }

    internal void SelectConversation(string? spaceId, ConversationKey? conversation = null)
    {
        if (conversation is { Kind: ConversationKind.Channel } key && (spaceId == null || key.SpaceId != spaceId))
            throw new ArgumentException("Канал не принадлежит выбранному сообществу.", nameof(conversation));
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (snapshot.SelectedSpaceId == spaceId && snapshot.Selected == conversation) return;
            Interlocked.Increment(ref navigationGeneration);
            Publish(snapshot with { SelectedSpaceId = spaceId, Selected = conversation, Declined = null,
                TypingNames = null, SelectedHistoryConfirmed = false,
                SelectedMembers = snapshot.SelectedSpaceId == spaceId ? snapshot.SelectedMembers : null });
        }
    }

    internal ChannelReader<VoiceTransportUpdate>? SelectVoice(VoiceRoomKey? room)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (session == null) throw new InvalidOperationException("Войдите в Alo.");
            var generation = snapshot.Voice.Generation + 1;
            var updates = session.Backend.SelectVoice(room, generation);
            Publish(snapshot with { Voice = EmptyVoice(generation, room), Declined = null });
            return updates;
        }
    }

    internal void StartPolling()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            loop ??= Task.Run(PollLoop);
        }
    }

    private async Task PollLoop()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await PollOnceAsync(lifetime.Token).ConfigureAwait(false);
                await Task.Delay(interval, clock, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref closed)) { }
    }

    internal async Task PollOnceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Session current;
        PollScope scope;
        CancellationTokenSource operation;
        TaskCompletionSource finished;
        long refresh, social, authGeneration;
        bool refreshMembers;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (activePoll != null || session == null) return;
            activePoll = finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            current = session;
            operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, current.Lifetime.Token, cancellationToken);
            scope = new(snapshot.AuthEpoch, navigationGeneration, snapshot.Voice.Generation,
                snapshot.SelectedSpaceId, snapshot.Selected, snapshot.Voice.Room, current.Voice.CallVersion);
            social = current.SocialGeneration;
            authGeneration = current.AuthorizationGeneration;
            refreshMembers = snapshot.SelectedSpaceId != null && snapshot.SelectedMembers == null;
            bool due = loop != null && (current.LastGlobalRefreshUtc is not { } last
                || clock.GetUtcNow() - last >= TimeSpan.FromSeconds(10));
            refresh = snapshot.Account == null || snapshot.Connection == ConnectionPhase.Offline ||
                snapshot.Connection == ConnectionPhase.Reconnecting || current.RefreshRequested > current.RefreshCompleted || due
                ? current.RefreshRequested : -1;
        }

        using (operation)
        {
            try
            {
                lock (sync)
                {
                    if (IsCurrent(current) && snapshot.Connection == ConnectionPhase.Offline)
                        Publish(snapshot with { Connection = ConnectionPhase.Reconnecting, Declined = null });
                }

                if (current.NeedsVerification)
                {
                    await Verify(current, operation.Token).ConfigureAwait(false);
                    return;
                }

                bool NavigationCurrent() => Volatile.Read(ref navigationGeneration) == scope.NavigationGeneration;
                var update = await current.Backend.PollAsync(scope, NavigationCurrent, operation.Token,
                    refreshBootstrap: refresh >= 0, refreshMembers: refreshMembers && loop != null, voiceLifecycle: mediaFactory != null).ConfigureAwait(false);

                lock (sync)
                {
                    if (!IsCurrent(current) || scope.AuthEpoch != snapshot.AuthEpoch || operation.IsCancellationRequested) return;
                    var next = snapshot;
                    if (social != current.SocialGeneration || authGeneration != current.AuthorizationGeneration)
                    {
                        update = update with { Bootstrap = null, Contacts = null, Community = null, History = null,
                            TypingNames = null, Members = null, NavigationRejected = false, SpaceRejected = false,
                            FriendRequests = null, Unread = null, LatestDirectIdPresent = false, Connection = next.Connection };
                    }
                    if (update.Bootstrap is { } bootstrap && update.Contacts is { } contacts)
                    {
                        next = WithBootstrap(next, bootstrap, contacts);
                        next = RemoveRevokedHistories(next);
                        current.LastGlobalRefreshUtc = clock.GetUtcNow();
                        current.RefreshCompleted = refresh;
                    }
                    ApplyPoll(current, next, update);
                }
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (IsReadFailure(ex)) { HandleReadFailure(current, ex); }
            finally
            {
                lock (sync)
                {
                    activePoll = null;
                    finished.TrySetResult();
                }
            }
        }
    }

    internal async Task<UiResult> ExecuteAsync(UiRequest request, CancellationToken cancellationToken = default,
        long? expectedAuthEpoch = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mediaFactory != null && IsStreamAction(request.Action))
            return await ExecuteStreamAsync(request, cancellationToken).ConfigureAwait(false);
        if (mediaFactory != null && IsVoiceAction(request.Action))
            return await ExecuteVoiceAsync(request, cancellationToken).ConfigureAwait(false);
        Session current;
        CancellationTokenSource operation;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (expectedAuthEpoch is long expected && snapshot.AuthEpoch != expected)
                return new(false,"Сеанс изменился.","stale_session");
            if (session == null) return new(false, "Войдите в Alo.", "unauthorized");
            if (session.NeedsVerification || snapshot.Connection != ConnectionPhase.Online || snapshot.Auth != AuthPhase.SignedIn)
                return new(false, "Сначала проверьте сеанс.", "verification_required");
            current = session;
            operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, current.Lifetime.Token, cancellationToken);
        }

        using (operation)
        {
            try
            {
                var result = await current.Backend.ExecuteAsync(request, operation.Token).ConfigureAwait(false);
                lock (sync)
                {
                    if (!IsCurrent(current)) return new(false, "Сеанс изменился.", "stale_session");
                    if (IsSocialMutation(request.Action) && (result.Success || result.Code == "outcome_unknown"))
                    {
                        current.SocialGeneration++;
                        if (request.Action is not (UiAction.SendMessage or UiAction.SendSticker or UiAction.React or UiAction.DeleteMessage))
                            current.RefreshRequested++;
                        if (result.Code == "outcome_unknown")
                            Publish(snapshot with { Connection = ConnectionPhase.Offline, Declined = null, TypingNames = null });
                        QueueReconciliation(current);
                    }
                }
                return result;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                var outcome = HandleReadFailure(current, ex);
                return outcome == AuthCheck.InvalidToken
                    ? new(false, "Требуется авторизация.", "unauthorized")
                    : new(false, "Сначала проверьте сеанс.", "verification_required");
            }
        }
    }

    private void QueueReconciliation(Session current)
    {
        // Reconcile via the same read path. Only the polling loop retries reads, never the mutation.
        if (loop != null || reconciliation is { IsCompleted: false }) return;
        var previousPoll = activePoll?.Task;
        reconciliation = Task.Run(async () =>
        {
            try
            {
                if (previousPoll != null) await previousPoll.WaitAsync(lifetime.Token).ConfigureAwait(false);
                lock (sync) if (!IsCurrent(current)) return;
                await PollOnceAsync(lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (Volatile.Read(ref closed)) { }
        });
    }

    private void ApplyPoll(Session current, AppSnapshot next, PollResult update)
    {
        var requests = update.FriendRequests is { } incoming &&
            (next.FriendRequests is not { } oldRequests || !oldRequests.ToHashSet().SetEquals(incoming))
            ? incoming : next.FriendRequests;
        if (next.FriendRequests is not null && requests != next.FriendRequests) current.RefreshRequested++;
        long? decline = update.Declined is { } declined && current.Declines.Add(declined) ? declined : null;
        next = next with
        {
            Connection = update.Connection,
            Call = mediaFactory == null ? update.Call ?? next.Call : next.Call,
            FriendRequests = requests,
            UnreadDirect = update.Unread ?? next.UnreadDirect,
            LatestDirectId = update.LatestDirectIdPresent ? update.LatestDirectId : next.LatestDirectId,
            Declined = decline
        };

        if (update.Scope.NavigationGeneration == navigationGeneration)
        {
            if (update.NavigationRejected && next.Selected is { } removed)
            {
                next = next with { Histories = next.Histories.Remove(removed), Selected = null, TypingNames = null,
                    SelectedHistoryConfirmed = false };
                if (removed.Kind == ConversationKind.Direct) current.RefreshRequested++;
            }
            if (update.SpaceRejected && next.SelectedSpaceId is { } denied)
            {
                next = next with { SelectedSpaceId = null, SelectedMembers = null,
                    Histories = next.Histories.RemoveRange(next.Histories.Keys.Where(key => key.SpaceId == denied)) };
                current.RefreshRequested++;
            }
            if (update.NavigationRejected || update.SpaceRejected) Interlocked.Increment(ref navigationGeneration);
            if (!update.SpaceRejected && update.Community is { } community)
            {
                int index = IndexOfCommunity(next.Communities, community.Id);
                if (index < 0)
                    next = next with { Communities = next.Communities.Add(community) };
                else if (!SameCommunity(next.Communities[index], community))
                    next = next with { Communities = next.Communities.SetItem(index, community) };
            }

            if (!update.SpaceRejected && update.Members is { } members
                && !(next.SelectedMembers?.SequenceEqual(members) ?? false))
                next = next with { SelectedMembers = members };
            if (!update.NavigationRejected && update.TypingNames is { } names
                && !Same(next.TypingNames, names))
                next = next with { TypingNames = names };
            if (!update.NavigationRejected && update.Scope.Conversation is { } key && update.History is { } history)
            {
                if (!next.Histories.TryGetValue(key, out var previous) || !previous.SequenceEqual(history))
                    next = next with { Histories = next.Histories.SetItem(key, history) };
                next = next with { SelectedHistoryConfirmed = true };
            }
        }

        Publish(mediaFactory == null ? next : ApplyVoiceRing(current, next, update));
    }

    private static bool IsSocialMutation(UiAction action) => action is
        UiAction.CreateCommunity or UiAction.JoinCommunity or UiAction.UpdateCommunity or UiAction.CreateChannel
        or UiAction.RenameChannel or UiAction.RotateInvite or UiAction.SendFriendRequest or UiAction.AcceptFriend
        or UiAction.DeclineFriend or UiAction.CancelFriendRequest or UiAction.RemoveFriend or UiAction.SendMessage
        or UiAction.SendSticker or UiAction.React or UiAction.DeleteMessage or UiAction.UpdateProfile or UiAction.UpdateProfileStyle;

    private AppSnapshot RemoveRevokedHistories(AppSnapshot state)
    {
        var spaces = state.Communities.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var friends = state.Contacts.Where(item => item.Relationship == Relationship.Friend).Select(item => item.Id).ToHashSet();
        bool Allowed(ConversationKey key) => key.Kind == ConversationKind.Direct ? friends.Contains(key.Id) :
            key.SpaceId != null && spaces.TryGetValue(key.SpaceId, out var space) &&
            (space.Owner == null || space.Rooms.Any(room => room.Id == key.Id && !room.Voice));
        var histories = state.Histories.RemoveRange(state.Histories.Keys.Where(key => !Allowed(key)));
        var selectedSpace = state.SelectedSpaceId;
        var selected = state.Selected;
        if (selectedSpace != null && !spaces.ContainsKey(selectedSpace)) selectedSpace = null;
        if (selected is { } key && !Allowed(key)) selected = null;
        if (selectedSpace != state.SelectedSpaceId || selected != state.Selected)
        {
            Interlocked.Increment(ref navigationGeneration);
            state = state with { Selected = selected, SelectedSpaceId = selectedSpace, TypingNames = null, SelectedHistoryConfirmed = false,
                SelectedMembers = selectedSpace == null ? null : state.SelectedMembers };
        }
        return state with { Histories = histories };
    }

    private static AppSnapshot WithBootstrap(AppSnapshot previous, Bootstrap bootstrap, ImmutableArray<ContactSnapshot> contacts)
    {
        var communities = bootstrap.Communities.Select(item =>
        {
            int index = IndexOfCommunity(previous.Communities, item.Id);
            return index < 0 ? item : previous.Communities[index] with { Name = item.Name };
        }).ToImmutableArray();
        if (communities.SequenceEqual(previous.Communities)) communities = previous.Communities;
        return previous with
        {
            Account = bootstrap.Account, Auth = AuthPhase.SignedIn, Communities = communities,
            Contacts = previous.Contacts.SequenceEqual(contacts) ? previous.Contacts : contacts
        };
    }

    private static bool Same(ImmutableArray<string>? previous, ImmutableArray<string> next) =>
        previous is { } old && old.SequenceEqual(next);

    private static bool SameCommunity(CommunitySnapshot previous, CommunitySnapshot next) =>
        previous == next with { Rooms = previous.Rooms } && previous.Rooms.SequenceEqual(next.Rooms);

    private static int IndexOfCommunity(ImmutableArray<CommunitySnapshot> communities, string id)
    {
        for (int i = 0; i < communities.Length; i++)
            if (communities[i].Id == id) return i;
        return -1;
    }

    private static bool IsReadFailure(Exception error) => error is HttpRequestException or TimeoutException or JsonException;

    private AuthCheck HandleReadFailure(Session current, Exception error)
    {
        lock (sync)
        {
            if (!IsCurrent(current)) return AuthCheck.Stale;
            if (error is AloApiException { InvalidToken: true })
            {
                long invalidated = snapshot.AuthEpoch;
                RequireAuthorization();
                TokenInvalidated?.Invoke(invalidated);
                return AuthCheck.InvalidToken;
            }
            if (error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
            {
                current.NeedsVerification = true;
                _ = PauseFiles(current);
                _ = StopAccountVoice(current, notifyServer: false);
                Publish(snapshot with { Connection = ConnectionPhase.Reconnecting, Declined = null });
            }
            else if (error is JsonException && loop != null || error is TimeoutException or HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError })
                Publish(snapshot with { Connection = ConnectionPhase.Offline, Declined = null, TypingNames = null });
            return AuthCheck.Retry;
        }
    }

    private void RequireAuthorization()
    {
        RetireSession();
        Interlocked.Increment(ref navigationGeneration);
        Publish(Empty(snapshot.Revision, snapshot.AuthEpoch + 1, AuthPhase.SignedOut, ConnectionPhase.Offline));
    }

    private bool IsCurrent(Session current) => !closed && ReferenceEquals(session, current);

    private void Publish(AppSnapshot next)
    {
        if (closed || next == snapshot) return;
        snapshot = next with { Revision = snapshot.Revision + 1 };
        notifications.Enqueue(snapshot);
        if (notifying) return;
        notifying = true;
        try
        {
            while (!closed && notifications.TryDequeue(out var update))
            {
                if (SnapshotChanged is not { } subscribers) continue;
                foreach (Action<AppSnapshot> subscriber in subscribers.GetInvocationList())
                {
                    if (closed) break;
                    subscriber(update);
                }
            }
        }
        finally
        {
            notifications.Clear();
            notifying = false;
        }
    }

    private static AppSnapshot Empty(long revision, long epoch, AuthPhase auth, ConnectionPhase connection) =>
        new(revision, epoch, auth, connection, null, [], [], null,
            ImmutableDictionary<ConversationKey, ImmutableArray<MessageSnapshot>>.Empty,
            EmptyVoice(0, null), new(null, null, null, CallPhase.None, null),
            new(false, false, false, false, false, false, false, false, 0));

    private static VoiceSnapshot EmptyVoice(long generation, VoiceRoomKey? room) =>
        new(room == null ? VoicePhase.Idle : VoicePhase.Unknown, generation, room, null, null, [],
            new(SharePhase.Unknown, null, null, null, null, null));

    private void RetireSession()
    {
        if (session is not { } old) return;
        var files = PauseFiles(old);
        var voice = StopAccountVoice(old, notifyServer: false);
        session = null;
        retired.RemoveAll(task => task.IsCompletedSuccessfully);
        retired.Add(Task.Run(async () =>
        {
            try
            {
                await old.Lifetime.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(files, voice).ConfigureAwait(false);
            }
            finally
            {
                try { await old.Backend.DisposeAsync().ConfigureAwait(false); }
                finally { old.Lifetime.Dispose(); }
            }
        }));
    }

    public ValueTask DisposeAsync()
    {
        lock (sync)
        {
            if (disposal != null) return new(disposal);
            closed = true;
            SnapshotChanged = null;
            TokenInvalidated = null;
            RetireSession();
            var operations = retired.ToList();
            if (reconciliation != null) operations.Add(reconciliation);
            if (activePoll != null) operations.Add(activePoll.Task);
            if (loop != null) operations.Add(loop);
            disposal = Task.Run(async () =>
            {
                try { await lifetime.CancelAsync().ConfigureAwait(false); }
                finally
                {
                    try { await Task.WhenAll(operations).ConfigureAwait(false); }
                    finally { lifetime.Dispose(); }
                }
            });
            return new(disposal);
        }
    }
}
