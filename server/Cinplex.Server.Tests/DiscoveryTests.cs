using System.Buffers.Binary;
using System.Net;
using System.Text;
using Cinplex.Server.Home;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class DiscoveryTests
{
    private const string Name = "Cinplex-CAFE1234";
    private const string Service = "_cinplex._tcp.local";
    private readonly IPAddress address = IPAddress.Parse("192.168.10.17");
    private ServiceRecords Records => new(Name, address, HomeBinding.HomePort);

    [TestMethod]
    public void OnlySelectedInterfaceAndSubnetCanQuery()
    {
        var binding = new HomeBinding(address, address, 24, 49443, InterfaceIndex: 7);
        var group = IPAddress.Parse("224.0.0.251");
        var peer = new IPEndPoint(IPAddress.Parse("192.168.10.20"), 5353);
        Assert.IsTrue(MdnsPublisher.Accepts(binding, group, 7, peer));
        Assert.IsFalse(MdnsPublisher.Accepts(binding, group, 6, peer));
        Assert.IsFalse(MdnsPublisher.Accepts(binding, address, 7, peer));
        Assert.IsFalse(MdnsPublisher.Accepts(binding, group, 7, new IPEndPoint(peer.Address, 53)));
        Assert.IsFalse(MdnsPublisher.Accepts(binding, group, 7, new IPEndPoint(IPAddress.Parse("192.168.11.20"), 5353)));
    }

    [TestMethod]
    public void OnlyServiceQuestionsIncludingCompressedNames()
    {
        byte[] query = [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0,
            8, .. "_cinplex"u8, 4, .. "_tcp"u8, 5, .. "local"u8, 0, 0, 12, 0x80, 1];
        var records = Records;
        Assert.IsTrue(records.Requested(query));
        for (var i = 0; i < query.Length; i++)
            Assert.IsFalse(records.Requested(query.AsSpan(0, i)));
        Assert.IsFalse(records.Requested(records.Response()));
        query[14] = (byte)'x';
        Assert.IsFalse(records.Requested(query));
        query[5] = 2;
        Assert.IsTrue(records.Requested([.. query, 8, .. "_CINPLEX"u8, 0xc0, 21, 0, 12, 0, 1]));
        Assert.IsFalse(records.Requested([.. query, 0xc0, (byte)query.Length, 0, 12, 0, 1]));
        Assert.IsFalse(records.Requested([.. query, 0xc0, 255, 0, 12, 0, 1]));
    }

    [TestMethod]
    [DataRow(false, HomeBinding.HomePort)]
    [DataRow(false, 54123)]
    [DataRow(true, 54123)]
    public void PublishOrWithdrawOnlyPublicDnsSdRecords(bool goodbye, int port)
    {
        var packet = new ServiceRecords(Name, address, port).Response(goodbye);
        var offset = 0;
        int Word()
        {
            offset += 2;
            return BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset - 2));
        }
        string Domain()
        {
            var labels = new List<string>();
            while (packet[offset] != 0)
            {
                var size = packet[offset++];
                labels.Add(Encoding.ASCII.GetString(packet, offset, size));
                offset += size;
            }
            offset++;
            return string.Join('.', labels);
        }
        void Read(string owner, int type, Action data)
        {
            Assert.AreEqual(owner, Domain());
            Assert.AreEqual(type, Word());
            Assert.AreEqual(type == 12 ? 1 : 0x8001, Word());
            Assert.AreEqual(0, Word());
            Assert.AreEqual(goodbye ? 0 : 30, Word());
            var end = Word() + offset;
            data();
            Assert.AreEqual(end, offset);
        }
        CollectionAssert.AreEqual(new[] { 0, 0x8400, 0, 4, 0, 0 }, Enumerable.Range(0, 6).Select(_ => Word()).ToArray());
        var instance = $"{Name}.{Service}";
        Read(Service, 12, () => Assert.AreEqual(instance, Domain()));
        Read(instance, 33, () =>
        {
            Assert.AreEqual(0, Word());
            Assert.AreEqual(0, Word());
            Assert.AreEqual(port, Word());
            Assert.AreEqual($"{Name}.local", Domain());
        });
        Read(instance, 16, () => Assert.AreEqual(0, packet[offset++]));
        Read($"{Name}.local", 1, () =>
        {
            CollectionAssert.AreEqual(address.GetAddressBytes(), packet[offset..]);
            offset += 4;
        });
        Assert.AreEqual(packet.Length, offset);
    }
}
