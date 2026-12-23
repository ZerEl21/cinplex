using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Cinplex.Server.Home;

// Только DNS-SD для одного IPv4-сервиса. Не публикуем имя ПК, ключ,
// состояние привязки, параметры панели или содержимое библиотеки.
internal sealed class ServiceRecords(string name, IPAddress address, int port)
{
    internal const string Service = "_cinplex._tcp.local";
    private readonly string instance = $"{name}.{Service}";
    private readonly string host = $"{name}.local";

    internal byte[] Response(bool goodbye = false)
    {
        using var output = new MemoryStream();
        void Word(int value)
        {
            output.WriteByte((byte)(value >> 8));
            output.WriteByte((byte)value);
        }
        void Name(string value)
        {
            foreach (var label in value.Split('.'))
            {
                output.WriteByte((byte)label.Length);
                output.Write(Encoding.ASCII.GetBytes(label));
            }
            output.WriteByte(0);
        }
        void Record(string owner, int type, Action data)
        {
            Name(owner);
            Word(type);
            Word(type == 12 ? 1 : 0x8001); // cache-flush только для уникальных записей
            Word(0);
            Word(goodbye ? 0 : 30);
            var position = output.Position;
            Word(0);
            data();
            var end = output.Position;
            output.Position = position;
            Word((int)(end - position - 2));
            output.Position = end;
        }

        Word(0);
        Word(0x8400); // ответ, авторитетный
        Word(0);
        Word(4);
        Word(0);
        Word(0);
        Record(Service, 12, () => Name(instance));
        Record(instance, 33, () => { Word(0); Word(0); Word(port); Name(host); });
        Record(instance, 16, () => output.WriteByte(0));
        Record(host, 1, () => output.Write(address.GetAddressBytes()));
        return output.ToArray();
    }

    internal bool Requested(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 12 || (packet[2] & 0xF8) != 0)
            return false;
        int count = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        if (count is 0 or > 64)
            return false;
        var offset = 12;
        var wanted = false;
        for (var i = 0; i < count; i++)
        {
            if (ReadName(packet, ref offset) is not { } query || offset + 4 > packet.Length)
                return false;
            var type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
            var cls = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) & 0x7fff;
            offset += 4;
            if (cls is not (1 or 255))
                continue;
            wanted |= (type is 12 or 255 && query.Equals(Service, StringComparison.OrdinalIgnoreCase)) ||
                (type is 33 or 16 or 255 && query.Equals(instance, StringComparison.OrdinalIgnoreCase)) ||
                (type is 1 or 255 && query.Equals(host, StringComparison.OrdinalIgnoreCase));
        }
        return wanted;
    }

    private static string? ReadName(ReadOnlySpan<byte> packet, ref int offset)
    {
        var name = new StringBuilder();
        var cursor = offset;
        var resume = -1;
        for (var steps = 0; steps < 128 && cursor < packet.Length; steps++)
        {
            var size = packet[cursor++];
            if (size == 0)
            {
                offset = resume < 0 ? cursor : resume;
                return name.ToString();
            }
            if ((size & 0xc0) == 0xc0 && cursor < packet.Length)
            {
                var target = ((size & 63) << 8) | packet[cursor++];
                if (target < 12 || target >= cursor - 2)
                    return null;
                if (resume < 0)
                    resume = cursor;
                cursor = target;
                continue;
            }
            if (size > 63 || cursor + size > packet.Length || name.Length + size > 253)
                return null;
            if (name.Length != 0)
                name.Append('.');
            name.Append(Encoding.ASCII.GetString(packet.Slice(cursor, size)));
            cursor += size;
        }
        return null;
    }
}
