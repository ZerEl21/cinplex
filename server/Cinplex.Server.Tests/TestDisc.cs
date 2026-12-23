using System.Buffers.Binary;
using System.Text;

namespace Cinplex.Server.Tests;

// Синтетическая BDMV. Позиции заданы в отсчётах 45 кГц, произвольные M2TS не декодируются.
internal sealed class TestDisc
{
    internal string Root { get; }
    internal string Bdmv { get; }
    internal string Streams { get; }
    internal string Playlists { get; }
    internal string Info { get; }

    internal TestDisc(string root)
    {
        Root = root;
        Bdmv = Directory.CreateDirectory(Path.Combine(root, "bdmv")).FullName;
        Streams = Directory.CreateDirectory(Path.Combine(Bdmv, "STREAM")).FullName;
        Playlists = Directory.CreateDirectory(Path.Combine(Bdmv, "PlayList")).FullName;
        Info = Directory.CreateDirectory(Path.Combine(Bdmv, "CLIPINF")).FullName;
    }

    internal string Stream(string clip, int size = 1)
    {
        var path = Path.Combine(Streams, clip + ".M2TS");
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    internal void ClipInfo(string clip, uint start, uint end, byte stc = 0)
    {
        var bytes = new byte[226];
        "HDMV0200"u8.CopyTo(bytes);
        DWord(bytes, 8, 200);
        DWord(bytes, 200, 22);
        bytes[205] = 1;
        bytes[210] = 1;
        bytes[211] = stc;
        Word(bytes, 212, 0x1001);
        DWord(bytes, 218, start);
        DWord(bytes, 222, end);
        File.WriteAllBytes(Path.Combine(Info, clip + ".clpi"), bytes);
    }

    internal string Write(string number, params (string Clip, uint In, uint Out)[] parts)
    {
        var file = Path.Combine(Playlists, number + ".MPLS");
        File.WriteAllBytes(file, Mpls(parts));
        return file;
    }

    internal static byte[] Mpls(params (string Clip, uint In, uint Out)[] parts)
    {
        const int start = 64;
        const int itemLength = 66;
        var marks = start + 10 + itemLength * parts.Length;
        var data = new byte[marks + 6 + parts.Length * 14];
        "MPLS0200"u8.CopyTo(data);
        DWord(data, 8, start);
        DWord(data, 12, (uint)marks);
        DWord(data, 40, 14);
        data[45] = 1;
        DWord(data, start, (uint)(marks - start - 4));
        Word(data, start + 6, parts.Length);
        DWord(data, marks, (uint)(data.Length - marks - 4));
        Word(data, marks + 4, parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var (clip, from, to) = parts[i];
            var pos = start + 10 + i * itemLength;
            Word(data, pos, itemLength - 2);
            Encoding.ASCII.GetBytes(clip + "M2TS").CopyTo(data, pos + 2);
            data[pos + 12] = (byte)(i == 0 ? 1 : 5);
            DWord(data, pos + 14, from);
            DWord(data, pos + 18, to);
            // STN с одним потоком AVC и PID 0x1011.
            Word(data, pos + 34, 30);
            data[pos + 38] = 1;
            new byte[] { 9, 1, 0x10, 0x11 }.CopyTo(data, pos + 50);
            new byte[] { 5, 0x1b, 0x62 }.CopyTo(data, pos + 60);
            var mark = marks + 6 + i * 14;
            data[mark + 1] = 1;
            Word(data, mark + 2, i);
            DWord(data, mark + 4, from);
            Word(data, mark + 8, 0xffff);
        }
        return data;
    }

    private static void Word(byte[] data, int index, int value) =>
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(index), (ushort)value);

    private static void DWord(byte[] data, int index, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(index), value);
}
