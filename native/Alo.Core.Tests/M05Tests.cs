using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M05Tests
{
    private static readonly ConversationKey Room = new(ConversationKind.Channel, "11", "1");
    private static readonly ConversationKey Direct = new(ConversationKind.Direct, "11");
    private static readonly MessageKey Message = new(Room, "17");
    private const string Spaces = """{"user":{"id":21,"name":"Fixture","bound":true},"spaces":[{"id":1,"name":"Space"}]}""";
    private const string Found = """{"messages":[{"id":17,"rid":11,"channel":"One","name":"Peer","body":"Hit"}]}""";
    private const string Context = """{"messages":[{"id":17,"name":"Peer","body":"Hit"}]}""";
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static void Require(bool condition, string label = "unexpected result")
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private static string Standard(string route) => route switch
    {
        "spaces" => Spaces,
        "contacts" => """{"people":[{"id":11,"name":"Peer","status":"friend"}]}""",
        "ring" => """{"unread":2,"latest":30,"requests":[]}""",
        "members" => """{"people":[{"id":21,"name":"Fixture","online":true}]}""",
        "state" => """{"spaceName":"Space","owner":21,"rooms":[{"id":11,"name":"One","kind":"text"},{"id":12,"name":"Two","kind":"text"}],"messages":[],"typing":["Peer"]}""",
        "direct" => """{"messages":[{"id":30,"uid":11,"name":"Peer","body":"DM"}]}""",
        "search" => Found, "around" => Context, "invite" => """{"invite":"code"}""",
        "create" or "join" => """{"id":1}""",
        _ => "{}"
    };

    private static OnlineBackend Wire(Func<string, object?, CancellationToken, Task<JsonElement>>? send = null, TimeSpan? timeout = null)
        => new(send ?? ((action, _, _) => Task.FromResult(Json(Standard(action)))), timeout);

    private static async Task Until(Func<bool> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!done()) await Task.Delay(20, limit.Token);
    }

    internal static async Task Run(Func<string, Func<Task>, Task> check)
    {
        await check("T01 typed reaction keys distinguish identical numeric IDs", async () =>
        {
            var routes = new List<string>();
            await using var backend = Wire((action, body, _) =>
            {
                var json = JsonSerializer.SerializeToElement(body);
                Require(json.GetProperty("mid").GetInt64() == 17 && json.GetProperty(action == "react" ? "rid" : "peer").GetInt64() == 11);
                routes.Add(action);
                return Task.FromResult(Json("{}"));
            });
            Require((await backend.ExecuteAsync(new(UiAction.React, Message: Message, Enabled: true))).Success);
            Require((await backend.ExecuteAsync(new(UiAction.React, Message: new(Direct, "17"), Enabled: true))).Success);
            Require(routes.SequenceEqual(new[] { "react", "direct_react" }));
        });
        await check("T02 mismatched, malformed and mixed keys rejected before HTTP", async () =>
        {
            await using var backend = Wire((_, _, _) => throw new InvalidOperationException("unexpected dispatch"));
            UiRequest[] rejected =
            [
                new(UiAction.SendMessage, Text: "body", Conversation: Room, Reply: new(Direct, "17")),
                new(UiAction.React, Message: Message, Conversation: Direct, Enabled: true),
                new(UiAction.React, Message: new(Room, "-1"), Enabled: true),
                new(UiAction.React, Message: new(Room, "9223372036854775808"), Enabled: true),
                new(UiAction.SendMessage, Text: "body", Conversation: Room, RoomId: "11"),
                new(UiAction.SendMessage, Text: "body", Conversation: Room with { Id = "demo" })
            ];
            foreach (var request in rejected) Require((await backend.ExecuteAsync(request)).Code == "invalid_input");
        });
        await check("T03 both legacy M03 payloads remain supported", async () =>
        {
            var routes = new List<string>();
            await using var backend = Wire((route, body, _) =>
            {
                var json = JsonSerializer.SerializeToElement(body);
                Require(json.GetProperty("text").GetString() == "body" && json.GetProperty("reply").GetInt64() == 17);
                Require(json.GetProperty(route == "send" ? "rid" : "peer").GetInt64() == 11);
                routes.Add(route);
                return Task.FromResult(Json("{}"));
            });
            Require((await backend.ExecuteAsync(new(UiAction.SendMessage, TargetId: "1", RoomId: "11", Text: "body", ReplyId: "17"))).Success);
            Require((await backend.ExecuteAsync(new(UiAction.SendMessage, TargetId: "11", Text: "body", ReplyId: "17"))).Success);
            Require(routes.SequenceEqual(new[] { "send", "direct_send" }));
        });
        await check("T04 all supported route and JSON mappings", RouteMatrix);
        await check("T05 unsupported features do not dispatch", async () =>
        {
            await using var backend = Wire((_, _, _) => throw new InvalidOperationException("unexpected dispatch"));
            foreach (var request in new UiRequest[]
            {
                new(UiAction.DeleteMessage, Message: new(Direct, "17")), new(UiAction.StartCall),
                new(UiAction.UploadAttachment), new(UiAction.DownloadAttachment), new(UiAction.JoinVoice),
                new(UiAction.Typing, Conversation: Direct)
            }) Require((await backend.ExecuteAsync(request)).Code == "not_supported");
        });
        await check("T06 compact search/context do not alter histories", async () =>
        {
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Wire());
            var search = await coordinator.ExecuteAsync(new(UiAction.Search, TargetId: "1", Text: "Hit"));
            var context = await coordinator.ExecuteAsync(new(UiAction.ReadSearchContext, Message: Message));
            Require(search.SearchHits!.Value.Single() == new SearchHit(Message, "One", "Peer", "Hit"));
            Require(context.SearchContext!.Value.Single() == new ContextLine(Message, "Peer", "Hit"));
            Require(coordinator.Snapshot.Histories.IsEmpty);
        });
        await check("T07 optional projection and marker whitelist", () =>
        {
            var input = Json("""{"messages":[{"id":1,"uid":11,"name":"Peer","body":":emoji/happy:","stamp":null,"liked":null},{"id":2,"uid":11,"name":"Peer","body":":stickers/unknown:"},{"id":3,"uid":11,"name":"Peer","body":":stickers/gg:"},{"id":4,"uid":11,"name":"Peer","body":":emoji/happy:","filename":"file.png","bytes":12}]}""");
            var messages = ApiProjection.ReadHistory(Room, input);
            Require(messages[0] is { TimestampUtc: null, Liked: null, ReplyId: null, Emoji: "happy", Attachment: null });
            Require(messages[1] is { Text: ":stickers/unknown:", Sticker: null } && messages[2].Sticker == "gg");
            Require(messages[3] is { Emoji: null, Attachment: { Name: "file.png", Bytes: 12 } });
            return Task.CompletedTask;
        });
        await check("T08 malformed mutation and read are not replayed", async () =>
        {
            int calls = 0;
            await using var backend = Wire((_, _, _) =>
            {
                calls++;
                return Task.FromResult(Json("""{"unexpected":true}"""));
            });
            Require((await backend.ExecuteAsync(new(UiAction.SendMessage, Text: "X", Conversation: Room))).Code == "outcome_unknown");
            Require((await backend.ExecuteAsync(new(UiAction.Invite, TargetId: "1"))).Code == "read_failed" && calls == 2);
        });
        await check("T09 HTTP failures and dispatched timeout policy", async () =>
        {
            var request = new UiRequest(UiAction.SendMessage, Text: "X", Conversation: Room);
            foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.InternalServerError, HttpStatusCode.Unauthorized })
            {
                await using var backend = Wire((_, _, _) => throw new HttpRequestException("fixture", null, status));
                try
                {
                    var result = await backend.ExecuteAsync(request);
                    Require(status != HttpStatusCode.Unauthorized && result.Code ==
                        (status == HttpStatusCode.BadRequest ? "server_rejected" : "outcome_unknown"));
                }
                catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized) { Require(status == error.StatusCode); }
            }
            await using var timed = Wire(async (_, _, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return default;
            }, TimeSpan.FromMilliseconds(20));
            Require((await timed.ExecuteAsync(request)).Code == "outcome_unknown");
        });
        await check("T10 cancellation queued vs dispatched", async () =>
        {
            int calls = 0;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var backend = Wire(async (_, _, ct) =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return default;
            });
            var request = new UiRequest(UiAction.SendMessage, Text: "X", Conversation: Room);
            using var running = new CancellationTokenSource();
            using var queued = new CancellationTokenSource();
            var sent = backend.ExecuteAsync(request, running.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var waiting = backend.ExecuteAsync(request, queued.Token);
            queued.Cancel();
            try { await waiting; throw new InvalidOperationException("queued cancellation returned unexpectedly"); }
            catch (OperationCanceledException) { }
            running.Cancel();
            Require((await sent).Code == "outcome_unknown" && calls == 1);
        });
        await CoordinatorTests(check);
        await SoundTests(check);
        await AuthorizationTests(check);
    }

    private static async Task RouteMatrix()
    {
        (UiRequest Request, string Route, string Body)[] cases =
        [
            (new(UiAction.CreateCommunity, Text: " X "), "create", """{"name":"X"}"""),
            (new(UiAction.JoinCommunity, Text: "code"), "join", """{"invite":"code"}"""),
            (new(UiAction.UpdateCommunity, TargetId: "1", Text: "X"), "rename_space", """{"sid":1,"name":"X"}"""),
            (new(UiAction.CreateChannel, TargetId: "1", Text: "X", Enabled: true), "room", """{"sid":1,"name":"X","kind":"voice"}"""),
            (new(UiAction.CreateChannel, TargetId: "1", Text: "X", Enabled: false), "room", """{"sid":1,"name":"X","kind":"text"}"""),
            (new(UiAction.RenameChannel, TargetId: "1", RoomId: "11", Text: "X"), "rename_room", """{"sid":1,"rid":11,"name":"X"}"""),
            (new(UiAction.Invite, TargetId: "1"), "invite", """{"sid":1}"""),
            (new(UiAction.RotateInvite, TargetId: "1"), "rotate_invite", """{"sid":1}"""),
            (new(UiAction.SendFriendRequest, TargetId: "11"), "friend", """{"peer":11}"""),
            (new(UiAction.AcceptFriend, TargetId: "11"), "friend", """{"peer":11}"""),
            (new(UiAction.DeclineFriend, TargetId: "11"), "unfriend", """{"peer":11}"""),
            (new(UiAction.CancelFriendRequest, TargetId: "11"), "unfriend", """{"peer":11}"""),
            (new(UiAction.RemoveFriend, TargetId: "11"), "unfriend", """{"peer":11}"""),
            (new(UiAction.SendMessage, Text: "X", Conversation: Room, Reply: Message), "send", """{"sid":1,"rid":11,"text":"X","reply":17}"""),
            (new(UiAction.SendSticker, Sticker: "gg", Conversation: Direct), "direct_send", """{"peer":11,"text":":stickers/gg:","reply":null}"""),
            (new(UiAction.SendMessage, Emoji: "happy", Conversation: Direct), "direct_send", """{"peer":11,"text":":emoji/happy:","reply":null}"""),
            (new(UiAction.React, Message: Message, Enabled: false), "react", """{"sid":1,"rid":11,"mid":17,"on":false}"""),
            (new(UiAction.React, Message: new(Direct, "17"), Enabled: true), "direct_react", """{"peer":11,"mid":17,"on":true}"""),
            (new(UiAction.DeleteMessage, Message: Message), "delete_message", """{"sid":1,"rid":11,"mid":17}"""),
            (new(UiAction.ReadSearchContext, Message: Message), "around", """{"sid":1,"rid":11,"mid":17}"""),
            (new(UiAction.Search, TargetId: "1", Text: "X"), "search", """{"sid":1,"query":"X"}"""),
            (new(UiAction.Typing, Conversation: Room), "typing", """{"sid":1,"rid":11}""")
        ];
        foreach (var item in cases)
        {
            await using var backend = Wire((action, body, _) =>
            {
                Require(action == item.Route && JsonSerializer.Serialize(body) == item.Body, item.Route);
                return Task.FromResult(Json(Standard(action)));
            });
            var result = await backend.ExecuteAsync(item.Request);
            Require(result.Success && result.DataId == (item.Route is "create" or "join" ? "1" : null), item.Route);
        }
    }

    private static async Task CoordinatorTests(Func<string, Func<Task>, Task> check)
    {
        await check("T11 fake clock drives one ten-second global refresh", async () =>
        {
            var log = new ConcurrentQueue<string>();
            var clock = new ShiftableClock();
            await using var coordinator = new SessionCoordinator(TimeSpan.FromMilliseconds(25), clock);
            await coordinator.StartSessionAsync(Wire((route, _, _) =>
            {
                log.Enqueue(route);
                return Task.FromResult(Json(Standard(route)));
            }));
            coordinator.StartPolling();
            coordinator.StartPolling();
            await Until(() => log.Count(route => route == "ring") >= 2);
            Require(log.Count(route => route == "contacts") == 1);
            clock.Seconds = 10;
            await Until(() => log.Count(route => route == "contacts") == 2);
            Require(log.Count(route => route == "spaces") == 2);
        });
        await check("T12 acknowledged mutations refresh and are not replayed", async () =>
        {
            var log = new ConcurrentQueue<string>();
            await using var coordinator = new SessionCoordinator(TimeSpan.FromMilliseconds(25));
            await coordinator.StartSessionAsync(Wire((action, _, _) =>
            {
                log.Enqueue(action);
                return Task.FromResult(Json(Standard(action)));
            }));
            coordinator.StartPolling();
            (UiRequest Request, string Route)[] mutations =
            [
                (new(UiAction.CreateCommunity, Text: "Fixture"), "create"), (new(UiAction.JoinCommunity, Text: "code"), "join"),
                (new(UiAction.SendFriendRequest, TargetId: "11"), "friend"), (new(UiAction.RemoveFriend, TargetId: "11"), "unfriend"),
                (new(UiAction.UpdateCommunity, TargetId: "1", Text: "Fixture"), "rename_space"),
                (new(UiAction.CreateChannel, TargetId: "1", Text: "Two", Enabled: false), "room"),
                (new(UiAction.RotateInvite, TargetId: "1"), "rotate_invite")
            ];
            foreach (var mutation in mutations)
            {
                int reads = log.Count(item => item == "contacts");
                Require((await coordinator.ExecuteAsync(mutation.Request)).Success);
                await Until(() => log.Count(item => item == "contacts") > reads);
                Require(log.Count(item => item == mutation.Route) == 1);
            }
            int polls = log.Count(item => item == "ring");
            Require((await coordinator.ExecuteAsync(new(UiAction.SendMessage, Text: "X", Conversation: Room))).Success);
            await Until(() => log.Count(item => item == "ring") > polls);
            Require(log.Count(item => item == "send") == 1);
        });
        await check("T13 search, invite, typing serialize without global refresh", async () =>
        {
            var log = new List<string>();
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Wire((route, _, _) =>
            {
                log.Add(route);
                return Task.FromResult(Json(Standard(route)));
            }));
            var results = await Task.WhenAll(
                coordinator.ExecuteAsync(new(UiAction.Search, TargetId: "1", Text: "X")),
                coordinator.ExecuteAsync(new(UiAction.Invite, TargetId: "1")),
                coordinator.ExecuteAsync(new(UiAction.Typing, Conversation: Room)));
            Require(results.All(result => result.Success));
            Require(log.SequenceEqual(new[] { "spaces", "contacts", "search", "invite", "typing" }));
        });
        await check("T14 navigation rejects old history and typing", async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Wire(async (route, body, ct) =>
            {
                if (route == "state" && JsonSerializer.SerializeToElement(body).GetProperty("rid").GetInt64() == 11)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
                return Json(Standard(route));
            }));
            coordinator.SelectConversation("1", Room);
            var pending = coordinator.PollOnceAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var next = Room with { Id = "12" };
            coordinator.SelectConversation("1", next);
            release.TrySetResult();
            await pending;
            Require(coordinator.Snapshot.Selected == next && !coordinator.Snapshot.Histories.ContainsKey(Room) && coordinator.Snapshot.TypingNames == null);
            await coordinator.PollOnceAsync();
            Require(coordinator.Snapshot.Histories.ContainsKey(next));
        });
        await check("T15 delayed acknowledgement cannot update a replacement session", async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Wire(async (route, _, _) =>
            {
                if (route == "send")
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(4));
                }
                return Json(Standard(route));
            }));
            var before = coordinator.Snapshot;
            var old = coordinator.ExecuteAsync(new(UiAction.SendMessage, Text: "X", Conversation: Room));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await coordinator.StartSessionAsync(Wire((route, _, _) =>
                Task.FromResult(Json(route == "spaces" ? Spaces.Replace("21", "22") : Standard(route)))));
            release.TrySetResult();
            Require(!(await old).Success && coordinator.Snapshot.AuthEpoch > before.AuthEpoch);
            Require(coordinator.Snapshot.Account?.SelfId == "22" && coordinator.Snapshot.Histories.IsEmpty);
            Require(!new UiIntent(before.AuthEpoch, null, null, 0).IsCurrent(coordinator.Snapshot, 0));
        });
        await check("T16 stale social poll preserves ring/declined after ACK or unknown mutation", async () =>
        {
            foreach (bool unknown in new[] { false, true })
            {
                var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var stateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseState = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int polls = 0;
                await using var coordinator = new SessionCoordinator();
                await coordinator.StartSessionAsync(Wire(async (route, _, ct) =>
                {
                    if (route == "send")
                    {
                        sendEntered.TrySetResult();
                        await releaseSend.Task.WaitAsync(ct);
                        if (unknown) throw new HttpRequestException("fixture", null, HttpStatusCode.InternalServerError);
                    }
                    if (route == "ring" && Interlocked.Increment(ref polls) == 1)
                        return Json("""{"key":-7,"name":"Fixture ring","incoming":true,"accepted":false,"declined":-8,"unread":99}""");
                    if (route == "state" && Volatile.Read(ref polls) == 1)
                    {
                        stateEntered.TrySetResult();
                        await releaseState.Task.WaitAsync(ct);
                        return Json(Standard("state").Replace("Peer", "Stale"));
                    }
                    return Json(Standard(route));
                }));
                var events = new ConcurrentQueue<AppSnapshot>();
                coordinator.SnapshotChanged += events.Enqueue;
                coordinator.SelectConversation("1", Room);
                var send = coordinator.ExecuteAsync(new(UiAction.SendMessage, Text: "X", Conversation: Room));
                await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var poll = coordinator.PollOnceAsync();
                releaseSend.TrySetResult();
                await stateEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var result = await send;
                Require(unknown ? result.Code == "outcome_unknown" : result.Success);
                releaseState.TrySetResult();
                await poll;
                await Until(() => coordinator.Snapshot.Histories.ContainsKey(Room));
                Require(!events.Any(snapshot => snapshot.TypingNames is { } names && names.Contains("Stale")));
                Require(events.Any(snapshot => snapshot.Call.RingKey == -7 && snapshot.Declined == -8 && snapshot.UnreadDirect != 99));
            }
        });
        await check("T17 and T21 hidden or revoked DM and continued ring poll", async () =>
        {
            var log = new ConcurrentQueue<string>();
            bool revoked = false;
            await using var coordinator = new SessionCoordinator(TimeSpan.FromMilliseconds(25));
            await coordinator.StartSessionAsync(Wire((route, _, _) =>
            {
                log.Enqueue(route);
                if (route == "direct" && Volatile.Read(ref revoked)) throw new HttpRequestException("fixture", null, HttpStatusCode.BadRequest);
                return Task.FromResult(Json(Standard(route)));
            }));
            coordinator.StartPolling();
            await Until(() => coordinator.Snapshot.UnreadDirect == 2);
            Require(!log.Contains("direct"));
            coordinator.SelectConversation(null, Direct);
            await Until(() => coordinator.Snapshot.Histories.ContainsKey(Direct));
            Volatile.Write(ref revoked, true);
            await Until(() => coordinator.Snapshot.Selected == null);
            Require(coordinator.Snapshot.Auth == AuthPhase.SignedIn && !coordinator.Snapshot.Histories.ContainsKey(Direct));
            int direct = log.Count(route => route == "direct");
            int ring = log.Count(route => route == "ring");
            await Until(() => log.Count(route => route == "ring") >= ring + 2);
            Require(log.Count(route => route == "direct") == direct);
        });
        await check("T18 and T22 missing room and unchanged snapshot", async () =>
        {
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Wire());
            coordinator.SelectConversation("1", Room with { Id = "999" });
            await coordinator.PollOnceAsync();
            Require(coordinator.Snapshot.Selected == null && coordinator.Snapshot.Histories.IsEmpty);
            var previous = coordinator.Snapshot;
            await coordinator.PollOnceAsync();
            Require(coordinator.Snapshot.Revision == previous.Revision);
        });
        await check("T19 membership loss prunes history and navigation", async () =>
        {
            var clock = new ShiftableClock();
            await using var coordinator = new SessionCoordinator(TimeSpan.FromMilliseconds(20), clock);
            await coordinator.StartSessionAsync(Wire((route, _, _) => Task.FromResult(Json(route == "spaces" && clock.Seconds >= 10
                ? """{"user":{"id":21,"name":"Fixture","bound":true},"spaces":[]}""" : Standard(route)))));
            coordinator.SelectConversation("1", Room);
            coordinator.StartPolling();
            await Until(() => coordinator.Snapshot.Histories.ContainsKey(Room));
            clock.Seconds = 10;
            await Until(() => coordinator.Snapshot.Communities.IsEmpty);
            Require(coordinator.Snapshot.Selected == null && coordinator.Snapshot.SelectedSpaceId == null && coordinator.Snapshot.Histories.IsEmpty);
        });
        await check("T20 malformed poll retains last data, clears typing and recovers", async () =>
        {
            bool malformed = false;
            await using var coordinator = new SessionCoordinator(TimeSpan.FromMilliseconds(100));
            await coordinator.StartSessionAsync(Wire((route, _, _) => Task.FromResult(Json(route == "state" && Volatile.Read(ref malformed)
                ? "invalid" : Standard(route)))));
            coordinator.SelectConversation("1", Room);
            coordinator.StartPolling();
            await Until(() => coordinator.Snapshot.TypingNames is { Length: 1 });
            var previous = coordinator.Snapshot.Histories;
            Volatile.Write(ref malformed, true);
            await Until(() => coordinator.Snapshot.Connection == ConnectionPhase.Offline);
            Require(coordinator.Snapshot.Auth == AuthPhase.SignedIn && coordinator.Snapshot.TypingNames == null &&
                coordinator.Snapshot.Histories == previous);
            Volatile.Write(ref malformed, false);
            await Until(() => coordinator.Snapshot.Connection == ConnectionPhase.Online && coordinator.Snapshot.TypingNames is { Length: 1 });
        });
        await check("T52 disposing during a poll cancels a queued search and prevents late publications", async () =>
        {
            var pollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int searches = 0;
            var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(Wire(async (route, _, ct) =>
            {
                if (route == "ring")
                {
                    pollEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                if (route == "search") Interlocked.Increment(ref searches);
                return Json(Standard(route));
            }));
            var polling = coordinator.PollOnceAsync();
            await pollEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var search = coordinator.ExecuteAsync(new(UiAction.Search, TargetId: "1", Text: "Hit"));
            long revision = coordinator.Snapshot.Revision;
            await coordinator.DisposeAsync();
            try { await search; throw new InvalidOperationException("queued search was not cancelled"); }
            catch (OperationCanceledException) { }
            await polling.WaitAsync(TimeSpan.FromSeconds(3));
            Require(searches == 0 && coordinator.Snapshot.Revision == revision);
        });
    }

    private sealed class ShiftableClock : TimeProvider
    {
        internal volatile int Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }

    private static async Task SoundTests(Func<string, Func<Task>, Task> check)
    {
        await using var coordinator = new SessionCoordinator();
        await coordinator.StartSessionAsync(Wire());
        var empty = coordinator.Snapshot with { Selected = Room, SelectedHistoryConfirmed = true,
            FriendRequests = ["11"], UnreadDirect = 1, LatestDirectId = "30" };
        MessageSnapshot Line(string id, string author = "11") => new(new(Room, id), author, "Peer", "Body", null, null, null, null, false, 0);
        AppSnapshot History(AppSnapshot state, params MessageSnapshot[] messages) =>
            state with { Histories = state.Histories.SetItem(Room, messages.ToImmutableArray()) };
        var baseline = History(empty, Line("17"));
        async Task Case(string name, Action<SocialSoundCursor> observe) => await check(name, () =>
        {
            var cursor = new SocialSoundCursor();
            Require(cursor.Observe(baseline) == null, "historical baseline played");
            observe(cursor);
            return Task.CompletedTask;
        });
        await Case("T30 no historical messages, requests or unread sound", _ => { });
        await Case("T31 identical and reaction snapshots silent; one new incoming message", cursor =>
        {
            Require(cursor.Observe(baseline) == null);
            var reacted = History(baseline with { Revision = baseline.Revision + 1 }, Line("17") with { Liked = true, Likes = 1 });
            Require(cursor.Observe(reacted) == null);
            var fresh = History(reacted with { Revision = reacted.Revision + 1 }, Line("17"), Line("18"));
            Require(cursor.Observe(fresh) == "message-in" && cursor.Observe(fresh) == null);
            Require(cursor.Observe(History(fresh with { Revision = fresh.Revision + 1 }, Line("19", "21"))) == null);
        });
        await Case("T32 DM high water survives unread falling to zero", cursor =>
        {
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 1, UnreadDirect = 0, LatestDirectId = null }) == null);
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 2, LatestDirectId = "29" }) == null);
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 3, LatestDirectId = "31" }) == "dm");
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 4, LatestDirectId = "31" }) == null);
        });
        await Case("T33 requests once despite reorder, disappearance and reappearance", cursor =>
        {
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 1, FriendRequests = ["11", "12"] }) == "friend-request");
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 2, FriendRequests = ["12", "11"] }) == null);
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 3, FriendRequests = [] }) == null);
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 4, FriendRequests = ["12"] }) == null);
        });
        await Case("T34 channel switching, deletion and reused IDs do not replay", cursor =>
        {
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 1, Selected = Room with { Id = "12" } }) == null);
            Require(cursor.Observe(baseline with { Revision = baseline.Revision + 2, SelectedHistoryConfirmed = false }) == null);
            var returned = History(baseline with { Revision = baseline.Revision + 3 }, Line("27"));
            Require(cursor.Observe(returned) == null);
            Require(cursor.Observe(History(returned with { Revision = returned.Revision + 1 })) == null);
            Require(cursor.Observe(History(returned with { Revision = returned.Revision + 2 }, Line("27"))) == null);
            Require(cursor.Observe(History(returned with { Revision = returned.Revision + 3 }, Line("28"))) == "message-in");
        });
        await Case("T35 DND, offline, reconnect and epoch isolation", cursor =>
        {
            var quiet = History(baseline with { Revision = baseline.Revision + 1, Account = baseline.Account! with { ServerStatus = "Не беспокоить" } }, Line("18"));
            Require(cursor.Observe(quiet) == null);
            Require(cursor.Observe(quiet with { Revision = quiet.Revision + 1, Account = baseline.Account }) == null);
            Require(cursor.Observe(quiet with { Revision = quiet.Revision + 2, Connection = ConnectionPhase.Offline }) == "connection-lost");
            Require(cursor.Observe(quiet with { Revision = quiet.Revision + 3, Connection = ConnectionPhase.Reconnecting }) == null);
            Require(cursor.Observe(quiet with { Revision = quiet.Revision + 4 }) == "reconnected");
            Require(cursor.Observe(quiet with { AuthEpoch = quiet.AuthEpoch + 1 }) == null);
            Require(cursor.Observe(quiet with { Revision = quiet.Revision + 20 }) == null);
        });
    }

    private static async Task AuthorizationTests(Func<string, Func<Task>, Task> check)
    {
        await check("M05-AUTH-1 and 4 structured background 401 revokes slot; credentials allow re-login", async () =>
        {
            var slot = new MemoryTokenSlot();
            var mode = new Mode();
            await using var owner = new AuthorizationSession(new SessionCoordinator(TimeSpan.FromMilliseconds(25)), new CredentialStore(slot),
                () => new AloApi(new AuthWire(mode)));
            await owner.AuthenticateAsync(false, "Fixture", "");
            Require(slot.Read() == "initial");
            Volatile.Write(ref mode.Value, 1);
            owner.Coordinator.StartPolling();
            await Until(() => owner.CanAuthenticate);
            Require(slot.Read() == null);
            Volatile.Write(ref mode.Value, 0);
            await owner.AuthenticateAsync(true, "fixture", "fixture-password");
            Require(slot.Read() == "second" && owner.Coordinator.Snapshot.Account?.SelfId == "21");
        });
        await check("M05-AUTH-2 generic background 401 re-verifies without deleting credential", async () =>
        {
            var slot = new MemoryTokenSlot();
            var mode = new Mode();
            await using var owner = new AuthorizationSession(new SessionCoordinator(TimeSpan.FromMilliseconds(25)), new CredentialStore(slot),
                () => new AloApi(new AuthWire(mode)));
            await owner.AuthenticateAsync(false, "Fixture", "");
            Volatile.Write(ref mode.Value, 2);
            owner.Coordinator.StartPolling();
            await Until(() => Volatile.Read(ref mode.Hits) > 0);
            Require(slot.Read() == "initial" && owner.Coordinator.Snapshot.Auth == AuthPhase.SignedIn);
            Volatile.Write(ref mode.Value, 0);
            await Until(() => owner.CanUseSocial);
        });
        await check("M05-AUTH-3 invalidation arriving while owner is busy survives release", async () =>
        {
            var slot = new MemoryTokenSlot();
            var mode = new Mode { Held = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            await using var owner = new AuthorizationSession(new SessionCoordinator(TimeSpan.FromMilliseconds(25)), new CredentialStore(slot),
                () => new AloApi(new AuthWire(mode)));
            await owner.AuthenticateAsync(false, "Fixture", "");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mode.Entered = entered;
            Volatile.Write(ref mode.Value, 1);
            var polling = owner.Coordinator.PollOnceAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            var checking = owner.RetryAsync();
            Require(owner.Busy && !owner.CanUseSocial);
            var rejected = await owner.ExecuteSocialAsync(new(UiAction.CreateCommunity, Text: "Forbidden"));
            Require(rejected.Code == "busy");
            mode.Held.TrySetResult();
            await Task.WhenAll(polling, checking).WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => owner.CanAuthenticate);
            Require(slot.Read() == null);
        });
    }

    private sealed class Mode
    {
        internal int Value;
        internal int Hits;
        internal TaskCompletionSource? Held, Entered;
    }

    private sealed class AuthWire(Mode mode) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string action = request.RequestUri!.Segments[^1];
            int value = Volatile.Read(ref mode.Value);
            bool reject = action == "ring" && value != 0;
            if (reject)
            {
                Interlocked.Increment(ref mode.Hits);
                mode.Entered?.TrySetResult();
                if (mode.Held != null) await mode.Held.Task.WaitAsync(ct);
            }
            var body = reject ? value == 1 ? """{"error":"Войдите заново"}""" : """{"error":"generic"}"""
                : action switch { "register" => """{"token":"initial"}""", "login" => """{"token":"second"}""", _ => Standard(action) };
            return new HttpResponseMessage(reject ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
