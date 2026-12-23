using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Cinplex.Server.Probe;

// Только адреса вложений. Не обходим содержимое Cluster/mdat и не ищем
// сигнатуры картинок в видеоданных. Границы каждого поля проверяем по родителю.
internal sealed class PictureReader(Stream stream, CancellationToken token)
{
    internal readonly record struct Payload(string? Name, long Offset, long Size);
    private readonly record struct Block(long Id, long Start, long End)
    {
        internal long Length => End - Start;
    }

    private const int Segment = 0x18538067, SeekHead = 0x114D9B74, Attachments = 0x1941A469;
    private int budget = 2048;

    internal byte[] Read(Payload picture)
    {
        var bytes = new byte[checked((int)picture.Size)];
        stream.Position = picture.Offset;
        for (int i = 0; i < bytes.Length; i += 65536)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes.AsSpan(i, Math.Min(bytes.Length - i, 65536)));
        }
        return bytes;
    }

    internal IEnumerable<Payload> Matroska()
    {
        var file = new Block(0, 0, stream.Length);
        var segment = Elements(file).Take(8).FirstOrDefault(e => e.Id == Segment);
        foreach (var block in Elements(segment).Take(128))
        {
            var attachments = block;
            if (block.Id == SeekHead)
            {
                var offset = AttachmentOffset(block);
                if (offset is null || offset < 0 || offset >= segment.Length)
                    continue;
                attachments = Element(segment.Start + offset.Value, segment.End);
            }
            if (attachments.Id != Attachments)
                continue;

            foreach (var item in Elements(attachments).Where(e => e.Id == 0x61A7).Take(128))
            {
                string? name = null;
                Block data = default;
                foreach (var field in Elements(item))
                {
                    if (field.Id == 0x466E && field.Length is > 0 and <= 1024)
                        name = Encoding.UTF8.GetString(Read(new(null, field.Start, field.Length))).TrimEnd('\0');
                    if (field.Id == 0x465C)
                        data = field;
                }
                if (name != null && data.Length > 0)
                    yield return new(name, data.Start, data.Length);
            }
            yield break;
        }
    }

    private long? AttachmentOffset(Block head)
    {
        foreach (var entry in Elements(head).Where(e => e.Id == 0x4DBB))
        {
            long id = 0, position = -1;
            foreach (var field in Elements(entry))
            {
                if (field.Id is not (0x53AB or 0x53AC) || field.Length is < 1 or > 8)
                    continue;
                long value = 0;
                foreach (var b in Read(new(null, field.Start, field.Length)))
                    value = (value << 8) | b;
                if (field.Id == 0x53AB)
                    id = value;
                else
                    position = value;
            }
            if (id == Attachments)
                return position;
        }
        return null;
    }

    private IEnumerable<Block> Elements(Block parent)
    {
        for (var position = parent.Start; position < parent.End;)
        {
            var child = Element(position, parent.End);
            yield return child;
            position = child.End;
        }
    }

    private Block Element(long position, long end)
    {
        Span<byte> header = stackalloc byte[12];
        int length = Header(position, end, header);
        int index = 0;
        var id = Vint(header[..length], ref index, true);
        var size = Vint(header[..length], ref index, false);
        long start = position + index;
        if (size == -1 && id is Segment or 0x1F43B675)
            size = end - start;
        if (size < 0 || size > end - start)
            throw new InvalidDataException();
        return new(id, start, start + size);
    }

    private static long Vint(ReadOnlySpan<byte> bytes, ref int index, bool identifier)
    {
        if (index >= bytes.Length || bytes[index] == 0)
            throw new InvalidDataException();
        int width = System.Numerics.BitOperations.LeadingZeroCount((uint)bytes[index]) - 23;
        if (identifier && width > 4 || width > bytes.Length - index)
            throw new InvalidDataException();
        long value = bytes[index++] & (identifier ? 255 : 255 >> width);
        for (int i = 1; i < width; i++)
            value = (value << 8) | bytes[index++];
        return !identifier && value == (1L << (7 * width)) - 1 ? -1 : value;
    }

    // Только штатная обложка iTunes в moov/udta/meta/ilst/covr/data.
    internal IEnumerable<Payload> Mp4()
    {
        var parent = new Block(0, 0, stream.Length);
        foreach (var name in new[] { "moov", "udta", "meta", "ilst" })
        {
            var id = ReadUInt32BigEndian(Encoding.ASCII.GetBytes(name));
            parent = Atoms(parent).FirstOrDefault(b => b.Id == id);
            if (parent.Length == 0)
                yield break;
            if (name == "meta")
                parent = parent with { Start = parent.Start + 4 };
        }
        foreach (var cover in Atoms(parent).Where(b => b.Id == 0x636F7672))
            foreach (var data in Atoms(cover).Where(b => b.Id == 0x64617461 && b.Length > 8))
                yield return new(null, data.Start + 8, data.Length - 8);
    }

    private IEnumerable<Block> Atoms(Block parent)
    {
        for (var position = parent.Start; position < parent.End;)
        {
            var child = Atom(position, parent.End);
            yield return child;
            position = child.End;
        }
    }

    private Block Atom(long position, long end)
    {
        Span<byte> bytes = stackalloc byte[16];
        int length = Header(position, end, bytes);
        if (length < 8)
            throw new InvalidDataException();
        long size = ReadUInt32BigEndian(bytes);
        int prefix = size == 1 ? 16 : 8;
        if (size == 0)
            size = end - position;
        if (size == 1 && length >= 16)
            size = ReadInt64BigEndian(bytes[8..]);
        if (size < prefix || size > end - position)
            throw new InvalidDataException();
        return new(ReadUInt32BigEndian(bytes[4..]), position + prefix, position + size);
    }

    private int Header(long position, long end, Span<byte> buffer)
    {
        token.ThrowIfCancellationRequested();
        if (--budget < 0)
            throw new InvalidDataException();
        stream.Position = position;
        int length = (int)Math.Min(end - position, buffer.Length);
        stream.ReadExactly(buffer[..length]);
        return length;
    }
}
