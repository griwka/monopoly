using System.Runtime.InteropServices;
using Alo.Setup.Core;
namespace Alo.Setup;

internal static class ShortcutWriter
{
    private static dynamic Shell() => Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("Механизм ярлыков Windows недоступен."))!;
    private static void Release(object value) { if (Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
    private static bool IsManagedTarget(string target)
    {
        try
        {
            var full = Path.GetFullPath(target);
            var release = Directory.GetParent(full);
            var releases = release?.Parent;
            return Path.GetFileName(full).Equals("Alo.exe", StringComparison.OrdinalIgnoreCase)
                && release != null && release.Name.StartsWith("release-", StringComparison.Ordinal)
                && releases?.Name == "releases" && releases.Parent != null && PayloadInstaller.IsOwnedRoot(releases.Parent.FullName);
        }
        catch { return false; }
    }
    public static void Create(InstallResult installed, bool desktop, string? testDirectory = null, Action? activate = null)
    {
        var start = testDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var desk = testDirectory == null ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : Path.Combine(testDirectory, "desktop");
        if (testDirectory != null) { Directory.CreateDirectory(start); Directory.CreateDirectory(desk); }
        if (string.IsNullOrWhiteSpace(start) || (desktop && string.IsNullOrWhiteSpace(desk))) throw new IOException("Не найдена папка системных ярлыков.");
        var paths = new List<string> { Path.Combine(start, "Alo.lnk") };
        if (!string.IsNullOrWhiteSpace(desk))
        {
            var path = Path.Combine(desk, "Alo.lnk");
            if (desktop || File.Exists(path)) paths.Add(path);
        }
        var shell = Shell();
        var staged = new List<(string Target, string Temp, byte[]? Backup)>();
        var committed = new List<(string Target, string Temp, byte[]? Backup)>();
        try
        {
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                byte[]? backup = null;
                if (File.Exists(path))
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Ярлык Alo является ссылкой на другой файл.");
                    dynamic old = shell.CreateShortcut(path);
                    try { if (!IsManagedTarget((string)old.TargetPath)) throw new IOException("Ярлык Alo уже принадлежит другому приложению. Переименуйте его и повторите."); }
                    finally { Release((object)old); }
                    backup = File.ReadAllBytes(path);
                }
                var temp = Path.Combine(Path.GetDirectoryName(path)!, ".alo-" + Guid.NewGuid().ToString("N") + ".lnk");
                staged.Add((path,temp,backup));
                dynamic link = shell.CreateShortcut(temp);
                try
                {
                    link.TargetPath = installed.Executable; link.WorkingDirectory = installed.ReleaseDirectory;
                    link.Description = "Alo — звонки, сообщения и трансляции"; link.IconLocation = installed.Executable + ",0"; link.Save();
                }
                finally { Release((object)link); }
            }
            foreach (var s in staged)
            {
                File.Move(s.Temp,s.Target,s.Backup != null); committed.Add(s);
            }
            activate?.Invoke();
        }
        catch
        {
            foreach (var s in committed.AsEnumerable().Reverse())
            {
                try { if (s.Backup == null) File.Delete(s.Target); else File.WriteAllBytes(s.Target,s.Backup); } catch { /* installer reports failure; no user data removed */ }
            }
            throw;
        }
        finally
        {
            foreach (var s in staged) { try { File.Delete(s.Temp); } catch { } }
            Release((object)shell);
        }
    }

    public static void Remove(string root, string? testDirectory)
    {
        var start = testDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var desk = testDirectory == null ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : Path.Combine(testDirectory, "desktop");
        var shell = Shell();
        try
        {
            foreach (var folder in new[] { start, desk }.Where(name => !string.IsNullOrEmpty(name)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(folder, "Alo.lnk");
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                dynamic link = shell.CreateShortcut(path);
                string target;
                try { target = (string)link.TargetPath; }
                finally { Release((object)link); }
                if (IsManagedTarget(target) && string.Equals(Directory.GetParent(Path.GetFullPath(target))?.Parent?.Parent?.FullName,
                     root, StringComparison.OrdinalIgnoreCase)) File.Delete(path);
            }
        }
        finally { Release((object)shell); }
    }
}

