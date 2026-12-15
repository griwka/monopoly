using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Alo.Setup.Core;

public sealed record InstallResult(string Root, string ReleaseDirectory, string Executable);
public static class PayloadInstaller
{
    public const string OwnerFile = ".alo-demo-install";
    public const string OwnerText = "Alo.Native.Demo.Install/v1";
    private const string InventoryName = ".alo-files.json";
    private const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxEntries = 30000;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³", "CONIN$", "CONOUT$" };

    public static string ValidateRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\') || path.StartsWith('/') || path.Length > 500)
            throw new InvalidDataException("Недопустимый путь внутри пакета.");
        var parts = path.Split('/');
        foreach (var part in parts)
            if (part.Length == 0 || part.Length > 240 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < 32 || "<>:\"|?*".Contains(c)) || Reserved.Contains(part.Split('.')[0].TrimEnd()))
                throw new InvalidDataException("Недопустимое имя файла в пакете.");
        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    public static void CheckAncestors(string path) => InstallPath.CheckAncestors(path);

    public static bool IsOwnedRoot(string root)
    {
        var marker = Path.Combine(root, OwnerFile);
        return File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0 && File.ReadAllText(marker) == OwnerText;
    }

    private static string PrepareRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("Укажите абсолютный путь к папке Alo.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (string.Equals(root, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase)) throw new IOException("Нельзя установить Alo в корень диска.");
        CheckAncestors(root);
        Directory.CreateDirectory(root);
        CheckAncestors(root);
        if (!IsOwnedRoot(root))
        {
            if (Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Выберите пустую папку или прежнюю папку установки Alo Demo.");
            using var f = new FileStream(Path.Combine(root, OwnerFile), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var w = new StreamWriter(f, new UTF8Encoding(false)); w.Write(OwnerText);
        }
        return root;
    }

    public static InstallResult Install(Stream payload, string expectedHash, string requestedRoot, IProgress<int>? progress = null, CancellationToken token = default)
    {
        if (!payload.CanSeek) throw new ArgumentException("Поток пакета должен поддерживать Seek.");
        token.ThrowIfCancellationRequested();
        payload.Position = 0;
        var actual = Convert.ToHexString(SHA256.HashData(payload));
        if (!actual.Equals(expectedHash.Trim(), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Контрольная сумма пакета не совпадает.");
        payload.Position = 0;
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count == 0 || zip.Entries.Count > MaxEntries) throw new InvalidDataException("Неверное количество файлов в пакете.");
        var entries = new List<(ZipArchiveEntry Entry, string Relative, bool Directory)>();
        var seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var e in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            bool directory = e.FullName.EndsWith('/');
            var relative = ValidateRelative(directory ? e.FullName[..^1] : e.FullName);
            if (string.Equals(relative, InventoryName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Служебное имя зарезервировано установщиком.");
            var unixType = (e.ExternalAttributes >> 16) & 0xF000;
            if (unixType != 0 && unixType != (directory ? 0x4000 : 0x8000) || (e.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Ссылки и специальные файлы запрещены.");
            if (!seen.TryAdd(relative, directory)) throw new InvalidDataException("Повторяющийся путь в пакете.");
            if (directory && e.Length != 0) throw new InvalidDataException("Некорректная запись каталога.");
            if (e.Length < 0 || e.Length > MaxBytes - total) throw new InvalidDataException("Пакет превышает ограничение размера.");
            total += e.Length;
            entries.Add((e, relative, directory));
        }
        if (!seen.TryGetValue("Alo.exe", out var isDir) || isDir || total == 0) throw new InvalidDataException("В пакете отсутствует клиент Alo.exe.");
        foreach (var entry in entries)
            for (var parent = Path.GetDirectoryName(entry.Relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (seen.TryGetValue(parent, out var parentDir) && !parentDir) throw new InvalidDataException("Конфликт файла и каталога.");
        token.ThrowIfCancellationRequested();
        var root = PrepareRoot(requestedRoot);
        var releases = Path.Combine(root, "releases");
        CheckAncestors(releases); Directory.CreateDirectory(releases); CheckAncestors(releases);
        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(releases, ".staging-" + id);
        var final = Path.Combine(releases, "release-" + id);
        Directory.CreateDirectory(staging);
        var prefix = Path.TrimEndingDirectorySeparator(staging) + Path.DirectorySeparatorChar;
        try
        {
            long copied = 0; int lastProgress = -1;
            var buffer = new byte[128 * 1024];
            foreach (var (entry, relative, directory) in entries)
            {
                token.ThrowIfCancellationRequested();
                var target = Path.GetFullPath(Path.Combine(staging, relative));
                if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Путь выходит за пределы пакета.");
                if (directory) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = entry.Open(); using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                long fileCopied = 0;
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (count > entry.Length - fileCopied) throw new InvalidDataException("Размер файла не совпадает с пакетом.");
                    output.Write(buffer, 0, count); fileCopied += count; copied += count;
                    var percent = (int)(copied * 95 / total);
                    if (percent != lastProgress) { lastProgress = percent; progress?.Report(percent); }
                }
                if (fileCopied != entry.Length) throw new InvalidDataException("Файл повреждён или неполный.");
            }
            token.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(staging, InventoryName),
                JsonSerializer.Serialize(entries.Where(entry => !entry.Directory).Select(entry => entry.Entry.FullName)));
            Directory.Move(staging, final);
            progress?.Report(96);
            return new(root, final, Path.Combine(final, "Alo.exe"));
        }
        catch
        {
            // Only our newly allocated staging directory; never delete existing releases or user data.
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { /* retain staging for diagnosis */ }
            throw;
        }
    }

    public static bool RemoveRelease(string root, string release)
    {
        root = Path.GetFullPath(root);
        release = Path.GetFullPath(release);
        CheckAncestors(root);
        CheckAncestors(release);
        if (!IsOwnedRoot(root) || !string.Equals(Path.GetDirectoryName(release), Path.Combine(root, "releases"),
                StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(release).StartsWith("release-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(Path.GetFileName(release)[8..], "N", out _))
            throw new IOException("Не удалось подтвердить, что этот выпуск установлен Alo.");
        var inventory = Path.Combine(release, InventoryName);
        CheckAncestors(inventory);
        if (!File.Exists(inventory)) return false;
        using var stream = File.OpenRead(inventory);
        if (stream.Length is 0 or > 16 * 1024 * 1024) throw new InvalidDataException("Повреждён список файлов Alo.");
        var paths = JsonSerializer.Deserialize<string[]>(stream) ?? throw new InvalidDataException("Нет списка файлов Alo.");
        if (paths.Length > MaxEntries) throw new InvalidDataException("Слишком длинный список файлов Alo.");
        var targets = paths.Select(path => Path.Combine(release, ValidateRelative(path))).ToArray();
        foreach (var target in targets) CheckAncestors(target);
        stream.Close();
        foreach (var target in targets) File.Delete(target);
        File.Delete(inventory);
        foreach (var parent in targets.Select(Path.GetDirectoryName).Where(path => path != null).Distinct()
                     .OrderByDescending(path => path!.Length))
        {
            for (var directory = parent; directory != null && directory.Length > release.Length;
                 directory = Path.GetDirectoryName(directory))
                RemoveEmpty(directory);
        }
        RemoveEmpty(release);
        return true;
    }

    private static void RemoveEmpty(string directory)
    {
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }
}
