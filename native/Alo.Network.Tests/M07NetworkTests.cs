using Alo.Client.Services.Streaming;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M07NetworkTests
{
    internal static async Task Run(Uri endpoint, AloApi a, AloApi b, int aid, int bid, int sid, int textId, int voiceId)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = limit.Token;
        var room = new VoiceRoomKey(sid.ToString(), voiceId.ToString());
        var text = new ConversationKey(ConversationKind.Channel, textId.ToString(), sid.ToString());
        var direct = new ConversationKey(ConversationKind.Direct, bid.ToString());
        var wire = new WireControl();
        var builtA = new ConcurrentQueue<VoiceRoom>();
        var builtB = new ConcurrentQueue<VoiceRoom>();
        VoiceRoom Media(VoiceJoinOptions options, Func<OutboundVoiceSignal, Func<bool>, CancellationToken, Task> send,
            ConcurrentQueue<VoiceRoom> tracked)
        {
            var media = new VoiceRoom(options, send, useDevices: false) { NoiseSuppression = false };
            tracked.Enqueue(media);
            return media;
        }
        VoiceRoom Current(ConcurrentQueue<VoiceRoom> rooms) => rooms.Last();
        await using var coordinatorA = new SessionCoordinator(Environment.GetEnvironmentVariable("ALO_TEST_REAL_POLL") == "1" ? null : TimeSpan.FromMilliseconds(120), mediaFactory: (options, send) => Media(options, send, builtA));
        await using var coordinatorB = new SessionCoordinator(Environment.GetEnvironmentVariable("ALO_TEST_REAL_POLL") == "1" ? null : TimeSpan.FromMilliseconds(120), mediaFactory: (options, send) => Media(options, send, builtB));
        var slotA = new MemoryTokenSlot();
        var slotB = new MemoryTokenSlot();
        slotA.Add(a.Token!);
        slotB.Add(b.Token!);
        await a.Call("bind_login", new { login = "m07-loopback-owner", password = "m07-disposable-testing" }, ct);
        await using var authA = new AuthorizationSession(coordinatorA, new CredentialStore(slotA),
            () => new AloApi(new WireHandler(endpoint, wire), new WireHandler(endpoint, new())));
        await using var authB = new AuthorizationSession(coordinatorB, new CredentialStore(slotB), endpoint);
        await authA.RestoreAsync();
        await authB.RestoreAsync();
        Check(authA.CanUseSocial && authB.CanUseSocial, "restored both test accounts");
        coordinatorA.StartPolling();
        coordinatorB.StartPolling();
        coordinatorA.SelectConversation(room.SpaceId, text);
        coordinatorB.SelectConversation(room.SpaceId, text);

        async Task Until(Func<bool> ready, string checkpoint, int seconds = 12)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            try { while (!ready()) await Task.Delay(35, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"M07 {checkpoint}: A {coordinatorA.Snapshot.Voice.Phase}/{coordinatorA.Snapshot.Call.Phase}," +
                    $" B {coordinatorB.Snapshot.Voice.Phase}/{coordinatorB.Snapshot.Call.Phase}");
            }
        }

        static bool Connected(SessionCoordinator co) => co.Snapshot.Voice.Peers.Any(p => p.Connection == "connected");
        async Task AudioBoth(VoiceRoom left, VoiceRoom right)
        {
            int fromLeft = right.ReceivedPackets, fromRight = left.ReceivedPackets;
            await Until(() =>
            {
                left.SendAudio(new short[960]);
                right.SendAudio(new short[960]);
                return right.ReceivedPackets > fromLeft && left.ReceivedPackets > fromRight;
            }, "bidirectional Opus");
        }
        static async Task Do(SessionCoordinator owner, UiRequest request)
        {
            var result = await owner.ExecuteAsync(request with { VoiceScope = VoiceCommandScope.From(owner.Snapshot) });
            Check(result.Success, request.Action + " " + result.Code + " " + result.Message);
        }
        async Task JoinBoth()
        {
            var joining = Stopwatch.StartNew();
            await Do(coordinatorA, new(UiAction.JoinVoice, VoiceRoom: room));
            await Do(coordinatorB, new(UiAction.JoinVoice, VoiceRoom: room));
            await Until(() => Connected(coordinatorA) && Connected(coordinatorB), "connected peers", 22);
            Console.WriteLine($"MEASURE both clients connected in {joining.ElapsedMilliseconds} ms (loopback)");
        }
        await Until(() => coordinatorA.Snapshot.SelectedHistoryConfirmed && coordinatorB.Snapshot.SelectedHistoryConfirmed &&
            coordinatorA.Snapshot.Contacts.Any(p => p.Id == bid.ToString()) &&
            coordinatorB.Snapshot.Contacts.Any(p => p.Id == aid.ToString()), "history and friends");

        await b.Call("profile", new { avatar = "astronaut", frame = "comet" }, ct);
        await JoinBoth();
        var left = Current(builtA);
        var right = Current(builtB);
        await AudioBoth(left, right);
        Console.WriteLine("PASS M07 two real coordinators, bidirectional synthetic Opus over WebRTC");

        var originalScope = VoiceCommandScope.From(coordinatorA.Snapshot);
        var rightId = bid.ToString();
        PeerSnapshot Remote() => coordinatorA.Snapshot.Voice.Peers.Single(peer => peer.Id == rightId);
        Check(coordinatorA.Snapshot.Capabilities.MaxPeerVolume == 100 &&
            Remote() is { Avatar: "astronaut", Frame: "comet", Levels.Voice: 100 }, "server appearance and actual volume");
        var samples = Enumerable.Range(0, 960).Select(i => (short)(4500 * Math.Sin(i * 0.06))).ToArray();
        var speakers = new HashSet<string>();
        var probe = new AudioSettingsDevices.MicSample();
        var pcm = new byte[1920];
        Buffer.BlockCopy(samples, 0, pcm, 0, pcm.Length);
        for (int i = 0; i < 150; ++i) probe.Append(pcm, pcm.Length);
        Array.Clear(pcm);
        var replay = probe.Finish(50, false);
        Check(probe.Ready.IsCompletedSuccessfully && replay.Length == 288000 &&
            Math.Abs(AudioSettingsDevices.Peak(replay) - 6.86) < .1, "bounded microphone replay and gain");
        right.SendAudio(samples);
        coordinatorB.ReadSpeakers(VoiceCommandScope.From(coordinatorB.Snapshot), speakers);
        Check(speakers.Contains(rightId), "real outgoing signal lights own row");
        await Do(coordinatorB, new(UiAction.SetMicrophone, Enabled: false));
        right.SendAudio(samples);
        coordinatorB.ReadSpeakers(VoiceCommandScope.From(coordinatorB.Snapshot), speakers);
        Check(!speakers.Contains(rightId), "mute immediately suppresses speech");
        await Do(coordinatorB, new(UiAction.SetMicrophone, Enabled: true));
        Console.WriteLine("PASS bounded 3s PCM replay, gain, local activity and mute");
        await Until(() =>
        {
            right.SendAudio(samples);
            return Remote().Speaking == true;
        }, "remote speech activity");
        await Do(coordinatorA, new(UiAction.SetPeerVolume, TargetId: rightId, Volume: 35));
        Check(Remote().Levels?.Voice == 35, "published applied peer volume");
        var missing = await coordinatorA.ExecuteAsync(new(UiAction.SetPeerVolume, TargetId: "999999",
            Volume: 35, VoiceScope: originalScope), ct);
        Check(!missing.Success && missing.Code == "peer_unavailable", "unknown participant cannot report volume success");
        var excessive = await coordinatorA.ExecuteAsync(new(UiAction.SetPeerVolume, TargetId: rightId,
            Volume: 120, VoiceScope: originalScope), ct);
        Check(!excessive.Success, "volume respects actual capability");
        Console.WriteLine("PASS M08 real profile assets, speech activity, and 0–100 per-peer volume");

        var edit = new AccountEdit("M10 Voice Fixture", "Temporary profile", "Не беспокоить", true);
        var style = new StyleEdit("artist", "halo");
        long profileEpoch = coordinatorA.Snapshot.AuthEpoch;
        Check((await authA.ExecuteSocialAsync(new(UiAction.UpdateProfile, AccountEdit: edit), ct, profileEpoch)).Success,
            "M10 account saved");
        Check((await authA.ExecuteSocialAsync(new(UiAction.UpdateProfileStyle, StyleEdit: style), ct, profileEpoch)).Success,
            "M10 profile style saved");
        var profile = await coordinatorA.ConfirmProfileAsync(profileEpoch, ct);
        Check(OnlineProfileRules.Matches(profile, edit) && OnlineProfileRules.Matches(profile, style), "M10 confirmed profile");
        await coordinatorA.ApplyVoicePreferences(profileEpoch, new SettingsState
        { MicGain = 120, OutputVolume = 0, NoiseSuppression = false });
        Check(left.Gain == 1.2 && !left.NoiseSuppression && VoiceCommandScope.From(coordinatorA.Snapshot) == originalScope,
            "M10 active preferences retain voice attempt");
        Console.WriteLine("PASS M10 real profile, private status and live media preferences");
        await Do(coordinatorA, new(UiAction.SetMicrophone, Enabled: false));
        int aBefore = left.ReceivedPackets;
        await Until(() => { right.SendAudio(new short[960]); return left.ReceivedPackets > aBefore; }, "mute leaves playback enabled");
        int bBefore = right.ReceivedPackets;
        left.SendAudio(new short[960]);
        await Task.Delay(180, ct);
        Check(right.ReceivedPackets == bBefore && left.Muted && !left.Deaf, "muted input only");
        await Do(coordinatorA, new(UiAction.SetDeafen, Enabled: true));
        await Do(coordinatorA, new(UiAction.SetMicrophone, Enabled: true));
        bBefore = right.ReceivedPackets;
        await Until(() => { left.SendAudio(new short[960]); return right.ReceivedPackets > bBefore; }, "deafen leaves mic enabled");
        Check(!left.Muted && left.Deaf, "deaf output only");
        await Do(coordinatorA, new(UiAction.SetDeafen, Enabled: false));
        Console.WriteLine("PASS M07 independent microphone and output controls");

        var generation = coordinatorA.Snapshot.Voice.Generation;
        coordinatorA.SelectConversation(null, direct);
        await Until(() => coordinatorA.Snapshot.SelectedHistoryConfirmed, "direct navigation while in voice");
        coordinatorA.SelectConversation(room.SpaceId, text);
        await Until(() => coordinatorA.Snapshot.SelectedHistoryConfirmed, "channel navigation while in voice");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int fileSize = 8 * 1024 * 1024;
        var job = authA.UploadAsync(Guid.NewGuid(), new(coordinatorA.Snapshot.AuthEpoch, text, null, "m07-voice.bin", fileSize,
            _ => Task.FromResult<Stream>(new PausedUpload(new byte[fileSize], started, gate))), null, ct);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await AudioBoth(left, right);
            Check(!job.IsCompleted && generation == coordinatorA.Snapshot.Voice.Generation,
                "file and navigation retain voice generation");
        }
        finally { gate.TrySetResult(); }
        Check((await job).Outcome == FileOutcome.Success, "8 MiB upload succeeds");
        Console.WriteLine("PASS M07 navigation and 8 MiB transfer while voice carries audio");

        Volatile.Write(ref wire.StalePeer, bid);
        await Until(() => Volatile.Read(ref wire.StalePeer) == 0, "stale signal injected");
        await AudioBoth(left, right);
        Check(generation == coordinatorA.Snapshot.Voice.Generation, "stale SDP did not restart media");
        Console.WriteLine("PASS M07 outdated remote-session signal discarded");

        Volatile.Write(ref wire.DropNetwork, true);
        await Until(() => coordinatorA.Snapshot.Voice.Phase == VoicePhase.Reconnecting, "transport loss detected");
        await Until(() => left.IsDisposed, "old engine disposed");
        Volatile.Write(ref wire.DropNetwork, false);
        await Until(() => generation < coordinatorA.Snapshot.Voice.Generation && Connected(coordinatorA) && Connected(coordinatorB),
            "connected after outage", 22);
        await AudioBoth(Current(builtA), Current(builtB));
        Console.WriteLine("PASS M07 signaling network outage, fresh generation, audio restored");

        foreach (var request in new UiRequest[]
        {
            new(UiAction.SetMicrophone, Enabled: false),
            new(UiAction.SetPeerVolume, TargetId: rightId, Volume: 20),
            new(UiAction.LeaveVoice, VoiceRoom: room),
            new(UiAction.ReconnectVoice)
        })
        {
            var stale = await coordinatorA.ExecuteAsync(request with { VoiceScope = originalScope }, ct);
            Check(!stale.Success && stale.Code == "stale_voice", "old generation cannot mutate " + request.Action);
        }
        Check(Connected(coordinatorA), "stale actions do not detach current voice");
        Console.WriteLine("PASS M08 coordinator rejects stale mic, volume, leave and reconnect");
        await M09NetworkTests.Run(coordinatorA, coordinatorB, Current(builtA), Current(builtB), aid, text, ct);
        if (Environment.GetEnvironmentVariable("ALO_M09P_TEST_DIR") is { } hardwareFolder)
            await M09PHardwareTests.Run(Current(builtA), Current(builtB), aid, hardwareFolder, ct);

        await a.Call("voice", new { sid, rid = voiceId }, ct);
        var otherGeneration = coordinatorA.Snapshot.Voice.Generation;
        await Until(() => coordinatorA.Snapshot.Voice.Phase == VoicePhase.Faulted, "different device detected");
        await Task.Delay(1600, ct);
        Check(otherGeneration == coordinatorA.Snapshot.Voice.Generation && coordinatorA.Snapshot.Voice.Phase == VoicePhase.Faulted,
            "no automatic takeover");
        await Do(coordinatorA, new(UiAction.LeaveVoice, VoiceRoom: room));
        await Do(coordinatorB, new(UiAction.LeaveVoice, VoiceRoom: room));
        var presence = await a.Call("state", new { sid }, ct);
        Check(presence.GetProperty("people").EnumerateArray().Any(p => p.GetProperty("id").GetInt32() == aid),
            "leaving did not evict other device");
        await a.Call("voice", new { sid, rid = (int?)null }, ct);
        Console.WriteLine("PASS M07 leave and another device's voice session preserved");

        await Do(coordinatorA, new(UiAction.StartCall, TargetId: bid.ToString()));
        Check(coordinatorA.Snapshot.Call.Phase == CallPhase.Outgoing, "caller outgoing");
        await Until(() => coordinatorB.Snapshot.Call.Phase == CallPhase.Incoming, "incoming call");
        await Do(coordinatorB, new(UiAction.DeclineCall, RingKey: coordinatorB.Snapshot.Call.RingKey));
        await Until(() => coordinatorA.Snapshot.Call.Phase == CallPhase.None, "decline stops ring");

        await Do(coordinatorB, new(UiAction.StartCall, TargetId: aid.ToString()));
        await Until(() => coordinatorA.Snapshot.Call.Phase == CallPhase.Incoming, "reverse incoming");
        await Do(coordinatorA, new(UiAction.AcceptCall, RingKey: coordinatorA.Snapshot.Call.RingKey));
        await Until(() => coordinatorA.Snapshot.Call.Phase == CallPhase.Active && coordinatorB.Snapshot.Call.Phase == CallPhase.Active, "accepted call active", 22);
        await AudioBoth(Current(builtA), Current(builtB));
        await Do(coordinatorB, new(UiAction.EndCall, RingKey: coordinatorB.Snapshot.Call.RingKey));
        await Until(() => coordinatorA.Snapshot.Voice.Room == null && coordinatorA.Snapshot.Call.Phase == CallPhase.None,
            "remote hangup stops media");
        await Until(() => coordinatorA.Snapshot.Connection == ConnectionPhase.Online &&
            coordinatorB.Snapshot.Connection == ConnectionPhase.Online, "ring poll after hangup");
        Console.WriteLine("PASS M07 both call directions, decline, accept, private audio and hangup");

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var before = (process.HandleCount, process.WorkingSet64);
        for (int i = 0; i < 30; i++)
        {
            await Do(coordinatorA, new(UiAction.JoinVoice, VoiceRoom: room));
            await Until(() => coordinatorA.Snapshot.Voice.Phase == VoicePhase.Connected, "repeated join");
            await Do(coordinatorA, new(UiAction.LeaveVoice, VoiceRoom: room));
            Check(Current(builtA).IsDisposed && coordinatorA.Snapshot.Voice.Phase == VoicePhase.Idle, "released resources after leave");
        }
        process.Refresh();
        Console.WriteLine($"PASS M07 30 isolated join/leave cycles, process handles {before.Item1}/{process.HandleCount}," +
            $" working set MiB {before.Item2 / 1048576}/{process.WorkingSet64 / 1048576}");

        await Do(coordinatorA, new(UiAction.StartCall, TargetId: bid.ToString()));
        await Until(() => coordinatorB.Snapshot.Call.Phase == CallPhase.Incoming, "logout test ring");
        await Do(coordinatorB, new(UiAction.AcceptCall, RingKey: coordinatorB.Snapshot.Call.RingKey));
        await Until(() => coordinatorA.Snapshot.Call.Phase == CallPhase.Active && coordinatorB.Snapshot.Call.Phase == CallPhase.Active, "logout test active", 22);
        await using var liveUntilLogout = new SourceLease(new LegacyFrames(new Pattern()));
        var logoutState = coordinatorA.Snapshot;
        var lastShare = await coordinatorA.ExecuteAsync(new(UiAction.StartShare,
            Capture: new("monitor-logout", "720p", 30, false, 4), VoiceScope: VoiceCommandScope.From(logoutState),
            StreamScope: StreamCommandScope.From(logoutState.Voice.Share)) { Source = liveUntilLogout }, ct);
        Check(lastShare.Success && Current(builtA).Broadcast != null, "active share before logout");
        await authA.LogoutAsync(confirmsRestoredRecovery: true);
        Check(Current(builtA).Broadcast == null, "logout closed share before disposing voice");
        await Until(() => coordinatorA.Snapshot.Auth == AuthPhase.SignedOut && coordinatorB.Snapshot.Call.Phase == CallPhase.None,
            "logout ends call on both sides");
        Check(builtA.All(media => media.IsDisposed) && coordinatorA.Snapshot.Voice.Room == null, "media teardown after logout");
        await Until(() => builtB.All(media => media.IsDisposed), "remote media teardown");
        Console.WriteLine("PASS M07 logout revokes isolated session and releases both media sets");

        await BoundedInbox(ct);
    }

    private static async Task BoundedInbox(CancellationToken ct)
    {
        var stamp = new VoiceStamp(1, 1, new("1", "2"));
        var scope = new PollScope(1, 0, 1, null, null, stamp.Room);
        await using var backend = new OnlineBackend((action, _, _) => Task.FromResult(JsonSerializer.Deserialize<JsonElement>(action switch
        {
            "voice" => """{"iceServers":[]}""",
            "state" => """{"people":[{"id":1,"sid":1,"rid":2,"name":"A","session":"test"}],"signals":[]}""",
            _ => "{}"
        })));
        backend.ReserveVoice(stamp);
        await backend.JoinVoiceAsync(stamp, 1, null, _ => { }, ct);
        for (int i = 0; i <= 8; i++) await backend.PollAsync(scope, ct);
        try { backend.CheckVoiceRoute(stamp); }
        catch (JsonException)
        {
            Console.WriteLine("PASS M07 bounded voice inbox faults on overflow");
            return;
        }
        throw new InvalidOperationException("Voice inbox exceeded its bound without failing");
    }

    private static void Check(bool success, string assertion)
    {
        if (!success) throw new InvalidOperationException("M07 " + assertion);
    }

    private sealed class WireControl
    {
        internal bool DropNetwork;
        internal int StalePeer;
    }

    private sealed class WireHandler(Uri endpoint, WireControl control)
        : DelegatingHandler(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri = new Uri(endpoint, request.RequestUri!.PathAndQuery);
            bool state = request.RequestUri.AbsolutePath == "/api/state";
            if (Volatile.Read(ref control.DropNetwork)) throw new HttpRequestException("Simulated local network interruption");
            var response = await base.SendAsync(request, ct);
            if (!state || !response.IsSuccessStatusCode || Interlocked.Exchange(ref control.StalePeer, 0) is not (> 0 and var peer))
                return response;
            using (response)
            {
                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;
                body["signals"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
                {
                    peer, source = "obsolete-remote-session",
                    payload = new { description = new { type = "answer", sdp = "obsolete SDP" } }
                }));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
            }
        }
    }

    private sealed class PausedUpload(byte[] payload, TaskCompletionSource started, TaskCompletionSource resume)
        : MemoryStream(payload, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= 512 * 1024 && !resume.Task.IsCompleted)
            {
                started.TrySetResult();
                await resume.Task.WaitAsync(cancellationToken);
            }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
