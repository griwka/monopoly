using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Alo.Client.Services.Streaming;

internal interface IGpuStreamSource : IStreamSource
{
    Task<GpuCaptureFrame> ReadGpuAsync(CancellationToken ct);
    Action<string>? Trace => null;
}

internal sealed class GpuCaptureFrame(ID3D11Texture2D texture, IDisposable frame) : IDisposable
{
    internal ID3D11Texture2D Texture { get; } = texture;
    public void Dispose()
    {
        try { Texture.Dispose(); }
        finally { frame.Dispose(); }
    }
}

// Video processor conversion and scaling stay on the capture device.
internal sealed class D3D11VideoConverter : IDisposable
{
    private readonly ID3D11VideoDevice videoDevice;
    private readonly ID3D11VideoContext1 context;
    private readonly ID3D11VideoProcessorEnumerator formats;
    private readonly ID3D11VideoProcessor processor;
    private readonly VideoProcessorStream[] inputs = [new() { Enable = true }];
    private readonly uint width, height;
    private readonly Format outputFormat;

    internal D3D11VideoConverter(ID3D11Device device, uint inputWidth, uint inputHeight,
        uint width, uint height, int fps, Format outputFormat)
    {
        this.width = width;
        this.height = height;
        this.outputFormat = outputFormat;
        var immediate = device.ImmediateContext;
        using var multithread = immediate.QueryInterface<ID3D11Multithread>();
        multithread.SetMultithreadProtected(true);
        videoDevice = device.QueryInterface<ID3D11VideoDevice>();
        try
        {
            context = immediate.QueryInterface<ID3D11VideoContext1>();
            formats = videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
            {
                InputWidth = inputWidth, InputHeight = inputHeight, OutputWidth = width, OutputHeight = height,
                InputFrameRate = new((uint)fps, 1), OutputFrameRate = new((uint)fps, 1),
                InputFrameFormat = VideoFrameFormat.Progressive, Usage = VideoUsage.PlaybackNormal
            });
            processor = videoDevice.CreateVideoProcessor(formats, 0);
            context.VideoProcessorSetStreamAutoProcessingMode(processor, 0, false);
            context.VideoProcessorSetStreamColorSpace1(processor, 0, ColorSpaceType.RgbFullG22NoneP709);
            context.VideoProcessorSetOutputColorSpace1(processor, outputFormat == Format.NV12
                ? ColorSpaceType.YcbcrStudioG22LeftP709 : ColorSpaceType.RgbFullG22NoneP709);
            context.VideoProcessorSetStreamSourceRect(processor, 0, true, new RawRect(0, 0, (int)inputWidth, (int)inputHeight));
            context.VideoProcessorSetStreamDestRect(processor, 0, true, new RawRect(0, 0, (int)width, (int)height));
        }
        catch { Dispose(); throw; }
    }

    internal ID3D11Texture2D Convert(ID3D11Device device, ID3D11Texture2D input)
    {
        var target = device.CreateTexture2D(new Texture2DDescription(outputFormat, width, height, 1, 1, BindFlags.RenderTarget));
        try
        {
            using var source = videoDevice.CreateVideoProcessorInputView(input, formats,
                new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D });
            using var output = videoDevice.CreateVideoProcessorOutputView(target, formats,
                new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
            inputs[0].InputSurface = source;
            try { context.VideoProcessorBlt(processor, output, 0, inputs).CheckError(); }
            finally { inputs[0].InputSurface = null; }
            return target;
        }
        catch { target.Dispose(); throw; }
    }

    public void Dispose()
    {
        processor?.Dispose();
        formats?.Dispose();
        context?.Dispose();
        videoDevice.Dispose();
    }
}
