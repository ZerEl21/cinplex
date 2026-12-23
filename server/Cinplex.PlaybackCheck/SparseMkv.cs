using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cinplex.PlaybackCheck;

// Только для своего короткого образца FFmpeg с одним треком, шагом 1 мс
// и ключевым кадром в начале каждого двухсекундного кластера.
internal static class SparseMkv
{
    internal const long Length = 180_000_000_000;
    private const int Segment = 0x18538067, Cluster = 0x1F43B675, Cues = 0x1C53BB6B;
    private const int Info = 0x1549A966, Tracks = 0x1654AE6B;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    internal static long Create(string source, string destination)
    {
        var bytes = File.ReadAllBytes(source);
        var segment = Elements(bytes).Single(e => e.Id == Segment);
        var fields = Elements(segment.Payload).ToArray();
        var info = fields.Single(e => e.Id == Info).Raw;
        var tracks = fields.Single(e => e.Id == Tracks).Raw;
        var clusters = fields.Where(e => e.Id == Cluster).ToArray();
        if (clusters.Length != 900)
            throw new InvalidDataException($"Ожидалось 900 кластеров, получено {clusters.Length}.");

        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        const uint setSparse = 0x900C4;
        if (!DeviceIoControl(output.SafeFileHandle, setSparse, 0, 0, 0, 0, out _, 0))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        output.SetLength(Length);
        output.Write(Elements(bytes).First().Raw.Span);
        output.Write(Header(Segment, Length - output.Position - 12));
        var origin = output.Position;

        // Все адреса восьмибайтовые, размер таблиц известен до расстановки кластеров.
        var positions = new long[clusters.Length];
        var index = Length - CueTable(positions).Length;
        var infoOffset = SeekHead(0, 0, 0).Length;
        output.Write(SeekHead(infoOffset, infoOffset + info.Length, index - origin));
        output.Write(info.Span);
        output.Write(tracks.Span);
        for (var i = 0; i < clusters.Length; i++)
        {
            var fieldsInCluster = Elements(clusters[i].Payload).ToArray();
            var time = fieldsInCluster.Single(e => e.Id == 0xE7).Payload;
            var block = fieldsInCluster.First(e => e.Id == 0xA3).Payload;
            if (Number(time.Span) != i * 2000 || block.Span[0] != 0x81 || (block.Span[3] & 0x80) == 0)
                throw new InvalidDataException($"Неверная точка входа {i}.");

            // После последнего кадра сразу идёт индекс. Пустота перед последней группой.
            var target = i switch
            {
                100 => (4L << 30) + 11,
                300 => 60_000_000_000,
                600 => 120_000_000_000,
                885 => index - clusters[i..].Sum(e => e.Raw.Length),
                _ => output.Position
            };
            if (target != output.Position)
            {
                output.Write(Header(0xEC, checked(target - output.Position - 9)));
                output.Position = target;
            }
            positions[i] = output.Position - origin;
            output.Write(clusters[i].Raw.Span);
        }
        if (output.Position != index)
            throw new InvalidDataException("Смещение Cues не совпало.");
        output.Write(CueTable(positions));
        Console.WriteLine($"MKV {output.Length} B, {clusters.Length} Cues, индекс с {index} B");
        return index;
    }

    private static byte[] CueTable(long[] positions) => Element(Cues, positions.Select((pos, i) =>
        Element(0xBB, Element(0xB3, UInt64(i * 2000)), Element(0xB7,
            Element(0xF7, [1]), Element(0xF1, UInt64(pos))))).ToArray());

    private static byte[] SeekHead(long info, long tracks, long cues)
    {
        static byte[] Seek(int id, long pos) => Element(0x4DBB, Element(0x53AB, IdBytes(id)), Element(0x53AC, UInt64(pos)));
        return Element(0x114D9B74, Seek(Info, info), Seek(Tracks, tracks), Seek(Cues, cues));
    }

    private static byte[] Element(int id, params byte[][] parts) =>
        [.. Header(id, parts.Sum(p => p.Length)), .. parts.SelectMany(p => p)];

    private static byte[] Header(int id, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return [.. IdBytes(id), .. UInt64(length | (1L << 56))];
    }

    private static byte[] IdBytes(int id) => UInt64(id).SkipWhile(b => b == 0).ToArray();

    private static byte[] UInt64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    private static long Number(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        foreach (var b in bytes)
            value = checked(value * 256 + b);
        return value;
    }

    private record struct Field(int Id, ReadOnlyMemory<byte> Raw, ReadOnlyMemory<byte> Payload);

    private static IEnumerable<Field> Elements(ReadOnlyMemory<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var idSize = Width(bytes.Span[0]);
            var id = checked((int)Number(bytes.Span[..idSize]));
            var width = Width(bytes.Span[idSize]);
            var length = checked((int)(Number(bytes.Span.Slice(idSize, width)) ^ (1L << (width * 7))));
            var start = idSize + width;
            yield return new Field(id, bytes[..(start + length)], bytes.Slice(start, length));
            bytes = bytes[(start + length)..];
        }
    }

    private static int Width(byte first) => first == 0
        ? throw new InvalidDataException("Некорректный EBML.")
        : System.Numerics.BitOperations.LeadingZeroCount(first) - 23;
}
