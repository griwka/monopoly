namespace Alo.Setup.Core;

internal static class InstallPath
{
    internal static void CheckAncestors(string path)
    {
        for (DirectoryInfo? directory = new(Path.GetFullPath(path)); directory != null; directory = directory.Parent)
            if ((directory.Exists || File.Exists(directory.FullName)) &&
                (File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Путь Alo не должен проходить через ссылку или junction.");
    }
}
