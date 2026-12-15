namespace Alo.Client.Services;

// This helper assumes the caller chose a trusted local folder via FolderPicker.
// A session-scoped commit fence is supplied by the coordinator, not by the view.
internal static class SafeSave
{
    internal static async Task<string> WriteAsync(string folder, string metadataName,
        Func<Stream,CancellationToken,Task> fill,
        Func<Func<string>,string> commitIfCurrent, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(folder)) throw new IOException("Выберите локальную папку.");
        folder = Path.GetFullPath(folder);
        CheckFolder(folder);
        string name = FilePolicy.SaveName(metadataName);
        string part = Path.Combine(folder, ".alo-" + Guid.NewGuid().ToString("N") + ".part");
        bool created = false;
        try
        {
            await using (var stream = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await fill(stream, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            // Caller serializes the final short rename with retiring the session, without UI callbacks.
            CheckFolder(folder);
            return commitIfCurrent(() =>
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < 1000; i++)
                {
                    string candidate = Path.Combine(folder, i == 0 ? name :
                        $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                    try { File.Move(part, candidate, overwrite: false); created = false; return candidate; }
                    catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate)) { }
                }
                throw new IOException("Не удалось выбрать свободное имя.");
            });
        }
        finally
        {
            if (created) try { File.Delete(part); } catch (IOException) { /* report cleanup failure via safe diagnostic in integration */ }
            catch (UnauthorizedAccessException) { /* same */ }
        }
    }

    private static void CheckFolder(string path)
    {
        string root = Path.GetPathRoot(path)!;
        if (root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType == DriveType.Network)
            throw new IOException("Выберите локальную папку.");
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
        {
            var attributes = File.GetAttributes(directory.FullName);
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Папка недоступна или является ссылкой.");
        }
    }
}
