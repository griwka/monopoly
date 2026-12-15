using System.Runtime.InteropServices;
namespace Alo.Client.Services;
internal interface IScreenFrames : IDisposable { int Width { get; } int Height { get; } byte[] Read(); }
internal sealed class MonitorCapture : IScreenFrames
{
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left,Top,Right,Bottom; }
    internal sealed record Monitor(string Name,Rect Area);
    private delegate bool EnumMonitor(nint monitor,nint dc,ref Rect rect,nint data);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc,nint clip,EnumMonitor callback,nint data);
    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window,nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc,nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern int SetStretchBltMode(nint dc,int mode);
    [DllImport("gdi32")] private static extern bool StretchBlt(nint dst,int dx,int dy,int dw,int dh,nint src,int sx,int sy,int sw,int sh,uint rop);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc,ref Header info,uint usage,out nint pixels,nint section,uint offset);
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [StructLayout(LayoutKind.Sequential)] private struct Header { public uint Size;public int Width,Height;public ushort Planes,Bits; public uint Compression,ImageSize; public int XPels,YPels;public uint Used,Important; }
    internal static List<Monitor> Screens(){
        var monitors=new List<Monitor>(); EnumDisplayMonitors(0,0,(nint id,nint dc,ref Rect r,nint _) => {monitors.Add(new($"Монитор {monitors.Count+1} · {r.Right-r.Left}×{r.Bottom-r.Top} ({r.Left}, {r.Top})",r));return true;},0);return monitors;
    }
    private readonly Rect area;
    private readonly nint screen,dc,bitmap,old,pixels;
    public int Width {get;} public int Height {get;}
    private readonly byte[] frame;
    internal MonitorCapture(Monitor monitor,int maxHeight){
        area=monitor.Area;Height=Math.Min(area.Bottom-area.Top,maxHeight)&~1;Width=(int)((long)(area.Right-area.Left)*Height/(area.Bottom-area.Top))&~1;
        frame=new byte[checked(Width*Height*4)];screen=GetDC(0);dc=CreateCompatibleDC(screen);
        var header=new Header{Size=40,Width=Width,Height=-Height,Planes=1,Bits=32};
        bitmap=CreateDIBSection(dc,ref header,0,out pixels,0,0);if(bitmap==0||dc==0||screen==0){Dispose();throw new InvalidOperationException("Не удалось открыть выбранный экран.");}
        old=SelectObject(dc,bitmap);SetStretchBltMode(dc,3);
    }
    public byte[] Read(){
        if(!StretchBlt(dc,0,0,Width,Height,screen,area.Left,area.Top,area.Right-area.Left,area.Bottom-area.Top,0x40CC0020))throw new InvalidOperationException("Экран недоступен.");
        GdiFlush();Marshal.Copy(pixels,frame,0,frame.Length);return frame;
    }
    public void Dispose(){if(old!=0)SelectObject(dc,old);if(bitmap!=0)DeleteObject(bitmap);if(dc!=0)DeleteDC(dc);if(screen!=0)ReleaseDC(0,screen);}
}

