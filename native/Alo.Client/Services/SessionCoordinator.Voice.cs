using Alo.Client.Services.Streaming;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Alo.Client.Models;

namespace Alo.Client.Services;

internal sealed partial class SessionCoordinator
{
    private sealed class VoiceState
    {
        internal readonly SemaphoreSlim Lane = new(1, 1);
        internal readonly Queue<long> Retries = new();
        internal VoiceAttempt? Attempt;
        internal (VoiceRoomKey Room, string Source, long At, TimeSpan Delay)? Recovery;
        internal Task? Shutdown;
        internal CancellationTokenSource? Probe;
        internal long CallVersion;
        internal long? ConsentedRing;
        internal long? PrivateJoinQueued;
        internal bool CallBusy, Blocked, ContinuationQueued;
        internal volatile bool Muted, Deaf;
    }

    private sealed class VoiceAttempt(VoiceStamp stamp, int self, CancellationToken lifetime)
    {
        internal readonly VoiceStamp Stamp = stamp;
        internal readonly int Self = self;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal readonly object Controls = new();
        internal readonly SemaphoreSlim StreamLane = new(1, 1);
        internal CancellationTokenSource? StreamPreparation;
        internal IVoiceMedia? Media;
        internal Task? Consumer;
        internal string? Source;
        internal long? StableSince;
    }

    private readonly Func<VoiceJoinOptions, Func<OutboundVoiceSignal, Func<bool>, CancellationToken, Task>, IVoiceMedia>? mediaFactory;

    internal void ReadSpeakers(VoiceCommandScope scope, HashSet<string> speakers)
    {
        speakers.Clear();
        lock (sync)
        {
            if (!scope.Matches(snapshot) || snapshot.Voice.Phase != VoicePhase.Connected ||
                session?.Voice.Attempt is not { Media: { } media } attempt || attempt.Stop.IsCancellationRequested) return;
            if (!session.Voice.Muted && media.IsSpeaking(attempt.Self) && snapshot.Account is { } account)
                speakers.Add(account.SelfId);
            foreach (var peer in snapshot.Voice.Peers)
                if (peer.Connection == "connected" && peer.Muted != true &&
                    int.TryParse(peer.Id, out int id) && media.IsSpeaking(id)) speakers.Add(peer.Id);
        }
    }

    private static bool IsVoiceAction(UiAction action) => action is UiAction.JoinVoice or UiAction.LeaveVoice or
        UiAction.ReconnectVoice or UiAction.StartCall or UiAction.AcceptCall or UiAction.DeclineCall or UiAction.EndCall or
        UiAction.SetMicrophone or UiAction.SetDeafen or UiAction.SetPeerVolume;

    private static bool IsVoiceExit(UiAction action) => action is UiAction.LeaveVoice or UiAction.EndCall;

    private bool VoiceAllowed(Session owner) => IsCurrent(owner) && !owner.Voice.Blocked && !owner.NeedsVerification
        && snapshot.Auth == AuthPhase.SignedIn && !owner.FileLogoutPending;

    private static UiResult VoiceError(string text, string code = "voice_unavailable") => new(false, text, code);
    private static UiResult VoiceOk() => new(true, "");

    private async Task<UiResult> ExecuteVoiceAsync(UiRequest request, CancellationToken ct)
    {
        Session owner;
        var action = request.Action;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (mediaFactory == null) return VoiceError("Голос недоступен.");
            if (session is not { } current || !VoiceAllowed(current) && !IsVoiceExit(action))
                return VoiceError("Сначала проверьте сеанс.", "verification_required");
            owner = current;
            if (request.VoiceScope is not { } expected || !expected.Matches(snapshot))
                return VoiceError("Голосовой сеанс уже изменился.", "stale_voice");
        }

        await owner.Voice.Lane.WaitAsync(IsVoiceExit(action) ? CancellationToken.None : ct).ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                if (!IsCurrent(owner) || !VoiceAllowed(owner) && !IsVoiceExit(action))
                    return VoiceError("Сеанс изменился.", "stale_session");
                if (request.VoiceScope is not { } expected || !expected.Matches(snapshot))
                    return VoiceError("Голосовой сеанс уже изменился.", "stale_voice");
                if (action == UiAction.EndCall && (request.RingKey is not < 0 || request.RingKey != snapshot.Call.RingKey))
                    return VoiceError("Этот вызов уже завершён.", "stale_call");
                if (action == UiAction.LeaveVoice && (snapshot.Voice.Room is not { } leavingRoom ||
                    VoicePolicy.ParseRoom(leavingRoom).Sid < 0 || request.VoiceRoom != leavingRoom))
                    return VoiceError("Голосовой канал уже изменился.", "stale_voice");
                if (snapshot.Connection != ConnectionPhase.Online && !IsVoiceExit(action) &&
                    action is not (UiAction.SetMicrophone or UiAction.SetDeafen or UiAction.SetPeerVolume))
                    return VoiceError("Alo восстанавливает соединение.", "offline");
            }
            if (action is UiAction.SetMicrophone or UiAction.SetDeafen or UiAction.SetPeerVolume)
                return SetVoiceControls(owner, request);
            if (action == UiAction.LeaveVoice) return await LeaveChannel(owner, request.VoiceRoom!.Value).ConfigureAwait(false);
            if (action is UiAction.StartCall or UiAction.AcceptCall or UiAction.DeclineCall or UiAction.EndCall)
                return await ControlCall(owner, request).ConfigureAwait(false);

            VoiceRoomKey room;
            lock (sync)
            {
                if (request.VoiceScope is not { } expected || !expected.Matches(snapshot))
                    return VoiceError("Голосовой сеанс уже изменился.", "stale_voice");
                var wanted = action == UiAction.ReconnectVoice ? snapshot.Voice.Room : request.VoiceRoom;
                if (wanted is not { } key) return VoiceError("Выберите голосовой канал.", "invalid_input");
                room = key;
                var (sid, _) = VoicePolicy.ParseRoom(room);
                if (sid > 0 && (snapshot.Call.RingKey != null ||
                    !snapshot.Communities.Any(space => space.Id == room.SpaceId && space.Rooms.Any(r => r.Voice && r.Id == room.RoomId))))
                    return VoiceError("Этот голосовой канал сейчас недоступен.");
                if (sid < 0 && (action != UiAction.ReconnectVoice || snapshot.Call.RingKey != sid ||
                    snapshot.Call.Phase is not (CallPhase.Connecting or CallPhase.Active)))
                    return VoiceError("Этот вызов уже завершён.", "stale_call");
                if (snapshot.Voice.Phase == VoicePhase.Connected && snapshot.Voice.Room == room) return VoiceOk();
                owner.Voice.Recovery = null;
                owner.Voice.Retries.Clear();
                if (sid < 0) owner.Voice.ConsentedRing = sid;
                InvalidateAttempt(owner);
            }
            await StopAttempt(owner, releaseChannel: true).ConfigureAwait(false);
            return await JoinVoice(owner, room).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return VoiceError("Голосовой сеанс изменился.", "stale_voice"); }
        catch (ArgumentException) { return VoiceError("Проверьте параметры голосового действия.", "invalid_input"); }
        catch (Exception ex) when (VoicePolicy.IsWireFailure(ex))
        { return VoiceWireError(owner, ex); }
        finally { owner.Voice.Lane.Release(); }
    }

    private UiResult SetVoiceControls(Session owner, UiRequest request)
    {
        VoiceAttempt? attempt;
        lock (sync) attempt = owner.Voice.Attempt;
        if (attempt == null) return VoiceError("Подключитесь к голосу.");
        lock (attempt.Controls)
        lock (sync)
        {
            if (request.VoiceScope is not { } expected || !expected.Matches(snapshot) || !CurrentAttempt(owner, attempt))
                return VoiceError("Голосовой сеанс уже изменился.", "stale_voice");
            if (snapshot.Voice.Phase != VoicePhase.Connected || attempt.Media is not { } media)
                return VoiceError("Подождите подключения к голосу.");
            if (request.Action == UiAction.SetPeerVolume)
            {
                if (request.Volume is not { } level || !SettingsRules.Range(level, snapshot.Capabilities.MaxPeerVolume)
                    || !int.TryParse(request.TargetId, out var peer) || peer <= 0)
                    return VoiceError("Проверьте участника и громкость от 0 до 100.", "invalid_input");
                if (!media.TrySetLevel(peer, level))
                    return VoiceError("Звук участника пока недоступен.", "peer_unavailable");
                var peers = media.ReadPeers();
                Publish(snapshot with { Voice = snapshot.Voice with { Peers = peers } });
                return VoiceOk();
            }
            if (request.Enabled is not { } enabled)
                return VoiceError("Укажите состояние устройства.", "invalid_input");
            if (request.Action == UiAction.SetMicrophone)
            {
                media.SetMuted(!enabled);
                owner.Voice.Muted = !enabled;
            }
            else
            {
                media.SetDeaf(enabled);
                owner.Voice.Deaf = enabled;
            }
            Publish(snapshot with { Voice = snapshot.Voice with { Muted = owner.Voice.Muted, Deafened = owner.Voice.Deaf } });
            return VoiceOk();
        }
    }

    private async Task<UiResult> LeaveChannel(Session owner, VoiceRoomKey room)
    {
        lock (sync)
        {
            if (!IsCurrent(owner) || snapshot.Voice.Room != room) return VoiceError("Канал уже изменился.", "stale_voice");
            owner.Voice.Recovery = null;
            InvalidateAttempt(owner);
            Publish(snapshot with { Voice = snapshot.Voice with { Phase = VoicePhase.Leaving, Peers = [] } });
        }
        try { await StopAttempt(owner, releaseChannel: true).ConfigureAwait(false); }
        finally
        {
            lock (sync)
                if (IsCurrent(owner)) Publish(snapshot with { Voice = EmptyVoice(snapshot.Voice.Generation + 1, null) });
        }
        return VoiceOk();
    }

    private async Task<UiResult> ControlCall(Session owner, UiRequest request)
    {
        var voice = owner.Voice;
        var action = request.Action;
        long key;
        bool reply;
        string? peer = request.TargetId;
        lock (sync)
        {
            if (request.VoiceScope is not { } expected || !expected.Matches(snapshot))
                return VoiceError("Голосовой сеанс уже изменился.", "stale_voice");
            var call = snapshot.Call;
            if (action == UiAction.EndCall && snapshot.Voice.Room == PrivateRoom(request.RingKey!.Value))
                InvalidateAttempt(owner);
            reply = action == UiAction.AcceptCall && call.Phase == CallPhase.Incoming;
            if (action == UiAction.StartCall)
            {
                key = VoicePolicy.ParseId(peer);
                if (key <= 0 || call.RingKey != null || snapshot.Voice.Room != null ||
                    !snapshot.Contacts.Any(c => c.Id == peer && c.Relationship == Relationship.Friend))
                    return VoiceError("Звонок доступен другу, когда вы свободны.");
            }
            else
            {
                if (request.RingKey is not < 0 || request.RingKey != call.RingKey ||
                    action == UiAction.DeclineCall && call.Phase != CallPhase.Incoming ||
                    action == UiAction.AcceptCall && (call.Phase is not (CallPhase.Incoming or CallPhase.Connecting) ||
                        snapshot.Voice.Room != null || voice.ConsentedRing == call.RingKey))
                    return VoiceError("Этот вызов уже изменился.", "stale_call");
                key = request.RingKey.Value;
            }
            voice.CallBusy = true;
            voice.CallVersion++;
        }

        try
        {
            if (action == UiAction.StartCall)
            {
                var outgoing = await owner.Backend.CallControlAsync("dial", key, owner.Lifetime.Token).ConfigureAwait(false);
                lock (sync)
                {
                    if (!VoiceAllowed(owner)) return VoiceError("Сеанс изменился.", "stale_session");
                    voice.ConsentedRing = outgoing.RingKey;
                    Publish(snapshot with { Call = outgoing with { PeerId = peer } });
                }
            }
            else if (action == UiAction.AcceptCall)
            {
                CallSnapshot? accepted = reply
                    ? await owner.Backend.CallControlAsync("answer", key, owner.Lifetime.Token).ConfigureAwait(false) : null;
                lock (sync)
                {
                    if (!VoiceAllowed(owner)) return VoiceError("Сеанс изменился.", "stale_session");
                    voice.ConsentedRing = key;
                    Publish(snapshot with { Call = (accepted ?? snapshot.Call) with { Phase = CallPhase.Connecting } });
                }
                return await JoinVoice(owner, PrivateRoom(key)).ConfigureAwait(false);
            }
            else
            {
                lock (sync)
                {
                    voice.ConsentedRing = null;
                    voice.Recovery = null;
                }
                bool privateRoom;
                lock (sync) privateRoom = snapshot.Voice.Room == PrivateRoom(key);
                if (action == UiAction.EndCall && privateRoom)
                {
                    await StopAttempt(owner, releaseChannel: false).ConfigureAwait(false);
                    lock (sync)
                        if (IsCurrent(owner)) Publish(snapshot with { Voice = EmptyVoice(snapshot.Voice.Generation + 1, null) });
                }
                if (!owner.NeedsVerification)
                    await owner.Backend.CallControlAsync("hangup", key, owner.Lifetime.Token).ConfigureAwait(false);
                lock (sync)
                    if (IsCurrent(owner)) Publish(snapshot with { Call = new(null, null, null, CallPhase.None, null) });
            }
            return VoiceOk();
        }
        finally
        {
            lock (sync)
            {
                voice.CallVersion++;
                voice.CallBusy = false;
                if (IsCurrent(owner)) QueueReconciliation(owner);
            }
        }
    }

    private async Task<UiResult> JoinVoice(Session owner, VoiceRoomKey room, string? expectedSource = null)
    {
        VoiceAttempt attempt;
        var (sid, rid) = VoicePolicy.ParseRoom(room);
        lock (sync)
        {
            if (!VoiceAllowed(owner) || sid < 0 && (snapshot.Call.RingKey != sid || owner.Voice.ConsentedRing != sid))
                return VoiceError("Сеанс изменился.", "stale_session");
            if (!int.TryParse(snapshot.Account?.SelfId, out var self) || self <= 0)
                return VoiceError("Этот аккаунт пока несовместим с голосом.");
            var stamp = new VoiceStamp(snapshot.AuthEpoch, snapshot.Voice.Generation + 1, room);
            owner.Voice.Attempt = attempt = new(stamp, self, owner.Lifetime.Token);
            owner.Backend.ReserveVoice(stamp);
            Publish(snapshot with { Voice = EmptyVoice(stamp.Generation, room) with
            {
                Phase = expectedSource == null ? VoicePhase.Joining : VoicePhase.Reconnecting,
                Muted = owner.Voice.Muted, Deafened = owner.Voice.Deaf
            } });
        }

        try
        {
            var token = attempt.Stop.Token;
            var joined = await owner.Backend.JoinVoiceAsync(attempt.Stamp, attempt.Self, expectedSource,
                source => Volatile.Write(ref attempt.Source, source), owner.Lifetime.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // The first roster validates membership before constructing the engine/opening devices.
            attempt.Consumer = Task.Run(() => ConsumeVoice(owner, attempt, joined, sid, rid));
            lock (sync) if (IsCurrent(owner)) QueueReconciliation(owner);
            return VoiceOk();
        }
        catch (OperationCanceledException) when (attempt.Stop.IsCancellationRequested)
        { return VoiceError("Подключение отменено.", "stale_voice"); }
        catch (VoiceOwnershipException)
        {
            await StopAttempt(owner, releaseChannel: false).ConfigureAwait(false);
            MarkVoiceFault(owner, room, "Голосовой сеанс изменился. Для нового подключения требуется ваше действие.");
            return VoiceError("Подключение прервано. Проверьте голос на другом устройстве.", "voice_owner_changed");
        }
        catch (Exception ex) when (VoicePolicy.IsWireFailure(ex))
        {
            await StopAttempt(owner, releaseChannel: false).ConfigureAwait(false);
            if (expectedSource != null && !VoicePolicy.IsUnauthorized(ex))
            {
                lock (sync)
                    if (VoiceAllowed(owner) && ScheduleRecovery(owner, room, expectedSource)) return VoiceOk();
            }
            MarkVoiceFault(owner, room, "Не удалось подключиться к голосу.");
            return VoiceWireError(owner, ex);
        }
    }

    private async Task ConsumeVoice(Session owner, VoiceAttempt attempt, OnlineBackend.JoinedVoice joined, long sid, long rid)
    {
        var token = attempt.Stop.Token;
        try
        {
            await foreach (var packet in joined.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                owner.Backend.CheckVoiceRoute(attempt.Stamp);
                if (packet.Room != attempt.Stamp.Room || packet.Generation != attempt.Stamp.Generation) continue;
                if (packet.State is not { } state || packet.RecoveryRequired) throw new JsonException("Voice state lost.");
                var presence = VoicePolicy.FindSelf(state, attempt.Self, sid);
                var source = Volatile.Read(ref attempt.Source);
                if (presence == null) throw new JsonException("Voice membership lost.");
                if (presence.Value.Room != rid || source != presence.Value.Source) throw new VoiceOwnershipException();

                if (attempt.Media == null)
                {
                    token.ThrowIfCancellationRequested();
                    var media = mediaFactory!(new(attempt.Self, sid, rid, joined.Ice),
                        (signal, isCurrent, ct) => owner.Backend.SendVoiceSignalAsync(attempt.Stamp, signal, isCurrent, ct));
                    lock (attempt.Controls) attempt.Media = media;
                }

                lock (sync)
                    if (!CurrentAttempt(owner, attempt)) return;
                lock (attempt.Controls)
                {
                    token.ThrowIfCancellationRequested();
                    if (attempt.Media.NeedsRecovery) throw new InvalidOperationException("Voice device lost.");
                    attempt.Media.SetMuted(owner.Voice.Muted);
                    attempt.Media.SetDeaf(owner.Voice.Deaf);
                }
                await attempt.Media.Sync(state, token).ConfigureAwait(false);
                owner.Backend.CheckVoiceRoute(attempt.Stamp);
                ImmutableArray<PeerSnapshot> peers;
                lock (attempt.Controls)
                {
                    peers = attempt.Media.ReadPeers();
                    ApplyVoicePeers(owner, attempt, peers, sid,
                        attempt.StreamLane.CurrentCount != 0 ? (attempt.Media as IStreamMedia)?.ReadStream() : null);
                }

                // During negotiation only, get the next offer/answer without waiting for chat.
                // A regular poll delivering state first cancels this wait. One consumer per attempt.
                int delay = peers.Any(p => p.Connection != "connected") ? 150 :
                    peers.IsEmpty && (sid < 0 || attempt.StableSince is { } joinedAt &&
                        clock.GetElapsedTime(joinedAt) < TimeSpan.FromSeconds(3)) ? 250 : 800;
                if (interval.TotalMilliseconds > delay && !joined.Reader.TryPeek(out _))
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                    wait.CancelAfter(delay);
                    try { await joined.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && wait.IsCancellationRequested)
                    {
                        if (!joined.Reader.TryPeek(out _))
                            await owner.Backend.RefreshVoiceAsync(attempt.Stamp, token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (sync)
            {
                if (!CurrentAttempt(owner, attempt)) return;
                if (VoicePolicy.IsUnauthorized(ex))
                {
                    HandleReadFailure(owner, ex);
                    return;
                }
                var source = Volatile.Read(ref attempt.Source);
                bool ownershipChanged = ex is VoiceOwnershipException;
                InvalidateAttempt(owner);
                if (ownershipChanged) owner.Voice.ConsentedRing = null;
                bool retry = !ownershipChanged && attempt.Media != null && source != null &&
                    ScheduleRecovery(owner, attempt.Stamp.Room, source);
                if (!retry) MarkVoiceFault(owner, attempt.Stamp.Room,
                    ownershipChanged ? "Голосовой сеанс изменился на другом устройстве." : "Голосовое подключение прервано.");
                // The consumer never awaits teardown of itself.
                _ = Task.Run(() => DrainFailedAttempt(owner, attempt, releaseChannel: !ownershipChanged && !retry));
            }
        }
    }

    private bool CurrentAttempt(Session owner, VoiceAttempt attempt) => VoiceAllowed(owner)
        && ReferenceEquals(owner.Voice.Attempt, attempt) && !attempt.Stop.IsCancellationRequested
        && snapshot.AuthEpoch == attempt.Stamp.Epoch && snapshot.Voice.Generation == attempt.Stamp.Generation;

    private void ApplyVoicePeers(Session owner, VoiceAttempt attempt, ImmutableArray<PeerSnapshot> peers, long sid, StreamMediaState? stream)
    {
        lock (sync)
        {
            if (!CurrentAttempt(owner, attempt)) return;
            attempt.StableSince ??= clock.GetTimestamp();
            if (clock.GetElapsedTime(attempt.StableSince.Value) >= TimeSpan.FromSeconds(30)) owner.Voice.Retries.Clear();
            var voice = snapshot.Voice;
            var call = snapshot.Call;
            if (sid < 0 && call.RingKey == sid && !owner.Voice.CallBusy)
                call = call with { Phase = peers.Any(peer => peer.Connection == "connected") ? CallPhase.Active : CallPhase.Connecting };
            Publish(snapshot with { Call = call, Voice = voice with
            {
                Phase = VoicePhase.Connected,
                Peers = voice.Peers.SequenceEqual(peers) ? voice.Peers : peers,
                Share = stream != null && attempt.StreamLane.CurrentCount != 0 ? MergeStream(voice.Share, stream) : voice.Share
            } });
        }
    }

    private bool ScheduleRecovery(Session owner, VoiceRoomKey room, string source)
    {
        var voice = owner.Voice;
        var now = clock.GetTimestamp();
        while (voice.Retries.TryPeek(out var oldest) && clock.GetElapsedTime(oldest, now) >= TimeSpan.FromMinutes(1))
            voice.Retries.Dequeue();
        if (voice.Retries.Count >= 3) return false;
        voice.Recovery = (room, source, now,
            TimeSpan.FromSeconds(1 << voice.Retries.Count) + TimeSpan.FromMilliseconds(Random.Shared.Next(501)));
        voice.Retries.Enqueue(now);
        Publish(snapshot with { Voice = snapshot.Voice with { Phase = VoicePhase.Reconnecting, Peers = [] } });
        return true;
    }

    private AppSnapshot ApplyVoiceRing(Session owner, AppSnapshot next, PollResult update)
    {
        var voice = owner.Voice;
        var call = next.Call;
        if (update.Call is { } fresh && !voice.CallBusy && update.Scope.CallVersion == voice.CallVersion)
        {
            bool same = call.RingKey == fresh.RingKey;
            call = fresh with
            {
                PeerId = same ? call.PeerId : null,
                Phase = same && fresh.Phase == CallPhase.Connecting && call.Phase == CallPhase.Active
                    ? CallPhase.Active : fresh.Phase
            };
        }

        if (voice.ConsentedRing is long intended && call.RingKey != intended && !voice.CallBusy)
            voice.ConsentedRing = null;

        var room = next.Voice.Room;
        if (room is { } current && VoicePolicy.ParseRoom(current).Sid < 0 && call.RingKey != VoicePolicy.ParseRoom(current).Sid &&
            !voice.CallBusy)
        {
            voice.Recovery = null;
            if (voice.Attempt is { } attempt)
            {
                InvalidateAttempt(owner);
                _ = Task.Run(() => DrainFailedAttempt(owner, attempt, releaseChannel: false));
            }
            next = next with { Voice = EmptyVoice(next.Voice.Generation + 1, null) };
        }

        if (next.Connection == ConnectionPhase.Online && VoiceAllowed(owner) && !voice.CallBusy && !voice.ContinuationQueued)
        {
            if (voice.Recovery is { } recovery && clock.GetElapsedTime(recovery.At) >= recovery.Delay &&
                (VoicePolicy.ParseRoom(recovery.Room).Sid > 0 ||
                    update.Call?.RingKey == call.RingKey && update.Call?.Phase == CallPhase.Connecting))
                _ = QueueVoiceContinuation(owner, recovery.Room, recovery.Source);
            else if (next.Voice.Room == null && call.RingKey is long key && key == voice.ConsentedRing &&
                call.Phase == CallPhase.Connecting && voice.PrivateJoinQueued != key)
            {
                voice.PrivateJoinQueued = key;
                _ = QueueVoiceContinuation(owner, PrivateRoom(key), null);
            }
        }
        return next with { Call = call };
    }

    private Task QueueVoiceContinuation(Session owner, VoiceRoomKey room, string? source)
    {
        owner.Voice.ContinuationQueued = true;
        return Task.Run(() => ContinueVoice(owner, room, source));
    }

    private async Task ContinueVoice(Session owner, VoiceRoomKey room, string? source)
    {
        await owner.Voice.Lane.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                if (!VoiceAllowed(owner) || snapshot.Connection != ConnectionPhase.Online) return;
                if (source != null)
                {
                    if (owner.Voice.Recovery is not { } pending || pending.Room != room || pending.Source != source ||
                        clock.GetElapsedTime(pending.At) < pending.Delay) return;
                    owner.Voice.Recovery = null;
                }
                else if (owner.Voice.PrivateJoinQueued != snapshot.Call.RingKey || snapshot.Voice.Room != null ||
                    snapshot.Call.Phase != CallPhase.Connecting) return;
            }
            await StopAttempt(owner, releaseChannel: false).ConfigureAwait(false);
            await JoinVoice(owner, room, source).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (sync)
            {
                if (source == null) owner.Voice.PrivateJoinQueued = null;
                owner.Voice.ContinuationQueued = false;
            }
            owner.Voice.Lane.Release();
        }
    }

    private static VoiceRoomKey PrivateRoom(long key)
    {
        var id = key.ToString(CultureInfo.InvariantCulture);
        return new(id, id);
    }

    private UiResult VoiceWireError(Session owner, Exception error)
    {
        if (VoicePolicy.IsUnauthorized(error))
        {
            HandleReadFailure(owner, error);
            return VoiceError("Сначала проверьте сеанс.", "verification_required");
        }
        if (error is HttpRequestException { StatusCode: HttpStatusCode.BadRequest })
            return VoiceError("Сервер отклонил голосовое действие.", "rejected");
        return VoiceError("Сервер не подтвердил голосовое действие.", "outcome_unknown");
    }

    private void MarkVoiceFault(Session owner, VoiceRoomKey room, string notice)
    {
        lock (sync)
            if (VoiceAllowed(owner)) Publish(snapshot with { Voice = snapshot.Voice with
            {
                Phase = VoicePhase.Faulted, Room = room, Peers = [], Error = notice
            } });
    }

    // Called under sync. Detach the route before waiting for media or issuing wire cleanup.
    private void InvalidateAttempt(Session owner)
    {
        if (owner.Voice.Attempt is not { } attempt) return;
        (attempt.Media as IStreamMedia)?.CloseStreamAdmission();
        owner.Backend.RetireVoice(attempt.Stamp);
        _ = attempt.Stop.CancelAsync();
    }

    private async Task DrainFailedAttempt(Session owner, VoiceAttempt attempt, bool releaseChannel)
    {
        await owner.Voice.Lane.WaitAsync().ConfigureAwait(false);
        try
        {
            bool current;
            lock (sync) current = ReferenceEquals(owner.Voice.Attempt, attempt);
            if (current) await StopAttempt(owner, releaseChannel).ConfigureAwait(false);
        }
        catch (Exception ex) when (VoicePolicy.IsWireFailure(ex)) { if (VoicePolicy.IsUnauthorized(ex)) HandleReadFailure(owner, ex); }
        finally { owner.Voice.Lane.Release(); }
    }

    // Called with the per-session transition lane held, never while holding sync.
    private async Task StopAttempt(Session owner, bool releaseChannel)
    {
        VoiceAttempt? attempt;
        lock (sync)
        {
            attempt = owner.Voice.Attempt;
            if (attempt == null) return;
            InvalidateAttempt(owner);
            owner.Voice.Attempt = null;
        }
        await attempt.Stop.CancelAsync().ConfigureAwait(false);
        try
        {
            if (attempt.Consumer != null) await attempt.Consumer.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await attempt.StreamLane.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (attempt.Media is IStreamMedia streams) await streams.StopStreamsAsync().ConfigureAwait(false);
                }
                finally
                {
                    try { attempt.Media?.Dispose(); }
                    finally { attempt.StreamLane.Release(); }
                }
            }
            finally { attempt.Stop.Dispose(); }
        }
        if (!releaseChannel || VoicePolicy.ParseRoom(attempt.Stamp.Room).Sid < 0 ||
            Volatile.Read(ref attempt.Source) is not { } source || owner.NeedsVerification || owner.Lifetime.IsCancellationRequested)
            return;
        await owner.Backend.ReleaseVoiceAsync(attempt.Stamp, attempt.Self, source, owner.Lifetime.Token).ConfigureAwait(false);
    }

    private Task StopAccountVoice(Session owner, bool notifyServer)
    {
        var voice = owner.Voice;
        voice.Blocked = true;
        if (voice.Probe is { } probe) _ = probe.CancelAsync();
        voice.Recovery = null;
        InvalidateAttempt(owner);
        if (voice.Shutdown is { IsCompleted: false }) return voice.Shutdown;
        if (voice.Attempt == null && voice.ConsentedRing == null && !voice.CallBusy && voice.Probe == null) return Task.CompletedTask;
        return voice.Shutdown = Task.Run(async () =>
        {
            await voice.Lane.WaitAsync().ConfigureAwait(false);
            long? authorizedRing;
            lock (sync)
            {
                authorizedRing = voice.ConsentedRing;
                voice.ConsentedRing = null;
                voice.CallVersion++;
            }
            try
            {
                await StopAttempt(owner, releaseChannel: notifyServer).ConfigureAwait(false);
                if (notifyServer && !owner.NeedsVerification && !owner.Lifetime.IsCancellationRequested && authorizedRing is long key)
                    await owner.Backend.CallControlAsync("hangup", key, owner.Lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (VoicePolicy.IsWireFailure(ex) || ex is OperationCanceledException) { }
            finally
            {
                lock (sync)
                    if (IsCurrent(owner)) Publish(snapshot with
                    {
                        Voice = EmptyVoice(snapshot.Voice.Generation + 1, null),
                        Call = authorizedRing == null ? snapshot.Call : new(null, null, null, CallPhase.None, null)
                    });
                voice.Lane.Release();
            }
        });
    }

    internal Task StopVoiceForAccount(long? epoch = null)
    {
        lock (sync)
            return session is { } owner && (epoch == null || snapshot.AuthEpoch == epoch)
                ? StopAccountVoice(owner, notifyServer: true) : Task.CompletedTask;
    }

    internal void ResumeVoiceAdmission(long epoch)
    {
        lock (sync)
            if (session is { } owner && snapshot.AuthEpoch == epoch && !owner.NeedsVerification)
                owner.Voice.Blocked = false;
    }
}
