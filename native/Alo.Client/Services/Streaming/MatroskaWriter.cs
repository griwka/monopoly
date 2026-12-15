using System.Buffers.Binary;
using System.Text;

namespace Alo.Client.Services.Streaming;

// Minimal Matroska writer for VP8 or AVC video and G.711 µ-law audio.
internal sealed class MatroskaWriter(Stream output, int width, int height, bool audio, byte[]? avcConfiguration = null)
{
    private readonly List<(ulong Time, ulong Position)> cues = [];
    private long segment, durationPosition, clusterStart = -1;
    private ulong clusterPosition;
    private bool clusterIndexed;
    private long end;

    internal void Begin()
    {
        Element(output, 0x1A45DFA3, p =>
        {
            Number(p, 0x4286, 1); Number(p, 0x42F7, 1); Number(p, 0x42F2, 4); Number(p, 0x42F3, 8);
            Text(p, 0x4282, "matroska"); Number(p, 0x4287, 4); Number(p, 0x4285, 2);
        });
        Unknown(output, 0x18538067);
        segment = output.Position;
        Element(output, 0x1549A966, p =>
        {
            Number(p, 0x2AD7B1, 1_000_000);
            Text(p, 0x4D80, "Alo"); Text(p, 0x5741, "Alo");
            Float(p, 0x4489, 0);
        });
        durationPosition = output.Position - sizeof(double);
        Element(output, 0x1654AE6B, p =>
        {
            Element(p, 0xAE, track =>
            {
                Track(track, 1, 1, avcConfiguration == null ? "V_VP8" : "V_MPEG4/ISO/AVC");
                if (avcConfiguration != null) Bytes(track, 0x63A2, avcConfiguration);
                Element(track, 0xE0, v => { Number(v, 0xB0, (ulong)width); Number(v, 0xBA, (ulong)height); });
            });
            if (audio) Element(p, 0xAE, track =>
            {
                Track(track, 2, 2, "A_MS/ACM");
                // WAVEFORMATEX, WAVE_FORMAT_MULAW, mono, 8 kHz, 8-bit.
                Bytes(track, 0x63A2, [7, 0, 1, 0, 64, 31, 0, 0, 64, 31, 0, 0, 1, 0, 8, 0, 0, 0]);
                Element(track, 0xE1, a => { Float(a, 0xB5, 8000); Number(a, 0x9F, 1); Number(a, 0x6264, 8); });
            });
        });
    }

    internal void Write(EncodedUnit unit, long start)
    {
        var milliseconds = (unit.PtsMicroseconds - start) / 1000;
        if (unit.PtsMicroseconds < start || !unit.Video && !audio) return;
        end = Math.Max(end, milliseconds + (unit.Video ? 1 : 20));
        if (clusterStart < 0 || milliseconds - clusterStart >= 1000 && unit.Video && unit.KeyFrame ||
            milliseconds - clusterStart >= 30_000)
        {
            clusterStart = milliseconds;
            clusterPosition = (ulong)(output.Position - segment);
            clusterIndexed = false;
            Unknown(output, 0x1F43B675);
            Number(output, 0xE7, (ulong)milliseconds);
        }
        if (unit.Video && unit.KeyFrame && !clusterIndexed && cues.Count < 65_536)
        {
            cues.Add(((ulong)milliseconds, clusterPosition));
            clusterIndexed = true;
        }

        Id(output, 0xA3);
        Size(output, unit.Payload.Length + 4);
        Span<byte> block = stackalloc byte[4];
        block[0] = unit.Video ? (byte)0x81 : (byte)0x82;
        BinaryPrimitives.WriteInt16BigEndian(block[1..3], checked((short)(milliseconds - clusterStart)));
        block[3] = !unit.Video || unit.KeyFrame ? (byte)0x80 : (byte)0;
        output.Write(block);
        output.Write(unit.Payload.Span);
    }

    internal void Finish()
    {
        if (cues.Count != 0) Element(output, 0x1C53BB6B, index =>
        {
            foreach (var (time, position) in cues)
                Element(index, 0xBB, point =>
                {
                    Number(point, 0xB3, time);
                    Element(point, 0xB7, p => { Number(p, 0xF7, 1); Number(p, 0xF1, position); });
                });
        });
        var finished = output.Position;
        output.Position = durationPosition;
        Span<byte> value = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(value, BitConverter.DoubleToInt64Bits(end));
        output.Write(value);
        output.Position = finished;
    }

    private static void Track(Stream s, ulong track, ulong type, string codec)
    {
        Number(s, 0xD7, track); Number(s, 0x73C5, track); Number(s, 0x83, type);
        Number(s, 0x9C, 0); Text(s, 0x86, codec);
    }

    private static void Element(Stream output, uint id, Action<Stream> write)
    {
        using var buffer = new MemoryStream();
        write(buffer);
        Bytes(output, id, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    private static void Text(Stream s, uint id, string value) => Bytes(s, id, Encoding.UTF8.GetBytes(value));

    private static void Float(Stream s, uint id, double value)
    {
        Span<byte> data = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(data, BitConverter.DoubleToInt64Bits(value));
        Bytes(s, id, data);
    }

    private static void Number(Stream s, uint id, ulong value)
    {
        Span<byte> data = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(data, value);
        int start = 0;
        while (start < 7 && data[start] == 0) start++;
        Bytes(s, id, data[start..]);
    }

    private static void Bytes(Stream s, uint id, ReadOnlySpan<byte> data)
    {
        Id(s, id);
        Size(s, data.Length);
        s.Write(data);
    }

    private static void Unknown(Stream s, uint id)
    {
        Id(s, id);
        s.Write([0x01, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff]);
    }

    private static void Id(Stream s, uint id)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, id);
        int first = 0;
        while (bytes[first] == 0) first++;
        s.Write(bytes[first..]);
    }

    private static void Size(Stream s, int size)
    {
        int length = 1;
        while ((ulong)size >= (1UL << (7 * length)) - 1) length++;
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, (uint)size | (1UL << (7 * length)));
        s.Write(bytes[(8 - length)..]);
    }
}
