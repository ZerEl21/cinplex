using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Cinplex.Server.Library;
using Microsoft.Win32.SafeHandles;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class PlaybackTests
{
    private static long Variant(Index index) =>
        index.Library.Browse(1)!.Children.Single(e => e.Kind == EntryKind.Video).VariantId!.Value;

    [TestMethod]
    public async Task UnknownFileOpensByVariantBeforeAnalysisAndAllowsIndependentReaders()
    {
        using var index = new Index();
        var path = index.Add(1, @"Архив с пробелами\00017.MKV");
        var original = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(path, original);
        index.Scan(1);
        var folder = index.Library.Browse(1)!.Children.Single();
        var entry = index.Library.Browse(1, folder.Id)!.Children.Single();
        Assert.IsNull(entry.Video);
        Assert.IsEmpty(index.Movies);
        var variant = entry.VariantId!.Value;
        using var first = index.Library.OpenVideo(variant);
        Assert.IsNotNull(first);
        Assert.IsFalse(first.Stream.CanWrite);
        Assert.IsTrue(first.Stream.CanSeek);
        Assert.IsTrue(first.Stream.IsAsync);
        Assert.AreEqual(original.Length, first.Stream.Length);
        Assert.AreEqual(0, first.Stream.ReadByte());

        // Пересканирование и запрос другого участка не зависят от первого чтения.
        index.Scan(1);
        using var second = index.Library.OpenVideo(variant, first.Version);
        Assert.IsNotNull(second);
        second.Stream.Seek(-16, SeekOrigin.End);
        var tail = new byte[16];
        await second.Stream.ReadExactlyAsync(tail);
        CollectionAssert.AreEqual(original[^16..], tail);
        Assert.AreEqual(1, first.Stream.ReadByte());
        Assert.IsNull(index.Library.OpenVideo(long.MaxValue));
        Assert.IsNull(index.Library.OpenVideo(0));
    }

    [TestMethod]
    public async Task GeneratedMkvIsByteExactBeforeAndAfterProbeAndRestart()
    {
        using var index = new Index();
        var tools = new EmbeddedTests.Tools();
        var path = Path.Combine(index.Root(1), "Фильм (2002).mkv");
        await tools.Make(path, "Фильм");
        var bytes = await File.ReadAllBytesAsync(path);
        index.Scan(1);
        var variant = Variant(index);
        VideoVersion version;
        using (var original = index.Library.OpenVideo(variant))
        {
            Assert.IsNotNull(original);
            version = original.Version;
            using var output = new MemoryStream();
            await original.Stream.CopyToAsync(output);
            CollectionAssert.AreEqual(bytes, output.ToArray());
            Assert.AreEqual(0, tools.Calls);
        }
        await EmbeddedTests.Analyze(index, tools);
        Assert.AreEqual(1, tools.Calls);
        index.Restart();
        using var again = index.Library.OpenVideo(variant, version);
        Assert.IsNotNull(again);
        var data = new byte[bytes.Length];
        await again.Stream.ReadExactlyAsync(data);
        CollectionAssert.AreEqual(bytes, data);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    public void CardAndTreeOpenSameFileAndCopiesStayIndependent()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        File.WriteAllText(index.Add(2, "Маяк.2019.mp4"), "copy");
        index.Scan(1);
        index.Scan(2);
        var sources = index.Movie.Sources;
        var first = sources.Single(s => s.SourceId == 1).Variant;
        var copy = sources.Single(s => s.SourceId == 2).Variant;
        Assert.AreEqual(Variant(index), first);
        Assert.AreNotEqual(first, copy);
        using var movie = index.Library.OpenVideo(first);
        Assert.IsNotNull(movie);
        Assert.IsNull(index.Library.OpenVideo(copy, movie.Version));
        using var other = index.Library.OpenVideo(copy);
        Assert.IsNotNull(other);
        Assert.AreEqual((int)'c', other.Stream.ReadByte());
        Assert.AreEqual((int)'s', movie.Stream.ReadByte());
    }

    [TestMethod]
    public void OldLocationCannotServeReplacementEvenWithSameLengthAndDatesBeforeRescan()
    {
        using var index = new Index();
        var path = index.Add(1, "файл.mkv");
        index.Scan(1);
        var variant = Variant(index);
        using var original = index.Library.OpenVideo(variant);
        Assert.IsNotNull(original);
        var replacement = Path.Combine(index.Temp.Create("замена"), "другой.mkv");
        File.WriteAllText(replacement, "different");
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
        File.SetCreationTimeUtc(replacement, File.GetCreationTimeUtc(path));
        // Windows позволяет переименовать открытый с FileShare.Delete файл,
        // но не всегда разрешает заменить его через MoveFileEx с overwrite.
        File.Move(path, path + ".old");
        File.Move(replacement, path);
        Assert.IsNull(index.Library.OpenVideo(variant));
        Assert.AreEqual((int)'s', original.Stream.ReadByte());
        index.Scan(1);
        Assert.IsNull(index.Library.OpenVideo(variant));
        Assert.AreNotEqual(variant, Variant(index));
        using var current = index.Library.OpenVideo(Variant(index));
        Assert.IsNotNull(current);
        Assert.AreEqual((int)'d', current.Stream.ReadByte());
    }

    [TestMethod]
    public void RewritingSameFileInvalidatesPreviousVersionEvenWithRestoredWriteTime()
    {
        using var index = new Index();
        var path = index.Add(1, "00017.mkv");
        index.Scan(1);
        var variant = Variant(index);
        VideoVersion version;
        using (var original = index.Library.OpenVideo(variant))
        {
            Assert.IsNotNull(original);
            version = original.Version;
        }
        var date = File.GetLastWriteTimeUtc(path);
        using (var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            writer.WriteByte(9);
            Assert.IsNull(index.Library.OpenVideo(variant));
        }
        File.SetLastWriteTimeUtc(path, date);
        var change = new ScanChanges(["00017.mkv"], []);
        change.Writes["00017.mkv"] = DateTime.UtcNow;
        new MediaScanner(index.Library).Scan(index.Store.List()[0], _ => { }, default, change);
        Assert.AreEqual(variant, Variant(index));
        Assert.IsNull(index.Library.OpenVideo(variant, version));
        using var current = index.Library.OpenVideo(variant);
        Assert.IsNotNull(current);
        Assert.AreEqual(9, current.Stream.ReadByte());
    }

    [TestMethod]
    public void DisablingAndRemovingSourceRevokeAccessDespiteHistoricalId()
    {
        using var index = new Index();
        index.Add(1, "00017.mkv");
        index.Scan(1);
        var variant = Variant(index);
        using var original = index.Library.OpenVideo(variant);
        Assert.IsNotNull(original);
        index.Store.SetEnabled(1, false);
        Assert.IsNull(index.Library.OpenVideo(variant));
        index.Store.SetEnabled(1, true);
        Assert.IsNull(index.Library.OpenVideo(variant, original.Version));
        using var active = index.Library.OpenVideo(variant);
        Assert.IsNotNull(active);
        index.Store.Remove(1);
        Assert.AreEqual(variant, index.Library.ResolveVariant(variant));
        Assert.IsNull(index.Library.OpenVideo(variant));
    }

    [TestMethod]
    public void MissingRootAndRenameRequireMatchingCurrentLocation()
    {
        using var index = new Index();
        var path = index.Add(1, "00017.mkv");
        index.Scan(1);
        var root = index.Root(1);
        var variant = Variant(index);
        Directory.Move(root, root + "-offline");
        index.Scan(1);
        Assert.AreEqual(variant, Variant(index));
        Assert.IsNull(index.Library.OpenVideo(variant));
        Directory.Move(root + "-offline", root);
        File.Move(path, path + ".mkv");
        Assert.IsNull(index.Library.OpenVideo(variant));
        index.Scan(1);
        Assert.AreEqual(variant, Variant(index));
        using var relocated = index.Library.OpenVideo(variant);
        Assert.IsNotNull(relocated);
    }

    [TestMethod]
    public void EmptyBusyChangedAndCancelledFilesDoNotLeakHandles()
    {
        using var index = new Index();
        var path = index.Add(1, "00017.mkv");
        File.WriteAllBytes(path, []);
        index.Scan(1);
        var variant = Variant(index);
        Assert.IsNull(index.Library.OpenVideo(variant));
        File.WriteAllText(path, "data");
        index.Scan(1);
        Assert.AreEqual(variant, Variant(index));
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.IsNull(index.Library.OpenVideo(variant));
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            index.Library.OpenVideo(variant, token: new CancellationToken(true)));
        File.AppendAllText(path, "more");
        Assert.IsNull(index.Library.OpenVideo(variant));
        index.Scan(1);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-1));
        Assert.IsNull(index.Library.OpenVideo(variant));
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [TestMethod]
    public void ExclusiveCreationPauseAndResumeDoNotRequireAnotherScan()
    {
        using var index = new Index();
        var path = index.Add(1, "00017.mkv");
        long id;
        using (var exclusive = File.Open(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            index.Scan(1);
            id = Variant(index);
            exclusive.SetLength(1024 * 1024);
            exclusive.Write([0x1a, 0x45, 0xdf, 0xa3]);
            exclusive.Position = exclusive.Length - 1;
            exclusive.WriteByte(9);
            exclusive.Flush();
            Assert.IsNull(index.Library.OpenVideo(id));
        }

        VideoVersion version;
        using (var paused = index.Library.OpenVideo(id))
        {
            Assert.IsNotNull(paused);
            version = paused.Version;
            Assert.IsNotNull(version.Download);
        }
        using var reading = index.Library.OpenVideo(id, version);
        Assert.IsNotNull(reading);
        using var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        writer.Position = 65536;
        writer.WriteByte(5);
        writer.Flush();
        reading.Stream.Position = writer.Position - 1;
        Assert.AreEqual(5, reading.Stream.ReadByte());
        index.Scan(1);
        using var again = index.Library.OpenVideo(id, version);
        Assert.IsNotNull(again);
        writer.SetLength(writer.Length + 1);
        Assert.IsNull(index.Library.OpenVideo(id, version));
        writer.SetLength(writer.Length - 1);
        writer.Position = 10;
        writer.WriteByte(8);
        writer.Flush();
        Assert.IsNull(index.Library.OpenVideo(id, version));
    }

    [TestMethod]
    public void PreallocatedMkvWithOnlyTailWrittenWaitsForStart()
    {
        using var index = new Index();
        var path = index.Add(1, "00017.mkv");
        var bytes = new byte[8192];
        bytes[^1] = 9;
        File.WriteAllBytes(path, bytes);
        index.Scan(1);
        var variant = Variant(index);
        Assert.IsNull(index.Library.OpenVideo(variant));
        using (var file = File.OpenWrite(path))
            file.Write([0x1a, 0x45, 0xdf, 0xa3]);
        index.Scan(1);
        Assert.AreEqual(variant, Variant(index));
        using var ready = index.Library.OpenVideo(variant);
        Assert.IsNotNull(ready);
        Assert.AreEqual(0, ready.Stream.Position);
        Assert.AreEqual(0x1a, ready.Stream.ReadByte());
    }

    [TestMethod]
    public void UnknownPhysicalIdRequiresScanBeforeServingTheFile()
    {
        using var index = new Index();
        index.Add(1, "00017.mkv");
        index.Scan(1);
        var variant = Variant(index);
        index.Sql("UPDATE assets SET file_id = NULL");
        Assert.IsNull(index.Library.OpenVideo(variant));
        index.Scan(1);
        using var current = index.Library.OpenVideo(variant);
        Assert.IsNotNull(current);
    }

    [TestMethod]
    public void OnlyThePhysicalClipHasByteRangesEvenWithRedirect()
    {
        using var index = new Index();
        var disc = new TestDisc(Path.Combine(index.Root(1), "Фильм"));
        disc.Stream("00001");
        disc.Write("00001", ("00001", 0u, 162_000_000u));
        index.Scan(1);
        var playlist = index.Library.Browse(1)!.Children.Single().VariantId!.Value;
        Assert.IsNull(index.Library.OpenVideo(playlist));
        disc.ClipInfo("00001", 0, 162_000_000);
        index.Scan(1);
        var clip = index.Library.Browse(1)!.Children.Single().VariantId!.Value;
        Assert.AreNotEqual(playlist, clip);
        Assert.AreEqual(clip, index.Library.ResolveVariant(playlist));
        Assert.IsNull(index.Library.OpenVideo(playlist));
        using var opened = index.Library.OpenVideo(clip);
        Assert.IsNotNull(opened);
        Assert.AreEqual(1, opened.Stream.Length);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string link, string path, IntPtr security);

    [TestMethod]
    public void HardLinkUsesAnotherActiveLocationOnlyWhenOpeningAnew()
    {
        using var index = new Index();
        var path = index.Add(1, "00017.mkv");
        Assert.IsTrue(CreateHardLink(Path.Combine(index.Root(2), "другое.mkv"), path, IntPtr.Zero));
        index.Scan(1);
        index.Scan(2);
        var variant = Variant(index);
        Assert.AreEqual(variant, index.Library.Browse(2)!.Children.Single().VariantId);
        using var first = index.Library.OpenVideo(variant);
        Assert.IsNotNull(first);
        index.Store.SetEnabled(1, false);
        Assert.IsNull(index.Library.OpenVideo(variant, first.Version));
        using var fallback = index.Library.OpenVideo(variant);
        Assert.IsNotNull(fallback);
        Assert.AreEqual(2, fallback.Version.Source);
    }

    [TestMethod]
    [DataRow("present = 0")]
    [DataRow("unreadable = 1")]
    public void HiddenOrUnreadableParentExcludesExistingFile(string change)
    {
        using var index = new Index();
        index.Add(1, @"Архив\00017.mkv");
        index.Scan(1);
        var variant = index.Library.Search("00017").Files.Single().Variant!.Value;
        index.Sql($"UPDATE media_entries SET {change} WHERE relative_path = 'Архив'");
        Assert.IsNull(index.Library.OpenVideo(variant));
    }

    [TestMethod]
    public void EscapingRelativePathCannotOpenEvenTheSamePhysicalFile()
    {
        using var index = new Index();
        var path = index.Add(1, "00017.mkv");
        index.Scan(1);
        var variant = Variant(index);
        File.Move(path, Path.Combine(index.Temp.Create("Вне"), "00017.mkv"));
        index.Sql(@"UPDATE media_entries SET relative_path = '..\Вне\00017.mkv' WHERE kind = 'Video'");
        Assert.IsNull(index.Library.OpenVideo(variant));
    }

    [TestMethod]
    public void ReplacingParentWithJunctionCannotExposeMovedVideoEvenWithSameFileId()
    {
        using var index = new Index();
        var path = index.Add(1, @"Архив\00017.mkv");
        index.Scan(1);
        var variant = index.Library.Search("00017").Files.Single().Variant!.Value;
        var info = new FileInfo(path);
        var stamp = new FileIdentity().Read(info);
        var parent = info.DirectoryName!;
        var outside = Path.Combine(index.Temp.Create("Вне"), "Архив");
        Directory.Move(parent, outside);
        CreateJunction(parent, outside);
        try
        {
            Assert.IsTrue(File.Exists(path));
            Assert.IsNull(index.Library.OpenVideo(variant));
            // Имитируем подмену после проверки каталогов. Здесь защитой служит
            // только проверка конечного пути открытого дескриптора.
            Assert.IsNull(FileIdentity.OpenOriginal(path, stamp, info.Length, info.LastWriteTimeUtc.Ticks, out _));
        }
        finally
        {
            Directory.Delete(parent);
        }
    }

    // Временная NTFS junction не требует разрешения на создание симлинков.
    private static void CreateJunction(string path, string target)
    {
        Directory.CreateDirectory(path);
        using var handle = CreateFileW(path, 0x40000000, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0x02200000, IntPtr.Zero);
        Assert.IsFalse(handle.IsInvalid);
        var name = Encoding.Unicode.GetBytes(@"\??\" + target);
        var buffer = new byte[16 + name.Length + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, 0xa0000003); // IO_REPARSE_TAG_MOUNT_POINT
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), checked((ushort)(buffer.Length - 8)));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10), checked((ushort)name.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12), checked((ushort)(name.Length + 2)));
        name.CopyTo(buffer, 16);
        Assert.IsTrue(DeviceIoControl(handle, 0x900a4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);
}
