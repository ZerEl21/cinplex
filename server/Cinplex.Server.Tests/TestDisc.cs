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
        File.WriteAllBytes(Path.Combine(Info, clip + ".clpi"), Sequence(start, end, stc));
    }

    internal static byte[] WithLanguages(uint end, params (int Pid, byte Type, string Code)[] tracks)
    {
        var data = Sequence(0, end, 0);
        const int program = 226;
        Array.Resize(ref data, program + 14 + tracks.Length * 8);
        DWord(data, 12, program);
        DWord(data, 16, (uint)data.Length);
        DWord(data, program, (uint)(data.Length - program - 4));
        data[program + 5] = 1;
        data[program + 12] = (byte)tracks.Length;
        var position = program + 14;
        foreach (var (pid, type, code) in tracks)
        {
            Word(data, position, pid);
            data[position + 2] = 5;
            data[position + 3] = type;
            Encoding.ASCII.GetBytes(code).CopyTo(data, position + (type == 0x90 ? 4 : 5));
            position += 8;
        }
        return data;
    }

    private static byte[] Sequence(uint start, uint end, byte stc)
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
        return bytes;
    }

    internal static byte[] IndexedClip(uint start, uint end, uint packets,
        (uint Time, uint Packet)[] video, (uint Time, uint Packet)[]? enhancement = null)
    {
        var bytes = Sequence(start, end, 0);
        DWord(bytes, 40, 156);
        DWord(bytes, 56, packets);
        DWord(bytes, 12, 226);
        DWord(bytes, 16, 232);
        const int map = 238;
        var count = enhancement == null ? 1 : 2;
        Array.Resize(ref bytes, map + 2 + count * 12);
        bytes[237] = 1;
        bytes[239] = (byte)count;
        WriteMap(240, 0x1011, video);
        if (enhancement != null)
            WriteMap(252, 0x1015, enhancement);
        DWord(bytes, 20, (uint)bytes.Length);
        DWord(bytes, 232, (uint)bytes.Length - 236);
        Array.Resize(ref bytes, bytes.Length + 4);
        return bytes;

        void WriteMap(int at, int pid, (uint Time, uint Packet)[] points)
        {
            var groups = Enumerable.Range(0, points.Length).Where(i => i == 0 ||
                points[i].Time >> 18 != points[i - 1].Time >> 18 ||
                points[i].Packet >> 17 != points[i - 1].Packet >> 17).ToArray();
            Word(bytes, at, pid);
            DWord(bytes, at + 2, (1u << 18) | ((uint)groups.Length << 2) | ((uint)points.Length >> 16));
            Word(bytes, at + 6, points.Length);
            var table = bytes.Length;
            DWord(bytes, at + 8, (uint)(table - map));
            var fine = 4 + groups.Length * 8;
            Array.Resize(ref bytes, table + fine + points.Length * 4);
            DWord(bytes, table, (uint)fine);
            for (var i = 0; i < groups.Length; i++)
            {
                var index = groups[i];
                DWord(bytes, table + 4 + i * 8, ((uint)index << 14) | (points[index].Time >> 18));
                DWord(bytes, table + 8 + i * 8, points[index].Packet);
            }
            for (var i = 0; i < points.Length; i++)
                DWord(bytes, table + fine + i * 4, 0xa0000000 |
                    ((points[i].Time >> 8 & 2047) << 17) | (points[i].Packet & 131071));
        }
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
