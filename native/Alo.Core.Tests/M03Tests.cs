using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M03Tests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly ConversationKey First = new(ConversationKind.Channel, "11", "1");
    private static readonly ConversationKey Second = new(ConversationKind.Channel, "12", "1");
    private static readonly ConversationKey Direct = new(ConversationKind.Direct, "9");
    private static readonly VoiceRoomKey Voice = new("1", "13");
    private static readonly PollScope Scope = new(1, 0, 0, null, null, null);
    private const long BigRing = -4000000007;
    private const string MessageFields = """{"id":7,"uid":9,"name":"Peer","body":"Text"}""";

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static JsonElement Bootstrap(string name = "User") => Json($$"""
        {"user":{"id":9,"name":"{{name}}","bound":true,"private":0,"status":"На связи"},"spaces":[{"id":1,"name":"Space"}]}
        """);
    private static JsonElement State(string body = "Text", bool signals = false) => Json($$"""
        {"spaceName":"Space","owner":9,"rooms":[{"id":11,"name":"One","kind":"text"},{"id":12,"name":"Two","kind":"text"},{"id":13,"name":"Voice","kind":"voice"}],
        "messages":[{"id":7,"uid":9,"name":"Peer","body":"{{body}}"}],"people":[],
        "signals":{{(signals ? """[{"peer":9,"source":"test","payload":{"test":true}}]""" : "[]")}}}
        """);
    private static JsonElement Standard(string action) => action switch
    {
        "spaces" => Bootstrap(), "contacts" or "members" => Json("""{"people":[]}"""),
        "state" => State(), "ring" => Json("""{"unread":0,"latest":null,"requests":[]}"""),
        "direct" => Json($$"""{"messages":[{{MessageFields}}]}"""),
        _ => throw new InvalidOperationException("Unexpected API action: " + action)
    };
    private static OnlineBackend Backend(Func<string, object?, CancellationToken, Task<JsonElement>>? send = null,
        TimeSpan? timeout = null)
        => new(send ?? ((action, _, _) => Task.FromResult(Standard(action))), timeout);
    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<T> Wait<T>(Task<T> task) => await task.WaitAsync(TimeSpan.FromSeconds(5));
    private static async Task Wait(Task task) => await task.WaitAsync(TimeSpan.FromSeconds(5));
    private static void Assert(bool condition, string message = "unexpected state")
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    internal static async Task Run(Func<string, Func<Task>, Task> check)
    {
        await check("M03-01 spaces without communities", () =>
        {
            var value = ApiProjection.ReadBootstrap(Json("""{"user":{"id":17,"name":"Empty"},"spaces":[]}"""));
            Assert(value.Account?.SelfId == "17" && value.Communities.IsEmpty);
            return Task.CompletedTask;
        });
        await check("M03-02 community without manufactured rooms", () =>
        {
            var value = ApiProjection.ReadCommunity("1", "2", Json("""{"spaceName":"Empty","owner":null,"rooms":[]}"""));
            Assert(value.Rooms.IsEmpty && value.Owner == null);
            return Task.CompletedTask;
        });
        await check("M03-03 source SelfId determines owner", () =>
        {
            var account = ApiProjection.ReadBootstrap(Bootstrap()).Account!;
            Assert(account.SelfId == "9" && account.Bound == true && account.Private == false);
            Assert(ApiProjection.ReadCommunity("1", account.SelfId, State()).Owner == true);
            Assert(ApiProjection.ReadCommunity("1", "12", State()).Owner == false);
            return Task.CompletedTask;
        });
        await check("M03-04 channel and direct message scope", () =>
        {
            var response = Standard("direct");
            var channel = ApiProjection.ReadHistory(First, response).Single();
            var direct = ApiProjection.ReadHistory(Direct, response).Single();
            Assert(channel.Key.Id == direct.Key.Id && channel.Key != direct.Key && direct.AuthorId == "9");
            return Task.CompletedTask;
        });
        await check("M03-05 UTC, quote, attachment and reactions", () =>
        {
            var response = Json("""
                {"messages":[{"id":7,"uid":9,"name":"Peer","body":"Text","stamp":1700000000,
                "quote":"A quote","filename":"document.pdf","bytes":42,"likes":2,"liked":1,
                "avatar":"classic","frame":"orbit"}]}
                """);
            var value = ApiProjection.ReadHistory(First, response).Single();
            Assert(value.TimestampUtc?.Offset == TimeSpan.Zero && value.TimestampUtc?.ToUnixTimeSeconds() == 1700000000);
            Assert(value.QuoteText == "A quote" && value.ReplyId == null && value.Attachment?.Bytes == 42);
            Assert(value.Attachment?.Name == "document.pdf" && value.Likes == 2 && value.Liked == true);
            Assert(value.Avatar == "classic" && value.Frame == "orbit");
            return Task.CompletedTask;
        });
        await check("M03-06 unknown values and asset whitelist", () =>
        {
            var account = ApiProjection.ReadBootstrap(Json("""
                {"user":{"id":9,"name":"Peer","avatar":"invalid","frame":"invalid","token":"synthetic"},"spaces":[]}
                """)).Account!;
            Assert(account.Bound == null && account.Private == null && account.ServerStatus == null);
            Assert(account.Profile.Avatar == null && account.Profile.Frame == null && account.Profile.Banner == null);
            var contact = ApiProjection.ReadContacts(Json("""{"people":[{"id":6,"name":"Other","status":"future"}]}""")).Single();
            Assert(contact.Relationship == Relationship.Unknown && contact.Online == null);
            var message = ApiProjection.ReadHistory(Direct, Standard("direct")).Single();
            Assert(message.Likes == null && message.Liked == null && message.TimestampUtc == null);
            return Task.CompletedTask;
        });
        await check("M03-07 valid legacy emoji and sticker markers", () =>
        {
            Assert(ApiProjection.ReadHistory(First, State(":emoji/happy:")).Single().Emoji == "happy");
            Assert(ApiProjection.ReadHistory(First, State(":stickers/hello:")).Single().Sticker == "hello");
            return Task.CompletedTask;
        });
        await check("M03-08 unknown and partial markers remain text", () =>
        {
            foreach (var marker in new[] { ":emoji/unknown:", ":stickers/unknown:", ":emoji/happy: extra" })
            {
                var value = ApiProjection.ReadHistory(First, State(marker)).Single();
                Assert(value.Text == marker && value.Emoji == null && value.Sticker == null);
            }
            return Task.CompletedTask;
        });
        await check("M03-09 malformed payload publishes no partial state", async () =>
        {
            bool valid = false;
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) => Task.FromResult(action switch
            {
                "ring" => Json("""{"unread":4,"latest":9,"requests":[]}"""),
                "state" when !valid => Json("""{"spaceName":"Modified","owner":9,"rooms":[{"id":11,"name":"One","kind":"text"}],"messages":[{"id":"7"}]}"""),
                _ => Standard(action)
            })));
            coordinator.SelectConversation("1", First);
            var before = coordinator.Snapshot;
            await coordinator.PollOnceAsync();
            Assert(ReferenceEquals(before, coordinator.Snapshot));
            valid = true;
            await coordinator.PollOnceAsync();
            Assert(coordinator.Snapshot.UnreadDirect == 4 && coordinator.Snapshot.Histories.ContainsKey(First));
        });
        await check("M03-10 full negative Int64 ring key", () =>
        {
            var ring = ApiProjection.ReadRing(Scope, Json($$"""{"key":{{BigRing}},"name":"Caller","incoming":true,"accepted":true}"""));
            Assert(ring.Call is { RingKey: BigRing, PeerId: null, Phase: CallPhase.Connecting });
            return Task.CompletedTask;
        });

        await check("M03-11 navigation change rejects stale history", () => Navigation(deliverVoice: false));
        await check("M03-12 active voice state survives navigation change", () => Navigation(deliverVoice: true));
        await check("M03-13 old voice packets do not cross generations", async () =>
        {
            var entered = Signal<bool>();
            var response = Signal<JsonElement>();
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) =>
            {
                if (action != "state") return Task.FromResult(Standard(action));
                entered.TrySetResult(true);
                return response.Task;
            }));
            var old = coordinator.SelectVoice(Voice)!;
            var poll = coordinator.PollOnceAsync();
            await Wait(entered.Task);
            var current = coordinator.SelectVoice(Voice)!;
            response.SetResult(State(signals: true));
            await Wait(poll);
            Assert(!old.TryRead(out _) && !current.TryRead(out _));
            await Wait(old.Completion);
        });
        await check("M03-14 old 401 cannot clear a new auth epoch", async () =>
        {
            var entered = Signal<bool>();
            var response = Signal<JsonElement>();
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) =>
            {
                if (action != "ring") return Task.FromResult(Standard(action));
                entered.TrySetResult(true);
                return response.Task;
            }));
            long epoch = coordinator.Snapshot.AuthEpoch;
            var stale = coordinator.PollOnceAsync();
            await Wait(entered.Task);
            await coordinator.StartSessionAsync(Backend((action, _, _) => Task.FromResult(
                action == "spaces" ? Bootstrap("New account") : Standard(action))));
            response.TrySetException(new AloApiException(HttpStatusCode.Unauthorized, true, "expired"));
            await Wait(stale);
            Assert(coordinator.Snapshot.AuthEpoch > epoch && coordinator.Snapshot.Account?.Profile.Name == "New account");
        });
        await check("M03-15 state, ring and direct never overlap", async () =>
        {
            var entered = Signal<bool>();
            var release = Signal<bool>();
            var order = new ConcurrentQueue<string>();
            int active = 0, maximum = 0;
            await using var coordinator = new SessionCoordinator();
            var backend = Backend(async (action, _, _) =>
            {
                int count = Interlocked.Increment(ref active);
                maximum = Math.Max(maximum, count);
                order.Enqueue(action);
                try
                {
                    if (action == "state" && entered.TrySetResult(true)) await release.Task;
                    return Standard(action);
                }
                finally { Interlocked.Decrement(ref active); }
            });
            await coordinator.StartSessionAsync(backend);
            coordinator.SelectVoice(Voice);
            coordinator.SelectConversation("1", Direct);
            var poll = coordinator.PollOnceAsync();
            await Wait(entered.Task);
            var competing = backend.GetHistoryAsync(Direct, None);
            await coordinator.PollOnceAsync();
            Assert(!competing.IsCompleted && order.Count(item => item == "state") == 1);
            release.SetResult(true);
            await Wait(Task.WhenAll(poll, competing));
            Assert(maximum == 1 && order.SequenceEqual(new[] { "spaces", "contacts", "state", "ring", "direct", "direct" }));
        });
        await check("M03-16 one delivery per received state response", async () =>
        {
            int polls = 0;
            await using var coordinator = new SessionCoordinator();
            var backend = Backend((action, _, _) => Task.FromResult(action == "state"
                ? State(signals: Interlocked.Increment(ref polls) == 1) : Standard(action)));
            await coordinator.StartSessionAsync(backend);
            coordinator.SelectConversation("1", First);
            var inbox = coordinator.SelectVoice(Voice)!;
            await coordinator.PollOnceAsync();
            Assert(inbox.TryRead(out var first) && first.State?.GetProperty("signals").GetArrayLength() == 1);
            Assert(!inbox.TryRead(out _) && polls == 1 && coordinator.Snapshot.Histories[First].Length == 1);
            await backend.GetCommunityAsync("1", None);
            await backend.GetHistoryAsync(First, None);
            Assert(inbox.TryRead(out var second) && second.State?.GetProperty("signals").GetArrayLength() == 0);
            Assert(inbox.TryRead(out var third) && third.State?.GetProperty("signals").GetArrayLength() == 0);
            Assert(!inbox.TryRead(out _) && polls == 3);
            var snapshot = coordinator.Snapshot;
            var data = JsonSerializer.Serialize(new { snapshot.Account, snapshot.Voice, History = snapshot.Histories.Values.ToArray() });
            Assert(!data.Contains("signals", StringComparison.OrdinalIgnoreCase)
                && !data.Contains("\"session\"", StringComparison.OrdinalIgnoreCase));
        });
        await check("M03-17 declined only once and retained across invalid state", async () =>
        {
            int stateReads = 0;
            var seen = new List<long>();
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) => Task.FromResult(action switch
            {
                "ring" => Json($$"""{"declined":{{BigRing}},"requests":[]}"""),
                "state" when ++stateReads == 1 => Json("""{"messages":[]}"""),
                _ => Standard(action)
            })));
            coordinator.SnapshotChanged += snapshot => { if (snapshot.Declined is long id) seen.Add(id); };
            coordinator.SelectConversation("1", First);
            await coordinator.PollOnceAsync();
            Assert(seen.Count == 0);
            await coordinator.PollOnceAsync();
            await coordinator.PollOnceAsync();
            await coordinator.PollOnceAsync();
            Assert(seen.SequenceEqual(new[] { BigRing }));
        });
        await check("M03-18 no update differs from empty and explicit null", async () =>
        {
            var missing = ApiProjection.ReadRing(Scope, Json("{}"));
            var empty = ApiProjection.ReadRing(Scope, Json("""{"requests":[],"unread":0,"latest":null}"""));
            Assert(missing.FriendRequests == null && missing.Unread == null && !missing.LatestDirectIdPresent);
            Assert(empty.FriendRequests?.IsEmpty == true && empty.Unread == 0 && empty.LatestDirectIdPresent);
            await using var backend = Backend((action, _, _) => Task.FromResult(
                action == "direct" ? Json("""{"messages":[]}""") : Standard(action)));
            Assert((await backend.PollAsync(Scope, None)).History == null);
            Assert((await backend.PollAsync(Scope with { Conversation = Direct }, None)).History?.IsEmpty == true);
        });
        await check("M03-19 gate releases after cancellation", async () =>
        {
            await using var gate = new SessionGate();
            var started = Signal<bool>();
            using var cancel = new CancellationTokenSource();
            var first = gate.RunAsync(async ct =>
            {
                started.SetResult(true);
                await Task.Delay(Timeout.Infinite, ct);
                return 1;
            }, cancel.Token);
            await Wait(started.Task);
            using var cancelQueued = new CancellationTokenSource();
            var queued = gate.RunAsync(_ => Task.FromResult(2), cancelQueued.Token);
            cancelQueued.Cancel();
            await Throws<OperationCanceledException>(() => queued);
            cancel.Cancel();
            await Throws<OperationCanceledException>(() => first);
            Assert(await Wait(gate.RunAsync(_ => Task.FromResult(3), None)) == 3);
        });
        await check("M03-20 disposal prevents publications and drains voice feed", async () =>
        {
            var entered = Signal<bool>();
            var received = Signal<JsonElement>();
            var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) =>
            {
                if (action != "state") return Task.FromResult(Standard(action));
                entered.SetResult(true);
                return received.Task;
            }));
            var inbox = coordinator.SelectVoice(Voice)!;
            int callbacks = 0;
            coordinator.SnapshotChanged += _ => Interlocked.Increment(ref callbacks);
            var poll = coordinator.PollOnceAsync();
            await Wait(entered.Task);
            await coordinator.DisposeAsync();
            received.SetResult(State(signals: true));
            await Wait(poll);
            await Wait(inbox.Completion);
            Assert(callbacks == 0 && !inbox.TryRead(out _));
            await Throws<ObjectDisposedException>(() => coordinator.PollOnceAsync());
        });
        await check("M03-21 POST timeout reports outcome unknown without retry", async () =>
        {
            int sends = 0;
            var confirmed = Signal<bool>();
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend(async (action, _, ct) =>
            {
                if (action != "send") return action == "state" ? State("Server copy") : Standard(action);
                Interlocked.Increment(ref sends);
                await Task.Delay(Timeout.Infinite, ct);
                return Json("{}");
            }, TimeSpan.FromMilliseconds(150)));
            coordinator.SelectConversation("1", First);
            coordinator.SnapshotChanged += snapshot =>
            {
                if (snapshot.Histories.TryGetValue(First, out var messages) && messages.Single().Text == "Server copy")
                    confirmed.TrySetResult(true);
            };
            var result = await coordinator.ExecuteAsync(new(UiAction.SendMessage, TargetId: "1", RoomId: "11", Text: "Server copy"));
            Assert(result.Code == "outcome_unknown" && !result.Success);
            await Wait(confirmed.Task);
            Assert(sends == 1);
        });
        await check("M03-22 offline and recovery preserve authorization", async () =>
        {
            bool offline = false;
            var states = new List<ConnectionPhase>();
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) =>
            {
                if (offline) throw new HttpRequestException("offline");
                return Task.FromResult(Standard(action));
            }));
            coordinator.SnapshotChanged += snapshot => states.Add(snapshot.Connection);
            long epoch = coordinator.Snapshot.AuthEpoch;
            offline = true;
            await coordinator.PollOnceAsync();
            Assert(coordinator.Snapshot.Account?.SelfId == "9" && coordinator.Snapshot.Auth == AuthPhase.SignedIn);
            offline = false;
            await coordinator.PollOnceAsync();
            Assert(coordinator.Snapshot.AuthEpoch == epoch && coordinator.Snapshot.Account?.SelfId == "9");
            Assert(states.SequenceEqual(new[] { ConnectionPhase.Offline, ConnectionPhase.Reconnecting, ConnectionPhase.Online }));
        });
        await check("M03-23 unsupported commands do not call transport", async () =>
        {
            await using var backend = Backend((_, _, _) => throw new InvalidOperationException("Unexpected network call"));
            var result = await backend.ExecuteAsync(new(UiAction.StartRecording), None);
            Assert(!result.Success && result.Code == "not_supported");
        });
        await check("M03-extra current 401 requires authorization", async () =>
        {
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) => action == "ring"
                ? Task.FromException<JsonElement>(new AloApiException(HttpStatusCode.Unauthorized, true, "expired"))
                : Task.FromResult(Standard(action))));
            long epoch = coordinator.Snapshot.AuthEpoch;
            await coordinator.PollOnceAsync();
            Assert(coordinator.Snapshot.Auth == AuthPhase.SignedOut && coordinator.Snapshot.Account == null &&
                coordinator.Snapshot.AuthEpoch > epoch);
        });
        await check("M03-extra opaque 401 blocks commands and rechecks spaces", async () =>
        {
            int rings = 0, verifications = 0;
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) =>
            {
                if (action == "ring")
                {
                    rings++;
                    return Task.FromException<JsonElement>(new AloApiException(HttpStatusCode.Unauthorized, false, "opaque"));
                }
                if (action == "spaces") verifications++;
                return Task.FromResult(Standard(action));
            }));
            var epoch = coordinator.Snapshot.AuthEpoch;
            await coordinator.PollOnceAsync();
            Assert(coordinator.Snapshot.Account?.SelfId == "9" && coordinator.Snapshot.AuthEpoch == epoch);
            Assert((await coordinator.ExecuteAsync(new(UiAction.CreateCommunity, Text: "blocked"))).Code == "verification_required");
            await coordinator.PollOnceAsync();
            Assert(coordinator.Snapshot.Connection == ConnectionPhase.Online && verifications == 2 && rings == 1);
        });
        await check("M03-extra revisions publish only for changed snapshots", async () =>
        {
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend());
            coordinator.SelectConversation("1", First);
            long baseline = coordinator.Snapshot.Revision;
            await coordinator.PollOnceAsync();
            long previous = coordinator.Snapshot.Revision;
            Assert(previous > baseline);
            await coordinator.PollOnceAsync();
            Assert(previous == coordinator.Snapshot.Revision);
        });
        await check("M03-extra voice transport failure asks for recovery", async () =>
        {
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend((action, _, _) => action == "state"
                ? Task.FromException<JsonElement>(new HttpRequestException("response lost"))
                : Task.FromResult(Standard(action))));
            var inbox = coordinator.SelectVoice(Voice)!;
            await coordinator.PollOnceAsync();
            Assert(inbox.TryRead(out var item) && item.RecoveryRequired && item.State == null);
        });
        await check("M03-extra reentrant observers see ordered revisions", async () =>
        {
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Backend());
            var observed = new List<long>();
            coordinator.SnapshotChanged += snapshot =>
            {
                if (snapshot.Selected == First) coordinator.SelectConversation("1", Second);
            };
            coordinator.SnapshotChanged += snapshot => observed.Add(snapshot.Revision);
            coordinator.SelectConversation("1", First);
            Assert(observed.Count == 2 && observed[0] + 1 == observed[1] && coordinator.Snapshot.Selected == Second);
        });
    }

    private static async Task Navigation(bool deliverVoice)
    {
        var request = Signal<JsonElement>();
        var response = Signal<JsonElement>();
        await using var coordinator = new SessionCoordinator();
        await coordinator.StartSessionAsync(Backend((action, args, _) =>
        {
            if (action != "state") return Task.FromResult(Standard(action));
            if (request.TrySetResult(JsonSerializer.SerializeToElement(args))) return response.Task;
            return Task.FromResult(State("Current"));
        }));
        var inbox = deliverVoice ? coordinator.SelectVoice(Voice) : null;
        coordinator.SelectConversation("1", First);
        var poll = coordinator.PollOnceAsync();
        Assert((await Wait(request.Task)).GetProperty("rid").GetInt64() == 11);
        coordinator.SelectConversation("1", Second);
        response.SetResult(State("Stale", signals: true));
        await Wait(poll);
        Assert(!coordinator.Snapshot.Histories.ContainsKey(First) && coordinator.Snapshot.Selected == Second);
        if (inbox != null)
            Assert(inbox.TryRead(out var packet) && packet.State?.GetProperty("signals").GetArrayLength() == 1);
        await coordinator.PollOnceAsync();
        Assert(coordinator.Snapshot.Histories[Second].Single().Text == "Current");
    }
}

