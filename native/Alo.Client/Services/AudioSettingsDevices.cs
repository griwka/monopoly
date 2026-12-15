using NAudio.Wave;

namespace Alo.Client.Services;

internal sealed record AudioDeviceChoice(string Id, string Name, bool Available = true);

internal static class AudioSettingsDevices
{
    internal const string Default = "";
    private static string[] Names(bool input) => input
        ? Enumerable.Range(0, WaveInEvent.DeviceCount).Select(index => WaveInEvent.GetCapabilities(index).ProductName).ToArray()
        : Enumerable.Range(0, WaveOut.DeviceCount).Select(index => WaveOut.GetCapabilities(index).ProductName).ToArray();

    internal static AudioDeviceChoice[] Catalog(bool input, string? selected)
    {
        string[] names = Names(input);
        var choices = new List<AudioDeviceChoice> { new(Default, "По умолчанию в Windows", names.Length != 0) };
        foreach (var group in names.GroupBy(name => name, StringComparer.Ordinal))
        {
            if (group.Count() == 1) choices.Add(new(group.Key, group.Key));
            else choices.Add(new(group.Key, group.Key + " · совпадающие имена", false));
        }
        if (selected != null && !names.Contains(selected, StringComparer.Ordinal))
            choices.Add(new(selected, selected + " · недоступно", false));
        return choices.ToArray();
    }

    internal static int Resolve(bool input, string? name)
    {
        var names = Names(input);
        if (names.Length == 0) throw new InvalidOperationException(input ? "Windows не нашла микрофон." : "Windows не нашла устройство вывода.");
        if (string.IsNullOrEmpty(name)) return -1;
        var matches = Enumerable.Range(0, names.Length).Where(index => names[index] == name).Take(2).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("Выбранное устройство недоступно или его имя совпадает с другим.");
        return matches[0];
    }

    internal static double Peak(ReadOnlySpan<byte> pcm)
    {
        int peak = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
            peak = Math.Max(peak, Math.Abs((int)System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(pcm[i..])));
        return peak * 100d / 32768;
    }

    // Three seconds of mono PCM, held only for the lifetime of the test.
    internal sealed class MicSample
    {
        private readonly short[] samples = new short[48000 * 3];
        private int count;
        private bool sealedSample;
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Ready => ready.Task;
        internal void Append(byte[] buffer, int bytes)
        {
            lock (samples)
            {
                if (sealedSample) return;
                int length = Math.Min(bytes / 2, samples.Length - count);
                Buffer.BlockCopy(buffer, 0, samples, count * 2, length * 2);
                count += length;
                if (count == samples.Length) ready.TrySetResult();
            }
        }

        internal byte[] Finish(double gain, bool suppress)
        {
            lock (samples)
            {
                sealedSample = true;
                if (count != samples.Length) throw new InvalidOperationException("Микрофон не передал достаточно звука.");
                if (suppress)
                {
                    using var filter = new MicFilter();
                    filter.Process(samples);
                }
                for (int i = 0; i < count; ++i)
                    samples[i] = (short)Math.Clamp(samples[i] * gain / 100, short.MinValue, short.MaxValue);
                var pcm = new byte[count * 2];
                Buffer.BlockCopy(samples, 0, pcm, 0, pcm.Length);
                return pcm;
            }
        }
    }

    internal static async Task TestInput(VoiceRoom? room, string? name, string? outputName, double gain,
        bool noise, double volume, Action<double> peak, Action playing, CancellationToken ct)
    {
        if (volume <= 0 || gain <= 0) throw new InvalidOperationException("Увеличьте усиление микрофона и громкость вывода.");
        int output = Resolve(false, outputName);
        int input = Resolve(true, name);
        var sample = new MicSample();
        void Capture(byte[] buffer, int count)
        {
            sample.Append(buffer, count);
            peak(Peak(buffer.AsSpan(0, count)));
        }
        ct.ThrowIfCancellationRequested();
        var format = new WaveFormat(48000, 16, 1);
        if (room != null)
        {
            if (!room.HasInput || room.InputDevice != input)
                throw new InvalidOperationException("Выберите микрофон, который используется в звонке, или завершите звонок.");
            room.ProbeInput += Capture;
            try { await sample.Ready.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
            finally { room.ProbeInput -= Capture; }
        }
        else
        {
            using var capture = new WaveInEvent { DeviceNumber = input, WaveFormat = format, BufferMilliseconds = 20 };
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            capture.DataAvailable += (_, args) => Capture(args.Buffer, args.BytesRecorded);
            capture.RecordingStopped += (_, args) =>
            {
                if (args.Exception != null) stopped.TrySetException(args.Exception);
                else stopped.TrySetResult();
            };
            capture.StartRecording();
            try { await Task.WhenAny(sample.Ready, stopped.Task).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
            finally
            {
                capture.StopRecording();
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
        }
        ct.ThrowIfCancellationRequested();
        var pcm = sample.Finish(gain, noise);
        if (Peak(pcm) == 0) throw new InvalidOperationException("Сигнала нет. Проверьте микрофон или отключите шумоподавление.");
        using var recording = new RawSourceWaveStream(new MemoryStream(pcm, writable: false), format);
        peak(0);
        playing();
        await Playback(recording, output, volume / 100, ct).ConfigureAwait(false);
    }

    internal static async Task TestOutput(string? name, double percent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (percent <= 0) throw new InvalidOperationException("Увеличьте громкость вывода для проверки.");
        using var sample = new WaveFileReader(Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", "success.wav"));
        await Playback(sample, Resolve(false, name), Math.Min(.2, percent / 100), ct).ConfigureAwait(false);
    }

    private static async Task Playback(IWaveProvider sample, int device, double factor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var output = new WaveOutEvent { DeviceNumber = device, DesiredLatency = 90 };
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, args) =>
        {
            if (args.Exception != null) stopped.TrySetException(args.Exception);
            else stopped.TrySetResult();
        };
        var level = new NAudio.Wave.SampleProviders.VolumeSampleProvider(sample.ToSampleProvider()) { Volume = (float)factor };
        output.Init(level.ToWaveProvider16());
        ct.ThrowIfCancellationRequested();
        output.Play();
        try { await stopped.Task.WaitAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false); }
        finally { output.Stop(); }
    }
}
