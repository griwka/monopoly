using System.Text.Json;
using Alo.Client.Models;

namespace Alo.Client.Services;

// Serializes credential transactions around the existing coordinator; never owns a second AppSnapshot.
internal sealed class AuthorizationSession : IAsyncDisposable
{
    private readonly Func<AloApi> openApi;
    private readonly CredentialStore store;
    private readonly SemaphoreSlim operation = new(1, 1);
    private string? token;
    private string? cleanupToken;
    private bool durable;
    private bool installed;
    private bool recoverable;
    private bool restored;
    private bool bindingAcknowledged;
    private bool bindingUnverified;
    private bool closing;
    private long epoch;
    private long pendingInvalidation;
    internal event Action? SocialAccessChanged;

    internal AuthorizationSession(SessionCoordinator coordinator, CredentialStore store, Uri endpoint)
        : this(coordinator, store, () => new AloApi(endpoint)) { }

    internal AuthorizationSession(SessionCoordinator coordinator, CredentialStore store, Func<AloApi> openApi)
    {
        Coordinator = coordinator;
        this.store = store;
        this.openApi = openApi;
        Coordinator.TokenInvalidated += OnInvalidated;
    }

    internal SessionCoordinator Coordinator { get; }
    internal AuthBarrier Barrier { get; private set; }
    internal string? Notice { get; private set; }
    internal bool Busy => operation.CurrentCount == 0;
    internal bool CanClose => !Busy && (token == null || durable || (recoverable && !bindingUnverified));
    internal bool CanAuthenticate => !Busy && Barrier == AuthBarrier.None && token == null && cleanupToken == null
        && Coordinator.Snapshot.Auth == AuthPhase.SignedOut;
    internal bool CanBind => !Busy && AuthPolicy.CanBind(Coordinator.Snapshot, Barrier);
    internal bool CanConfirmRestoredRecovery => CanConfirmRecovery(Coordinator.Snapshot);
    internal bool CanLogout => !Busy && (AuthPolicy.CanLogout(Coordinator.Snapshot, Barrier, durable, recoverable)
        || CanConfirmRestoredRecovery);
    internal bool CanUseSocial => !Busy && SocialSessionReady;
    private bool SocialSessionReady => durable && Barrier == AuthBarrier.None &&
        Coordinator.Snapshot is { Auth: AuthPhase.SignedIn, Connection: ConnectionPhase.Online };

    internal Task<TransferResult> UploadAsync(Guid id, UploadSpec spec, Action<TransferProgress>? progress, CancellationToken ct)
        => AdmitFile(id, spec.AuthEpoch, () => Coordinator.QueueUpload(id, spec, progress, ct));

    internal Task<TransferResult> DownloadAsync(Guid id, DownloadSpec spec, Action<TransferProgress>? progress,
        CancellationToken ct, Func<Stream, CancellationToken, Task<PreviewPixels>>? decode = null)
        => AdmitFile(id, spec.AuthEpoch, () => Coordinator.QueueDownload(id, spec, progress, ct, decode));

    private async Task<TransferResult> AdmitFile(Guid id, long authEpoch, Func<Task<TransferResult>> enqueue)
    {
        var rejected = new TransferResult(id, authEpoch, FileOutcome.Rejected, "verification_required",
            "Сначала дождитесь подтверждения сеанса.");
        if (closing || !operation.Wait(0)) return rejected;
        Task<TransferResult> job;
        try
        {
            if (closing || !SocialSessionReady || epoch != authEpoch) return rejected;
            job = enqueue();
        }
        finally { await FinishOperation().ConfigureAwait(false); }
        return await job.ConfigureAwait(false);
    }

    internal async Task<UiResult> ExecuteSocialAsync(UiRequest request, CancellationToken cancellationToken = default,
        long? expectedAuthEpoch = null)
    {
        if (closing || !operation.Wait(0)) return new(false, "Сеанс занят.", "busy");
        Task<UiResult> work;
        try
        {
            if (!SocialSessionReady) return new(false, "Сначала проверьте сеанс.", "verification_required");
            if (expectedAuthEpoch is long expected && (epoch != expected || Coordinator.Snapshot.AuthEpoch != expected))
                return new(false,"Сеанс изменился.","stale_session");
            work = Coordinator.ExecuteAsync(request, cancellationToken, expectedAuthEpoch);
            if (request.Action != UiAction.Typing)
                return await work.ConfigureAwait(false);
        }
        finally { await FinishOperation().ConfigureAwait(false); }

        // Typing uses the transport gate but must not block a subsequent send or navigation.
        return await work.ConfigureAwait(false);
    }

    internal async Task<UiResult> ExecuteVoiceAsync(UiRequest request, CancellationToken cancellationToken = default)
    {
        if (closing || !operation.Wait(0)) return new(false, "Сеанс занят.", "busy");
        Task<UiResult> work;
        try
        {
            bool local = request.Action is UiAction.LeaveVoice or UiAction.EndCall or UiAction.SetMicrophone
                or UiAction.SetDeafen or UiAction.SetPeerVolume or UiAction.StopShare or UiAction.StopWatching or UiAction.StopRecording;
            if (!SocialSessionReady && !(local && durable && Coordinator.Snapshot.Auth == AuthPhase.SignedIn))
                return new(false, "Сначала проверьте сеанс.", "verification_required");
            work = Coordinator.ExecuteAsync(request, cancellationToken);
        }
        finally { await FinishOperation().ConfigureAwait(false); }
        return await work.ConfigureAwait(false);
    }

    private void OnInvalidated(long invalidatedEpoch)
    {
        Interlocked.Exchange(ref pendingInvalidation, invalidatedEpoch);
        ScheduleInvalidation();
    }

    private void ScheduleInvalidation()
    {
        if (Volatile.Read(ref pendingInvalidation) == 0 || Busy || closing) return;
        // Never run locker operations on the coordinator's publication stack.
        _ = Task.Run(async () =>
        {
            if (closing || Volatile.Read(ref pendingInvalidation) == 0 || !operation.Wait(0)) return;
            await FinishOperation().ConfigureAwait(false);
            SocialAccessChanged?.Invoke();
        });
    }

    private async Task FinishOperation()
    {
        try
        {
            long invalidatedEpoch = Interlocked.Exchange(ref pendingInvalidation, 0);
            if (!closing && invalidatedEpoch != 0 && epoch == invalidatedEpoch && token != null)
                await ClearRevokedToken().ConfigureAwait(false);
        }
        finally { operation.Release(); }
        ScheduleInvalidation();
    }

    private bool CanConfirmRecovery(AppSnapshot snapshot)
        => restored && !bindingUnverified && AuthPolicy.CanLogout(snapshot, Barrier, durable, recoverable: true);

    internal Task RestoreAsync() => Run(ReadStoredToken);

    private async Task ReadStoredToken()
    {
        Coordinator.ShowUnauthenticatedPhase(AuthPhase.Restoring);
        try { token = store.Read(); }
        catch (Exception)
        {
            Set(AuthBarrier.RetryStorage, "Хранилище сеансов недоступно. Повторите проверку.");
            return;
        }
        if (token == null)
        {
            Coordinator.ShowUnauthenticatedPhase(AuthPhase.SignedOut);
            Set(AuthBarrier.None);
            return;
        }

        durable = restored = true;
        await InstallAndVerify().ConfigureAwait(false);
    }

    internal Task AuthenticateAsync(bool password, string name, string secret, string? registrationLogin = null)
        => Run(async () =>
        {
            // Recheck the slot immediately before a non-idempotent authentication request.
            if (Barrier != AuthBarrier.None || token != null || cleanupToken != null
                || Coordinator.Snapshot.Auth != AuthPhase.SignedOut) return;
            string? existing;
            try { existing = store.Read(); }
            catch (Exception)
            {
                Set(AuthBarrier.RetryStorage, "Хранилище сеансов недоступно. Повторите проверку.");
                return;
            }
            if (existing != null)
            {
                Set(AuthBarrier.RetryStorage, "Найден сохранённый сеанс. Повторите проверку.");
                return;
            }

            if (password ? !AuthPolicy.ValidLogin(name) || !AuthPolicy.ValidPassword(secret, binding: false)
                : !AuthPolicy.ValidNickname(name) || registrationLogin != null &&
                    (!AuthPolicy.ValidLogin(registrationLogin) || !AuthPolicy.ValidPassword(secret, binding: true)))
            {
                Set(AuthBarrier.None, password ? "Проверьте логин и пароль." : registrationLogin == null ?
                    "Введите ник от 1 до 32 символов." : "Введите ник, логин и пароль не короче 12 символов.");
                return;
            }

            Coordinator.ShowUnauthenticatedPhase(AuthPhase.Authenticating);
            AloApi? api = openApi();
            try
            {
                object body = password ? new { login = name, password = secret } :
                    registrationLogin == null ? new { name } : new { name, login = registrationLogin, password = secret };
                var response = await api.CallWithToken(password ? "login" : registrationLogin == null ? "register" : "register_account",
                    body, null, CancellationToken.None)
                    .ConfigureAwait(false);
                if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("token", out var value)
                    || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                    throw new JsonException("Invalid authorization response.");

                // From this point a returned token belongs to this owner, even if persistence fails.
                token = value.GetString();
                recoverable = password;
                restored = false;
                SaveToken();
                api.Token = token;
                var backend = new OnlineBackend(api);
                api = null;
                await InstallAndVerify(backend).ConfigureAwait(false);
            }
            catch (Exception error) when (token == null && IsAuthError(error))
            {
                Coordinator.ShowUnauthenticatedPhase(AuthPhase.SignedOut);
                var fault = AuthPolicy.Classify(error, authenticated: false, mutation: true);
                if (fault == AuthFault.UnknownOutcome && !password)
                    Set(AuthBarrier.UnknownRegistration, registrationLogin == null ?
                        "Ответ потерян. Аккаунт мог быть создан. Повтор создаст новый аккаунт." :
                        "Ответ потерян. Попробуйте войти с указанным логином и паролем.");
                else if (fault == AuthFault.Rejected)
                    Set(AuthBarrier.None, password ? "Вход отклонён. Проверьте логин и пароль." :
                        registrationLogin == null ? "Регистрация отклонена сервером." : "Не удалось создать аккаунт. Проверьте данные или выберите другой логин.");
                else
                    Set(AuthBarrier.None, "Ответ на вход не подтверждён. Проверьте соединение и повторите вход.");
            }
            finally { api?.Dispose(); }
        });

    // Explicit user decision. Never repeats register by itself.
    internal Task AcknowledgeUnknownRegistrationAsync() => Run(() =>
    {
        if (Barrier == AuthBarrier.UnknownRegistration) Set(AuthBarrier.None);
        return Task.CompletedTask;
    });

    internal Task RetryAsync() => Run(async () =>
    {
        if (cleanupToken != null) { CleanExpected(); return; }
        if (Barrier == AuthBarrier.UnknownRegistration) return;
        if (token == null) { await ReadStoredToken().ConfigureAwait(false); return; }
        if (!durable) SaveToken();
        await InstallAndVerify().ConfigureAwait(false);
    });

    private void SaveToken()
    {
        var result = store.SaveNew(token!);
        durable = result == SlotResult.Done;
        Set(result switch
        {
            SlotResult.Done => AuthBarrier.None,
            SlotResult.Conflict => AuthBarrier.Conflict,
            _ => AuthBarrier.PendingToken
        }, result switch
        {
            SlotResult.Done => null,
            SlotResult.Conflict => "Область хранения содержит другой сеанс. Новый токен сохранён только в памяти.",
            _ => "Сеанс пока сохранён только в памяти. Повторите сохранение или настройте вход по паролю."
        });
    }

    private async Task InstallAndVerify(OnlineBackend? backend = null)
    {
        AuthCheck check;
        if (!installed)
        {
            if (backend == null)
            {
                var api = openApi();
                api.Token = token;
                backend = new OnlineBackend(api);
            }
            installed = true;
            epoch = Coordinator.Snapshot.AuthEpoch + 1;
            check = await Coordinator.StartSessionAsync(backend, loadContacts: false).ConfigureAwait(false);
        }
        else
            check = await Coordinator.RefreshAuthorizationAsync().ConfigureAwait(false);

        if (check == AuthCheck.InvalidToken)
        {
            await ClearRevokedToken().ConfigureAwait(false);
            return;
        }
        if (check != AuthCheck.Verified)
        {
            if (Barrier is not (AuthBarrier.PendingBinding or AuthBarrier.PendingLogout or AuthBarrier.Conflict))
                Set(AuthBarrier.RetrySession, "Сеанс не подтверждён. Повторите проверку соединения.");
            return;
        }

        if (bindingUnverified)
        {
            if (Coordinator.Snapshot.Account?.Bound == true)
            {
                recoverable = bindingAcknowledged;
                bindingUnverified = !bindingAcknowledged;
                Set(durable ? AuthBarrier.None : AuthBarrier.PendingToken, bindingAcknowledged
                    ? durable ? "Вход по паролю настроен." : "Вход по паролю настроен. После закрытия может потребоваться войти снова."
                    : "Сервер подтвердил привязку, но результат операции неизвестен. Выход из сеанса заблокирован.");
                return;
            }
            if (Coordinator.Snapshot.Account?.Bound == null || bindingAcknowledged)
            {
                Set(AuthBarrier.PendingBinding, "Результат привязки ещё не подтверждён.");
                return;
            }
            bindingUnverified = false;
        }

        var previous = Barrier;
        if (!durable)
        {
            if (previous != AuthBarrier.Conflict)
                Set(AuthBarrier.PendingToken, "Сеанс пока сохранён только в памяти. Повторите сохранение или настройте вход по паролю.");
        }
        else
            Set(AuthBarrier.None, previous == AuthBarrier.PendingLogout
                ? "Сеанс ещё действует. Для выхода подтвердите команду снова."
                : null);
    }

    internal Task BindAsync(string login, string password, string repeatedPassword)
        => Run(async () =>
        {
            if (!AuthPolicy.CanBind(Coordinator.Snapshot, Barrier)) return;
            if (!AuthPolicy.ValidLogin(login) || !AuthPolicy.ValidPassword(password, binding: true) || password != repeatedPassword)
            {
                Notice = "Укажите логин и одинаковые пароли от 12 до 256 символов.";
                return;
            }

            string? self = Coordinator.Snapshot.Account?.SelfId;
            try
            {
                await Coordinator.BindLoginAsync(epoch, login, password).ConfigureAwait(false);
                bindingAcknowledged = bindingUnverified = true;
                Set(AuthBarrier.PendingBinding, "Проверяем привязку входа по паролю.");
            }
            catch (Exception error) when (IsAuthError(error))
            {
                if (await HandleMutationFailure(error, binding: true).ConfigureAwait(false)) return;
            }

            await InstallAndVerify().ConfigureAwait(false);
            // The coordinator verifies the same account before applying a refresh.
            if (self != Coordinator.Snapshot.Account?.SelfId && token != null)
                Set(AuthBarrier.PendingBinding, "Не удалось подтвердить привязку текущего аккаунта.");
        });

    internal Task LogoutAsync(bool confirmsRestoredRecovery = false) => Run(async () =>
    {
        var snapshot = Coordinator.Snapshot;
        if (confirmsRestoredRecovery && CanConfirmRecovery(snapshot)) recoverable = true;
        if (!AuthPolicy.CanLogout(snapshot, Barrier, durable, recoverable)) return;
        try
        {
            await Task.WhenAll(Coordinator.PauseFilesForLogout(epoch), Coordinator.StopVoiceForAccount(epoch)).ConfigureAwait(false);
            if (Coordinator.Snapshot.AuthEpoch != epoch) return;
            await Coordinator.LogoutAsync(epoch).ConfigureAwait(false);
            await ClearRevokedToken().ConfigureAwait(false);
        }
        catch (Exception error) when (IsAuthError(error))
        {
            if (!await HandleMutationFailure(error, binding: false).ConfigureAwait(false))
                await InstallAndVerify().ConfigureAwait(false);
        }
        finally
        {
            Coordinator.ResumeFilesAfterLogoutAttempt(epoch);
            Coordinator.ResumeVoiceAdmission(epoch);
        }
    });

    private async Task<bool> HandleMutationFailure(Exception error, bool binding)
    {
        var fault = AuthPolicy.Classify(error, authenticated: true, mutation: true);
        if (fault == AuthFault.InvalidSession && Coordinator.Snapshot.AuthEpoch == epoch)
        {
            await ClearRevokedToken().ConfigureAwait(false);
            return true;
        }
        if (fault == AuthFault.Rejected)
        {
            var barrier = Barrier;
            await InstallAndVerify().ConfigureAwait(false);
            if (token != null && Barrier == barrier)
                Notice = binding ? "Сервер отклонил привязку. Проверьте логин и пароль."
                    : "Сервер отклонил выход. Сохранённый сеанс остался на месте.";
            return true;
        }

        Coordinator.SuspendAuthorization(epoch);
        if (binding)
        {
            bindingAcknowledged = false;
            bindingUnverified = true;
        }
        Set(binding ? AuthBarrier.PendingBinding : AuthBarrier.PendingLogout,
            "Ответ не подтверждён. Проверяем состояние сеанса.");
        return false;
    }

    private async Task ClearRevokedToken()
    {
        var snapshot = Coordinator.Snapshot;
        if (snapshot.AuthEpoch != epoch &&
            (snapshot.AuthEpoch != epoch + 1 || snapshot.Auth != AuthPhase.SignedOut)) return;
        cleanupToken = token;
        token = null;
        installed = durable = restored = recoverable = bindingAcknowledged = bindingUnverified = false;
        await Coordinator.EndSessionAsync(epoch).ConfigureAwait(false);
        if (cleanupToken != null) CleanExpected();
    }

    private void CleanExpected()
    {
        var result = store.RemoveExpected(cleanupToken!);
        if (result == SlotResult.Done)
        {
            cleanupToken = null;
            Set(AuthBarrier.None, "Сеанс завершён. Можно войти снова.");
        }
        else if (result == SlotResult.Conflict)
            Set(AuthBarrier.Conflict, "В хранилище найден другой сеанс. Он оставлен на месте.");
        else
            Set(AuthBarrier.Cleanup, "Сеанс завершён, но хранилище недоступно. Повторите очистку.");
    }

    private static bool IsAuthError(Exception error)
        => error is HttpRequestException or JsonException or TimeoutException or OperationCanceledException;

    private void Set(AuthBarrier barrier, string? notice = null)
    {
        Barrier = barrier;
        Notice = notice;
    }

    private async Task Run(Func<Task> work)
    {
        if (closing || !operation.Wait(0)) return;
        try { await work().ConfigureAwait(false); }
        finally { await FinishOperation().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        closing = true;
        Coordinator.TokenInvalidated -= OnInvalidated;
        SocialAccessChanged = null;
        await operation.WaitAsync().ConfigureAwait(false);
        try { await Coordinator.DisposeAsync().ConfigureAwait(false); }
        finally { operation.Release(); }
    }
}
