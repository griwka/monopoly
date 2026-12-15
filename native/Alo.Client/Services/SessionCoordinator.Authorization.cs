using Alo.Client.Models;

namespace Alo.Client.Services;

internal sealed partial class SessionCoordinator
{
    internal void ShowUnauthenticatedPhase(AuthPhase phase)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (session != null) throw new InvalidOperationException("Сначала завершите текущую сессию.");
            Publish(snapshot with { Auth = phase, Connection = phase == AuthPhase.SignedOut
                ? ConnectionPhase.Offline : ConnectionPhase.Connecting });
        }
    }

    internal Task<AuthCheck> RefreshAuthorizationAsync(CancellationToken cancellationToken = default)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            return session == null ? Task.FromResult(AuthCheck.Stale) : VerifyScoped(session, cancellationToken);
        }
    }

    private async Task<AuthCheck> VerifyScoped(Session current, CancellationToken ct)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, current.Lifetime.Token, ct);
        return await Verify(current, operation.Token).ConfigureAwait(false);
    }

    private async Task<AuthCheck> Verify(Session current, CancellationToken ct)
    {
        try
        {
            var bootstrap = await current.Backend.GetBootstrapAsync(ct).ConfigureAwait(false);
            lock (sync)
            {
                if (!IsCurrent(current) || ct.IsCancellationRequested) return AuthCheck.Stale;
                if (snapshot.Account is { } previous && previous.SelfId != bootstrap.Account?.SelfId)
                {
                    current.NeedsVerification = true;
                    _ = PauseFiles(current);
                    _ = StopAccountVoice(current, notifyServer: false);
                    Publish(snapshot with { Connection = ConnectionPhase.Reconnecting, Declined = null });
                    return AuthCheck.Retry;
                }
                current.NeedsVerification = false;
                current.FilesPaused = false;
                if (!current.FileLogoutPending) current.Voice.Blocked = false;
                current.AuthorizationGeneration++;
                Publish(WithBootstrap(snapshot, bootstrap, snapshot.Contacts) with
                {
                    Connection = ConnectionPhase.Online,
                    Declined = null
                });
                return AuthCheck.Verified;
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            // A malformed bootstrap must never leave a previously confirmed session actionable.
            lock (sync)
            {
                if (IsCurrent(current))
                {
                    current.NeedsVerification = true;
                    _ = PauseFiles(current);
                    _ = StopAccountVoice(current, notifyServer: false);
                    if (ex is not AloApiException { InvalidToken: true })
                        Publish(snapshot with { Connection = ConnectionPhase.Reconnecting, Declined = null });
                }
            }
            return HandleReadFailure(current, ex);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return AuthCheck.Stale;
        }
    }

    internal Task BindLoginAsync(long epoch, string login, string password)
        => RunAuthMutation(epoch, (backend, ct) => backend.BindLoginAsync(login, password, ct));

    internal Task LogoutAsync(long epoch) => RunAuthMutation(epoch, (backend, ct) => backend.LogoutAsync(ct));

    private async Task RunAuthMutation(long epoch, Func<OnlineBackend, CancellationToken, Task> action)
    {
        Session owner;
        CancellationTokenSource operation;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (session == null || snapshot.AuthEpoch != epoch || session.NeedsVerification
                || snapshot.Auth != AuthPhase.SignedIn || snapshot.Connection != ConnectionPhase.Online)
                throw new InvalidOperationException("Сначала проверьте сеанс.");
            owner = session;
            operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, owner.Lifetime.Token);
        }

        using (operation)
            await action(owner.Backend, operation.Token).ConfigureAwait(false);
    }

    internal void SuspendAuthorization(long epoch)
    {
        lock (sync)
        {
            if (closed || session == null || snapshot.AuthEpoch != epoch) return;
            session.NeedsVerification = true;
            _ = PauseFiles(session);
            _ = StopAccountVoice(session, notifyServer: false);
            session.AuthorizationGeneration++;
            Publish(snapshot with { Connection = ConnectionPhase.Reconnecting, Declined = null });
        }
    }

    internal Task EndSessionAsync(long epoch)
    {
        lock (sync)
        {
            if (!closed && session != null && snapshot.AuthEpoch == epoch) RequireAuthorization();
            return Task.WhenAll(retired);
        }
    }
}
