using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M06NetworkTests
{
    internal static async Task Run(Uri endpoint, CancellationToken ct)
    {
        string folder = Directory.CreateTempSubdirectory("alo-m06-wire-").FullName;
        using var ownerApi = new AloApi(endpoint);
        using var peerApi = new AloApi(endpoint);
        using var outsider = new AloApi(endpoint);
        var ownerId = await Register(ownerApi, "M06 Owner", ct);
        var peerId = await Register(peerApi, "M06 Peer", ct);
        await Register(outsider, "M06 Outsider", ct);
        string ownerToken = ownerApi.Token!;
        long sid = (await ownerApi.Call("create", new { name = "M06 Files" }, ct)).GetProperty("id").GetInt64();
        string invite = (await ownerApi.Call("invite", new { sid }, ct)).GetProperty("invite").GetString()!;
        await peerApi.Call("join", new { invite }, ct);
        await ownerApi.Call("friend", new { peer = peerId }, ct);
        await peerApi.Call("friend", new { peer = ownerId }, ct);
        var channel = new ConversationKey(ConversationKind.Channel,
            (await ownerApi.Call("state", new { sid }, ct)).GetProperty("rooms").EnumerateArray()
                .First(room => room.GetProperty("kind").GetString() == "text").GetProperty("id").GetInt64().ToString(),
            sid.ToString());
        var direct = new ConversationKey(ConversationKind.Direct, peerId.ToString());
        var peerDirect = new ConversationKey(ConversationKind.Direct, ownerId.ToString());
        await using var coordinator = new SessionCoordinator();
        var slot = new MemoryTokenSlot();
        slot.Add(ownerToken);
        await using var authorization = new AuthorizationSession(coordinator, new CredentialStore(slot), endpoint);
        await authorization.RestoreAsync();
        long epoch = coordinator.Snapshot.AuthEpoch;
        Check(authorization.CanUseSocial, "authorization restore");
        coordinator.StartPolling();
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            while (!coordinator.Snapshot.Contacts.Any(contact => contact.Id == peerId.ToString()))
                await Task.Delay(50, limit.Token);
        }
        await using var peer = new OnlineBackend(peerApi);

        async Task History(ConversationKey target)
        {
            coordinator.SelectConversation(target.SpaceId, target);
            for (int attempt = 0; attempt < 30; attempt++)
            {
                await coordinator.PollOnceAsync(ct);
                if (coordinator.Snapshot.SelectedHistoryConfirmed) return;
                await Task.Delay(60, ct);
            }
            throw new InvalidOperationException("History polling did not complete");
        }

        async Task<TransferResult> Upload(string name, byte[] bytes, ConversationKey target, MessageKey? reply = null)
            => await authorization.UploadAsync(Guid.NewGuid(), new(epoch, target, reply, name, bytes.Length,
                _ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))), null, ct);

        async Task<TransferResult> Save(MessageSnapshot message) => await authorization.DownloadAsync(Guid.NewGuid(),
            new(epoch, message.Key, message.Attachment!, folder), null, ct);

        try
        {
            await History(channel);
            byte[] tiny = [0, 1, 33, 127, 255];
            Check((await Upload("fixture.bin", tiny, channel)).Outcome == FileOutcome.Success, "small upload");
            var incoming = (await peer.GetHistoryAsync(channel, ct)).Single(row => row.Attachment?.Name == "fixture.bin");
            using (var copy = new MemoryStream())
            {
                var (route, body) = FilePolicy.DownloadRoute(incoming.Key);
                await peer.DownloadFile!(route, body, tiny.Length, copy, null, ct);
                Check(copy.ToArray().AsSpan().SequenceEqual(tiny), "peer roundtrip");
                try
                {
                    await outsider.DownloadFileAsync(route, body, tiny.Length, Stream.Null, outsider.Token!, null, ct);
                    throw new InvalidOperationException("Outsider received file");
                }
                catch (FileRejectedException) { }
            }
            await History(channel);
            var saved = await Save(incoming);
            Check(saved.Outcome == FileOutcome.Success && File.ReadAllBytes(saved.SavedPath!).SequenceEqual(tiny), "safe real save");
            Console.WriteLine("PASS I01 authorized channel upload, server metadata and exact download");

            var (badRoute, badBody) = FilePolicy.DownloadRoute(incoming.Key with { Conversation = channel with { Id = "9999999" } });
            try
            {
                await ownerApi.DownloadFileAsync(badRoute, badBody, tiny.Length, Stream.Null, ownerToken, null, ct);
                throw new InvalidOperationException("Wrong room received file");
            }
            catch (FileRejectedException) { }

            await Upload("fixture.bin", tiny, channel);
            await History(channel);
            var same = coordinator.Snapshot.Histories[channel].Where(row => row.Attachment?.Name == "fixture.bin").ToArray();
            Check(same.Length == 2 && same[0].Key != same[1].Key, "distinct identical uploads");
            Console.WriteLine("PASS I09 two files with identical names and size have different server ids");
            Check((await authorization.ExecuteSocialAsync(new(UiAction.DeleteMessage, Message: incoming.Key), ct)).Success,
                "delete own attachment");
            for (int attempt = 0; attempt < 30 && coordinator.Snapshot.Histories[channel].Any(row => row.Key == incoming.Key); attempt++)
            {
                await coordinator.PollOnceAsync(ct);
                await Task.Delay(60, ct);
            }
            Check(!coordinator.Snapshot.Histories[channel].Any(row => row.Key == incoming.Key), "remove stale attachment");
            try
            {
                var (route, body) = FilePolicy.DownloadRoute(incoming.Key);
                await peer.DownloadFile!(route, body, tiny.Length, Stream.Null, null, ct);
                throw new InvalidOperationException("Deleted file returned content");
            }
            catch (FileRejectedException) { }
            Console.WriteLine("PASS I17 deleted file no longer appears in history or downloads");

            await peerApi.Call("direct_send", new { peer = ownerId, text = "M06 parent" }, ct);
            await History(direct);
            var parent = coordinator.Snapshot.Histories[direct].Single(row => row.Text == "M06 parent");
            Check((await Upload("dm.bin", tiny, direct, parent.Key)).Outcome == FileOutcome.Success, "DM upload with reply");
            int unread = (await peerApi.Call("ring", ct: ct)).GetProperty("unread").GetInt32();
            long mid = (await peerApi.Call("ring", ct: ct)).GetProperty("latest").GetInt64();
            var dmKey = new MessageKey(peerDirect, mid.ToString());
            var (dmRoute, dmBody) = FilePolicy.DownloadRoute(dmKey);
            using (var copy = new MemoryStream())
            {
                await peer.DownloadFile!(dmRoute, dmBody, tiny.Length, copy, null, ct);
                Check(copy.ToArray().SequenceEqual(tiny), "DM peer bytes");
            }
            Check(unread == 1 && (await peerApi.Call("ring", ct: ct)).GetProperty("unread").GetInt32() == unread,
                "direct_download preserves unread");
            Console.WriteLine("PASS I16 downloading an unread DM attachment preserves unread count");
            var dm = (await peer.GetHistoryAsync(peerDirect, ct)).Single(row => row.Key == dmKey);
            await History(direct);
            var mine = coordinator.Snapshot.Histories[direct].Single(row => row.Key.Id == dmKey.Id);
            Check(dm.QuoteText == "M06 parent" && dm.Attachment?.Bytes == tiny.Length &&
                (await Save(mine)).Outcome == FileOutcome.Success, "DM quote and both downloads");
            Console.WriteLine("PASS I02 DM reply, metadata and both sides can download");
            await peerApi.Call("unfriend", new { peer = ownerId }, ct);
            try
            {
                await peer.DownloadFile!(dmRoute, dmBody, tiny.Length, Stream.Null, null, ct);
                throw new InvalidOperationException("Revoked friend received file");
            }
            catch (FileRejectedException) { }
            Console.WriteLine("PASS I03 real outsider, wrong channel and revoked friendship denied");

            await using (var pinned = new OnlineBackend(ownerApi))
            {
                ownerApi.Token = outsider.Token;
                var account = await pinned.GetBootstrapAsync(ct);
                var (route, body) = FilePolicy.DownloadRoute(same[1].Key);
                await pinned.DownloadFile!(route, body, tiny.Length, Stream.Null, null, ct);
                Check(account.Account?.SelfId == ownerId.ToString(), "pinned token");
                ownerApi.Token = ownerToken;
                Console.WriteLine("PASS I05 both transport lanes keep original bearer after token property changes");

                await Perf(pinned, channel, ownerApi, sid, ct);
            }
            await VerifyLostAck(endpoint, ownerToken, channel, peer, ct);
            await VerifyTransportTrust(ct);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(folder)) File.Delete(file);
            Directory.Delete(folder);
        }
    }

    private static async Task VerifyLostAck(Uri endpoint, string token, ConversationKey channel, OnlineBackend peer, CancellationToken ct)
    {
        using var wire = new DropAcknowledgement(endpoint);
        using var api = new AloApi(new HttpClientHandler(), wire) { Token = token };
        await using var backend = new OnlineBackend(api);
        var result = await TransferWorker.UploadAsync(Guid.NewGuid(), new(1, channel, null, "lost-ack.bin", 1,
            _ => Task.FromResult<Stream>(new MemoryStream([42]))), backend.UploadFile!, null, () => true, _ => { }, ct);
        Check(result.Outcome == FileOutcome.OutcomeUnknown && wire.Attempts == 1, "lost ack outcome or replay");
        var items = await peer.GetHistoryAsync(channel, ct);
        Check(items.Count(message => message.Attachment?.Name == "lost-ack.bin") == 1, "server commit before lost acknowledgement");
        Console.WriteLine("PASS I08 real loopback server committed once before response was discarded");
    }

    private sealed class DropAcknowledgement(Uri endpoint) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker transport = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        internal int Attempts { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Attempts++;
            request.RequestUri = new Uri(endpoint, request.RequestUri!.PathAndQuery);
            using var response = await transport.SendAsync(request, ct);
            Check(response.IsSuccessStatusCode, "fixture only drops successful acknowledgements");
            throw new HttpRequestException("Synthetic connection loss after server commit");
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) transport.Dispose();
            base.Dispose(disposing);
        }
    }

    private static async Task VerifyTransportTrust(CancellationToken ct)
    {
        async Task ThrowsHttp(Func<Task> request)
        {
            try { await request(); }
            catch (HttpRequestException) { return; }
            throw new InvalidOperationException("Request was expected to fail");
        }

        try { using var forbidden = new AloApi(new Uri("http://example.invalid/")); throw new InvalidOperationException(); }
        catch (ArgumentException) { }
        using var sink = new TcpListener(IPAddress.Loopback, 0);
        using var redirect = new TcpListener(IPAddress.Loopback, 0);
        sink.Start();
        redirect.Start();
        int port = ((IPEndPoint)redirect.LocalEndpoint).Port;
        int targetPort = ((IPEndPoint)sink.LocalEndpoint).Port;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var host = Task.Run(async () =>
        {
            using var socket = await redirect.AcceptTcpClientAsync(deadline.Token);
            await using var stream = socket.GetStream();
            var bytes = new byte[2048];
            await stream.ReadAsync(bytes, deadline.Token);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{targetPort}/moved\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), deadline.Token);
        });
        using (var api = new AloApi(new Uri($"http://127.0.0.1:{port}")))
            await ThrowsHttp(() => api.DownloadFileAsync("download", new { mid = 1 }, 1,
                Stream.Null, "redirect-fixture", null, deadline.Token));
        await host;
        Check(!sink.Pending(), "no connection, therefore no bearer sent to redirect destination");

        X509Certificate2 Certificate(string commonName)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(commonName);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        async Task BadTls(X509Certificate2 server, X509Certificate2 trust)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int tlsPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lifetime.CancelAfter(TimeSpan.FromSeconds(8));
            var accept = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync(lifetime.Token);
                await using var ssl = new SslStream(socket.GetStream());
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = server }, lifetime.Token);
                    var buffer = new byte[1024];
                    Check(await ssl.ReadAsync(buffer, lifetime.Token) == 0, "bearer reached a rejected TLS endpoint");
                }
                catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { }
            });
            using var api = new AloApi(new Uri($"https://localhost:{tlsPort}"), trust);
            await ThrowsHttp(() => api.DownloadFileAsync("download", new { mid = 1 }, 1, Stream.Null,
                "tls-fixture", null, lifetime.Token));
            await accept;
        }
        using var localhost = Certificate("localhost");
        using var mismatch = Certificate("other.fixture");
        await BadTls(mismatch, mismatch);
        await BadTls(localhost, mismatch);
        Console.WriteLine("PASS I06 remote HTTP, redirects, TLS hostname and wrong root rejected without forwarding bearer");
    }

    private static async Task Perf(OnlineBackend backend, ConversationKey channel, AloApi ordinary,
        long sid, CancellationToken ct)
    {
        var bytes = new byte[FilePolicy.MaxRaw];
        new Random(123).NextBytes(bytes);
        var hash = SHA256.HashData(bytes);
        var prefix = FilePolicy.UploadRoute(channel, null, "8mib.bin");
        using var process = Process.GetCurrentProcess();
        GC.Collect(2, GCCollectionMode.Forced, true);
        process.Refresh();
        long initialPrivate = process.PrivateMemorySize64, initialGc = GC.GetTotalMemory(false);
        long privatePeak = initialPrivate, gcPeak = initialGc;
        using var scan = new CancellationTokenSource();
        var sampling = Task.Run(async () =>
        {
            while (!scan.IsCancellationRequested)
            {
                process.Refresh();
                privatePeak = Math.Max(privatePeak, process.PrivateMemorySize64);
                gcPeak = Math.Max(gcPeak, GC.GetTotalMemory(false));
                await Task.Delay(20);
            }
        });
        var watch = Stopwatch.StartNew();
        try
        {
            for (int i = 0; i < 10; i++)
            {
                using var source = new MemoryStream(bytes, writable: false);
                await backend.UploadFile!(prefix.Action, prefix.Prefix, source, bytes.Length, () => { }, null, ct);
                var message = (await backend.GetHistoryAsync(channel, ct))[^1];
                Check(message.Attachment?.Bytes == bytes.Length, "8 MiB server metadata");
                var target = FilePolicy.DownloadRoute(message.Key);
                using var output = new HashSink();
                await backend.DownloadFile!(target.Action, target.Body, bytes.Length, output, null, ct);
                Check(hash.SequenceEqual(output.Digest()), "8 MiB bytes differ");
                Console.WriteLine($"P01 iteration {i + 1} exact SHA-256, elapsed {watch.Elapsed.TotalMilliseconds:F0} ms");
            }
        }
        finally
        {
            scan.Cancel();
            await sampling;
        }
        Console.WriteLine($"MEASURE P01 10 round trips {watch.Elapsed.TotalSeconds:F2}s; private baseline {initialPrivate}, peak {privatePeak}, delta {privatePeak-initialPrivate}; managed allocated heap estimate baseline {initialGc}, peak {gcPeak}, delta {gcPeak-initialGc}");

        async Task<double> MeasurePair()
        {
            var timer = Stopwatch.StartNew();
            await ordinary.Call("ring", ct: ct);
            await ordinary.Call("state", new { sid }, ct);
            return timer.Elapsed.TotalMilliseconds;
        }
        var idle = new List<double>();
        for (int i = 0; i < 10; i++) idle.Add(await MeasurePair());
        var loaded = new List<double>();
        using var slow = new DelayedMemory(bytes);
        var inProgress = backend.UploadFile!(prefix.Action, prefix.Prefix, slow, bytes.Length, () => { }, null, ct);
        var window = Stopwatch.StartNew();
        while (window.Elapsed < TimeSpan.FromSeconds(10) && !inProgress.IsCompleted)
        {
            loaded.Add(await MeasurePair());
            await Task.Delay(500, ct);
        }
        Check(!inProgress.IsCompleted && loaded.Count >= 3, "poll starvation or upload too short");
        await inProgress;
        static string Stats(List<double> values)
        {
            values.Sort();
            return $"n={values.Count}, p50={values[(values.Count-1)/2]:F1}ms, p95={values[(int)Math.Ceiling(values.Count*.95)-1]:F1}ms, max={values[^1]:F1}ms";
        }
        Console.WriteLine($"PASS I07 P02 throttled transfer over {window.Elapsed.TotalSeconds:F2}s; idle {Stats(idle)}; loaded {Stats(loaded)}");
    }

    private static async Task<long> Register(AloApi api, string name, CancellationToken ct)
    {
        api.Token = (await api.Call("register", new { name }, ct)).GetProperty("token").GetString();
        return (await api.Call("spaces", ct: ct)).GetProperty("user").GetProperty("id").GetInt64();
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private sealed class DelayedMemory(byte[] bytes) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(66, ct);
            return await base.ReadAsync(buffer, ct);
        }
    }

    private sealed class HashSink : MemoryStream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer.Span);
            return ValueTask.CompletedTask;
        }
        internal byte[] Digest() => hash.GetHashAndReset();
        protected override void Dispose(bool disposing)
        {
            if (disposing) hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
