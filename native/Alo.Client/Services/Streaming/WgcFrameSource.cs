using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading.Channels;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Alo.Client.Services.Streaming;

internal sealed class WgcFrameSource : IGpuStreamSource
{
    private readonly GraphicsCaptureItem item;
    private readonly IDirect3DDevice device;
    private readonly Direct3D11CaptureFramePool pool;
    private readonly GraphicsCaptureSession session;
    private readonly Channel<byte> ready = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private SizeInt32 size;
    private int stopped;
    private readonly bool trace = App.TestPort != null && Environment.GetEnvironmentVariable("ALO_M09P_TRACE") == "1";
    private readonly StageTimes captureTime = new(), readbackTime = new(), copyTime = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? owner = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
    public Action<string>? Trace => trace ? App.RecordStartup : null;

    private WgcFrameSource(GraphicsCaptureItem item, IDirect3DDevice device)
    {
        this.item = item;
        this.device = device;
        size = item.Size;
        pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
        try
        {
            session = pool.CreateCaptureSession(item);
            item.Closed += ItemClosed;
            pool.FrameArrived += FrameArrived;
            session.StartCapture();
        }
        catch
        {
            item.Closed -= ItemClosed;
            pool.FrameArrived -= FrameArrived;
            session?.Dispose();
            pool.Dispose();
            throw;
        }
    }

    internal static WgcFrameSource Open(nint handle, bool monitor)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new InvalidOperationException("Графический захват Windows недоступен.");
        var item = GraphicsInterop.CreateItem(handle, monitor);
        var device = GraphicsInterop.CreateDevice();
        try { return new(item, device); }
        catch { device.Dispose(); throw; }
    }

    private void ItemClosed(GraphicsCaptureItem sender, object args) => ready.Writer.TryComplete();
    private void FrameArrived(Direct3D11CaptureFramePool sender, object args) => ready.Writer.TryWrite(0);

    public async Task<GpuCaptureFrame> ReadGpuAsync(CancellationToken ct)
    {
        long start = trace ? Stopwatch.GetTimestamp() : 0;
        while (await ready.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            ready.Reader.TryRead(out _);
            var result = await OnOwner(() => Task.FromResult(TakeGpuFrame())).ConfigureAwait(false);
            if (result != null)
            {
                if (trace) captureTime.End(start);
                if (!ct.IsCancellationRequested) return result;
                result.Dispose();
                ct.ThrowIfCancellationRequested();
            }
        }
        throw new InvalidOperationException("Источник трансляции закрыт.");
    }

    private GpuCaptureFrame? TakeGpuFrame()
    {
        var frame = pool.TryGetNextFrame();
        if (frame == null) return null;
        var next = frame.ContentSize;
        if (next.Width == size.Width && next.Height == size.Height)
        {
            try { return new(GraphicsInterop.GetTexture(frame.Surface), frame); }
            catch { frame.Dispose(); throw; }
        }
        frame.Dispose();
        Resize(next);
        return null;
    }

    public async Task<RawFrame> ReadAsync(CancellationToken ct)
    {
        long start = trace ? Stopwatch.GetTimestamp() : 0;
        while (await ready.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            ready.Reader.TryRead(out _);
            using var bitmap = await OnOwner(CopySurface).ConfigureAwait(false);
            if (bitmap == null) continue;
            ct.ThrowIfCancellationRequested();
            if (trace) captureTime.End(start);
            start = trace ? Stopwatch.GetTimestamp() : 0;
            var result = BitmapFrame.Copy(bitmap);
            if (trace) copyTime.End(start);
            return result;
        }
        throw new InvalidOperationException("Источник трансляции закрыт.");
    }

    private async Task<SoftwareBitmap?> CopySurface()
    {
        SizeInt32 nextSize;
        using (var frame = pool.TryGetNextFrame())
        {
            if (frame == null) return null;
            nextSize = frame.ContentSize;
            if (nextSize.Width == size.Width && nextSize.Height == size.Height)
            {
                long start = trace ? Stopwatch.GetTimestamp() : 0;
                var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
                if (trace) readbackTime.End(start);
                return bitmap;
            }
        }
        Resize(nextSize);
        return null;
    }

    private void Resize(SizeInt32 nextSize)
    {
        if (nextSize.Width < 2 || nextSize.Height < 2)
            throw new InvalidOperationException("Размер источника недоступен.");
        pool.Recreate(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, nextSize);
        size = nextSize;
    }

    private Task<T> OnOwner<T>(Func<Task<T>> work)
    {
        if (owner == null || owner.HasThreadAccess) return work();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!owner.TryEnqueue(async () =>
        {
            try { completion.TrySetResult(await work()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) completion.TrySetException(new InvalidOperationException("Окно приложения закрылось."));
        return completion.Task;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        if (trace) App.RecordStartup($"M09P WGC acquisition incl. wait [{captureTime}] full surface readback [{readbackTime}] CPU BGRA copy [{copyTime}]");
        ready.Writer.TryComplete();
        await OnOwner(() =>
        {
            item.Closed -= ItemClosed;
            pool.FrameArrived -= FrameArrived;
            try { session.Dispose(); }
            finally
            {
                try { pool.Dispose(); }
                finally { device.Dispose(); }
            }
            return Task.FromResult(true);
        }).ConfigureAwait(false);
    }

}

internal static class BitmapFrame
{
    internal static RawFrame Copy(SoftwareBitmap source)
    {
        if (source.PixelWidth is < 2 or > 8192 || source.PixelHeight is < 2 or > 4320)
            throw new InvalidOperationException("Источник прислал неподдерживаемый размер кадра.");
        if (source.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
        {
            using var converted = SoftwareBitmap.Convert(source, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
            return Copy(converted);
        }
        var pixels = new byte[checked(source.PixelWidth * source.PixelHeight * 4)];
        var buffer = new Windows.Storage.Streams.Buffer((uint)pixels.Length) { Length = (uint)pixels.Length };
        source.CopyToBuffer(buffer);
        using var reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(pixels);
        return new(source.PixelWidth, source.PixelHeight, pixels);
    }
}

internal static class GraphicsInterop
{
    private static readonly Guid ItemFactory = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid ItemInterface = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid DxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid DxgiAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateItemAbi(nint factory, nint target, in Guid iid, out nint item);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QuerySurface(nint access, in Guid iid, out nint texture);
    [DllImport("combase", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string name, uint length, out nint value);
    [DllImport("combase")] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);
    [DllImport("d3d11")]
    private static extern int D3D11CreateDevice(nint adapter, uint mode, nint module, uint flags, nint levels,
        uint levelsCount, uint sdkVersion, out nint device, out uint level, out nint context);
    [DllImport("d3d11")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint projected);

    internal static Vortice.Direct3D11.ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var reference = WinRT.MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
        try
        {
            var iid = DxgiAccess;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(reference.ThisPtr, ref iid, out nint access));
            try
            {
                var call = Marshal.GetDelegateForFunctionPointer<QuerySurface>(
                    Marshal.ReadIntPtr(Marshal.ReadIntPtr(access), 3 * IntPtr.Size));
                Marshal.ThrowExceptionForHR(call(access, typeof(Vortice.Direct3D11.ID3D11Texture2D).GUID, out nint texture));
                return new(texture);
            }
            finally { Marshal.Release(access); }
        }
        finally { reference.Dispose(); }
    }

    internal static GraphicsCaptureItem CreateItem(nint handle, bool monitor)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(className, (uint)className.Length, out nint name));
        try
        {
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, ItemFactory, out nint factory));
            try
            {
                // IUnknown plus CreateForWindow and CreateForMonitor in the Windows SDK interface.
                var slot = Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory), (monitor ? 4 : 3) * IntPtr.Size);
                var create = Marshal.GetDelegateForFunctionPointer<CreateItemAbi>(slot);
                Marshal.ThrowExceptionForHR(create(factory, handle, ItemInterface, out nint item));
                try { return WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(item); }
                finally { Marshal.Release(item); }
            }
            finally { Marshal.Release(factory); }
        }
        finally { WindowsDeleteString(name); }
    }

    internal static IDirect3DDevice CreateDevice()
    {
        int hr = D3D11CreateDevice(0, 1, 0, 0x820, 0, 0, 7, out nint native, out _, out nint context);
        if (hr < 0) hr = D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out native, out _, out context);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var iid = DxgiDevice;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native, ref iid, out nint dxgi));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out nint device));
                try { return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(device); }
                finally { Marshal.Release(device); }
            }
            finally { Marshal.Release(dxgi); }
        }
        finally
        {
            Marshal.Release(context);
            Marshal.Release(native);
        }
    }
}
