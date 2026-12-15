using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M04Tests
{
    private const string First = "fixture-primary";
    private const string Other = "fixture-other";
    private const string Password = "тестовый-пароль";
    private static readonly CancellationToken None = CancellationToken.None;

    private static void Assert(bool condition, string message = "unexpected auth state")
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static HttpResponseMessage Reply(string json, HttpStatusCode code = HttpStatusCode.OK, string mime = "application/json")
        => new(code) { Content = new StringContent(json, Encoding.UTF8, mime) };

    private static HttpResponseMessage Spaces(bool bound = false) => Reply($$"""
        {"user":{"id":21,"name":"Fixture","bound":{{(bound ? "true" : "false")}}},"spaces":[]}
        """);

    private static HttpResponseMessage Invalid() => Reply("""{"error":"Войдите заново"}""", HttpStatusCode.Unauthorized);
    private static HttpResponseMessage Token() => Reply($$"""{"token":"{{First}}"}""");
    private static HttpResponseMessage Reject() => Reply("""{"error":"invalid"}""", HttpStatusCode.BadRequest);

    private sealed class Slot : ITokenSlot
    {
        internal string? Value;
        internal Action<Slot, string>? OnAdd;
        internal Action<Slot, string>? OnRemove;
        internal Func<string?>? OnRead;
        internal int Writes, Deletes;
        public string? Read() => OnRead != null ? OnRead() : Value;
        public void Add(string token) { Writes++; if (OnAdd != null) OnAdd(this, token); else Value = token; }
        public void Remove(string expected)
        {
            Deletes++;
            if (OnRemove != null) OnRemove(this, expected);
            else if (Value == expected) Value = null;
        }
    }

    private sealed class Fixture(HttpMessageHandler inner) : IDisposable
    {
        internal AloApi Open() => new(new Forward(inner));
        public void Dispose() => inner.Dispose();

        private sealed class Forward(HttpMessageHandler handler) : HttpMessageHandler
        {
            private readonly HttpMessageInvoker invoker = new(handler, disposeHandler: false);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
                => invoker.SendAsync(message, ct);
            protected override void Dispose(bool disposing)
            {
                if (disposing) invoker.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    private sealed class Transport(Func<string, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => send(request.RequestUri!.Segments[^1], request, ct);
    }

    private static Fixture Wire(Func<string, HttpRequestMessage, HttpResponseMessage> send)
        => new(new Transport((action, request, _) => Task.FromResult(send(action, request))));

    private static AuthorizationSession Owner(Fixture wire, Slot slot)
        => new(new SessionCoordinator(), new CredentialStore(slot), wire.Open);

    private static async Task Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    internal static async Task Run(Func<string, Func<Task>, Task> check)
    {
        await check("M04-U01 missing slot and read failure gate authentication", async () =>
        {
            var slot = new Slot { OnRead = () => throw new IOException() };
            using var wire = Wire((_, _) => throw new InvalidOperationException());
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            Assert(!owner.CanAuthenticate && owner.Barrier == AuthBarrier.RetryStorage);
            slot.OnRead = null;
            await owner.RetryAsync();
            Assert(owner.CanAuthenticate);
        });
        await check("M04-U02 logout and bind policy require verified states", async () =>
        {
            var slot = new Slot { Value = First };
            bool bound = false;
            using var wire = Wire((action, _) => action == "spaces" ? Spaces(bound) : throw new InvalidOperationException());
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            var value = owner.Coordinator.Snapshot;
            Assert(value.Communities.IsEmpty && owner.CanBind && !owner.CanLogout);
            Assert(!AuthPolicy.CanLogout(value with { Account = value.Account! with { Bound = null } }, AuthBarrier.None, true, true));
            bound = true;
            await owner.RetryAsync();
            value = owner.Coordinator.Snapshot;
            Assert(!AuthPolicy.CanLogout(value, AuthBarrier.None, true, false));
            Assert(!AuthPolicy.CanLogout(value with { Connection = ConnectionPhase.Offline }, AuthBarrier.None, true, true));
        });
        await check("M04-U03 HTTP status, structured token evidence and outcome classification", async () =>
        {
            using var wire = Wire((action, _) => action switch
            {
                "structured" => Invalid(),
                "html" => Reply("<html>unauthorized</html>", HttpStatusCode.Unauthorized, "text/html"),
                "bad_json" => Reply("{", HttpStatusCode.Unauthorized),
                "forbidden" => Reply("{}", HttpStatusCode.Forbidden),
                "wrong" => Reject(),
                _ => Reply("{}", HttpStatusCode.ServiceUnavailable)
            });
            using var api = wire.Open();

            async Task<AuthFault> Classify(string action, bool authenticated, bool mutation)
            {
                try { await api.CallWithToken(action, null, authenticated ? First : null, None); }
                catch (AloApiException error)
                {
                    Assert(error.StatusCode.HasValue);
                    return AuthPolicy.Classify(error, authenticated, mutation);
                }
                throw new InvalidOperationException("Expected HTTP failure");
            }

            Assert(await Classify("structured", true, false) == AuthFault.InvalidSession);
            Assert(await Classify("structured", false, false) == AuthFault.Protocol);
            Assert(await Classify("html", true, false) == AuthFault.VerifySession);
            Assert(await Classify("bad_json", true, false) == AuthFault.VerifySession);
            Assert(await Classify("forbidden", true, false) == AuthFault.Protocol);
            Assert(await Classify("wrong", false, true) == AuthFault.Rejected);
            Assert(await Classify("server", true, true) == AuthFault.UnknownOutcome);
            Assert(AuthPolicy.Classify(new TimeoutException(), true, true) == AuthFault.UnknownOutcome);
            Assert(AuthPolicy.Classify(new HttpRequestException("TLS"), true, false) == AuthFault.Unavailable);
            Assert(AuthPolicy.Classify(new JsonException(), true, true) == AuthFault.UnknownOutcome);
            Assert(AuthPolicy.Classify(new OperationCanceledException(), true, false) == AuthFault.Cancelled);
        });
        await check("M04-U04 credential limits use Unicode code points and server trim", () =>
        {
            Assert(AuthPolicy.ValidNickname("x") && AuthPolicy.ValidNickname(new('x', 32)) && !AuthPolicy.ValidNickname(new('x', 33)));
            Assert(AuthPolicy.ValidNickname(string.Concat(Enumerable.Repeat("😀", 32))));
            Assert(AuthPolicy.ValidLogin(new('x', 64)) && !AuthPolicy.ValidLogin(new('x', 65)));
            Assert(AuthPolicy.ValidPassword("  x  ", false) && !AuthPolicy.ValidPassword(" ", false));
            Assert(!AuthPolicy.ValidPassword(new('x', 11), true) && AuthPolicy.ValidPassword(new('x', 12), true));
            Assert(AuthPolicy.ValidPassword(new('x', 256), true) && !AuthPolicy.ValidPassword(new('x', 257), true));
            return Task.CompletedTask;
        });
        await check("M04-U05 credential readback, failure before or after commit, exact removal", () =>
        {
            var slot = new Slot();
            var store = new CredentialStore(slot);
            Assert(store.Read() == null && store.SaveNew(First) == SlotResult.Done);
            Assert(store.SaveNew(First) == SlotResult.Done && slot.Writes == 1);
            Assert(store.SaveNew(Other) == SlotResult.Conflict && store.RemoveExpected(Other) == SlotResult.Conflict);
            Assert(slot.Value == First && slot.Deletes == 0);
            slot.OnRemove = (_, _) => throw new IOException();
            Assert(store.RemoveExpected(First) == SlotResult.Unavailable && slot.Value == First);
            slot.OnRemove = (target, _) => { target.Value = null; throw new IOException(); };
            Assert(store.RemoveExpected(First) == SlotResult.Done && slot.Value == null);
            slot.OnRead = () => throw new IOException();
            Assert(store.SaveNew(First) == SlotResult.Unavailable && store.RemoveExpected(First) == SlotResult.Unavailable);
            slot.OnRead = null;
            slot.OnAdd = (_, _) => throw new IOException();
            Assert(store.SaveNew(First) == SlotResult.Unavailable);
            slot.OnAdd = (target, _) => target.Value = Other;
            Assert(store.SaveNew(First) == SlotResult.Conflict && slot.Value == Other);
            slot.Value = null;
            slot.OnAdd = (target, text) => { target.Value = text; throw new IOException(); };
            Assert(store.SaveNew(First) == SlotResult.Done && slot.Value == First);
            return Task.CompletedTask;
        });
        await check("M11 normal and legacy cannot consume loopback configuration", () =>
        {
            Assert(AloLaunchPolicy.Resolve([], false) == AloLaunchMode.Production);
            Assert(AloLaunchPolicy.Resolve(["--legacy-online"], false) == AloLaunchMode.Legacy);
            Assert(AloLaunchPolicy.Resolve(["--demo"], true) == AloLaunchMode.Demo);
            Assert(AloLaunchPolicy.Resolve(["--unified-online"], true) == AloLaunchMode.Loopback);
            Assert(AloLaunchPolicy.Resolve(["--smoke-window"], true) == AloLaunchMode.Smoke);
            foreach (var (flags, fixture) in new (string[], bool)[]
            {
                ([], true), (["--legacy-online"], true), (["--unified-online"], false),
                (["--smoke-window"], false), (["--demo", "--unified-online"], true), (["--unrecognized"], false)
            })
            {
                try { AloLaunchPolicy.Resolve(flags, fixture); }
                catch (ArgumentException) { continue; }
                throw new InvalidOperationException("Accepted unsafe or ambiguous launch arguments.");
            }
            return Task.CompletedTask;
        });
        await check("M04-U06 launch is loopback-only and lock is scoped to process and endpoint", async () =>
        {
            string root = Path.Combine(Path.GetTempPath(), "alo-m04-policy-" + Guid.NewGuid().ToString("N"));
            var vars = new Dictionary<string, string> { ["ALO_SMOKE_PORT"] = "17473", ["ALO_M04_SCOPE"] = Guid.NewGuid().ToString("N") };
            string? Env(string name) => vars.GetValueOrDefault(name);
            M04Launch Parse(params string[] flags) => M04LaunchPolicy.Parse(flags, Env, root);
            Task Call(params string[] flags) { _ = Parse(flags); return Task.CompletedTask; }
            await Throws<ArgumentException>(() => Call("--unified-online", "--demo"));
            vars["ALO_SMOKE_PORT"] = "65536";
            await Throws<ArgumentException>(() => Call("--unified-online"));
            vars["ALO_SMOKE_PORT"] = "17473";
            vars["ALO_M04_VAULT"] = "other";
            await Throws<ArgumentException>(() => Call("--unified-online"));
            vars["ALO_M04_VAULT"] = "windows-test";
            string scope = vars["ALO_M04_SCOPE"];
            vars.Remove("ALO_M04_SCOPE");
            await Throws<ArgumentException>(() => Call("--unified-online"));
            vars["ALO_M04_SCOPE"] = scope;
            try
            {
                var policy = Parse("--unified-online");
                Assert(policy.Endpoint.Host == "127.0.0.1" && policy.UseWindowsTestVault && policy.SettingsPath.StartsWith(root));
                using (policy.AcquireScope())
                    await Throws<InvalidOperationException>(() => { using var other = policy.AcquireScope(); return Task.CompletedTask; });
                vars["ALO_SMOKE_PORT"] = "17474";
                await Throws<InvalidOperationException>(() => { using var other = Parse("--unified-online").AcquireScope(); return Task.CompletedTask; });
                vars["ALO_M04_SCOPE"] = Guid.NewGuid().ToString("N");
                using var independent = Parse("--unified-online").AcquireScope();
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        });
        await check("M04-I01 register once without bearer and store before spaces", async () =>
        {
            var slot = new Slot();
            var actions = new List<string>();
            using var wire = Wire((action, request) =>
            {
                actions.Add(action);
                if (action == "register") { Assert(request.Headers.Authorization == null); return Token(); }
                Assert(action == "spaces" && slot.Value == First && request.Headers.Authorization?.Parameter == First);
                return Spaces();
            });
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            await owner.AuthenticateAsync(false, "Fixture", "");
            Assert(actions.SequenceEqual(new[] { "register", "spaces" }));
            Assert(owner.Coordinator.Snapshot is { Auth: AuthPhase.SignedIn, Account.SelfId: "21", Account.Bound: false });
            Assert(owner.Coordinator.Snapshot.Communities.IsEmpty && owner.CanClose);
        });
        await check("M04-I02 login 400 is retryable, lost registration never retries implicitly", async () =>
        {
            var slot = new Slot();
            int mutations = 0;
            using var wire = Wire((action, _) =>
            {
                mutations++;
                if (action == "login") return Reject();
                throw new HttpRequestException("fixture response lost");
            });
            await using var owner = Owner(wire, slot);
            await owner.AuthenticateAsync(true, "Fixture", "short");
            Assert(owner.CanAuthenticate && mutations == 1 && slot.Value == null);
            await owner.AuthenticateAsync(false, "Fixture", "");
            Assert(owner.Barrier == AuthBarrier.UnknownRegistration && !owner.CanAuthenticate);
            await owner.RetryAsync();
            Assert(mutations == 2);
            await owner.AcknowledgeUnknownRegistrationAsync();
            Assert(owner.CanAuthenticate && mutations == 2);
        });
        await check("M04-I03 malformed bootstrap retains token; contacts are secondary", async () =>
        {
            var slot = new Slot();
            bool valid = false;
            using var wire = Wire((action, _) => action switch
            {
                "register" => Token(),
                "spaces" when !valid => Reply("""{"user":{"id":0,"name":"Invalid"},"spaces":[]}"""),
                "spaces" => Spaces(),
                _ => throw new InvalidOperationException("Unexpected secondary read")
            });
            await using var owner = Owner(wire, slot);
            await owner.AuthenticateAsync(false, "Fixture", "");
            Assert(owner.Coordinator.Snapshot.Account == null && slot.Value == First && !owner.CanAuthenticate);
            valid = true;
            await owner.RetryAsync();
            Assert(owner.Coordinator.Snapshot.Auth == AuthPhase.SignedIn);
            var transport = new OnlineBackend((action, _, _) => action == "spaces"
                ? Task.FromResult(JsonSerializer.Deserialize<JsonElement>("""{"user":{"id":21,"name":"Fixture"},"spaces":[]}"""))
                : Task.FromException<JsonElement>(new HttpRequestException("secondary unavailable")));
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(transport);
            Assert(coordinator.Snapshot.Auth == AuthPhase.SignedIn && coordinator.Snapshot.Account?.SelfId == "21");
        });
        await check("M04-I04 restore uses stored token and spaces only", async () =>
        {
            var slot = new Slot { Value = First };
            using var wire = Wire((action, _) => action == "spaces" ? Spaces() : throw new InvalidOperationException(action));
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            Assert(owner.Coordinator.Snapshot.Account?.SelfId == "21" && slot.Writes == 0);
        });
        await check("M04-I05 pending token blocks duplicate auth and normal close", async () =>
        {
            var slot = new Slot { OnAdd = (_, _) => throw new IOException() };
            int registered = 0;
            using var wire = Wire((action, _) =>
            {
                if (action == "register") { registered++; return Token(); }
                return Spaces();
            });
            await using var owner = Owner(wire, slot);
            await owner.AuthenticateAsync(false, "Fixture", "");
            Assert(owner.Barrier == AuthBarrier.PendingToken && !owner.CanClose && !owner.CanAuthenticate && owner.CanBind);
            await owner.AuthenticateAsync(false, "Fixture", "");
            slot.OnAdd = null;
            await owner.RetryAsync();
            Assert(registered == 1 && slot.Value == First && owner.CanClose);
        });
        await check("M04-I06 offline restore and recovery keep account and credential", async () =>
        {
            var slot = new Slot { Value = First };
            bool offline = true;
            using var wire = Wire((_, _) => offline ? throw new HttpRequestException("fixture offline") : Spaces());
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            Assert(owner.Barrier == AuthBarrier.RetrySession && slot.Value == First && !owner.CanAuthenticate);
            long epoch = owner.Coordinator.Snapshot.AuthEpoch;
            offline = false;
            await owner.RetryAsync();
            Assert(owner.Coordinator.Snapshot.Account?.SelfId == "21" && owner.Coordinator.Snapshot.AuthEpoch == epoch);
            offline = true;
            await owner.RetryAsync();
            Assert(owner.Coordinator.Snapshot.Account?.SelfId == "21" && !owner.CanBind && slot.Value == First);
        });
        await check("M04-I07 authoritative 401 invalidates only exact token and blocks failed cleanup", async () =>
        {
            var slot = new Slot { Value = First, OnRemove = (_, _) => throw new IOException() };
            bool invalid = false;
            using var wire = Wire((_, _) => invalid ? Invalid() : Spaces());
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            var epoch = owner.Coordinator.Snapshot.AuthEpoch;
            invalid = true;
            await owner.RetryAsync();
            Assert(owner.Coordinator.Snapshot.AuthEpoch > epoch && owner.Coordinator.Snapshot.Account == null);
            Assert(owner.Barrier == AuthBarrier.Cleanup && !owner.CanAuthenticate && slot.Value == First);
            slot.Value = Other;
            await owner.RetryAsync();
            Assert(owner.Barrier == AuthBarrier.Conflict && slot.Value == Other && slot.Deletes == 1);
        });
        await check("M04-I08 opaque 401 and protocol errors preserve exact token, then verify spaces", async () =>
        {
            var slot = new Slot { Value = First };
            int response = 0;
            using var wire = Wire((action, _) =>
            {
                Assert(action == "spaces");
                return response switch
                {
                    1 => Reply("<html/>", HttpStatusCode.Unauthorized, "text/html"),
                    2 => Reply("{"),
                    3 => Reply("{}", HttpStatusCode.Forbidden),
                    4 => Reply("[]", HttpStatusCode.ServiceUnavailable),
                    _ => Spaces()
                };
            });
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            for (response = 1; response <= 4; response++)
            {
                await owner.RetryAsync();
                Assert(slot.Value == First && !owner.CanBind && owner.Barrier == AuthBarrier.RetrySession);
            }
            await owner.RetryAsync();
            Assert(owner.CanBind && slot.Deletes == 0);
        });
        await check("M04-I09 ambiguous binding cannot unlock logout", async () =>
        {
            var slot = new Slot { Value = First };
            bool bound = false;
            int sent = 0;
            using var wire = Wire((action, _) =>
            {
                if (action == "spaces") return Spaces(bound);
                Assert(action == "bind_login");
                sent++;
                bound = true;
                throw new HttpRequestException("reply lost");
            });
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            await owner.BindAsync("fixture", "short", "short");
            Assert(sent == 0);
            await owner.BindAsync("fixture", Password, Password);
            Assert(sent == 1 && slot.Value == First && owner.Coordinator.Snapshot.Account?.Bound == true);
            await owner.LogoutAsync(confirmsRestoredRecovery: true);
            Assert(!owner.CanLogout && slot.Deletes == 0);
        });
        await check("M04-I10 success logout revokes before removing saved credential", async () =>
        {
            var slot = new Slot { Value = First };
            bool bound = false;
            int logouts = 0;
            using var wire = Wire((action, _) =>
            {
                if (action == "spaces") return Spaces(bound);
                if (action == "bind_login") { bound = true; return Reply("{}"); }
                Assert(action == "logout" && slot.Value == First);
                logouts++;
                return Reply("{}");
            });
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            await owner.LogoutAsync();
            Assert(logouts == 0 && slot.Value == First);
            await owner.BindAsync("fixture", Password, Password);
            Assert(owner.CanLogout && owner.Coordinator.Snapshot.Account?.SelfId == "21");
            await owner.LogoutAsync();
            Assert(logouts == 1 && slot.Value == null && owner.CanAuthenticate);
        });
        await check("M04-I11 ambiguous logout verifies, does not resend or clear a valid token", async () =>
        {
            var slot = new Slot { Value = First };
            int logouts = 0;
            bool revoked = false;
            using var wire = Wire((action, _) =>
            {
                if (action == "spaces") return revoked ? Invalid() : Spaces(bound: true);
                Assert(action == "logout");
                logouts++;
                if (logouts == 3) revoked = true;
                return logouts switch
                {
                    1 => Reject(),
                    2 => Reply("{}", HttpStatusCode.ServiceUnavailable),
                    _ => Reply("{")
                };
            });
            await using var owner = Owner(wire, slot);
            await owner.RestoreAsync();
            await owner.LogoutAsync(confirmsRestoredRecovery: true);
            Assert(owner.CanLogout && slot.Value == First && logouts == 1);
            await owner.LogoutAsync();
            Assert(owner.CanLogout && slot.Value == First && logouts == 2);
            await owner.LogoutAsync();
            Assert(slot.Value == null && owner.CanAuthenticate && logouts == 3);
        });
        await check("M04-I12 duplicate login and close are gated while register is outstanding", async () =>
        {
            var slot = new Slot();
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int sent = 0;
            using var wire = new Fixture(new Transport(async (action, _, ct) =>
            {
                if (action == "spaces") return Spaces();
                Interlocked.Increment(ref sent);
                received.TrySetResult();
                await release.Task.WaitAsync(ct);
                return Token();
            }));
            await using var owner = Owner(wire, slot);
            var register = owner.AuthenticateAsync(false, "Fixture", "");
            await received.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert(!owner.CanClose && !owner.CanAuthenticate);
            await owner.AuthenticateAsync(false, "Duplicate", "");
            release.SetResult();
            await register;
            Assert(sent == 1 && slot.Value == First && owner.CanClose);
        });
    }
}
