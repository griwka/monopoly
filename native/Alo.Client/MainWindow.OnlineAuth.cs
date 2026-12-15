using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private readonly AuthorizationSession? authorization;
    private readonly IDisposable? scopeLease;
    private bool authAction;
    private bool closeRequested;
    private bool drainingFilesForClose;
    private long renderedRevision = -1;
    private long renderedEpoch = -1;

    internal MainWindow(AuthorizationSession authorization, SettingsStore store, IDisposable scopeLease, string profileServer, bool production = false)
    {
        this.authorization = authorization;
        this.scopeLease = scopeLease;
        this.profileServer = profileServer;
        settingsStore = store;
        InitializeWindow();
        InitializeSettings(demo: false);
        ModeLabel.Visibility = Visibility.Collapsed;
        AuthCaption.Text = "Вход в Alo";
        AuthHint.Text = "Ник увидят друзья. Логин и пароль нужны для входа.";
        AuthName.Text = "";
        AuthName.Header = "Логин";
        AuthName.MaxLength = 64;
        AuthNickname.Visibility = Visibility.Visible;
        AuthPassword.Header = "Пароль";
        AuthPassword.MaxLength = 512;
        NicknameButton.Content = "Создать аккаунт";
        PasswordButton.Content = "Войти по паролю";
        NicknameButton.IsEnabled = PasswordButton.IsEnabled = false;
        InitializeOnlineSocial();
        if (production) InitializeTray();
        authorization.Coordinator.SnapshotChanged += EnqueueSnapshot;
        authorization.Coordinator.StartPolling();
        Root.Loaded += RestoreAuthorizationOnLoad;
        AppWindow.Closing += GuardAuthorizationOnClose;
        Closed += CloseAuthorization;
    }

    private async void RestoreAuthorizationOnLoad(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= RestoreAuthorizationOnLoad;
        await RunAuthorization(authorization!.RestoreAsync);
    }

    private void EnqueueSnapshot(AppSnapshot snapshot)
    {
        onlineSnapshots?.Offer(snapshot);
    }

    private void ApplyAuthorization(AppSnapshot snapshot)
    {
        if (closed || authorization == null || snapshot.Revision < renderedRevision || snapshot.AuthEpoch < renderedEpoch) return;
        var current = authorization.Coordinator.Snapshot;
        if (current.AuthEpoch != snapshot.AuthEpoch) return;
        renderedRevision = snapshot.Revision;
        if (renderedEpoch != snapshot.AuthEpoch && snapshot.Auth == AuthPhase.SignedOut)
        {
            AuthName.Text = "";
            AuthNickname.Text = "";
            AuthPassword.Password = "";
        }
        renderedEpoch = snapshot.AuthEpoch;

        var account = snapshot.Auth == AuthPhase.SignedIn ? snapshot.Account : null;
        bool waiting = authAction || authorization.Busy;
        var barrier = authorization.Barrier;
        AuthView.Visibility = account == null ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        bool showShell = account != null && !accountPanel &&
            authorization.Barrier is not (AuthBarrier.PendingToken or AuthBarrier.PendingBinding or AuthBarrier.PendingLogout or AuthBarrier.Conflict or AuthBarrier.Cleanup);
        OnlineAccountView.Visibility = account != null && !showShell ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        Shell.Visibility = showShell ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        OnlineBack.Visibility = account != null && authorization.Barrier == AuthBarrier.None ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        UpdateNotificationMode(snapshot);
        UpdateTray(snapshot);
        ApplyOnlineSocial(snapshot, showShell);
        AuthProgress.Visibility = waiting ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        NicknameButton.IsEnabled = PasswordButton.IsEnabled = AuthName.IsEnabled = AuthPassword.IsEnabled =
            !waiting && authorization.CanAuthenticate;
        AuthNickname.IsEnabled = AuthName.IsEnabled;
        AuthRetry.Visibility = barrier == AuthBarrier.None ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
        AuthRetry.Content = barrier == AuthBarrier.UnknownRegistration ? "Понятно, вернуться ко входу" : "Повторить проверку";
        AuthRetry.IsEnabled = !waiting;
        ShowNotice(AuthError, authorization.Notice ?? settingsWarning);

        if (account == null) return;
        RenderOnlineProfile(snapshot);
        OnlineName.Text = account.Profile.Name;
        OnlineStatus.Text = snapshot.Connection == ConnectionPhase.Online ? "Сеанс подтверждён" : "Требуется проверка соединения";
        OnlineEmpty.Visibility = snapshot.Communities.IsEmpty ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        OnlineCommunities.ItemsSource = snapshot.Communities.Select(item => item.Name).ToArray();
        OnlineBound.Text = account.Bound switch
        {
            true => "Вход по паролю настроен.",
            false => "Настройте вход по паролю, чтобы можно было выйти и войти снова.",
            _ => "Привязку входа по паролю нужно проверить."
        };
        OnlineBind.IsEnabled = !waiting && authorization.CanBind;
        OnlineLogout.IsEnabled = !waiting && authorization.CanLogout;
        OnlineRetry.IsEnabled = !waiting;
        OnlineRetry.Content = barrier is AuthBarrier.PendingToken or AuthBarrier.Conflict
            ? "Повторить сохранение сеанса" : "Проверить сеанс";
        ShowNotice(OnlineNotice, authorization.Notice ?? settingsWarning);
    }

    private static void ShowNotice(InfoBar target, string? message)
    {
        target.Message = message ?? "";
        target.IsOpen = !string.IsNullOrEmpty(message);
    }

    private async Task RunAuthorization(Func<Task> work)
    {
        if (authorization == null || authAction || closed) return;
        authAction = true;
        ApplyAuthorization(authorization.Coordinator.Snapshot);
        bool failed = false;
        try { await work(); }
        catch (Exception) { failed = true; }
        finally
        {
            authAction = false;
            if (!closed)
            {
                ApplyAuthorization(authorization.Coordinator.Snapshot);
                if (failed)
                    ShowNotice(OnlineAccountView.Visibility == Microsoft.UI.Xaml.Visibility.Visible ? OnlineNotice : AuthError,
                        "Не удалось выполнить действие. Повторите проверку сеанса.");
                if (closeRequested && authorization.CanClose) Close();
                closeRequested = false;
            }
        }
    }

    private Task AuthenticateOnline(bool password)
    {
        var login = AuthName.Text.Trim();
        var nickname = AuthNickname.Text.Trim();
        var secret = AuthPassword.Password;
        if (!password && (!AuthPolicy.ValidNickname(nickname) || !AuthPolicy.ValidLogin(login) ||
            !AuthPolicy.ValidPassword(secret, binding: true)))
        {
            ShowNotice(AuthError, "Для регистрации заполните ник, логин и пароль от 12 символов.");
            return Task.CompletedTask;
        }
        AuthPassword.Password = "";
        return RunAuthorization(() => password ? authorization!.AuthenticateAsync(true, login, secret) :
            authorization!.AuthenticateAsync(false, nickname, secret, registrationLogin: login));
    }

    private async void RetryAuthorizationClick(object sender, RoutedEventArgs args)
        => await RunAuthorization(authorization!.Barrier == AuthBarrier.UnknownRegistration
            ? authorization.AcknowledgeUnknownRegistrationAsync : authorization.RetryAsync);

    private async void BindAuthorizationClick(object sender, RoutedEventArgs args)
    {
        if (authorization is not { CanBind: true } owner || authAction) return;
        long epoch = owner.Coordinator.Snapshot.AuthEpoch;
        var login = new TextBox { Header = "Логин", MaxLength = 128 };
        var password = new PasswordBox { Header = "Пароль", MaxLength = 512 };
        var repeat = new PasswordBox { Header = "Повторите пароль", MaxLength = 512 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(login, "M04BindLogin");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(password, "M04BindPassword");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(repeat, "M04BindRepeat");
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(login);
        panel.Children.Add(password);
        panel.Children.Add(repeat);
        panel.Children.Add(Label("От 12 символов. Сервер игнорирует пробелы по краям пароля."));
        var dialog = Dialog("Вход по паролю", panel, "Сохранить");
        try
        {
            if (await ShowOnlineDialog(dialog) == ContentDialogResult.Primary && !closed && owner.Coordinator.Snapshot.AuthEpoch == epoch)
            {
                var value = password.Password;
                var confirmation = repeat.Password;
                password.Password = repeat.Password = "";
                await RunAuthorization(() => owner.BindAsync(login.Text, value, confirmation));
            }
        }
        finally { password.Password = repeat.Password = ""; }
    }

    private async void LogoutAuthorizationClick(object sender, RoutedEventArgs args)
    {
        if (authorization is not { CanLogout: true } owner || authAction) return;
        long epoch = owner.Coordinator.Snapshot.AuthEpoch;
        var dialog = Dialog("Выйти из сеанса?",
            Label("Подтвердите, что помните логин и пароль для повторного входа."), "Выйти");
        if (await ShowOnlineDialog(dialog) == ContentDialogResult.Primary && !closed && owner.Coordinator.Snapshot.AuthEpoch == epoch)
            await RunAuthorization(() => owner.LogoutAsync(confirmsRestoredRecovery: true));
    }

    private void GuardAuthorizationOnClose(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (authorization!.CanClose && !authAction)
        {
            if (drainingFilesForClose) { args.Cancel = true; return; }
            var drain = Task.WhenAll(authorization.Coordinator.StopFilesForClose(),
                authorization.Coordinator.StopVoiceForAccount(), StopStreamUiForClose(), activeSettings?.DrainForClose() ?? Task.CompletedTask);
            if (drain.IsCompletedSuccessfully) return;
            args.Cancel = true;
            drainingFilesForClose = true;
            _ = FinishFileClose(drain);
            return;
        }
        args.Cancel = true;
        closeRequested = authAction || authorization.Busy;
        ShowNotice(OnlineAccountView.Visibility == Microsoft.UI.Xaml.Visibility.Visible ? OnlineNotice : AuthError,
            closeRequested ? "Дождитесь завершения операции." : "Сохраните сеанс или настройте вход по паролю перед закрытием.");
    }

    private async Task FinishFileClose(Task drain)
    {
        try { await drain; }
        finally
        {
            drainingFilesForClose = false;
            if (!closed) Close();
        }
    }

    private async void CloseAuthorization(object sender, WindowEventArgs args)
    {
        closed = true;
        tray?.Dispose();
        onlineSnapshots?.Dispose();
        ResetOnlineVoice();
        ClearFileShelf();
        CancelOnlineTyping();
        authorization!.Coordinator.SnapshotChanged -= EnqueueSnapshot;
        authorization.SocialAccessChanged -= RefreshSocialAccess;
        AppWindow.Closing -= GuardAuthorizationOnClose;
        Root.Loaded -= RestoreAuthorizationOnLoad;
        soundService?.Dispose();
        try { await authorization.DisposeAsync(); }
        finally { scopeLease?.Dispose(); }
    }
}
