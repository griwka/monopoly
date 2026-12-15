using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Alo.Client.Services.Streaming;

// Keep a transform, its D3D context and COM sample ownership on one MTA thread.
internal sealed class MediaWorker : IDisposable
{
    private readonly BlockingCollection<Action> queue = new(1);
    private readonly Thread thread;

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();

    internal MediaWorker()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        thread = new Thread(() =>
        {
            int result = CoInitializeEx(0, 0);
            if (result < 0)
            {
                ready.TrySetException(Marshal.GetExceptionForHR(result)!);
                return;
            }
            try
            {
                ready.TrySetResult();
                foreach (var run in queue.GetConsumingEnumerable()) run();
            }
            finally { CoUninitialize(); }
        }) { IsBackground = true, Name = "Alo Media Foundation" };
        thread.Start();
        try { ready.Task.GetAwaiter().GetResult(); }
        catch { thread.Join(); queue.Dispose(); throw; }
    }

    internal T Run<T>(Func<T> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Add(() =>
        {
            try { result.TrySetResult(work()); }
            catch (Exception error) { result.TrySetException(error); }
        });
        return result.Task.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        queue.CompleteAdding();
        thread.Join();
        queue.Dispose();
    }
}
