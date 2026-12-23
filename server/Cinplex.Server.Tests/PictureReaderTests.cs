using Cinplex.Server.Probe;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class PictureReaderTests
{
    // Логическая область Cluster не существует физически. Любая попытка
    // прочитать её содержимое провалит тест, включая линейный поиск вложений.
    private sealed class SparseStream(byte[] prefix, long after, byte[] suffix) : Stream
    {
        internal int Bytes;
        public override long Position { get; set; }
        public override long Length => after + suffix.Length;
        public override bool CanSeek => true;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            Assert.IsTrue(Position >= after || Position + buffer.Length <= prefix.Length);
            var available = Position >= after ? suffix.AsSpan((int)(Position - after)) : prefix.AsSpan((int)Position);
            int length = Math.Min(available.Length, buffer.Length);
            available[..length].CopyTo(buffer);
            Position += length;
            Bytes += length;
            return length;
        }
    }

    [TestMethod]
    public void SeekHeadCanPointBeyond180GBWithoutReadingCluster()
    {
        long offset = 180_000_000_000;
        byte[] position = BitConverter.GetBytes(offset).Reverse().ToArray();
        byte[] prefix = [
            0x18, 0x53, 0x80, 0x67, 0xff, // Segment
            0x11, 0x4d, 0x9b, 0x74, 0x95, 0x4d, 0xbb, 0x92,
            0x53, 0xab, 0x84, 0x19, 0x41, 0xa4, 0x69,
            0x53, 0xac, 0x88, .. position,
            0x1f, 0x43, 0xb6, 0x75, 0xff, 0, 0, 0, 0, 0, 0, 0
        ];
        byte[] suffix = [0x19, 0x41, 0xa4, 0x69, 0x95, 0x61, 0xa7, 0x92,
            0x46, 0x6e, 0x89, .. "Cover.jpg"u8, 0x46, 0x5c, 0x83, 1, 2, 3];
        using var stream = new SparseStream(prefix, offset + 5, suffix);
        var reader = new PictureReader(stream, default);
        var item = reader.Matroska().Single();
        Assert.AreEqual("Cover.jpg", item.Name);
        Assert.IsGreaterThan(offset, item.Offset);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, reader.Read(item));
        Assert.IsLessThan(256, stream.Bytes);
    }

    [TestMethod]
    public void TruncatedAndInvalidBlocksDoNotEscapeOrPreventCancellation()
    {
        var info = new EmbeddedInfo("Film (2019)", [new Picture(1, "Cover.jpg", null, "image/jpeg", "mjpeg", true, 600, 900)]);
        byte[][] data = [[], [0], [0x18, 0x53, 0x80, 0x67, 0x01],
            [0x18, 0x53, 0x80, 0x67, 0xff, 0x19, 0x41, 0xa4, 0x69, 0xfe],
            [0x18, 0x53, 0x80, 0x67, 0xff, 0x19, 0x41, 0xa4, 0x69, 0x83, 0x61, 0xa7, 0x98]];
        foreach (var bytes in data)
        {
            using var stream = new MemoryStream(bytes);
            var result = PosterExtractor.Extract(stream, "MKV", info, default);
            Assert.IsNull(result.Thumbnail);
            Assert.AreEqual(info.Title, result.Info.Title);
            Assert.ThrowsExactly<OperationCanceledException>(() =>
                PosterExtractor.Extract(stream, "MKV", info, new CancellationToken(true)));
        }
    }
}
