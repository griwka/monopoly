using System.Runtime.InteropServices;
using System.Diagnostics;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Alo.Client.Services.Streaming;

internal sealed class HardwareStreamEncoder : IDisposable
{
    private readonly ID3D11Device device;
    private readonly MfAvcEncoder encoder;
    private readonly StreamProfile profile;
    private D3D11VideoConverter? conversion, preview;
    private uint inputWidth, inputHeight;
    private int previewWidth, previewHeight;
    private readonly Action<string>? trace;
    private readonly StageTimes conversionTime = new(), encodingTime = new(), previewReadback = new();

    internal HardwareStreamEncoder(ID3D11Texture2D first, StreamProfile profile, Action<string>? trace)
    {
        this.profile = profile;
        this.trace = trace;
        var desc = first.Description;
        (Width, Height) = StreamPolicy.FitEven((int)desc.Width, (int)desc.Height, profile.Width, profile.Height);
        // The texture wrapper owns its cached Device property. Take a separate COM reference.
        device = first.Device.QueryInterface<ID3D11Device>();
        try { encoder = new(device, Width, Height, profile); }
        catch { device.Dispose(); throw; }
    }

    internal int Width { get; }
    internal int Height { get; }

    internal byte[] Encode(ID3D11Texture2D input, bool key, CancellationToken ct)
    {
        var desc = input.Description;
        if (conversion == null || desc.Width != inputWidth || desc.Height != inputHeight)
        {
            conversion?.Dispose();
            preview?.Dispose();
            preview = null;
            conversion = null;
            inputWidth = desc.Width;
            inputHeight = desc.Height;
            conversion = new(device, inputWidth, inputHeight, (uint)Width, (uint)Height, profile.Fps, Format.NV12);
            (previewWidth, previewHeight) = StreamPolicy.FitEven((int)inputWidth, (int)inputHeight, 480, 270);
        }
        long start = trace != null ? Stopwatch.GetTimestamp() : 0;
        using var nv12 = conversion.Convert(device, input);
        if (trace != null) conversionTime.End(start);
        start = trace != null ? Stopwatch.GetTimestamp() : 0;
        var result = encoder.Encode(nv12, key, ct);
        if (trace != null) encodingTime.End(start);
        return result;
    }

    internal RawFrame Preview(ID3D11Texture2D input)
    {
        long start = trace != null ? Stopwatch.GetTimestamp() : 0;
        preview ??= new(device, inputWidth, inputHeight, (uint)previewWidth, (uint)previewHeight,
            profile.Fps, Format.B8G8R8A8_UNorm);
        using var scaled = preview.Convert(device, input);
        using var readback = device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
            (uint)previewWidth, (uint)previewHeight, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        var context = device.ImmediateContext;
        context.CopyResource(readback, scaled);
        var map = context.Map(readback, 0, MapMode.Read);
        try
        {
            int row = previewWidth * 4;
            var pixels = new byte[row * previewHeight];
            for (int y = 0; y < previewHeight; y++)
                Marshal.Copy(map.DataPointer + checked((int)map.RowPitch * y), pixels, row * y, row);
            return new(previewWidth, previewHeight, pixels);
        }
        finally { context.Unmap(readback, 0); if (trace != null) previewReadback.End(start); }
    }

    public void Dispose()
    {
        trace?.Invoke($"M09P GPU conversion submission [{conversionTime}] MFT output wait/copy [{encodingTime}] small preview readback [{previewReadback}]");
        try { encoder.Dispose(); }
        finally
        {
            preview?.Dispose();
            conversion?.Dispose();
            device.Dispose();
        }
    }
}
