using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M06Tests
{
    private static readonly ConversationKey Room = new(ConversationKind.Channel, "11", "1");
    private static readonly ConversationKey Direct = new(ConversationKind.Direct, "9");
    private static readonly CancellationToken None = CancellationToken.None;

    private static void Require(bool condition, string message = "unexpected result")
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Reject<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    internal static async Task Run(Func<string, Func<Task>, Task> check)
    {
        await check("U01 exact Base64 and HTTP length at boundaries", async () =>
        {
            foreach (int length in new[] { 1, 2, 3, 49151, 49152, 49153, FilePolicy.MaxRaw })
            {
                var bytes = new byte[length];
                new Random(11).NextBytes(bytes);
                var body = await Encode(new MemoryStream(bytes), length);
                using var json = JsonDocument.Parse(body);
                Require(json.RootElement.GetProperty("content").GetBytesFromBase64().AsSpan().SequenceEqual(bytes));
                Require(body.Length == FilePolicy.UploadRoute(Room, null, "test.bin").Prefix.Length + 4 * ((length + 2) / 3) + 2);
            }
        });
        await check("U02 Unicode quotes are escaped without payload injection", async () =>
        {
            const string name = " Русский 🚀\"},\"sid\" ";
            var body = await Encode(new MemoryStream([1]), 1, name);
            using var json = JsonDocument.Parse(body);
            Require(json.RootElement.GetProperty("name").GetString() == name.Trim());
            Require(json.RootElement.EnumerateObject().Count() == 4 && json.RootElement.GetProperty("sid").GetInt32() == 1);
        });
        await check("U03 reject invalid size and filename before dispatch", async () =>
        {
            foreach (int length in new[] { 0, FilePolicy.MaxRaw + 1 })
                await Reject<ArgumentException>(() => Encode(new MemoryStream(), length));
            await Reject<ArgumentException>(() => Encode(new MemoryStream([1]), 1, new string('x', 201)));
        });
        await check("U04 exact upload with nonseekable fragmented reads", async () =>
        {
            var bytes = Enumerable.Range(0, 100000).Select(i => (byte)i).ToArray();
            using var json = JsonDocument.Parse(await Encode(new Fragmented(bytes), bytes.Length));
            Require(json.RootElement.GetProperty("content").GetBytesFromBase64().AsSpan().SequenceEqual(bytes));
        });
        await check("U05 growing or truncated upload cannot complete its envelope", async () =>
        {
            foreach (int sourceLength in new[] { 2, 4 })
            {
                using var source = new Fragmented(new byte[sourceLength]);
                using var sink = new MemoryStream();
                using var content = new StreamingUploadContent(source, FilePolicy.UploadRoute(Room, null, "x").Prefix, 3, None, null);
                bool failed = false;
                try { await content.CopyToAsync(sink); }
                catch (HttpRequestException) { failed = true; }
                Require(failed && !Encoding.UTF8.GetString(sink.ToArray()).EndsWith("\"}", StringComparison.Ordinal));
            }
        });
        await check("U06 serializing upload twice is rejected", async () =>
        {
            using var source = new MemoryStream([1]);
            using var content = new StreamingUploadContent(source, FilePolicy.UploadRoute(Room, null, "x").Prefix, 1, None, null);
            await content.CopyToAsync(Stream.Null);
            await Reject<InvalidOperationException>(() => content.CopyToAsync(Stream.Null));
        });
        await check("U07 fragmented download bytes match", async () =>
        {
            var body = Encoding.UTF8.GetBytes("""{"content":"AAECA/8="}""");
            using var output = new MemoryStream();
            long progress = 0;
            await BoundedDownload.DecodeAsync(new Fragmented(body), body.Length, 5, output, (n, _) => progress = n, None);
            Require(output.ToArray().AsSpan().SequenceEqual(new byte[] { 0, 1, 2, 3, 255 }) && progress == body.Length);
        });
        await check("U08 malformed or ambiguous envelopes produce no decoded output", async () =>
        {
            foreach (var value in new[] { "null", "", "{}", """{"content":"YQ==","content":"YQ=="}""",
                """{"content":"YQ==","extra":0}""", """{"content":"\u0059Q=="}""", """{"content":""" })
                await RejectDownload(value);
        });
        await check("U09 rejects invalid Base64, wrong size and truncated download", async () =>
        {
            foreach (var value in new[] { """{"content":"Y?=="}""", """{"content":"Y==="}""",
                """{"content":"YWI="}""", """{"content":"YQ==""" })
                await RejectDownload(value);
        });
        await check("U10 download cap with and without Content-Length", async () =>
        {
            await RejectDownload("""{"content":"YQ=="}""", 10000000);
            await RejectDownload(new string(' ', 1200));
            using var output = new MemoryStream();
            await BoundedDownload.DecodeAsync(new Fragmented("""{"content":"YQ=="}"""u8.ToArray()), null, 1, output, null, None);
            Require(output.ToArray().Single() == 97);
        });
        await check("U11 Windows basenames remain bounded and path-free", () =>
        {
            foreach (var raw in new[] { "../another.txt", @"\\host\share\file", "x:ads.exe", "a\0b", "CON.txt",
                "COM¹", "a\u202Eb", "a. ", string.Concat(Enumerable.Repeat("🚀", 170)) })
            {
                var name = FilePolicy.SaveName(raw);
                Require(name.Length <= 141 && !name.Any(c => c is '/' or '\\' or ':' or '\0' or '\u202E'));
                Require(name != "CON.txt" && name != "COM¹" && !name.EndsWith('.'));
            }
            return Task.CompletedTask;
        });
        await check("U12 external name collision never overwrites", async () =>
        {
            using var fixture = new FixtureFolder();
            string original = Path.Combine(fixture.Path, "test.dat");
            string saved = await SafeSave.WriteAsync(fixture.Path, "test.dat",
                (stream, ct) => stream.WriteAsync(new byte[] { 7 }, ct).AsTask(), commit =>
                {
                    File.WriteAllBytes(original, [42]);
                    return commit();
                }, None);
            Require(saved != original && File.ReadAllBytes(original).Single() == 42 && File.ReadAllBytes(saved).Single() == 7);
        });
        await check("U13 upload and download route identity and reply restrictions", async () =>
        {
            var post = FilePolicy.UploadRoute(Direct, new(Direct, "8"), "a");
            Require(post.Action == "direct_upload" && Encoding.UTF8.GetString(post.Prefix).Contains("\"reply\":8"));
            Require(FilePolicy.DownloadRoute(new(Room, "8")).Action == "download");
            Require(FilePolicy.DownloadRoute(new(Direct, "8")).Action == "direct_download");
            await Reject<ArgumentException>(() => Task.FromResult(FilePolicy.UploadRoute(Room, new(Room, "8"), "a")));
            await Reject<ArgumentException>(() => Task.FromResult(FilePolicy.UploadRoute(Direct, new(Room, "8"), "a")));
            await Reject<ArgumentException>(() => Task.FromResult(FilePolicy.DownloadRoute(new(Room, "-1"))));
        });
        await check("U14 allowlisted icons and bounded image geometry", async () =>
        {
            Require(FilePolicy.Icon("x.pdf") == "pdf" && FilePolicy.Icon("https://x") == "unknown");
            Require(FilePolicy.Icon("an.HTML") == "code" && !PreviewPolicy.SupportsName("an.HTML"));
            Require(PreviewPolicy.Thumbnail(4000, 2000) == (1024u, 512u));
            await Reject<InvalidDataException>(() => Task.FromResult(PreviewPolicy.Thumbnail(4096, 4096)));
            await Reject<InvalidDataException>(() => Task.FromResult(PreviewPolicy.Thumbnail(4097, 1)));
        });
        await QueueTests(check);
        await WorkerTests(check);
        await M06LifecycleTests.Run(check);
    }

    private static async Task<byte[]> Encode(Stream source, int length, string name = "test.bin")
    {
        using (source)
        using (var output = new MemoryStream())
        using (var content = new StreamingUploadContent(source, FilePolicy.UploadRoute(Room, null, name).Prefix, length, None, null))
        {
            await content.CopyToAsync(output);
            Require(content.Headers.ContentLength == output.Length);
            return output.ToArray();
        }
    }

    private static async Task QueueTests(Func<string, Func<Task>, Task> check)
    {
        await check("U15 queue one active and seven waiting, rejects ninth", async () =>
        {
            await using var queue = new FileQueue();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            var jobs = Enumerable.Range(0, 8).Select(_ => new FileJob(Guid.NewGuid(), None, async (id, ct) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { }
                return new(id, 1, FileOutcome.Cancelled, "cancelled", "");
            }, FileOperation.Download)).ToArray();
            var waiting = queue.TryEnqueue(1, jobs)!;
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(queue.TryEnqueue(1, [jobs[0]]) == null && calls == 1);
            var start = System.Diagnostics.Stopwatch.StartNew();
            await queue.DisposeAsync();
            Require((await Task.WhenAll(waiting)).All(result => result.Outcome == FileOutcome.Cancelled) && calls == 1);
            Console.WriteLine($"PASS P04 eight jobs drained in {start.Elapsed.TotalMilliseconds:F1} ms; one active stream");
        });
        await check("U16 queued cancellation never opens file and drain settles tasks", async () =>
        {
            await using var queue = new FileQueue();
            using var cancelled = new CancellationTokenSource();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var jobs = queue.TryEnqueue(1, [
                new(Guid.NewGuid(), None, async (id, ct) =>
                {
                    await release.Task.WaitAsync(ct);
                    return new(id, 1, FileOutcome.Success, "ok", "");
                }, FileOperation.Download),
                new(Guid.NewGuid(), cancelled.Token, (_, _) =>
                    throw new InvalidOperationException("queued job dispatched"), FileOperation.Upload)])!;
            cancelled.Cancel();
            release.TrySetResult();
            var results = await Task.WhenAll(jobs);
            Require(results[0].Outcome == FileOutcome.Success && results[1].Outcome == FileOutcome.Cancelled);
        });
    }

    private static async Task WorkerTests(Func<string, Func<Task>, Task> check)
    {
        var target = new UploadSpec(1, Room, null, "upload.bin", 1,
            _ => Task.FromResult<Stream>(new MemoryStream([1])));
        async Task<TransferResult> Upload(UploadWire wire, CancellationToken ct = default, Action<HttpRequestException>? auth = null) =>
            await TransferWorker.UploadAsync(Guid.NewGuid(), target, wire, null, () => true, auth ?? (_ => { }), ct);

        await check("U17 cancellation before dispatch and timeout after dispatch are distinct", async () =>
        {
            using var early = new CancellationTokenSource();
            early.Cancel();
            int calls = 0;
            UploadWire wire = (_, _, _, _, dispatched, _, _) =>
            {
                Interlocked.Increment(ref calls);
                dispatched();
                throw new TimeoutException();
            };
            Require((await Upload(wire, early.Token)).Outcome == FileOutcome.Cancelled && calls == 0);
            Require((await Upload(wire)).Outcome == FileOutcome.OutcomeUnknown && calls == 1);
        });
        await check("U18 confirmed rejection, acknowledgement, malformed ack and 5xx", async () =>
        {
            foreach (var (status, json, expected) in new[]
            {
                (HttpStatusCode.BadRequest, """{"error":"rejected"}""", FileOutcome.Rejected),
                (HttpStatusCode.BadRequest, "proxy body", FileOutcome.OutcomeUnknown),
                (HttpStatusCode.OK, "{}", FileOutcome.Success),
                (HttpStatusCode.OK, """{"unexpected":1}""", FileOutcome.OutcomeUnknown),
                (HttpStatusCode.InternalServerError, "{}", FileOutcome.OutcomeUnknown)
            })
            {
                int requests = 0;
                using var api = new AloApi(new Wire((_, _) => throw new InvalidOperationException()),
                    new Wire(async (request, ct) =>
                    {
                        requests++;
                        await request.Content!.CopyToAsync(Stream.Null, ct);
                        return Response(status, json);
                    })) { Token = "fixture" };
                await using var backend = new OnlineBackend(api);
                Require((await Upload(backend.UploadFile!)).Outcome == expected && requests == 1, status.ToString());
            }
        });
        await check("U19 canonical and noncanonical 401 retain distinct auth signals", async () =>
        {
            foreach (bool canonical in new[] { false, true })
            {
                using var api = new AloApi(new Wire((_, _) => throw new InvalidOperationException()),
                    new Wire((_, _) => Task.FromResult(Response(HttpStatusCode.Unauthorized,
                        canonical ? """{"error":"Войдите заново"}""" : """{"error":"upstream"}""")))) { Token = "fixture" };
                await using var backend = new OnlineBackend(api);
                AloApiException? auth = null;
                var result = await Upload(backend.UploadFile!, auth: failure => auth = (AloApiException)failure);
                Require(auth?.InvalidToken == canonical && result.Outcome ==
                    (canonical ? FileOutcome.Rejected : FileOutcome.OutcomeUnknown));
            }
        });
        await check("U20 commit fence cancellation on both sides of rename", async () =>
        {
            using var fixture = new FixtureFolder();
            using var first = new CancellationTokenSource();
            using var second = new CancellationTokenSource();
            Func<Stream, CancellationToken, Task> fill = (stream, ct) => stream.WriteAsync(new byte[] { 4 }, ct).AsTask();
            await Reject<OperationCanceledException>(() => SafeSave.WriteAsync(fixture.Path, "test.bin", fill,
                commit => { first.Cancel(); return commit(); }, first.Token));
            Require(!Directory.EnumerateFiles(fixture.Path).Any());
            string saved = await SafeSave.WriteAsync(fixture.Path, "test.bin", fill,
                commit => { var file = commit(); second.Cancel(); return file; }, second.Token);
            Require(File.ReadAllBytes(saved).Single() == 4);
        });
        await check("U21 failed save cleans only its own temporary file", async () =>
        {
            using var fixture = new FixtureFolder();
            string unrelated = Path.Combine(fixture.Path, ".alo-foreign.part");
            File.WriteAllBytes(unrelated, [42]);
            await Reject<IOException>(() => SafeSave.WriteAsync(fixture.Path, "file.bin", async (output, ct) =>
            {
                await output.WriteAsync(new byte[] { 1, 2 }, ct);
                throw new IOException("Synthetic disk failure");
            }, commit => commit(), None));
            await Reject<IOException>(() => SafeSave.WriteAsync(Path.Combine(fixture.Path, "missing"), "file.bin",
                (_, _) => Task.CompletedTask, commit => commit(), None));
            Require(Directory.EnumerateFiles(fixture.Path).Single() == unrelated && File.ReadAllBytes(unrelated).Single() == 42);
        });
        await check("U22 progress callback cannot fail transfer and stale job does not dispatch", async () =>
        {
            using var api = new AloApi(new Wire((_, _) => throw new InvalidOperationException()),
                new Wire(async (request, ct) =>
                {
                    await request.Content!.CopyToAsync(Stream.Null, ct);
                    return Response(HttpStatusCode.OK, "{}");
                })) { Token = "fixture" };
            await using var backend = new OnlineBackend(api);
            Action<TransferProgress> throwing = _ => throw new InvalidOperationException();
            Require((await TransferWorker.UploadAsync(Guid.NewGuid(), target, backend.UploadFile!, throwing, () => true,
                _ => { }, None)).Outcome == FileOutcome.Success);
            Require((await TransferWorker.UploadAsync(Guid.NewGuid(), target, backend.UploadFile!, throwing, () => false,
                _ => { }, None)).Outcome == FileOutcome.Stale);
        });
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Wire(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private static async Task RejectDownload(string json, long? length = null)
    {
        using var output = new MemoryStream();
        try
        {
            await BoundedDownload.DecodeAsync(new Fragmented(Encoding.UTF8.GetBytes(json)), length, 1, output, null, None);
            throw new InvalidOperationException("Accepted bad download");
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        { Require(output.Length == 0); }
    }

    private sealed class Fragmented(byte[] bytes) : MemoryStream(bytes)
    {
        private int reads;
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, (++reads % 7) + 1)], ct);
    }

    internal sealed class FixtureFolder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("alo-m06-test-").FullName;
        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(Path)) File.Delete(file);
            Directory.Delete(Path);
        }
    }
}
