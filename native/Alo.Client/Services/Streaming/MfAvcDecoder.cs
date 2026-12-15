using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Buffers.Binary;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;

namespace Alo.Client.Services.Streaming;

internal sealed class MfAvcDecoder : IDisposable
{
    private const int NeedInput = unchecked((int)0xC00D6D72);
    private const int StreamChange = unchecked((int)0xC00D6D61);
    private readonly IMFTransform decoder;
    private readonly int inputId, outputId;
    private int width, height, stride;
    private byte[] scratch = [];

    internal MfAvcDecoder()
    {
        MFStartup(true).CheckError();
        try
        {
            using var candidates = MFTEnumEx(TransformCategoryGuids.VideoDecoder, 0x41,
                MfAvcEncoder.Register(VideoFormatGuids.H264), MfAvcEncoder.Register(VideoFormatGuids.NV12));
            decoder = (candidates.FirstOrDefault() ?? throw new InvalidOperationException("Декодер H.264 недоступен."))
                .ActivateObject<IMFTransform>();
            (inputId, outputId) = MfAvcEncoder.StreamIds(decoder);
            using var input = MfAvcEncoder.VideoType(VideoFormatGuids.H264, 0, 0, 0);
            decoder.SetInputType(inputId, input, 0);
            ConfigureOutput();
            decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
            decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        }
        catch { Dispose(); throw; }
    }

    internal RawFrame? Decode(byte[] packet, bool present = true)
    {
        using var buffer = MFCreateMemoryBuffer(packet.Length);
        buffer.Lock(out nint address, out _, out _);
        try { Marshal.Copy(packet, 0, address, packet.Length); }
        finally { buffer.Unlock(); }
        buffer.CurrentLength = packet.Length;
        using var input = MFCreateSample();
        input.AddBuffer(buffer);
        decoder.ProcessInput(inputId, input, 0);

        RawFrame? newest = null;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var info = decoder.GetOutputStreamInfo(outputId);
            if (info.Size is < 0 or > 16 * 1024 * 1024)
                throw new InvalidDataException("Слишком большой кадр H.264.");
            using var sample = (info.Flags & 0x300) == 0 ? MFCreateSample() : null;
            if (sample != null)
            {
                using var output = MFCreateMemoryBuffer(info.Size);
                sample.AddBuffer(output);
            }
            var data = new OutputDataBuffer { StreamID = outputId, Sample = sample };
            try
            {
                var result = decoder.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _);
                if (result.Code == NeedInput) return newest;
                if (result.Code == StreamChange) { ConfigureOutput(); continue; }
                result.CheckError();
                if (data.Sample is { NativePointer: not 0 })
                {
                    using var output = data.Sample.ConvertToContiguousBuffer();
                    if (present)
                    {
                        output.Lock(out nint outputAddress, out _, out int bytes);
                        try
                        {
                            if (bytes is < 0 or > 32 * 1024 * 1024) throw new InvalidDataException("Размер NV12 вне диапазона.");
                            if (scratch.Length < bytes) scratch = GC.AllocateUninitializedArray<byte>(bytes);
                            Marshal.Copy(outputAddress, scratch, 0, bytes);
                        }
                        finally { output.Unlock(); }
                        newest = ToBgra(scratch.AsSpan(0, bytes), width, height, stride);
                    }
                }
            }
            finally
            {
                data.Events?.Dispose();
                if (data.Sample != null && data.Sample.NativePointer != sample?.NativePointer) data.Sample.Dispose();
            }
        }
        throw new InvalidDataException("Декодер H.264 вернул слишком много кадров за раз.");
    }

    private void ConfigureOutput()
    {
        for (int index = 0; index < 16; index++)
        {
            using var type = decoder.GetOutputAvailableType(outputId, index);
            if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12) continue;
            MFGetAttributeSize(type, MediaTypeAttributeKeys.FrameSize, out uint w, out uint h).CheckError();
            if (w is < 2 or > 4096 || h is < 2 or > 2160 || (w | h) % 2 != 0)
                throw new InvalidDataException("Неподдерживаемое разрешение H.264.");
            width = (int)w;
            height = (int)h;
            stride = (int)Math.Max(w, MFGetAttributeUInt32(type, MediaTypeAttributeKeys.DefaultStride, w));
            decoder.SetOutputType(outputId, type, 0);
            return;
        }
        throw new InvalidOperationException("Декодер H.264 не поддерживает NV12.");
    }

    private static Vector256<int> Channel(Vector256<int> values) =>
        Vector256.Min(Vector256.Create(255), Vector256.Max(Vector256<int>.Zero, values >> 8));

    // NV12 supplies one U/V pair for each 2x2 block. Pack eight BGRA pixels in one store.
    internal static RawFrame ToBgra(ReadOnlySpan<byte> nv12, int width, int height, int stride, bool useSimd = true)
    {
        int chromaStart = checked(stride * height);
        if (stride > 8192 || nv12.Length < checked(chromaStart + stride * (height / 2)))
            throw new InvalidDataException("Неполный кадр NV12.");
        var pixels = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        for (int y = 0; y < height; y++)
        {
            int x = 0;
            if (Avx2.IsSupported && useSimd)
            {
                int uvRow = chromaStart + y / 2 * stride;
                for (; x <= width - 8; x += 8)
                {
                    var uv = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(nv12[(uvRow + x)..])).AsByte();
                    var yy = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(nv12[(y * stride + x)..])).AsByte();
                    var y8 = Avx2.ConvertToVector256Int32(yy);
                    var u = Avx2.ConvertToVector256Int32(Ssse3.Shuffle(uv, Vector128.CreateScalar(0x0606040402020000UL).AsByte())) - Vector256.Create(128);
                    var v = Avx2.ConvertToVector256Int32(Ssse3.Shuffle(uv, Vector128.CreateScalar(0x0707050503030101UL).AsByte())) - Vector256.Create(128);
                    var lum = Vector256.Max(y8 - Vector256.Create(16), Vector256<int>.Zero) * 298 + Vector256.Create(128);
                    var bgra = Channel(lum + u * 541) | (Channel(lum - u * 55 - v * 136) << 8) |
                        (Channel(lum + v * 459) << 16) | Vector256.Create(unchecked((int)0xff000000));
                    bgra.AsByte().CopyTo(pixels.AsSpan((y * width + x) * 4, 32));
                }
            }
            for (; x < width; x += 2)
            {
                int chroma = chromaStart + y / 2 * stride + x;
                int u = nv12[chroma] - 128, v = nv12[chroma + 1] - 128;
                int red = 459 * v, green = -55 * u - 136 * v, blue = 541 * u;
                for (int offset = 0; offset < 2; offset++)
                {
                    int luma = Math.Max(0, nv12[y * stride + x + offset] - 16) * 298 + 128;
                    int pixel = (y * width + x + offset) * 4;
                    pixels[pixel] = (byte)Math.Clamp((luma + blue) >> 8, 0, 255);
                    pixels[pixel + 1] = (byte)Math.Clamp((luma + green) >> 8, 0, 255);
                    pixels[pixel + 2] = (byte)Math.Clamp((luma + red) >> 8, 0, 255);
                    pixels[pixel + 3] = 255;
                }
            }
        }
        return new(width, height, pixels);
    }

    public void Dispose()
    {
        try
        {
            if (decoder != null) _ = MFShutdownObject(decoder);
            decoder?.Dispose();
        }
        finally { _ = MFShutdown(); }
    }
}
