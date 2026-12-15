using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;

namespace Alo.Client.Services;

// Caller checks HTTP status + media type first. Strict response shape of original server.
internal static class BoundedDownload
{
    private static byte[]? spare;

    internal static async Task DecodeAsync(Stream body, long? contentLength, long expectedRaw,
        Stream destination, Action<long,long?>? onRead, CancellationToken ct)
    {
        FilePolicy.Size(expectedRaw);
        int cap = checked((int)(((expectedRaw + 2) / 3) * 4 + 1024));
        if (contentLength is <= 0 || contentLength > cap) throw new InvalidDataException("Размер ответа неверен.");
        // One cleared buffer is reused across worker continuations. No per-thread large-object pool.
        byte[]? previous = Interlocked.Exchange(ref spare, null);
        byte[] buffer = previous != null && previous.Length >= cap + 1 ? previous : new byte[cap + 1];
        try
        {
            int n = 0;
            while (true)
            {
                int got = await body.ReadAsync(buffer.AsMemory(n, Math.Min(64 * 1024, cap + 1 - n)), ct).ConfigureAwait(false);
                if (got == 0) break;
                n += got; if (n > cap) throw new InvalidDataException("Ответ превышает лимит.");
                try { onRead?.Invoke(n, contentLength); }
                catch (Exception) { /* Observers cannot interrupt the file response. */ }
            }
            if (contentLength.HasValue && n != contentLength.Value) throw new InvalidDataException("Ответ оборван.");
            ct.ThrowIfCancellationRequested();
            var (offset, decoded) = DecodeInPlace(buffer, n, expectedRaw);
            await destination.WriteAsync(buffer.AsMemory(offset, decoded), ct).ConfigureAwait(false);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer.AsSpan(0, cap + 1));
            Interlocked.CompareExchange(ref spare, buffer, null);
        }
    }
    // Synchronous so Utf8JsonReader/Span cannot cross an await (.NET 8 / C# 12).
    private static (int Offset, int Length) DecodeInPlace(byte[] buffer, int n, long expected)
    {
        var reader = new Utf8JsonReader(buffer.AsSpan(0, n));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject ||
            !reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("content"u8) ||
            !reader.Read() || reader.TokenType != JsonTokenType.String || reader.ValueIsEscaped)
            throw new InvalidDataException("Неизвестный формат файла.");
        int offset = checked((int)reader.TokenStartIndex + 1), len = reader.ValueSpan.Length;
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw new InvalidDataException("Лишние поля ответа.");
        if (len != ((expected + 2) / 3) * 4) throw new InvalidDataException("Размер Base64 неверен.");
        var data = buffer.AsSpan(offset, len);
        foreach (byte b in data)
            if (!(b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'+' or (byte)'/' or (byte)'='))
                throw new InvalidDataException("Некорректный Base64.");
        if (Base64.DecodeFromUtf8InPlace(data, out int decoded) != OperationStatus.Done || decoded != expected)
            throw new InvalidDataException("Размер или содержимое файла неверны.");
        return (offset, decoded);
    }
}
