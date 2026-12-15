using System.Text;
using System.Text.RegularExpressions;
using Alo.Client.Models;

namespace Alo.Client.Services;

// The server accepts file names and bytes independently from the local save policy.
internal static class FilePolicy
{
    internal const int MaxRaw = 8 * 1024 * 1024;
    internal const int MaxEncoded = ((MaxRaw + 2) / 3) * 4;
    internal const int MaxRequest = 11_210_000;
    internal const int MaxDownloadEnvelope = MaxEncoded + 1024;
    internal const int MaxErrorEnvelope = 16 * 1024;
    internal const int MaxOutstanding = 8; // includes active transfer
    internal static long Id(string? id) => ApiProjection.ParseId(id) is > 0 and var n
        ? n : throw new ArgumentException("Некорректный идентификатор.");
    internal static void Size(long length)
    {
        if (length is < 1 or > MaxRaw) throw new ArgumentException("Файл должен быть от 1 байта до 8 МиБ.");
    }
    internal static string UploadName(string name)
    {
        name = name.Trim();
        int count = 0; foreach (var _ in name.EnumerateRunes()) count++;
        if (name.Length == 0 || count > 200 || name.Any(char.IsControl)
            || name.IndexOfAny(new[] {'/', '\\', ':'}) >= 0)
            throw new ArgumentException("Некорректное имя файла.");
        return name;
    }
    internal static string SaveName(string raw)
    {
        // Never treat raw metadata as a path. Explicit Windows rules also on Linux tests.
        var b = new StringBuilder();
        foreach (var rune in raw.EnumerateRunes())
        {
            if (b.Length + rune.Utf16SequenceLength > 140) break;
            var v = rune.Value;
            b.Append(Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.Control ||
                v is 0x061C or 0x200E or 0x200F || (v >= 0x202A && v <= 0x202E) || (v >= 0x2066 && v <= 0x2069)
                || (v < 128 && "<>:\"/\\|?*".Contains((char)v)) ? "_" : rune.ToString());
        }
        var name = b.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length == 0 || name is "." or "..") name = "Вложение.bin";
        if (Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) name = "_" + name;
        return name;
    }
    internal static string DisplayName(string raw) =>
        string.Concat(raw.EnumerateRunes().Where(rune => Rune.GetUnicodeCategory(rune) is not
            (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format)).Take(200));
    internal static bool IsExecutableName(string name) =>
        Path.GetExtension(SaveName(name)).ToLowerInvariant() is
            ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" or ".lnk" or ".url" or ".scr" or ".com" or ".vbs" or ".js" or ".hta";
    internal static string Icon(string name) => Path.GetExtension(SaveName(name)).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".tiff" => "image",
        ".pdf" => "pdf", ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "archive",
        ".doc" or ".docx" or ".odt" or ".rtf" => "document",
        ".xls" or ".xlsx" or ".csv" or ".ods" => "spreadsheet",
        ".ppt" or ".pptx" or ".odp" => "presentation",
        ".txt" or ".md" or ".log" => "text",
        ".mp3" or ".wav" or ".ogg" or ".flac" => "audio",
        ".mp4" or ".mkv" or ".avi" or ".webm" => "video",
        ".cs" or ".py" or ".js" or ".json" or ".xml" or ".html" => "code",
        ".db" or ".sqlite" or ".sql" => "database",
        ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" or ".lnk" => "app",
        ".psd" or ".ai" or ".fig" or ".svg" => "design", ".ttf" or ".otf" => "font", ".url" => "link",
        _ => "unknown"
    };
    internal static (string Action, byte[] Prefix) UploadRoute(ConversationKey key, MessageKey? reply, string name)
    {
        if (reply is { } r && r.Conversation != key) throw new ArgumentException("Ответ из другой переписки.");
        object args; string action;
        if (key.Kind == ConversationKind.Channel && key.SpaceId != null)
        {
            if (reply != null) throw new ArgumentException("Ответ файлом в канале не поддерживается.");
            args = new { sid = Id(key.SpaceId), rid = Id(key.Id), name = UploadName(name) }; action = "upload";
        }
        else if (key.Kind == ConversationKind.Direct && key.SpaceId == null)
        { args = new { peer = Id(key.Id), name = UploadName(name), reply = reply is { } p ? Id(p.Id) : (long?)null }; action = "direct_upload"; }
        else throw new ArgumentException("Некорректная переписка.");
        var json = System.Text.Json.JsonSerializer.Serialize(args);
        return (action, Encoding.UTF8.GetBytes(json[..^1] + ",\"content\":\""));
    }
    internal static (string Action, object Body) DownloadRoute(MessageKey key) => key.Conversation switch
    {
        { Kind: ConversationKind.Channel, SpaceId: not null } c => ("download", new { sid = Id(c.SpaceId), rid = Id(c.Id), mid = Id(key.Id) }),
        { Kind: ConversationKind.Direct, SpaceId: null } c => ("direct_download", new { peer = Id(c.Id), mid = Id(key.Id) }),
        _ => throw new ArgumentException("Некорректная переписка.")
    };
}
