using System.Buffers.Binary;
using System.Text;

namespace Cinplex.Server.BluRay;

// Все смещения в заголовке абсолютные. Длина блока не включает само поле длины.
internal static partial class NavigationReader
{
    internal static Playlist ReadPlaylist(string number, ReadOnlySpan<byte> data)
    {
        Header(data, "MPLS"u8);
        var start = Offset(data, 8);
        var marks = Offset(data, 12);
        var app = Section(data, 40);
        Require(app.Length >= 14 && 44 + app.Length <= start);
        var list = Section(data, start);
        Require(start + 4 + list.Length <= marks);
        var count = Word(list, 2);
        var subPaths = Word(list, 4);
        Require(count > 0 && count <= (list.Length - 6) / 50);
        var items = new PlayItem[count];
        var multiAngle = false;
        var hasVideo = false;
        var sequential = app[1] == 1;
        var position = 6;
        for (var i = 0; i < count; i++)
        {
            var length = Word(list, position);
            var item = Slice(list, position + 2, length);
            position += 2 + length;
            Require(item.Length >= 32);
            var clip = ClipId(item);
            var connection = (byte)(item[10] & 15);
            var from = DWord(item, 12);
            var to = DWord(item, 16);
            Require(to > from);
            items[i] = new PlayItem(clip, item[11], from, to, connection);

            // Угол 1 уже указан в PlayItem. Остальные ракурсы не удлиняют фильм.
            var streams = 32;
            if ((item[10] & 16) != 0)
            {
                multiAngle = true;
                var angles = Slice(item, 32, 2)[0];
                Require(angles > 0);
                streams += 2 + (angles - 1) * 10;
                for (var angle = 1; angle < angles; angle++)
                    ClipId(Slice(item, 34 + (angle - 1) * 10, 10));
            }
            hasVideo |= HasPrimaryVideo(Slice(item, streams + 2, Word(item, streams)));
            sequential &= item[29] == 0 && connection is 1 or 5 or 6;
        }
        // Параллельные потоки не являются продолжением основной последовательности.
        for (var i = 0; i < subPaths; i++)
            position += 4 + Section(list, position).Length;

        var starts = new long[count];
        for (var i = 1; i < count; i++)
            starts[i] = starts[i - 1] + items[i - 1].Duration;
        var entries = Section(data, marks);
        var markCount = Word(entries, 0);
        Require(markCount <= (entries.Length - 2) / 14);
        var chapters = new List<long>(markCount);
        for (var i = 0; i < markCount; i++)
        {
            var mark = entries[(2 + i * 14)..];
            var index = Word(mark, 2);
            var time = DWord(mark, 4);
            if (mark[1] == 1 && index < count && time >= items[index].In && time < items[index].Out)
                chapters.Add(starts[index] + time - items[index].In);
        }
        chapters.Sort();
        return new Playlist(number, items, chapters.ToArray(), multiAngle,
            !sequential ? PlaylistIssue.Unsupported : !hasVideo ? PlaylistIssue.NoVideo : null);
    }

    private static bool HasPrimaryVideo(ReadOnlySpan<byte> table)
    {
        Require(table.Length >= 14);
        var position = 14;
        for (var i = 0; i < table[2]; i++)
        {
            // Каждому потоку в STN соответствуют две записи переменной длины.
            var entry = Slice(table, position + 1, Slice(table, position, 1)[0]);
            Require(entry.Length >= 3);
            position += 1 + entry.Length;
            var attributes = Slice(table, position + 1, Slice(table, position, 1)[0]);
            Require(attributes.Length >= 2);
            position += 1 + attributes.Length;
        }
        return table[2] > 0;
    }

    // CLPI SequenceInfo. Полный охват клипа подтверждаем только при единственной STC.
    internal static ClipSequence[] ReadSequences(ReadOnlySpan<byte> data)
    {
        Header(data, "HDMV"u8);
        var startOffset = Offset(data, 8);
        Require(startOffset >= 40);
        var sequences = Section(data, startOffset);
        var count = Slice(sequences, 0, 2)[1];
        var result = new List<ClipSequence>();
        var position = 2;
        for (var i = 0; i < count; i++)
        {
            var atc = Slice(sequences, position, 6);
            position += 6;
            Require(atc[4] + atc[5] <= 256 && result.Count + atc[4] <= 256);
            for (var j = 0; j < atc[4]; j++)
            {
                var stc = Slice(sequences, position, 14);
                position += 14;
                var start = DWord(stc, 6);
                var end = DWord(stc, 10);
                Require(start < end);
                result.Add(new ClipSequence((byte)(atc[5] + j), start, end));
            }
        }
        return result.ToArray();
    }

    // В ProgramInfo язык относится к PID внутри клипа. При смене программы
    // тот же PID может обозначать уже другую дорожку.
    internal static Dictionary<int, ClipLanguage> ReadLanguages(ReadOnlySpan<byte> data)
    {
        Header(data, "HDMV"u8);
        var sequence = Offset(data, 8);
        var program = Offset(data, 12);
        Require(sequence >= 40 && sequence + 4 + Section(data, sequence).Length <= program);
        var table = Section(data, program);
        Require(program + 4 + table.Length <= Offset(data, 16));
        Require(table.Length >= 10 && table[1] == 1);
        var result = new Dictionary<int, ClipLanguage>();
        var position = 10;
        for (var i = 0; i < table[8]; i++)
        {
            var pid = Word(table, position);
            var length = Slice(table, position + 2, 1)[0];
            var stream = Slice(table, position + 3, length);
            position += 3 + length;
            Require(stream.Length > 0 && pid is > 0 and < 0x1fff);
            var offset = stream[0] switch
            {
                >= 0x80 and <= 0x86 or 0xa1 or 0xa2 => 2, // Аудиоформат и частота перед языком
                0x90 => 1, // PGS
                _ => 0
            };
            if (offset == 0)
                continue;
            var code = Slice(stream, offset, 3);
            if (code.ContainsAnyExceptInRange((byte)'a', (byte)'z') || code.SequenceEqual("und"u8) ||
                code.SequenceEqual("zxx"u8))
                continue;
            Require(result.TryAdd(pid, new ClipLanguage(offset == 2, Encoding.ASCII.GetString(code))));
        }
        return result;
    }

    private static void Header(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        Require(data.Length >= 40 && data.StartsWith(signature));
        var version = data.Slice(4, 4);
        Require(version.SequenceEqual("0100"u8) || version.SequenceEqual("0200"u8) ||
            version.SequenceEqual("0240"u8) || version.SequenceEqual("0300"u8));
    }

    private static string ClipId(ReadOnlySpan<byte> item)
    {
        Require(!item[..5].ContainsAnyExceptInRange((byte)'0', (byte)'9'));
        Require(item.Slice(5, 4).SequenceEqual("M2TS"u8));
        return Encoding.ASCII.GetString(item[..5]);
    }

    private static ushort Word(ReadOnlySpan<byte> data, int position) =>
        BinaryPrimitives.ReadUInt16BigEndian(Slice(data, position, 2));

    private static uint DWord(ReadOnlySpan<byte> data, int position) =>
        BinaryPrimitives.ReadUInt32BigEndian(Slice(data, position, 4));

    private static int Offset(ReadOnlySpan<byte> data, int position)
    {
        var offset = DWord(data, position);
        Require(offset <= data.Length);
        return (int)offset;
    }

    private static ReadOnlySpan<byte> Section(ReadOnlySpan<byte> data, int position) =>
        Slice(data, position + 4, Offset(data, position));

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, int position, int length)
    {
        Require(position >= 0 && position <= data.Length - length);
        return data.Slice(position, length);
    }

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidDataException("Неверная структура данных Blu-ray.");
    }
}

internal sealed record ClipSequence(byte Stc, uint Start, uint End);
