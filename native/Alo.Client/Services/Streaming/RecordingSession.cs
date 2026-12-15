using System.Threading.Channels;

namespace Alo.Client.Services.Streaming;

internal sealed class RecordingSession
{
    private const long DiskReserve = 256L * 1024 * 1024;
    private readonly Channel<EncodedUnit> queue = Channel.CreateBounded<EncodedUnit>(
        new BoundedChannelOptions(192) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly object sync = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task worker;
    private readonly string partial, final;
    private int bytes;
    private readonly Queue<long> timestamps = new();
    private volatile bool accepting = true;
    private long duration;
    private string? fault, fileName;

    internal RecordingSession(string folder, RawFrame dimensions, bool audio, long generation, byte[]? avcConfiguration = null)
    {
        var path = Path.GetFullPath(folder);
        if (!Directory.Exists(path)) throw new IOException("Папка записи недоступна.");
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (drive.AvailableFreeSpace < DiskReserve) throw new IOException("На диске недостаточно места для записи.");
        final = Path.Combine(path, $"Alo-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.mkv");
        partial = final + ".part";
        Generation = generation;
        worker = Task.Run(() => Write(dimensions.Width, dimensions.Height, audio, drive, avcConfiguration));
    }

    internal long Generation { get; }
    internal Task Ready => ready.Task;
    internal bool IsComplete => worker.IsCompleted;
    internal RecordState ReadState() => new(fault != null ? RecordingPhase.Faulted : IsComplete ? RecordingPhase.Off :
        !accepting ? RecordingPhase.Finalizing : Ready.IsCompletedSuccessfully ? RecordingPhase.Recording : RecordingPhase.Starting,
        Generation, TimeSpan.FromTicks(Interlocked.Read(ref duration) * 10), Volatile.Read(ref fileName), Volatile.Read(ref fault));

    internal void Add(EncodedUnit unit)
    {
        lock (sync)
        {
            if (!accepting) return;
            if (bytes + unit.Payload.Length > 8 * 1024 * 1024 ||
                (timestamps.TryPeek(out long oldest) && unit.PtsMicroseconds - oldest > 1_000_000) ||
                !queue.Writer.TryWrite(unit))
            {
                accepting = false;
                Volatile.Write(ref fault, "Диск не успевает записывать трансляцию. Частичный файл сохранён.");
                queue.Writer.TryComplete();
                return;
            }
            timestamps.Enqueue(unit.PtsMicroseconds);
            bytes += unit.Payload.Length;
        }
    }

    internal Task StopAsync()
    {
        lock (sync)
        {
            accepting = false;
            queue.Writer.TryComplete();
        }
        return worker;
    }

    private async Task Write(int width, int height, bool audio, DriveInfo drive, byte[]? avcConfiguration)
    {
        try
        {
            long? start = null;
            long checkDiskAt = 0;
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var muxer = new MatroskaWriter(file, width, height, audio, avcConfiguration);
                muxer.Begin();
                await foreach (var sample in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    lock (sync)
                    {
                        timestamps.Dequeue();
                        bytes -= sample.Payload.Length;
                    }
                    if (fault != null) break;
                    if (start == null && (!sample.Video || !sample.KeyFrame)) continue;
                    start ??= sample.PtsMicroseconds;
                    muxer.Write(sample, start.Value);
                    var current = Math.Max(Interlocked.Read(ref duration), sample.PtsMicroseconds - start.Value);
                    Interlocked.Exchange(ref duration, current);
                    ready.TrySetResult();
                    if (current >= checkDiskAt)
                    {
                        if (drive.AvailableFreeSpace < DiskReserve) throw new IOException("На диске закончилось место.");
                        checkDiskAt = current + 5_000_000;
                    }
                }
                muxer.Finish();
                await file.FlushAsync().ConfigureAwait(false);
            }
            if (fault != null || start == null)
            {
                Volatile.Write(ref fileName, Path.GetFileName(partial));
                if (fault == null) Volatile.Write(ref fault, "Запись завершилась до первого ключевого кадра.");
                ready.TrySetException(new IOException("Запись не началась."));
                return;
            }
            File.Move(partial, final, overwrite: false);
            Volatile.Write(ref fileName, Path.GetFileName(final));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Volatile.Write(ref fault, "Не удалось сохранить запись. Проверьте папку и свободное место.");
            if (File.Exists(partial)) Volatile.Write(ref fileName, Path.GetFileName(partial));
            ready.TrySetException(error);
        }
        finally
        {
            lock (sync)
            {
                accepting = false;
                queue.Writer.TryComplete();
                while (queue.Reader.TryRead(out _)) { }
                timestamps.Clear();
                bytes = 0;
            }
        }
    }
}
