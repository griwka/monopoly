using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Alo.Client.Models;
using Alo.Client.Services;
using Alo.Setup.Core;

namespace Alo.Client;

public partial class App : Application
{
    private Window? window;
    private static readonly string? StartupLog = Environment.GetEnvironmentVariable("ALO_STARTUP_LOG");
    internal static readonly string? TestPort = Environment.GetEnvironmentVariable("ALO_SMOKE_PORT");

    internal static void RecordStartup(string message)
    {
        if (StartupLog != null)
            File.AppendAllText(StartupLog, message + Environment.NewLine);
    }

    private static void RecordFailure(string stage, Exception error) =>
        RecordStartup($"{stage}: 0x{error.HResult:X8}{Environment.NewLine}{error}");

    public App()
    {
        if (StartupLog != null)
            UnhandledException += (_, e) => RecordFailure("XAML dispatcher", e.Exception);

        try
        {
            RecordStartup("App.InitializeComponent");
            InitializeComponent();
        }
        catch (Exception e)
        {
            RecordFailure("App.InitializeComponent", e);
            throw;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs();
        try
        {
            try
            {
                var mode = AloLaunchPolicy.Resolve(commandLine.AsSpan(1), TestPort != null ||
                    Environment.GetEnvironmentVariable("ALO_M04_SCOPE") != null ||
                    Environment.GetEnvironmentVariable("ALO_M04_VAULT") != null ||
                    Environment.GetEnvironmentVariable("ALO_SMOKE_SETTINGS_DIR") != null ||
                    Environment.GetEnvironmentVariable("ALO_M07_TEST_NO_DEVICES") != null);
                RecordStartup(mode switch
                {
                    AloLaunchMode.Production => "Create MainWindow production",
                    AloLaunchMode.Loopback => "Create MainWindow M04",
                    AloLaunchMode.Demo => "Create MainWindow",
                    _ => "Create OnlineWindow"
                });
                window = mode switch
                {
                    AloLaunchMode.Production => CreateProductionWindow(false),
                    AloLaunchMode.Legacy => CreateProductionWindow(true),
                    AloLaunchMode.Loopback => CreateUnifiedWindow(commandLine),
                    AloLaunchMode.Demo => new MainWindow(),
                    AloLaunchMode.Smoke when int.TryParse(TestPort, out int port) && port is > 0 and <= 65535
                        => new OnlineWindow(),
                    _ => throw new ArgumentException("Укажите порт локального тестового сервера Alo.")
                };
            }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or
                UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                RecordFailure("Launch rejected", error);
                window = StartupError(error.Message);
            }
            if (StartupLog != null)
                window.Closed += (_, _) => RecordStartup("Window closed");
            RecordStartup("Activate window");
            window.Activate();
            RecordStartup("Window activated");
        }
        catch (Exception e)
        {
            RecordFailure("App.OnLaunched", e);
            throw;
        }
    }

    private static Window StartupError(string text)
    {
        Environment.ExitCode = 2;
        var failure = new Window { Title = "Alo — ошибка запуска" };
        var done = new Button { Content = "Закрыть" };
        done.Click += (_, _) => failure.Close();
        var panel = new StackPanel { Padding = new Thickness(24), Spacing = 16, MaxWidth = 640 };
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(done);
        failure.Content = panel;
        failure.AppWindow.Resize(new Windows.Graphics.SizeInt32(650, 235));
        return failure;
    }

    private static Window CreateProductionWindow(bool legacy)
    {
        var lease = ProductionLease.Acquire();
        System.Security.Cryptography.X509Certificates.X509Certificate2? root = null;
        try
        {
            root = ProductionServer.OpenRoot();
            var lifetime = new ProductionLifetime(lease, root);
            var vault = new CredentialStore(WindowsVaultTokenSlot.Production());
            AloApi OpenApi() => new(ProductionServer.Endpoint, root);
            if (legacy) return new OnlineWindow(OpenApi(), vault, lifetime);
            var store = new SettingsStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Alo", "settings.json"));
            return ComposeMainWindow(vault, store, lifetime, ProductionServer.Endpoint, OpenApi, true, production: true);
        }
        catch
        {
            root?.Dispose();
            lease.Dispose();
            throw;
        }
    }

    private sealed class ProductionLifetime(FileStream lease, System.Security.Cryptography.X509Certificates.X509Certificate2 root) : IDisposable
    {
        public void Dispose()
        {
            root.Dispose();
            lease.Dispose();
        }
    }

    private static Window CreateUnifiedWindow(string[] args)
    {
        M04Launch launch;
        FileStream lease;
        try
        {
            launch = M04LaunchPolicy.Parse(args, Environment.GetEnvironmentVariable, Path.GetTempPath());
            lease = launch.AcquireScope();
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            RecordStartup("M04 configuration rejected");
            return StartupError("Укажите порт локального сервера и свободную область теста, привязанную к этому порту.");
        }

        try
        {
            ITokenSlot slot = launch.UseWindowsTestVault ? WindowsVaultTokenSlot.Test(launch.Scope) : new MemoryTokenSlot();
            var store = new SettingsStore(launch.SettingsPath);
            bool useVoiceDevices = Environment.GetEnvironmentVariable("ALO_M07_TEST_NO_DEVICES") != "1";
            return ComposeMainWindow(new CredentialStore(slot), store, lease, launch.Endpoint,
                () => new AloApi(launch.Endpoint), useVoiceDevices);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static MainWindow ComposeMainWindow(CredentialStore vault, SettingsStore store, IDisposable lifetime,
        Uri endpoint, Func<AloApi> openApi, bool useVoiceDevices, bool production = false)
    {
        var coordinator = new SessionCoordinator(mediaFactory: (options, send) =>
            {
                var preferences = store.Load().Value;
                int input = useVoiceDevices ? AudioSettingsDevices.Resolve(true, preferences.InputDeviceName) : -1;
                int output = useVoiceDevices ? AudioSettingsDevices.Resolve(false, preferences.OutputDeviceName) : -1;
                var media = new VoiceRoom(options, send, useVoiceDevices, input, output);
                media.ApplyPreferences(preferences.MicGain, preferences.OutputVolume, preferences.NoiseSuppression);
                media.RememberLevels(preferences.Peers);
                return media;
        });
        var owner = new AuthorizationSession(coordinator, vault, openApi);
        return new MainWindow(owner, store, lifetime, endpoint.GetLeftPart(UriPartial.Authority), production);
    }
}
