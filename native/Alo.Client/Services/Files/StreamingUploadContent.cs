using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;

namespace Alo.Client.Services;

// Single-use HttpContent. Source remains owned by caller until SendAsync completes.
internal sealed class StreamingUploadContent : HttpContent
{
    private readonly Stream source;
    private readonly byte[] prefix;
    private readonly long length;
    private readonly CancellationToken cancellation;
    private readonly Action<long>? onWritten;
    private int used;
    internal StreamingUploadContent(Stream source, byte[] prefix, long length,
        CancellationToken cancellation, Action<long>? onWritten)
    {
        FilePolicy.Size(length);
        this.source = source; this.prefix = prefix; this.length = length;
        this.cancellation = cancellation; this.onWritten = onWritten;
        Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        TryComputeLength(out long size);
        if (size > FilePolicy.MaxRequest) throw new ArgumentException("Запрос слишком большой.");
        Headers.ContentLength = size;
    }
    protected override bool TryComputeLength(out long size)
    { size = prefix.LongLength + ((length + 2) / 3) * 4 + 2; return true; }
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, cancellation);
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException("Повтор отправки запрещён.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellation);
        ct = linked.Token;
        const int Chunk = 48 * 1024; // divisible by 3; only last block gets padding
        var raw = ArrayPool<byte>.Shared.Rent(Chunk);
        var encoded = ArrayPool<byte>.Shared.Rent(Chunk / 3 * 4);
        try
        {
            await stream.WriteAsync(prefix, ct).ConfigureAwait(false);
            long done = 0;
            while (done < length)
            {
                int count = (int)Math.Min(Chunk, length - done);
                await source.ReadExactlyAsync(raw.AsMemory(0, count), ct).ConfigureAwait(false);
                if (Base64.EncodeToUtf8(raw.AsSpan(0, count), encoded, out int consumed, out int written) != OperationStatus.Done || consumed != count)
                    throw new InvalidDataException("Ошибка кодирования.");
                // Check EOF BEFORE final encoded bytes and closing JSON are emitted.
                if (done + count == length && await source.ReadAsync(raw.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                    throw new IOException("Размер файла изменился.");
                await stream.WriteAsync(encoded.AsMemory(0, written), ct).ConfigureAwait(false);
                done += count;
                if (done < length) Report(done);
            }
            await stream.WriteAsync("\"}"u8.ToArray(), ct).ConfigureAwait(false);
            Report(done);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw, clearArray: true);
            ArrayPool<byte>.Shared.Return(encoded, clearArray: true);
        }
    }

    private void Report(long bytes)
    {
        try { onWritten?.Invoke(bytes); }
        catch (Exception) { /* Observers cannot interrupt a request already being sent. */ }
    }
}
