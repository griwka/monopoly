using System.Net;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M04NetworkTests
{
    internal static async Task Run(Uri endpoint, Func<Task> stopServer, Func<Task> startServer, CancellationToken ct)
    {
        const string nickname = "M04 Network Fixture";
        const string login = "m04-network-fixture";
        const string password = "temporary-fixture-password";
        var firstSlot = new MemoryTokenSlot();
        var secondSlot = new MemoryTokenSlot();

        AuthorizationSession Open(MemoryTokenSlot slot) =>
            new(new SessionCoordinator(), new CredentialStore(slot), endpoint);

        string firstId;
        string originalToken;
        await using (var first = Open(firstSlot))
        {
            await first.RestoreAsync();
            Assert(first.CanAuthenticate);
            await first.AuthenticateAsync(false, nickname, "");
            var snapshot = first.Coordinator.Snapshot;
            Assert(snapshot is { Auth: AuthPhase.SignedIn, Account.Bound: false } && snapshot.Communities.IsEmpty);
            firstId = snapshot.Account!.SelfId;
            originalToken = firstSlot.Read()!;
            await first.LogoutAsync();
            Assert(firstSlot.Read() == originalToken && !first.CanLogout);
            Console.WriteLine("PASS M04-N01 fresh registration and blocked unbound logout");

            await using var second = Open(secondSlot);
            await second.AuthenticateAsync(false, nickname, "");
            Assert(second.Coordinator.Snapshot.Account?.SelfId != firstId && secondSlot.Read() != originalToken);
            Console.WriteLine("PASS M04-N02 explicit repeat nickname creates a distinct account");

            await first.BindAsync(login, password, password);
            Assert(first.CanLogout && first.Coordinator.Snapshot.Account is { Bound: true } account && account.SelfId == firstId);
            Assert(firstSlot.Read() == originalToken);
            Console.WriteLine("PASS M04-N03 binding verified by spaces without changing token or identity");
        }

        await using var restored = Open(firstSlot);
        await stopServer();
        await restored.RestoreAsync();
        Assert(restored.Barrier == AuthBarrier.RetrySession && firstSlot.Read() == originalToken);
        await startServer();
        await restored.RetryAsync();
        Assert(restored.Coordinator.Snapshot.Account?.SelfId == firstId && firstSlot.Read() == originalToken);
        Console.WriteLine("PASS M04-N04 same account restored after server restart");

        var loginSlot = new MemoryTokenSlot();
        await using var signedIn = Open(loginSlot);
        await signedIn.AuthenticateAsync(true, login, "incorrect");
        Assert(signedIn.CanAuthenticate && loginSlot.Read() == null && firstSlot.Read() == originalToken);
        await signedIn.AuthenticateAsync(true, login, password);
        Assert(signedIn.CanLogout && signedIn.Coordinator.Snapshot.Account?.SelfId == firstId);
        using var revoked = new AloApi(endpoint) { Token = loginSlot.Read() };
        await signedIn.LogoutAsync();
        Assert(signedIn.CanAuthenticate && loginSlot.Read() == null);
        try { await revoked.Call("spaces", ct: ct); throw new InvalidOperationException("revoked session still works"); }
        catch (AloApiException error) when (error.StatusCode == HttpStatusCode.Unauthorized && error.InvalidToken) { }
        await restored.RetryAsync();
        Assert(restored.Coordinator.Snapshot.Account?.SelfId == firstId && firstSlot.Read() == originalToken);
        Console.WriteLine("PASS M04-N05 wrong password, correct same-account login and scoped logout");

        using var external = new AloApi(endpoint) { Token = originalToken };
        await external.Call("logout", ct: ct);
        await restored.RetryAsync();
        Assert(restored.CanAuthenticate && firstSlot.Read() == null && restored.Coordinator.Snapshot.Account == null);
        Console.WriteLine("PASS M04-N06 actual structured 401 cleans the exact saved credential");
    }

    private static void Assert(bool condition)
    {
        if (!condition) throw new InvalidOperationException("M04 network assertion failed.");
    }
}
