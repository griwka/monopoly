using System.Diagnostics;
using System.Net;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M05NetworkTests
{
    internal static async Task Run(Uri endpoint, string testDatabase, CancellationToken ct)
    {
        var aSlot = new MemoryTokenSlot();
        var bSlot = new MemoryTokenSlot();
        await using var a = new AuthorizationSession(new SessionCoordinator(TimeSpan.FromMilliseconds(100)), new CredentialStore(aSlot), endpoint);
        await using var b = new AuthorizationSession(new SessionCoordinator(TimeSpan.FromMilliseconds(100)), new CredentialStore(bSlot), endpoint);
        await a.AuthenticateAsync(false, "M05 Primary", "");
        await b.AuthenticateAsync(false, "M05 Primary", "");
        var aid = a.Coordinator.Snapshot.Account!.SelfId;
        var bid = b.Coordinator.Snapshot.Account!.SelfId;
        using var aApi = new AloApi(endpoint) { Token = aSlot.Read() };
        using var bApi = new AloApi(endpoint) { Token = bSlot.Read() };
        await using var owner = new OnlineBackend(aApi, TimeSpan.FromSeconds(15));
        await using var member = new OnlineBackend(bApi, TimeSpan.FromSeconds(15));
        async Task<UiResult> Ok(OnlineBackend backend, UiRequest request)
        {
            var result = await backend.ExecuteAsync(request, ct);
            Require(result.Success, $"{request.Action} failed: {result.Code}");
            return result;
        }
        async Task Reject(OnlineBackend backend, UiRequest request) =>
            Require((await backend.ExecuteAsync(request, ct)).Code == "server_rejected", $"{request.Action} should be rejected");

        var sid = (await Ok(owner, new(UiAction.CreateCommunity, Text: "M05 Community"))).DataId!;
        var code = (await Ok(owner, new(UiAction.Invite, TargetId: sid))).InviteCode!;
        await Reject(member, new(UiAction.Invite, TargetId: sid));
        await Reject(owner, new(UiAction.SendFriendRequest, TargetId: bid));
        Require((await Ok(member, new(UiAction.JoinCommunity, Text: code))).DataId == sid, "joined space ID");
        Require((await Ok(member, new(UiAction.Invite, TargetId: sid))).InviteCode == code, "member invite");
        await Reject(member, new(UiAction.UpdateCommunity, TargetId: sid, Text: "Forbidden"));
        await Reject(member, new(UiAction.CreateChannel, TargetId: sid, Text: "Forbidden", Enabled: false));
        await Reject(member, new(UiAction.RotateInvite, TargetId: sid));
        await Ok(owner, new(UiAction.RotateInvite, TargetId: sid));
        await Reject(member, new(UiAction.JoinCommunity, Text: code));
        Require((await owner.GetCommunityAsync(sid, ct)).Owner == true && (await member.GetCommunityAsync(sid, ct)).Owner == false, "owner roles");
        Console.WriteLine("PASS T23 C# and loopback API: invite, join, permissions and rotation");

        var baseline = await owner.GetCommunityAsync(sid, ct);
        var room = new ConversationKey(ConversationKind.Channel, baseline.Rooms.Single(item => !item.Voice).Id, sid);
        foreach (bool voice in new[] { false, false, true })
            Require((await Ok(owner, new(UiAction.CreateChannel, TargetId: sid, Text: "M05 Duplicate", Enabled: voice))).DataId == null, "no invented channel ID");
        var updated = await owner.GetCommunityAsync(sid, ct);
        var duplicates = updated.Rooms.Where(item => item.Name == "M05 Duplicate").ToArray();
        Require(duplicates.Length == 3 && duplicates.Select(item => item.Id).Distinct().Count() == 3 &&
            duplicates.Count(item => item.Voice) == 1, "duplicate names do not collide");
        var other = new ConversationKey(ConversationKind.Channel, duplicates.First(item => !item.Voice).Id, sid);
        await Ok(owner, new(UiAction.RenameChannel, TargetId: sid, RoomId: other.Id, Text: "M05 other"));
        await Ok(owner, new(UiAction.UpdateCommunity, TargetId: sid, Text: "M05 renamed"));
        Require((await member.GetCommunityAsync(sid, ct)) is { Name: "M05 renamed" } renamed &&
            renamed.Rooms.Any(item => item.Id == other.Id && item.Name == "M05 other"), "renamed space and room");
        Console.WriteLine("PASS T24 C# and loopback API: duplicate names, text and voice metadata");

        var sent = await Ok(owner, new(UiAction.SendMessage, Text: "Старый Уникальный", Conversation: room));
        Require(sent.DataId == null, "no invented message ID");
        var original = (await member.GetHistoryAsync(room, ct)).Single();
        await Reject(member, new(UiAction.SendMessage, Text: "bad quote", Conversation: other, Reply: new(other, original.Key.Id)));
        await Ok(member, new(UiAction.SendMessage, Text: "response", Conversation: room, Reply: original.Key));
        await Ok(member, new(UiAction.React, Message: original.Key, Enabled: true));
        await Reject(member, new(UiAction.DeleteMessage, Message: original.Key));
        var withQuote = await member.GetHistoryAsync(room, ct);
        Require(withQuote[0].Liked == true && withQuote[0].Likes == 1 && withQuote[1].QuoteText == original.Text, "reaction and quote");
        await SeedHistory(testDatabase, room.Id, aid, ct);
        await Ok(owner, new(UiAction.SendMessage, Text: "уникальный второй", Conversation: other));
        var recent = await owner.GetHistoryAsync(room, ct);
        Require(recent.Length == 100 && recent[0].Text == "Граница 2" && recent[^1].Text == "Граница 101", "latest 100 chronological");
        var hits = (await Ok(owner, new(UiAction.Search, TargetId: sid, Text: "УНИКАЛЬНЫЙ"))).SearchHits!.Value;
        Require(hits.Length == 2 && hits.Any(item => item.Key == original.Key) && hits.Any(item => item.Key.Conversation == other), "cross-channel casefold");
        var context = (await Ok(owner, new(UiAction.ReadSearchContext, Message: original.Key))).SearchContext!.Value;
        var capped = (await Ok(owner, new(UiAction.Search, TargetId: sid, Text: "граница"))).SearchHits!.Value;
        var tail = (await Ok(owner, new(UiAction.ReadSearchContext, Message: recent[^1].Key))).SearchContext!.Value;
        Require(context[^1].Key == original.Key && capped.Length == 50 && tail.Length == 15, "search/context limits");
        await Ok(owner, new(UiAction.DeleteMessage, Message: original.Key));
        var survivor = (await Ok(owner, new(UiAction.ReadSearchContext, Message: withQuote[1].Key))).SearchContext!.Value;
        Require(survivor.All(item => item.Key != original.Key), "own delete");
        Console.WriteLine("PASS T25 C# and loopback API: send, reply, react, delete and history cap");
        Console.WriteLine("PASS T26 C# and loopback API: old result, around and search cap");

        await Ok(member, new(UiAction.Typing, Conversation: room));
        var roomScope = new PollScope(1, 0, 0, sid, room, null);
        var otherScope = roomScope with { Conversation = other };
        Require((await owner.PollAsync(roomScope, () => true, ct)).TypingNames is { Length: 1 } &&
            (await member.PollAsync(roomScope, () => true, ct)).TypingNames is { Length: 0 } &&
            (await owner.PollAsync(otherScope, () => true, ct)).TypingNames is { Length: 0 }, "typing scope");
        await Task.Delay(TimeSpan.FromSeconds(4.15), ct);
        Require((await owner.PollAsync(roomScope, () => true, ct)).TypingNames is { Length: 0 }, "typing expiry");
        await Ok(member, new(UiAction.Typing, Conversation: room));
        await Ok(member, new(UiAction.SendMessage, Text: "typing cleared", Conversation: room));
        Require((await owner.PollAsync(roomScope, () => true, ct)).TypingNames is { Length: 0 }, "send clears typing");
        Console.WriteLine("PASS T27 C# and loopback API: server typing, scope and expiration");

        async Task Status(OnlineBackend backend, string id, Relationship state) =>
            Require((await backend.GetContactsAsync(ct)).Single(item => item.Id == id) is var contact &&
                contact.Relationship == state && contact.Online == null, state.ToString());
        await Status(owner, bid, Relationship.New);
        await Ok(owner, new(UiAction.SendFriendRequest, TargetId: bid));
        await Status(owner, bid, Relationship.Sent);
        await Status(member, aid, Relationship.Received);
        await Ok(owner, new(UiAction.CancelFriendRequest, TargetId: bid));
        await Status(member, aid, Relationship.New);
        await Ok(owner, new(UiAction.SendFriendRequest, TargetId: bid));
        await Ok(member, new(UiAction.DeclineFriend, TargetId: aid));
        await Status(owner, bid, Relationship.New);
        await Ok(owner, new(UiAction.SendFriendRequest, TargetId: bid));
        await Ok(member, new(UiAction.AcceptFriend, TargetId: aid));
        await Status(owner, bid, Relationship.Friend);

        var dmToB = new ConversationKey(ConversationKind.Direct, bid);
        var dmToA = new ConversationKey(ConversationKind.Direct, aid);
        await Ok(owner, new(UiAction.SendMessage, Text: "M05 direct", Conversation: dmToB));
        var hidden = new PollScope(1, 0, 0, null, null, null);
        var ring = await member.PollAsync(hidden, () => true, ct);
        Require(ring.Unread == 1 && ring.LatestDirectId != null, "unread and latest");
        Require((await member.PollAsync(hidden, () => true, ct)).Unread == 1, "hidden direct does not read");
        using var thirdApi = new AloApi(endpoint);
        thirdApi.Token = (await thirdApi.Call("register", new { name = "M05 second sender" }, ct)).GetProperty("token").GetString();
        await using var third = new OnlineBackend(thirdApi);
        var thirdId = (await third.GetBootstrapAsync(ct)).Account!.SelfId;
        await Ok(third, new(UiAction.JoinCommunity, Text: (await Ok(owner, new(UiAction.Invite, TargetId: sid))).InviteCode));
        await Ok(third, new(UiAction.SendFriendRequest, TargetId: bid));
        await Ok(member, new(UiAction.AcceptFriend, TargetId: thirdId));
        await Ok(third, new(UiAction.SendMessage, Text: "Second sender", Conversation: dmToB));
        var both = await member.PollAsync(hidden, () => true, ct);
        Require(both.Unread == 2 && both.LatestDirectId != ring.LatestDirectId, "aggregate unread from two peers");
        var direct = (await member.GetHistoryAsync(dmToA, ct)).Single();
        Require((await member.PollAsync(hidden, () => true, ct)).Unread == 1, "reading one peer leaves the other unread");
        Require((await member.GetHistoryAsync(new(ConversationKind.Direct, thirdId), ct)).Single().Text == "Second sender", "second sender");
        var read = await member.PollAsync(hidden, () => true, ct);
        Require(read.Unread == 0 && read.LatestDirectId == null, "explicit direct read clears unread");
        await Ok(member, new(UiAction.SendMessage, Text: "M05 DM reply", Conversation: dmToA, Reply: direct.Key));
        await Ok(member, new(UiAction.React, Message: direct.Key, Enabled: true));
        var thread = await owner.GetHistoryAsync(dmToB, ct);
        Require(thread[0].Likes == 1 && thread[^1].QuoteText == direct.Text, "direct reaction and reply");
        await Ok(owner, new(UiAction.RemoveFriend, TargetId: bid));
        await Status(member, aid, Relationship.New);
        try { await member.GetHistoryAsync(dmToA, ct); throw new InvalidOperationException("DM access after removal"); }
        catch (AloApiException error) when (error.StatusCode == HttpStatusCode.BadRequest) { }
        Console.WriteLine("PASS T28 C# and loopback API: pending, declined, cancelled, accepted and removed");
        Console.WriteLine("PASS T29 C# and loopback API: aggregate unread across two peers and read only when opened");
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("M05 assertion: " + label);
    }

    private static async Task SeedHistory(string testDatabase, string room, string author, CancellationToken ct)
    {
        var fixture = new ProcessStartInfo("python") { UseShellExecute = false, CreateNoWindow = true };
        fixture.ArgumentList.Add("-c");
        fixture.ArgumentList.Add("""
            from contextlib import closing
            import sqlite3, sys, time
            database, room, author = sys.argv[1:]
            with closing(sqlite3.connect(database)) as conn, conn:
                conn.executemany("insert into messages(rid,uid,body,stamp) values(?,?,?,?)",
                    [(int(room), int(author), f"Граница {i}", int(time.time())) for i in range(102)])
            """);
        fixture.ArgumentList.Add(testDatabase);
        fixture.ArgumentList.Add(room);
        fixture.ArgumentList.Add(author);
        using var process = Process.Start(fixture) ?? throw new InvalidOperationException("Python fixture did not start.");
        await process.WaitForExitAsync(ct);
        Require(process.ExitCode == 0, "populate temporary history fixture");
    }
}
