using NAudio.Codecs;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Alo.Client.Services;

// The system mix is captured only when authorized by the publisher.
internal sealed class GameAudio : IDisposable
{
    private readonly WasapiLoopbackCapture capture = new();
    private readonly object callbacks = new();
    private int stopped;

    public GameAudio(Action<byte[]> send, Action? fault = null)
    {
        try
        {
            var buffer = new BufferedWaveProvider(capture.WaveFormat) { ReadFully = false, DiscardOnBufferOverflow = true };
            var floating = buffer.ToSampleProvider();
            var resampled = new WdlResamplingSampleProvider(floating, 8000);
            int channels = floating.WaveFormat.Channels;
            var samples = new float[160 * channels];
            var packet = new byte[160];
            int used = 0;
            capture.DataAvailable += (_, args) =>
            {
                lock (callbacks)
                {
                    if (Volatile.Read(ref stopped) != 0) return;
                    buffer.AddSamples(args.Buffer, 0, args.BytesRecorded);
                    int read;
                    while ((read = resampled.Read(samples, 0, samples.Length)) > 0)
                    {
                        for (int position = 0; position + channels <= read; position += channels)
                        {
                            float sum = 0;
                            for (int channel = 0; channel < channels; channel++) sum += samples[position + channel];
                            packet[used++] = MuLawEncoder.LinearToMuLawSample((short)Math.Clamp(sum / channels * 32767,
                                short.MinValue, short.MaxValue));
                            if (used != packet.Length) continue;
                            send(packet);
                            packet = new byte[160];
                            used = 0;
                        }
                    }
                }
            };
            capture.RecordingStopped += (_, args) =>
            {
                if (args.Exception != null && Volatile.Read(ref stopped) == 0) fault?.Invoke();
            };
            capture.StartRecording();
        }
        catch { capture.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        try { capture.StopRecording(); }
        finally
        {
            lock (callbacks) { }
            capture.Dispose();
        }
    }
}
