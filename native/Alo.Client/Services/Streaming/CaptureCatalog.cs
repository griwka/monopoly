using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics.Capture;
using Windows.Media.Capture.Frames;

namespace Alo.Client.Services.Streaming;

internal enum SourceKind { Monitor, Window, Camera }

internal sealed record SourceDescriptor(string Id, SourceKind Kind, string Name, string Detail,
    nint Handle = default, uint ProcessId = default, MediaFrameSourceGroup? Camera = null)
{
    internal Task<IStreamSource> OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Camera is { } group) return CameraFrameSource.OpenAsync(group, ct);
        if (!CaptureCatalog.IsAvailable(this))
            throw new InvalidOperationException("Выбранный источник больше недоступен.");
        return Task.FromResult<IStreamSource>(WgcFrameSource.Open(Handle, Kind == SourceKind.Monitor));
    }
}

internal static class CaptureCatalog
{
    private delegate bool MonitorCallback(nint handle, nint dc, nint rect, nint context);
    private delegate bool WindowCallback(nint handle, nint context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        internal uint Size;
        internal MonitorCapture.Rect Area, Work;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Device;
    }

    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint context);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] private static extern bool EnumWindows(WindowCallback callback, nint context);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool IsIconic(nint window);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int limit);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, uint size);

    private static bool ReadMonitor(nint handle, out MonitorInfo info)
    {
        info = new() { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(handle, ref info);
    }

    internal static bool IsAvailable(SourceDescriptor source)
    {
        if (source.Kind == SourceKind.Monitor)
            return ReadMonitor(source.Handle, out var info) && source.Id == "monitor-" + info.Device;
        return IsWindowVisible(source.Handle) && !IsIconic(source.Handle) &&
            GetWindowThreadProcessId(source.Handle, out var pid) != 0 && pid == source.ProcessId;
    }

    internal static async Task<IReadOnlyList<SourceDescriptor>> EnumerateAsync(CancellationToken ct)
    {
        var items = new List<SourceDescriptor>();
        if (GraphicsCaptureSession.IsSupported())
        {
            EnumDisplayMonitors(0, 0, (handle, _, _, _) =>
            {
                if (ReadMonitor(handle, out var info))
                {
                    var r = info.Area;
                    items.Add(new("monitor-" + info.Device, SourceKind.Monitor,
                        "Монитор " + (items.Count + 1), $"{r.Right - r.Left} × {r.Bottom - r.Top}" +
                        ((info.Flags & 1) != 0 ? " · основной" : ""), handle));
                }
                return true;
            }, 0);
            EnumWindows((handle, _) =>
            {
                if (!IsWindowVisible(handle) || IsIconic(handle) ||
                    DwmGetWindowAttribute(handle, 14, out var cloaked, 4) == 0 && cloaked != 0) return true;
                var title = new StringBuilder(240);
                if (GetWindowText(handle, title, title.Capacity) != 0 &&
                    GetWindowThreadProcessId(handle, out var pid) != 0)
                    items.Add(new($"window-{pid}-{handle:x}", SourceKind.Window, title.ToString(),
                        "Окно приложения", handle, pid));
                return items.Count < 256;
            }, 0);
        }

        try
        {
            var cameras = await MediaFrameSourceGroup.FindAllAsync().AsTask(ct);
            foreach (var group in cameras.Where(group => group.SourceInfos.Any(info => info.SourceKind == MediaFrameSourceKind.Color)))
                items.Add(new("camera-" + group.Id, SourceKind.Camera, group.DisplayName, "Камера", Camera: group));
        }
        catch (UnauthorizedAccessException) { }
        catch (COMException) { }
        return items;
    }
}
