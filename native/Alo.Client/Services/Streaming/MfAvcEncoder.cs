using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;

namespace Alo.Client.Services.Streaming;

internal sealed class MfAvcEncoder : IDisposable
{
    private const int NoEvents = unchecked((int)0xC00D3E80);
    private const int StreamChange = unchecked((int)0xC00D6D61);
    private const int ProvidesSamples = 0x100;
    private const int CanProvideSamples = 0x200;
    private static readonly Guid CodecApi = new("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA");
    private static readonly Guid LowLatency = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    private static readonly Guid RateControl = new("1C0608E9-370C-4710-8A58-CB6181C42423");
    private static readonly Guid Gop = new("95F31B26-95A4-41AA-9303-246A7FC6EEF1");
    private static readonly Guid ForceKey = new("398C1B98-8353-475A-9EF2-8F265D260345");
    private readonly IMFDXGIDeviceManager manager;
    private readonly IMFTransform encoder;
    private readonly IMFMediaEventGenerator events;
    private readonly long frameDuration;
    private readonly int inputId, outputId, length;
    private readonly SetCodecValue? setValue;
    private readonly SafeWaitHandle eventTimer;
    private nint codec;
    private int inputCredits;
    private long index;
    private bool disposed;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct CodecValue
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal uint Value;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetCodecValue(nint self, in Guid key, in CodecValue value);

    [DllImport("kernel32", SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period,
        nint completion, nint argument, [MarshalAs(UnmanagedType.Bool)] bool resume);
    [DllImport("kernel32")]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    internal MfAvcEncoder(ID3D11Device device, int width, int height, StreamProfile profile)
    {
        frameDuration = 10_000_000L / profile.Fps;
        length = checked(width * height * 3 / 2);
        MFStartup(true).CheckError();
        try
        {
            // Per-encoder high-resolution wait. The default Sleep(1) often rounds up to a full frame.
            eventTimer = CreateWaitableTimerExW(0, 0, 2, 0x00100002);
            manager = MFCreateDXGIDeviceManager();
            manager.ResetDevice(device).CheckError();
            using var candidates = MFTEnumEx(TransformCategoryGuids.VideoEncoder, 0x44,
                Register(VideoFormatGuids.NV12), Register(VideoFormatGuids.H264));
            var candidate = candidates.FirstOrDefault() ??
                throw new InvalidOperationException("Windows не нашла аппаратный кодировщик H.264.");
            encoder = candidate.ActivateObject<IMFTransform>();
            using var attributes = encoder.Attributes;
            if (attributes.GetUInt32(TransformAttributeKeys.D3D11Aware) != 1)
                throw new InvalidOperationException("Кодировщик H.264 не принимает текстуры D3D11.");
            attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, true).CheckError();
            encoder.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)manager.NativePointer);
            (inputId, outputId) = StreamIds(encoder);
            var api = CodecApi;
            if (Marshal.QueryInterface(encoder.NativePointer, ref api, out codec) >= 0)
            {
                // ICodecAPI::SetValue, after IUnknown and six ICodecAPI methods.
                var slot = Marshal.ReadIntPtr(Marshal.ReadIntPtr(codec), 9 * IntPtr.Size);
                setValue = Marshal.GetDelegateForFunctionPointer<SetCodecValue>(slot);
            }
            Set(LowLatency, 11, 0xFFFF);
            Set(RateControl, 19, 0); // eAVEncCommonRateControlMode_CBR
            Set(Gop, 19, (uint)profile.Fps * 2);
            using var output = VideoType(VideoFormatGuids.H264, width, height, profile.Fps);
            output.Set(MediaTypeAttributeKeys.AvgBitrate, checked(profile.TargetKbps * 1000)).CheckError();
            output.Set(MediaTypeAttributeKeys.Mpeg2Profile, 66u).CheckError();
            output.Set(MediaTypeAttributeKeys.Mpeg2Level, 51u).CheckError();
            encoder.SetOutputType(outputId, output, 0);
            using var input = VideoType(VideoFormatGuids.NV12, width, height, profile.Fps);
            encoder.SetInputType(inputId, input, 0);
            events = encoder.QueryInterface<IMFMediaEventGenerator>();
            encoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
            encoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        }
        catch { Dispose(); throw; }
    }

    internal byte[] Encode(ID3D11Texture2D nv12, bool key, CancellationToken ct)
    {
        var start = Stopwatch.StartNew();
        bool submitted = false;
        while (start.Elapsed < TimeSpan.FromSeconds(2))
        {
            // After ProcessInput, finish this frame before releasing its D3D surface.
            // The same two-second deadline bounds shutdown if the device stops responding.
            if (!submitted) ct.ThrowIfCancellationRequested();
            if (!submitted && inputCredits > 0)
            {
                if (key) Set(ForceKey, 19, 1);
                using var buffer = MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, nv12, 0, false);
                buffer.CurrentLength = length;
                using var sample = MFCreateSample();
                sample.AddBuffer(buffer);
                sample.SampleTime = index * frameDuration;
                sample.SampleDuration = frameDuration;
                encoder.ProcessInput(inputId, sample, 0);
                index++;
                inputCredits--;
                submitted = true;
            }
            IMFMediaEvent message;
            try { message = events.GetEvent(1); } // MF_EVENT_FLAG_NO_WAIT
            catch (SharpGenException error) when (error.ResultCode.Code == NoEvents)
            {
                long due = -5_000; // 0.5 ms, relative in 100 ns units.
                if (!eventTimer.IsInvalid && SetWaitableTimer(eventTimer, due, 0, 0, 0, false))
                    _ = WaitForSingleObject(eventTimer, 2);
                else Thread.Sleep(1);
                continue;
            }
            using (message)
            {
                message.Status.CheckError();
                if (message.EventType == MediaEventTypes.TransformNeedInput) inputCredits++;
                if (message.EventType == MediaEventTypes.TransformHaveOutput && Read() is { Length: > 0 } output)
                    return output;
            }
        }
        throw new TimeoutException("Аппаратный кодировщик H.264 перестал отдавать кадры.");
    }

    private byte[]? Read()
    {
        var info = encoder.GetOutputStreamInfo(outputId);
        var data = new OutputDataBuffer { StreamID = outputId };
        if ((info.Flags & (ProvidesSamples | CanProvideSamples)) == 0)
            throw new InvalidOperationException("Аппаратный кодировщик требует неподдерживаемый тип выходного буфера.");
        try
        {
            var result = encoder.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _);
            if (result.Code == StreamChange)
            {
                using var format = encoder.GetOutputAvailableType(outputId, 0);
                encoder.SetOutputType(outputId, format, 0);
                return null;
            }
            result.CheckError();
            if (data.Sample == null || data.Sample.NativePointer == 0) return null;
            using var payload = data.Sample.ConvertToContiguousBuffer();
            return ReadBuffer(payload);
        }
        finally
        {
            data.Events?.Dispose();
            data.Sample?.Dispose();
        }
    }

    internal static byte[] ReadBuffer(IMFMediaBuffer buffer)
    {
        buffer.Lock(out nint address, out _, out int bytes);
        try
        {
            if (bytes is < 0 or > 32 * 1024 * 1024) throw new InvalidDataException("Недопустимый размер видеобуфера.");
            var output = new byte[bytes];
            Marshal.Copy(address, output, 0, bytes);
            return output;
        }
        finally { buffer.Unlock(); }
    }

    internal static RegisterTypeInfo Register(Guid subtype) => new() { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = subtype };

    internal static IMFMediaType VideoType(Guid subtype, int width, int height, int fps)
    {
        var media = MFCreateMediaType();
        try
        {
            media.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
            media.Set(MediaTypeAttributeKeys.Subtype, subtype).CheckError();
            if (width > 0) MFSetAttributeSize(media, MediaTypeAttributeKeys.FrameSize, (uint)width, (uint)height).CheckError();
            if (fps > 0) MFSetAttributeRatio(media, MediaTypeAttributeKeys.FrameRate, (uint)fps, 1).CheckError();
            media.Set(MediaTypeAttributeKeys.InterlaceMode, 2u).CheckError();
            return media;
        }
        catch { media.Dispose(); throw; }
    }

    internal static (int Input, int Output) StreamIds(IMFTransform transform)
    {
        var input = new int[1];
        var output = new int[1];
        // E_NOTIMPL indicates the documented default sequential stream IDs.
        try { transform.GetStreamIDs(1, input, 1, output); }
        catch (SharpGenException error) when (error.ResultCode.Code == unchecked((int)0x80004001)) { }
        return (input[0], output[0]);
    }

    private void Set(Guid key, ushort type, uint value) => _ = setValue?.Invoke(codec, key, new CodecValue { Type = type, Value = value });

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (events != null)
            {
                encoder.ProcessMessage(TMessageType.MessageCommandFlush, 0);
                encoder.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0);
            }
        }
        finally
        {
            if (encoder != null) _ = MFShutdownObject(encoder);
            if (codec != 0) Marshal.Release(codec);
            events?.Dispose();
            encoder?.Dispose();
            manager?.Dispose();
            eventTimer?.Dispose();
            _ = MFShutdown();
        }
    }
}
