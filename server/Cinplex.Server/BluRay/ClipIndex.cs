using System.Buffers.Binary;

namespace Cinplex.Server.BluRay;

internal readonly record struct EntryPoint(uint Time45, uint Packet);

internal sealed record ClipIndex(uint Packets, ClipSequence Sequence, EntryPoint[] Video, EntryPoint[] Enhancement)
{
    // CPI1. Обе таблицы относятся к одной STC. Выбор слоёв зависит от декодера на ТВ.
    internal byte[] Encode()
    {
        var data = new byte[24 + 8 * (Video.Length + Enhancement.Length)];
        "CPI1"u8.CopyTo(data);
        var offset = 4;
        Write(Packets);
        Write(Sequence.Start);
        Write(Sequence.End);
        Write((uint)Video.Length);
        Write((uint)Enhancement.Length);
        foreach (var point in Video.Concat(Enhancement))
        {
            Write(point.Time45);
            Write(point.Packet);
        }
        return data;

        void Write(uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset), value);
            offset += 4;
        }
    }
}

internal static partial class NavigationReader
{
    // Читается отдельно от анализа плейлистов. Повреждение CPI не отменяет
    // подтверждённые в SequenceInfo границы фильма и связь с полным клипом.
    internal static ClipIndex ReadClipIndex(ReadOnlySpan<byte> data, long length)
    {
        var sequences = ReadSequences(data);
        Require(sequences.Length == 1);
        var sequence = sequences[0];
        var clip = Section(data, 40);
        var packets = DWord(clip, 12);
        Require(packets > 0 && packets * 192L == length);
        var start = Offset(data, 8);
        var program = Offset(data, 12);
        var cpi = Offset(data, 16);
        var marks = Offset(data, 20);
        var info = Section(data, start);
        Require(44 + clip.Length <= start && info[1] == 1 && start + 4 + info.Length <= program &&
            program + 4 + Section(data, program).Length <= cpi);
        var firstPacket = DWord(info, 10);
        Require(firstPacket < packets);

        var section = Section(data, cpi);
        Require(cpi + 4 + section.Length <= marks && (Word(section, 0) & 15) == 1);
        // Адрес таблицы PID отсчитывается от EP_map, после поля CPI_type.
        var map = section[2..];
        var count = Slice(map, 0, 2)[1];
        Require(count is 1 or 2);
        EntryPoint[]? video = null, enhancement = null;
        var previousEnd = 2 + count * 12;
        for (var i = 0; i < count; i++)
        {
            var entry = Slice(map, 2 + i * 12, 12);
            var pid = Word(entry, 0);
            var type = (Word(entry, 2) >> 2) & 15;
            Require(pid == 0x1011 && video == null && type == 1 ||
                pid == 0x1015 && enhancement == null && type is 1 or 2);
            var coarseCount = (int)(DWord(entry, 2) >> 2) & 0xffff;
            var fineCount = (int)(DWord(entry, 4) & 0x3ffff);
            Require(coarseCount > 0 && coarseCount <= fineCount && fineCount <= 65_536);
            var address = Offset(map, 2 + i * 12 + 8);
            Require(address >= previousEnd);
            var stream = map[address..];
            var fineStart = Offset(stream, 0);
            Require(fineStart >= 4 + 8 * coarseCount);
            var coarse = Slice(stream, 4, 8 * coarseCount);
            var fine = Slice(stream, fineStart, 4 * fineCount);
            previousEnd = address + fineStart + fine.Length;
            var points = ReadPoints(coarse, fine, sequence, firstPacket, packets);
            if (pid == 0x1011)
                video = points;
            else
                enhancement = points;
        }
        Require(video != null);
        return new ClipIndex(packets, sequence, video!, enhancement ?? []);
    }

    private static EntryPoint[] ReadPoints(ReadOnlySpan<byte> coarse, ReadOnlySpan<byte> fine,
        ClipSequence sequence, uint firstPacket, uint packets)
    {
        var points = new EntryPoint[fine.Length / 4];
        for (var i = 0; i < coarse.Length; i += 8)
        {
            var group = DWord(coarse, i);
            var packet = DWord(coarse, i + 4);
            var first = (int)(group >> 14);
            var end = i + 8 == coarse.Length ? points.Length : (int)(DWord(coarse, i + 8) >> 14);
            Require((i != 0 || first == 0) && first < end && end <= points.Length);
            for (var j = first; j < end; j++)
            {
                var item = DWord(fine, j * 4);
                // Шаг времени 256 отсчётов 45 кГц. Один бит coarse и fine
                // перекрывается, младшие 17 бит SPN берём из fine.
                var time = ((group & 0x3ffe) << 18) | ((item >> 17 & 0x7ff) << 8);
                var spn = (packet & ~0x1ffffu) | (item & 0x1ffff);
                Require(j != first || spn == packet && time >> 18 == (group & 0x3fff));
                Require(time + 255 >= sequence.Start && time < sequence.End && spn >= firstPacket && spn < packets);
                Require(j == 0 || time > points[j - 1].Time45 && spn > points[j - 1].Packet);
                points[j] = new EntryPoint(time, spn);
            }
        }
        return points;
    }
}
