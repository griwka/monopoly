using System.Globalization;
namespace Alo.Client.Services;

internal enum AloLaunchMode { Production, Legacy, Demo, Loopback, Smoke }

internal static class AloLaunchPolicy
{
    internal static AloLaunchMode Resolve(ReadOnlySpan<string> arguments, bool hasTestEnvironment)
    {
        var mode = arguments.Length switch
        {
            0 => AloLaunchMode.Production,
            1 => arguments[0] switch
            {
                "--legacy-online" => AloLaunchMode.Legacy,
                "--demo" => AloLaunchMode.Demo,
                "--unified-online" => AloLaunchMode.Loopback,
                "--smoke-window" => AloLaunchMode.Smoke,
                _ => throw new ArgumentException("Неизвестный режим запуска Alo.")
            },
            _ => throw new ArgumentException("Выберите только один режим запуска Alo.")
        };
        if (hasTestEnvironment && mode is AloLaunchMode.Production or AloLaunchMode.Legacy)
            throw new ArgumentException("Изолированные настройки запуска нельзя использовать для рабочей сессии Alo.");
        if (!hasTestEnvironment && mode is AloLaunchMode.Smoke or AloLaunchMode.Loopback)
            throw new ArgumentException("Укажите порт локального тестового сервера Alo.");
        return mode;
    }
}

internal sealed record M04Launch(Uri Endpoint, Guid Scope, bool UseWindowsTestVault, string SettingsPath)
{
    internal FileStream AcquireScope()
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        FileStream? lease = null;
        try
        {
            lease = new FileStream(Path.Combine(directory, "scope.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            using var reader = new BinaryReader(lease, System.Text.Encoding.UTF8, leaveOpen: true);
            if (lease.Length == 0)
            {
                using var writer = new BinaryWriter(lease, System.Text.Encoding.UTF8, leaveOpen: true);
                writer.Write(Endpoint.Port);
                writer.Flush();
            }
            else if (lease.Length != sizeof(int) || reader.ReadInt32() != Endpoint.Port)
                throw new InvalidOperationException("Область M04 уже привязана к другому порту.");
            return lease;
        }
        catch (IOException)
        {
            lease?.Dispose();
            throw new InvalidOperationException("Область M04 уже используется или недоступна.");
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }
}
internal static class M04LaunchPolicy
{
    // Call only if --unified-online is present. env delegate permits pure tests.
    // Legacy smoke/demo/ordinary paths unchanged unless M01 already updated them.
    internal static M04Launch Parse(string[] args, Func<string,string?> env, string tempRoot)
    {
        if (args.Count(arg => arg == "--unified-online") != 1 || args.Contains("--demo") || args.Contains("--smoke-window"))
            throw new ArgumentException("Несовместимые режимы запуска M04.");
        if (!int.TryParse(env("ALO_SMOKE_PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw new ArgumentException("Укажите порт изолированного тестового сервера.");
        if (!Guid.TryParseExact(env("ALO_M04_SCOPE"), "N", out var scope) || scope == Guid.Empty)
            throw new ArgumentException("Укажите уникальную область теста M04.");
        var vault = env("ALO_M04_VAULT");
        if (vault is not null && vault != "memory" && vault != "windows-test")
            throw new ArgumentException("Недопустимый режим хранилища M04.");
        // tempRoot is injected by trusted composition (Path.GetTempPath()), not env path input.
        var settings = Path.Combine(Path.GetFullPath(tempRoot), "Alo-M04", scope.ToString("N"), "settings.json");
        return new(new Uri($"http://127.0.0.1:{port}/"), scope, vault == "windows-test", settings);
    }
}
