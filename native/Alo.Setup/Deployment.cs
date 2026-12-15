using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;
using Alo.Setup.Core;

namespace Alo.Setup;

internal sealed class Deployment(Guid? testId = null)
{
    private const string MaintenanceName = "Alo-Maintenance.exe";
    private const string ProductionKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Alo.Native";
    internal string? TestDirectory => testId is Guid id ? Path.Combine(Path.GetTempPath(), "Alo-M11-Setup", id.ToString("N")) : null;
    internal string DefaultRoot => TestDirectory is { } fixture ? Path.Combine(fixture, "app") :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Alo");
    internal string RegistryPath => testId is Guid id ? @"Software\Alo.Install.Tests\" + id.ToString("N") : ProductionKey;
    internal string? ShortcutDirectory => TestDirectory is { } fixture ? Path.Combine(fixture, "links") : null;

    internal IDisposable Lock()
    {
        if (TestDirectory is not { } fixture) return ProductionLease.Acquire();
        PayloadInstaller.CheckAncestors(fixture);
        Directory.CreateDirectory(fixture);
        return new FileStream(Path.Combine(fixture, "install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal void ValidateRoot(string candidate)
    {
        if (TestDirectory != null && !string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)), DefaultRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Изолированная установка может использовать только временную папку теста.");
        using var entry = Registry.CurrentUser.OpenSubKey(RegistryPath);
        if (entry?.GetValue("InstallLocation") is string previous && !string.Equals(Path.GetFullPath(previous),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Уже зарегистрирована другая папка Alo. Для смены папки сначала удалите приложение.");
    }

    internal void Activate(InstallResult installed, bool desktop)
    {
        var maintenance = Path.Combine(installed.Root, MaintenanceName);
        PayloadInstaller.CheckAncestors(maintenance);
        bool newMaintenance = !File.Exists(maintenance);
        if (newMaintenance) File.Copy(Environment.ProcessPath!, maintenance);
        try { ShortcutWriter.Create(installed, desktop, ShortcutDirectory, () => Register(installed, maintenance)); }
        catch
        {
            if (newMaintenance) File.Delete(maintenance);
            throw;
        }
    }

    private void Register(InstallResult installed, string maintenance)
    {
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.1.0";
        string uninstall = $"\"{maintenance}\" --uninstall" + (testId is Guid id ? " " + id.ToString("N") : "");
        var values = new Dictionary<string, object>
        {
            ["DisplayName"] = "Alo", ["Publisher"] = "Alo", ["DisplayVersion"] = version,
            ["DisplayIcon"] = installed.Executable, ["InstallLocation"] = installed.Root,
            ["UninstallString"] = uninstall, ["NoModify"] = 1, ["NoRepair"] = 1
        };
        bool existing;
        var before = new Dictionary<string, (object? Value, RegistryValueKind Kind)>();
        using (var prior = Registry.CurrentUser.OpenSubKey(RegistryPath))
        {
            existing = prior != null;
            if (prior != null)
                foreach (string key in prior.GetValueNames().Where(values.ContainsKey))
                    before[key] = (prior.GetValue(key, null, RegistryValueOptions.DoNotExpandEnvironmentNames), prior.GetValueKind(key));
        }
        try
        {
            using var entry = Registry.CurrentUser.CreateSubKey(RegistryPath);
            foreach (var (key, value) in values) entry.SetValue(key, value);
        }
        catch
        {
            if (!existing) Registry.CurrentUser.DeleteSubKey(RegistryPath, throwOnMissingSubKey: false);
            else
            {
                using var entry = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true);
                foreach (string key in values.Keys)
                {
                    if (before.TryGetValue(key, out var saved) && saved.Value != null) entry?.SetValue(key, saved.Value, saved.Kind);
                    else entry?.DeleteValue(key, throwOnMissingValue: false);
                }
            }
            throw;
        }
    }

    internal string InstalledRoot()
    {
        using var entry = Registry.CurrentUser.OpenSubKey(RegistryPath);
        var root = entry?.GetValue("InstallLocation") as string;
        if (root == null || !Path.IsPathFullyQualified(root) || !PayloadInstaller.IsOwnedRoot(root))
            throw new IOException("Установленный Alo не найден.");
        PayloadInstaller.CheckAncestors(root);
        return root;
    }

    internal int BeginUninstall()
    {
        var root = InstalledRoot();
        var self = Path.Combine(root, MaintenanceName);
        if (!string.Equals(Environment.ProcessPath, self, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Запустите удаление Alo через параметры Windows.");
        if (TestDirectory == null && MessageBox.Show("Удалить приложение Alo? Аккаунт и настройки сохранятся.",
            "Удаление Alo", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 0;
        var worker = Path.Combine(Path.GetTempPath(), "Alo-Remove-" + Guid.NewGuid().ToString("N") + ".exe");
        File.Copy(self, worker);
        var launch = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true };
        launch.ArgumentList.Add("--uninstall-worker");
        launch.ArgumentList.Add(Environment.ProcessId.ToString());
        if (testId is Guid id) launch.ArgumentList.Add(id.ToString("N"));
        using var process = Process.Start(launch) ?? throw new IOException("Не удалось запустить удаление Alo.");
        return 0;
    }

    internal int FinishUninstall(int parent)
    {
        QueueWorkerCleanup();
        try
        {
            using var original = Process.GetProcessById(parent);
            if (!original.WaitForExit(10000)) throw new IOException("Не удалось закрыть процесс удаления Alo.");
        }
        catch (ArgumentException) { }
        using var lease = Lock();
        var root = InstalledRoot();
        ValidateRoot(root);
        var releases = Path.Combine(root, "releases");
        PayloadInstaller.CheckAncestors(releases);
        if (Directory.Exists(releases))
            foreach (var release in Directory.EnumerateDirectories(releases, "release-*"))
                if (Guid.TryParseExact(Path.GetFileName(release)[8..], "N", out _))
                    PayloadInstaller.RemoveRelease(root, release);
        ShortcutWriter.Remove(root, ShortcutDirectory);
        var maintenance = Path.Combine(root, MaintenanceName);
        PayloadInstaller.CheckAncestors(maintenance);
        for (int attempt = 0; ; attempt++)
        {
            try { File.Delete(maintenance); break; }
            catch (Exception error) when (attempt < 20 && error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        }
        Registry.CurrentUser.DeleteSubKey(RegistryPath, throwOnMissingSubKey: false);
        if (TestDirectory is { } fixture) File.WriteAllText(Path.Combine(fixture, "uninstalled"), "0");
        else MessageBox.Show("Приложение Alo удалено. Аккаунт и настройки сохранены.", "Удаление Alo");
        return 0;
    }

    private static void QueueWorkerCleanup()
    {
        var executable = Environment.ProcessPath!;
        if (!string.Equals(Path.GetDirectoryName(executable), Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase) || Path.GetFileName(executable) is not { Length: 47 } name ||
            !name.StartsWith("Alo-Remove-", StringComparison.Ordinal) || !name.EndsWith(".exe", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[11..^4], "N", out _))
            throw new IOException("Недопустимый путь временного обработчика удаления Alo.");
        QueueSelfCleanup(executable);
    }

    internal static void QueueDownloadCleanup()
    {
        var image = Environment.ProcessPath!;
        var folder = Path.GetDirectoryName(image)!;
        var name = Path.GetFileName(folder);
        if (Path.GetFileName(image) != "Alo-Setup-Offline.exe" ||
            !string.Equals(Path.GetDirectoryName(folder), Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase) || name.Length != 45 || !name.StartsWith("Alo-Download-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[13..], "N", out _))
            throw new IOException("Недопустимый путь загруженного установщика Alo.");
        PayloadInstaller.CheckAncestors(image);
        QueueSelfCleanup(image, folder);
    }

    private static void QueueSelfCleanup(string executable, string? folder = null)
    {
        var cleanup = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "Wait-Process -Id ([int]$env:ALO_REMOVE_PID) -ErrorAction SilentlyContinue; Remove-Item -LiteralPath $env:ALO_REMOVE_IMAGE -Force -ErrorAction SilentlyContinue; if ($env:ALO_REMOVE_FOLDER -and (Test-Path -LiteralPath $env:ALO_REMOVE_FOLDER) -and -not (Get-ChildItem -LiteralPath $env:ALO_REMOVE_FOLDER -Force)) { [IO.Directory]::Delete($env:ALO_REMOVE_FOLDER) }" })
            cleanup.ArgumentList.Add(argument);
        cleanup.Environment["ALO_REMOVE_PID"] = Environment.ProcessId.ToString();
        cleanup.Environment["ALO_REMOVE_IMAGE"] = executable;
        cleanup.Environment["ALO_REMOVE_FOLDER"] = folder ?? "";
        using var process = Process.Start(cleanup);
    }
}
