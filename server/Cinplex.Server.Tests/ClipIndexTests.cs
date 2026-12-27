using System.Buffers.Binary;
using Cinplex.Server.BluRay;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class ClipIndexTests
{
    [TestMethod]
    public void RebuildsUnsignedTimesAndPacketsAcrossCoarseGroupsForBothLayers()
    {
        const uint start = 0xf003ff23;
        const uint packets = 0xf0030000;
        var data = TestDisc.IndexedClip(start, start + 900_000, packets,
            [(start, 10), (start + 45_000, 131070), (start + 90_000, 131072), (start + 550_000, packets - 1)],
            [(start, 15), (start + 90_000, 131071)]);
        var index = NavigationReader.ReadClipIndex(data, packets * 192L);
        Assert.AreEqual(new ClipSequence(0, start, start + 900_000), index.Sequence);
        CollectionAssert.AreEqual(new EntryPoint[]
        {
            new(start & ~255u, 10), new((start + 45_000) & ~255u, 131070),
            new((start + 90_000) & ~255u, 131072), new((start + 550_000) & ~255u, packets - 1)
        }, index.Video);
        Assert.AreEqual(2, index.Enhancement.Length);
        Assert.AreEqual(new EntryPoint(index.Video[2].Time45, 131071), index.Enhancement[1]);
        var encoded = index.Encode();
        Assert.AreEqual(24 + 6 * 8, encoded.Length);
        Assert.AreEqual(packets, BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(4)));
        Assert.AreEqual(131071u, BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(^4)));
    }

    [TestMethod]
    public void RejectsBadSectionsTablesAndEntriesWithoutAffectingSequenceReader()
    {
        const long size = 100 * 192L;
        var original = TestDisc.IndexedClip(45_000, 190_000, 100, [(45_000, 5), (90_000, 20), (135_000, 99)]);
        Assert.AreEqual(3, NavigationReader.ReadClipIndex(original, size).Video.Length);
        Assert.ThrowsExactly<InvalidDataException>(() => NavigationReader.ReadClipIndex(original, size - 1));
        for (var n = 0; n < original.Length - 4; n++)
            Assert.ThrowsExactly<InvalidDataException>(() => NavigationReader.ReadClipIndex(original.AsSpan(0, n), size));
        foreach (var (position, value) in new (int, byte)[]
        {
            (16, 255), (23, 240), (217, 8), (235, 8), (237, 2), (239, 0), (241, 0x15),
            (243, 12), (245, 0), (247, 255), (248, 255), (251, 2), (255, 4), (257, 64),
            (263, 9), (271, 4), (275, 100), (268, 0xa0)
        })
        {
            var data = original.ToArray();
            data[position] = value;
            Assert.AreEqual(1, NavigationReader.ReadSequences(data).Length);
            Assert.ThrowsExactly<InvalidDataException>(() => NavigationReader.ReadClipIndex(data, size), $"byte {position}");
        }
        var dual = TestDisc.IndexedClip(45_000, 190_000, 100, [(45_000, 5)], [(45_000, 6)]);
        dual[253] = 0x11;
        Assert.ThrowsExactly<InvalidDataException>(() => NavigationReader.ReadClipIndex(dual, size));
        var multiple = original[..226].Concat(original[212..226]).Concat(original[226..]).ToArray();
        multiple[203] = 36;
        multiple[210] = 2;
        Assert.AreEqual(2, NavigationReader.ReadSequences(multiple).Length);
        Assert.ThrowsExactly<InvalidDataException>(() => NavigationReader.ReadClipIndex(multiple, size));
    }
}
