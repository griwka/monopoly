using System.Net;
using System.Text;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M06LifecycleTests
{
    private static readonly ConversationKey Room = new(ConversationKind.Channel, "11", "1");
    private static readonly ConversationKey Other = new(ConversationKind.Channel, "12", "1");
    private const string Bootstrap = """{"user":{"id":21,"name":"Fixture","bound":true},"spaces":[{"id":1,"name":"Space"}]}""";
    private const string History = """{"spaceName":"Space","owner":21,"rooms":[{"id":11,"name":"One","kind":"text"},{"id":12,"name":"Two","kind":"text"}],"messages":[{"id":17,"uid":21,"name":"Fixture","body":"fixture","filename":"file.dat","bytes":1}],"typing":[]}""";

    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly MemoryTokenSlot Slot = new();
        internal readonly SessionCoordinator Coordinator = new();
        internal readonly AuthorizationSession Owner;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Uploads, Downloads, Rings;
        internal bool DropAck, IgnoreCancellation;
        internal TaskCompletionSource? PollEntered, PollRelease;
        internal int StateCalls;
        internal string? Error401;
        internal HttpStatusCode LogoutStatus = HttpStatusCode.OK;

        internal Fixture()
        {
            Slot.Add("fixture");
            Owner = new(Coordinator, new CredentialStore(Slot), () => new AloApi(new Handler(Ordinary), new Handler(Files)));
        }

        private async Task<HttpResponseMessage> Ordinary(HttpRequestMessage request, CancellationToken ct)
        {
            var route = request.RequestUri!.Segments[^1];
            if (route == "ring") Interlocked.Increment(ref Rings);
            if (route == "state" && Interlocked.Increment(ref StateCalls) == 2 && PollEntered != null)
            {
                PollEntered.TrySetResult();
                await PollRelease!.Task.WaitAsync(ct);
                return Reply(History.Replace("file.dat", "stale.dat", StringComparison.Ordinal));
            }
            return route switch
            {
                "spaces" => Reply(Bootstrap),
                "ring" => Reply("""{"unread":0,"latest":null,"requests":[]}"""),
                "state" => Reply(History),
                "contacts" or "members" => Reply("""{"people":[]}"""),
                "logout" when LogoutStatus != HttpStatusCode.OK => Reply("""{"error":"rejected logout"}""", LogoutStatus),
                _ => Reply("{}")
            };
        }

        private async Task<HttpResponseMessage> Files(HttpRequestMessage request, CancellationToken ct)
        {
            bool upload = request.RequestUri!.Segments[^1] == "upload";
            if (upload)
            {
                Interlocked.Increment(ref Uploads);
                await request.Content!.CopyToAsync(Stream.Null, ct);
            }
            else Interlocked.Increment(ref Downloads);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(IgnoreCancellation ? CancellationToken.None : ct);
            if (Error401 != null) return Reply(Error401, HttpStatusCode.Unauthorized);
            if (DropAck) throw new HttpRequestException("Synthetic lost acknowledgement");
            return Reply(upload ? "{}" : """{"content":"YQ=="}""");
        }

        internal async Task Start()
        {
            await Owner.RestoreAsync();
            Coordinator.SelectConversation("1", Room);
            await Coordinator.PollOnceAsync();
            Require(Owner.CanUseSocial && Coordinator.Snapshot.SelectedHistoryConfirmed);
        }

        internal Task<TransferResult> Upload(CancellationToken ct = default, long? epoch = null) =>
            Owner.UploadAsync(Guid.NewGuid(), new(epoch ?? Coordinator.Snapshot.AuthEpoch, Room, null, "fixture.dat", 1,
                _ => Task.FromResult<Stream>(new MemoryStream([1]))), null, ct);

        internal Task<TransferResult> Download(string folder) =>
            Owner.DownloadAsync(Guid.NewGuid(), new(Coordinator.Snapshot.AuthEpoch, new(Room, "17"),
                new("file.dat", 1), folder), null, default);

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            PollRelease?.TrySetResult();
            await Owner.DisposeAsync();
        }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Unexpected file lifecycle");
    }

    internal static async Task Run(Func<string, Func<Task>, Task> check)
    {
        await check("I04 blocked file handler does not hold SessionGate", async () =>
        {
            await using var test = new Fixture();
            await test.Start();
            var uploading = test.Upload();
            await test.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            int before = test.Rings;
            await test.Coordinator.PollOnceAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Require(test.Rings == before + 1 && !uploading.IsCompleted);
            test.Release.TrySetResult();
            Require((await uploading).Outcome == FileOutcome.Success);
        });
        await check("I08 lost acknowledgement is unknown and sends once", async () =>
        {
            await using var test = new Fixture { DropAck = true };
            await test.Start();
            var uploading = test.Upload();
            await test.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            test.Release.TrySetResult();
            Require((await uploading).Outcome == FileOutcome.OutcomeUnknown && test.Uploads == 1);
        });
        await check("I10 stale poll cannot apply after acknowledged upload", async () =>
        {
            await using var test = new Fixture
            {
                PollEntered = new(TaskCreationOptions.RunContinuationsAsynchronously),
                PollRelease = new(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            await test.Start();
            test.Release.TrySetResult();
            var oldPoll = test.Coordinator.PollOnceAsync();
            await test.PollEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require((await test.Upload()).Outcome == FileOutcome.Success);
            test.PollRelease.TrySetResult();
            await oldPoll;
            Require(test.Coordinator.Snapshot.Histories[Room].Single().Attachment?.Name == "file.dat");
        });
        await check("I11 navigation during transfer preserves new selection", async () =>
        {
            await using var test = new Fixture();
            await test.Start();
            var uploading = test.Upload();
            await test.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            test.Coordinator.SelectConversation("1", Other);
            test.Release.TrySetResult();
            Require((await uploading).Outcome == FileOutcome.Success && test.Coordinator.Snapshot.Selected == Other);
        });
        await check("I12 old epoch rejected and I13 old canonical 401 cannot revoke new session", async () =>
        {
            await using var test = new Fixture { IgnoreCancellation = true, Error401 = """{"error":"Войдите заново"}""" };
            await test.Start();
            var epoch = test.Coordinator.Snapshot.AuthEpoch;
            var uploading = test.Upload();
            await test.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var api = new AloApi(new Handler((_, _) => Task.FromResult(Reply(Bootstrap)))) { Token = "new-fixture" };
            Require(await test.Coordinator.StartSessionAsync(new OnlineBackend(api), false) == AuthCheck.Verified);
            Require((await test.Upload(epoch: epoch)).Outcome is FileOutcome.Stale or FileOutcome.Rejected);
            test.Release.TrySetResult();
            _ = await uploading;
            Require(test.Coordinator.Snapshot.Auth == AuthPhase.SignedIn && test.Coordinator.Snapshot.AuthEpoch != epoch);
        });
        await check("I14 logout drains upload, queued work and active download before saving", async () =>
        {
            foreach (bool upload in new[] { true, false })
            {
                using var dir = new M06Tests.FixtureFolder();
                await using var test = new Fixture();
                await test.Start();
                var active = upload ? test.Upload() : test.Download(dir.Path);
                await test.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var queued = test.Upload();
                var logout = test.Owner.LogoutAsync(confirmsRestoredRecovery: true);
                var activeResult = await active.WaitAsync(TimeSpan.FromSeconds(2));
                Require(activeResult.Outcome == (upload ? FileOutcome.OutcomeUnknown : FileOutcome.Cancelled));
                Require((await queued).Outcome == FileOutcome.Cancelled);
                await logout;
                Require(test.Slot.Read() == null && !Directory.EnumerateFiles(dir.Path).Any());
            }
        });
        await check("I15 rejected and ambiguous logout verify and only admit new jobs", async () =>
        {
            foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.InternalServerError })
            {
                await using var test = new Fixture { LogoutStatus = status };
                await test.Start();
                var active = test.Upload();
                await test.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                await test.Owner.LogoutAsync(confirmsRestoredRecovery: true);
                Require((await active).Outcome == FileOutcome.OutcomeUnknown && test.Owner.CanUseSocial && test.Uploads == 1);
                test.Release.TrySetResult();
                Require((await test.Upload()).Outcome == FileOutcome.Success && test.Uploads == 2);
            }
        });
        await check("I18 close drains cancelled file operation before disposal", async () =>
        {
            await using var test = new Fixture();
            await test.Start();
            var active = test.Upload();
            await test.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var pending = Enumerable.Range(0, 7).Select(_ => test.Upload()).ToArray();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            await test.Coordinator.StopFilesForClose().WaitAsync(TimeSpan.FromSeconds(2));
            Require((await Task.WhenAll(pending)).All(job => job.Outcome == FileOutcome.Cancelled) && test.Uploads == 1);
            Console.WriteLine($"PASS P04 scoped close drained one active and seven queued in {timer.Elapsed.TotalMilliseconds:F1} ms");
            Require((await active).Outcome == FileOutcome.OutcomeUnknown && test.Owner.CanClose && test.Slot.Read() != null);
        });
    }
}
