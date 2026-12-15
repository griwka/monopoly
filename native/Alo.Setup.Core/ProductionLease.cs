namespace Alo.Setup.Core;

public static class ProductionLease
{
    public static FileStream Acquire()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local)) throw new IOException("Не найдена папка локальных данных Alo.");
        var directory = Path.Combine(local, "Alo");
        InstallPath.CheckAncestors(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "production-session.lock");
        InstallPath.CheckAncestors(path);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { throw new IOException("Alo уже запущен или обновляется. Закройте приложение и повторите.", error); }
    }
}
