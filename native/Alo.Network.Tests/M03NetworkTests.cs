using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M03NetworkTests
{
    internal static async Task Run(string root, bool filesOnly = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var ct = limit.Token;
        var db = Path.Combine(Path.GetTempPath(), "alo-m03-" + Guid.NewGuid().ToString("N") + ".sqlite");
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var url = new Uri($"http://127.0.0.1:{port}");
        Process? server = null;

        async Task StartServer()
        {
            var info = new ProcessStartInfo("python") { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("server.py");
            info.Environment["SQUAD_HOST"] = "127.0.0.1";
            info.Environment["SQUAD_PORT"] = port.ToString();
            info.Environment["SQUAD_DB"] = db;
            info.Environment["SQUAD_ICE"] = "[]";
            server = Process.Start(info) ?? throw new InvalidOperationException("Python failed to start.");
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (server.HasExited) throw new InvalidOperationException("Temporary server exited.");
                try
                {
                    using var socket = new TcpClient();
                    await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                    return;
                }
                catch (SocketException) when (attempt < 50) { await Task.Delay(100, ct); }
            }
        }

        async Task StopServer()
        {
            if (server == null) return;
            if (!server.HasExited) server.Kill();
            await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            server.Dispose();
            server = null;
        }

        try
        {
            await StartServer();
            if (filesOnly)
            {
                await M06NetworkTests.Run(url, ct);
                return;
            }
            var api = new AloApi(url);
            using var observer = new AloApi(url);
            await using var coordinator = new SessionCoordinator();
            var id = await Register(api, "M03 Primary", ct);
            var peer = await Register(observer, "M03 Observer", ct);
            long voiceSpace = (await observer.Call("create", new { name = "M03 Voice" }, ct)).GetProperty("id").GetInt64();
            var invite = (await observer.Call("invite", new { sid = voiceSpace }, ct)).GetProperty("invite").GetString();
            await api.Call("join", new { invite }, ct);
            await api.Call("friend", new { peer }, ct);
            await observer.Call("friend", new { peer = id }, ct);
            await observer.Call("direct_send", new { peer = id, text = "M03 Direct" }, ct);
            var voiceDescription = await observer.Call("state", new { sid = voiceSpace }, ct);
            long voiceRoom = voiceDescription.GetProperty("rooms").EnumerateArray()
                .Single(item => item.GetProperty("kind").GetString() == "voice").GetProperty("id").GetInt64();
            await api.Call("voice", new { sid = voiceSpace, rid = voiceRoom }, ct);
            await observer.Call("voice", new { sid = voiceSpace, rid = voiceRoom }, ct);
            var peers = (await observer.Call("state", new { sid = voiceSpace }, ct)).GetProperty("people");
            string PeerSession(long who) => peers.EnumerateArray()
                .Single(item => item.GetProperty("id").GetInt64() == who).GetProperty("session").GetString()!;

            var backend = new OnlineBackend(api);
            // The test changes the legacy property after ownership transfer to prove that the backend pins its authorization.
            api.Token = observer.Token;
            await coordinator.StartSessionAsync(backend, ct);
            var bootstrap = coordinator.Snapshot;
            var community = await backend.GetCommunityAsync(voiceSpace.ToString(), ct);
            var direct = await backend.GetHistoryAsync(new(ConversationKind.Direct, peer.ToString()), ct);
            Assert(bootstrap.Account?.SelfId == id.ToString() && bootstrap.Contacts.Single().Relationship == Relationship.Friend);
            Assert(community.Owner == false && community.Rooms.Length == 2 && direct.Single().Text == "M03 Direct");
            Console.WriteLine("PASS M03-24 real bootstrap, community, contacts and direct history; pinned account");

            var created = await backend.ExecuteAsync(new(UiAction.CreateCommunity, Text: "M03 Text"), ct);
            Assert(created.Success && created.DataId != null);
            var textSpace = (await backend.GetCommunityAsync(created.DataId!, ct));
            var textRoom = textSpace.Rooms.Single(item => !item.Voice);
            Assert((await backend.ExecuteAsync(new(UiAction.SendMessage, TargetId: textSpace.Id, RoomId: textRoom.Id, Text: "M03 Chat"), ct)).Success);
            var textKey = new ConversationKey(ConversationKind.Channel, textRoom.Id, textSpace.Id);
            Assert((await backend.GetHistoryAsync(textKey, ct)).Single().Text == "M03 Chat");
            Assert((await backend.ExecuteAsync(new(UiAction.SendMessage, TargetId: peer.ToString(), Text: "M03 Reply"), ct)).Success);
            Assert((await backend.GetHistoryAsync(new(ConversationKind.Direct, peer.ToString()), ct))[^1].Text == "M03 Reply");
            Console.WriteLine("PASS M03-25 create community and send channel/direct messages through OnlineBackend");

            var feed = coordinator.SelectVoice(new VoiceRoomKey(voiceSpace.ToString(), voiceRoom.ToString()))!;
            coordinator.SelectConversation(textSpace.Id, textKey);
            await coordinator.PollOnceAsync(ct);
            Assert(coordinator.Snapshot.Histories[textKey].Single().Text == "M03 Chat");
            Assert(feed.TryRead(out var heartbeat) && heartbeat.Room.SpaceId == voiceSpace.ToString()
                && heartbeat.State?.GetProperty("people").GetArrayLength() == 2 && !feed.TryRead(out _));
            Console.WriteLine("PASS M03-26 independent voice state while another community is selected");

            await observer.Call("signal", new { sid = voiceSpace, peer = id, source = PeerSession(peer), target = PeerSession(id),
                payload = new { testSignal = "fixture" } }, ct);
            await coordinator.PollOnceAsync(ct);
            Assert(feed.TryRead(out var received) && received.State?.GetProperty("signals")[0]
                .GetProperty("payload").GetProperty("testSignal").GetString() == "fixture");
            await coordinator.PollOnceAsync(ct);
            Assert(feed.TryRead(out var following) && following.State?.GetProperty("signals").GetArrayLength() == 0
                && !feed.TryRead(out _));
            Console.WriteLine("PASS M03-27 server signal consumed once by the active voice feed");

            coordinator.StartPolling();
            var pendingUser = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var elapsed = Stopwatch.StartNew();
            var userWait = WaitForUser(pendingUser.Task, ct);
            int ticks = 0;
            while (elapsed.Elapsed < TimeSpan.FromSeconds(31))
            {
                var update = await feed.ReadAsync(ct);
                Assert(!update.RecoveryRequired && update.State.HasValue);
                ticks++;
            }
            Assert(!userWait.IsCompleted && ticks >= 10);
            Assert((await observer.Call("state", new { sid = voiceSpace }, ct)).GetProperty("people").EnumerateArray()
                .Any(item => item.GetProperty("id").GetInt64() == id));
            pendingUser.SetResult();
            await userWait;
            Console.WriteLine($"PASS M03-28 {ticks} heartbeats in {elapsed.Elapsed.TotalSeconds:F1}s during independent user wait");

            await StopServer();
            await Until(coordinator, snapshot => snapshot.Connection == ConnectionPhase.Offline, ct);
            Assert(coordinator.Snapshot.Account?.SelfId == id.ToString());
            await StartServer();
            await Until(coordinator, snapshot => snapshot.Connection == ConnectionPhase.Online, ct);
            Assert(coordinator.Snapshot.Auth == AuthPhase.SignedIn && coordinator.Snapshot.Account?.SelfId == id.ToString());
            Console.WriteLine("PASS M03-29 coordinator recovers after temporary Python restart");

            await coordinator.DisposeAsync();
            Assert(!feed.TryRead(out _));
            await feed.Completion.WaitAsync(ct);
            await StopServer();
            Console.WriteLine("PASS M03-30 coordinator and temporary Python process stopped");

            await StartServer();
            await M04NetworkTests.Run(url, StopServer, StartServer, ct);
            await M05NetworkTests.Run(url, db, ct);
            await M06NetworkTests.Run(url, ct);
        }
        finally
        {
            await StopServer();
            File.Delete(db);
        }
    }

    private static async Task<long> Register(AloApi api, string name, CancellationToken ct)
    {
        api.Token = (await api.Call("register", new { name }, ct)).GetProperty("token").GetString();
        return (await api.Call("spaces", null, ct)).GetProperty("user").GetProperty("id").GetInt64();
    }

    private static Task WaitForUser(Task choice, CancellationToken ct) => choice.WaitAsync(ct);

    private static async Task Until(SessionCoordinator coordinator, Func<AppSnapshot, bool> condition, CancellationToken ct)
    {
        while (!condition(coordinator.Snapshot)) await Task.Delay(60, ct);
    }

    private static void Assert(bool condition)
    {
        if (!condition) throw new InvalidOperationException("M03 integration assertion failed.");
    }
}
