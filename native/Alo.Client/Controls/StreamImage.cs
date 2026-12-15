using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Alo.Client.Services.Streaming;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Alo.Client.Controls;

internal sealed class StreamImage(Image target)
{
    private WriteableBitmap? bitmap;
    private RawFrame? last;
    private byte[]? reduced;
    private bool halfSize;

    // Downsample only when the actual display area cannot show even half the source
    // resolution. A 1440p stream in a small dock then uploads 3.5 instead of 14 MiB.
    private static void Halve(RawFrame frame, byte[] output)
    {
        var input = MemoryMarshal.Cast<byte, Vector128<byte>>(frame.Bgra);
        var target = MemoryMarshal.Cast<byte, ulong>(output);
        int row = frame.Width / 4;
        for (int y = 0, dest = 0; y < frame.Height; y += 2)
        {
            for (int i = y * row; i < (y + 1) * row; i++)
            {
                var pair = Sse2.Average(input[i], input[i + row]);
                var average = Sse2.Average(pair, Sse2.ShiftRightLogical128BitLane(pair, 4));
                target[dest++] = Sse2.Shuffle(average.AsUInt32(), 0x88).AsUInt64().GetElement(0);
            }
        }
    }

    internal void Paint(RawFrame? frame)
    {
        double scale = target.XamlRoot?.RasterizationScale ?? 1;
        bool half = Sse2.IsSupported && frame != null && frame.Width >= 1280 && frame.Width % 4 == 0 &&
            frame.Height % 2 == 0 && target.ActualWidth > 0 && target.ActualHeight > 0 &&
            target.ActualWidth * scale <= frame.Width / 2 && target.ActualHeight * scale <= frame.Height / 2;
        if (ReferenceEquals(frame, last) && halfSize == half) return;
        halfSize = half;
        last = frame;
        if (frame == null)
        {
            target.Source = null;
            bitmap = null;
            reduced = null;
            return;
        }
        int width = half ? frame.Width / 2 : frame.Width;
        int height = half ? frame.Height / 2 : frame.Height;
        if (bitmap == null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            target.Source = bitmap = new(width, height);
        byte[] pixels = frame.Bgra;
        if (half)
        {
            int length = width * height * 4;
            if (reduced?.Length != length) reduced = new byte[length];
            Halve(frame, reduced);
            pixels = reduced;
        }
        using var buffer = bitmap.PixelBuffer.AsStream();
        buffer.Write(pixels, 0, pixels.Length);
        bitmap.Invalidate();
    }
}
