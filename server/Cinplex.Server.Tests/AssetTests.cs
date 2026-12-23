using System.Runtime.InteropServices;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class AssetTests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string link, string path, IntPtr security);

    private sealed class Index : IDisposable
    {
        internal readonly TestFolders Temp = new();
        internal FolderStore Store { get; private set; }
        internal LibraryStore Library { get; private set; }
        internal readonly string Root;
        internal Func<FileSystemInfo, FileStamp>? Identify;

        internal Index()
        {
            Root = Temp.Create("Видео");
            Store = new FolderStore(Temp.Data);
            Assert.IsNull(Store.Add(Root));
            Library = new(Store);
        }

        internal void Restart()
        {
            Store = new(Temp.Data);
            Library = new(Store);
            Assert.IsEmpty(Library.Backfill(default));
        }

        internal long Scan(long source = 1, ScanChanges? changes = null, Action<ScanStatus>? report = null,
            CancellationToken token = default) =>
            new MediaScanner(Library, Identify).Scan(Store.List().Single(f => f.Id == source),
                report ?? (_ => { }), token, changes).Scan;

        internal LibraryEntry FileAt(long source = 1, long? directory = null) =>
            Library.Browse(source, directory)!.Children.Single(e => e.Kind == EntryKind.Video);

        internal LibraryEntry Cache(long scan)
        {
            var file = Library.PendingVideos(1, scan, default).Files.Single();
            Assert.IsTrue(Library.TrySaveVideo(1, file, new ProbeResult(FfprobeTests.Parse()), default));
            return file;
        }

        public void Dispose() => Temp.Dispose();
    }

    [TestMethod]
    public void ExclusiveDownloadHasIdsAtPublicationThroughGrowthAndPreallocation()
    {
        using var index = new Index();
        var path = Path.Combine(index.Root, "00017.mkv");
        LibraryEntry initial;
        using (var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var published = false;
            index.Scan(report: _ =>
            {
                var current = index.FileAt();
                Assert.IsTrue(current is { Size: 0, VariantId: > 0, AssetId: > 0 });
                published = true;
            });
            Assert.IsTrue(published);
            initial = index.FileAt();
            TestFolders.SetSparseLength(stream, 180_000_000_000);
            for (var i = 0; i < 3; i++)
            {
                stream.Position = i * 60_000_000_000L;
                stream.WriteByte(1);
                stream.Flush();
                var changes = new ScanChanges([initial.Name], []);
                changes.Writes[initial.Name] = DateTime.UtcNow;
                index.Scan(changes: changes);
                var current = index.FileAt();
                Assert.AreEqual(180_000_000_000, current.Size);
                Assert.AreEqual(initial.AssetId, current.AssetId);
                Assert.AreEqual(initial.VariantId, current.VariantId);
            }
        }
        index.Restart();
        index.Scan();
        Assert.AreEqual(initial.VariantId, index.FileAt().VariantId);
    }

    [TestMethod]
    public void ReplacementWithIdenticalDatesAndLengthCannotInheritCacheOrPendingWork()
    {
        using var index = new Index();
        var path = Path.Combine(index.Root, "Маяк.mkv");
        File.WriteAllText(path, "old");
        var pending = index.Cache(index.Scan());
        var first = index.FileAt();
        var stamp = new FileIdentity().Read(new FileInfo(path));
        Assert.IsNotNull(stamp.FileId);
        Assert.IsNotNull(stamp.Volume);
        var replacement = Path.Combine(index.Temp.Create("другое"), first.Name);
        File.WriteAllText(replacement, "new");
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
        File.SetCreationTimeUtc(replacement, File.GetCreationTimeUtc(path));
        File.Move(replacement, path, overwrite: true);
        index.Restart();
        var scan = index.Scan();
        var other = index.FileAt();
        Assert.AreEqual(first.Id, other.Id);
        Assert.AreEqual(first.Size, other.Size);
        Assert.AreEqual(first.ModifiedUtc, other.ModifiedUtc);
        Assert.AreNotEqual(first.AssetId, other.AssetId);
        Assert.AreNotEqual(first.VariantId, other.VariantId);
        Assert.IsNull(other.Video);
        Assert.IsFalse(index.Library.TrySaveVideo(1, pending, new ProbeResult(FfprobeTests.Parse()), default));
        Assert.AreEqual(first.VariantId, index.Library.ResolveVariant(first.VariantId!.Value));
        index.Cache(scan);
        Assert.IsNotNull(index.FileAt().Video);
        File.WriteAllText(path, "x");
        index.Scan();
        Assert.AreNotEqual(other.VariantId, index.FileAt().VariantId);
    }

    [TestMethod]
    public void OfflineFileAndFolderRenamesKeepVariantsAndAnalysisAtNewPlaces()
    {
        using var index = new Index();
        var dir = index.Temp.Create(@"Видео\Сезон");
        var path = Path.Combine(dir, "03.mkv");
        File.WriteAllText(path, "episode");
        index.Cache(index.Scan());
        LibraryEntry Read() => index.FileAt(directory: index.Library.Browse(1)!.Children.Single().Id);
        var first = Read();
        File.Move(path, Path.Combine(dir, "Орбита.S01E03.mkv"));
        index.Restart();
        index.Scan();
        var second = Read();
        Assert.AreNotEqual(first.Id, second.Id);
        Assert.AreEqual(first.AssetId, second.AssetId);
        Assert.AreEqual(first.VariantId, second.VariantId);
        Assert.IsNotNull(second.Video);

        Directory.Move(dir, dir + " 1");
        index.Restart();
        var scan = index.Scan();
        var third = Read();
        Assert.AreNotEqual(second.Id, third.Id);
        Assert.AreEqual(first.AssetId, third.AssetId);
        Assert.AreEqual(first.VariantId, third.VariantId);
        Assert.IsEmpty(index.Library.PendingVideos(1, scan, default).Files);
        Assert.IsNotNull(third.Video);
        Assert.IsTrue(index.Library.Browse(1, index.Library.Browse(1)!.Children.Single().Id, third.Id)!
            .Children.Single().Tracks is { Audio.Length: 3 });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void GrowthWhileRenamingNeedsBothPhysicalEvidenceAndMatchingNames(bool paired)
    {
        using var index = new Index();
        var path = Path.Combine(index.Temp.Create(@"Видео\A"), "03.mkv");
        File.WriteAllText(path, "old");
        index.Cache(index.Scan());
        LibraryEntry Read() => index.FileAt(directory: index.Library.Browse(1)!.Children.Single().Id);
        var first = Read();
        File.AppendAllText(path, "more");
        Directory.Move(Path.GetDirectoryName(path)!, Path.Combine(index.Root, "B"));
        index.Scan(changes: paired ? new ScanChanges(["A", "B"], new() { ["B"] = "A" }) : null);
        var current = Read();
        Assert.AreEqual(paired, current.VariantId == first.VariantId);
        Assert.IsNull(current.Video);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void MoveAcrossRootsWorksInEitherOrderAndCopyIsIndependent(bool destinationFirst)
    {
        using var index = new Index();
        var target = index.Temp.Create("Архив");
        Assert.IsNull(index.Store.Add(target));
        var path = Path.Combine(index.Root, "a.mkv");
        var moved = Path.Combine(target, "b.mkv");
        File.WriteAllText(path, "one");
        index.Cache(index.Scan());
        var first = index.FileAt();
        File.Move(path, moved);
        index.Restart();
        index.Scan(destinationFirst ? 2 : 1);
        index.Scan(destinationFirst ? 1 : 2);
        Assert.IsEmpty(index.Library.Browse(1)!.Children);
        var current = index.FileAt(2);
        Assert.AreEqual(first.AssetId, current.AssetId);
        Assert.AreEqual(first.VariantId, current.VariantId);
        Assert.IsNotNull(current.Video);

        File.Copy(moved, path);
        index.Scan();
        Assert.AreNotEqual(first.AssetId, index.FileAt().AssetId);
        Assert.AreNotEqual(first.VariantId, index.FileAt().VariantId);
        Assert.IsNull(index.FileAt().Video);
        Assert.AreEqual(current, index.FileAt(2));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void VolumeChangeOrMissingFileIdRulesOutMoveEvenWithWatcherPair(bool noId)
    {
        using var index = new Index();
        var volume = 10L;
        index.Identify = item => new(item.CreationTimeUtc.Ticks, volume, noId ? null : "same");
        var path = Path.Combine(index.Root, "a.mkv");
        File.WriteAllText(path, "one");
        index.Cache(index.Scan());
        var first = index.FileAt();
        index.Scan();
        Assert.AreEqual(first, index.FileAt());
        File.Move(path, Path.Combine(index.Root, "b.mkv"));
        if (!noId)
            volume++;
        index.Scan(changes: new(["a.mkv", "b.mkv"], new() { ["B.MKV"] = "A.MKV" }));
        Assert.AreNotEqual(first.AssetId, index.FileAt().AssetId);
        Assert.AreNotEqual(first.VariantId, index.FileAt().VariantId);
        Assert.IsNull(index.FileAt().Video);
    }

    [TestMethod]
    public void IdentityFirstAvailableAfterPublicationEnrichesTheSameVariantWithoutAuthorizingMovesByName()
    {
        using var index = new Index();
        File.WriteAllText(Path.Combine(index.Root, "пусто.mkv"), "1");
        index.Identify = item => new(item.CreationTimeUtc.Ticks, null, null);
        index.Scan();
        var first = index.FileAt();
        Assert.IsNotNull(first.VariantId);
        index.Identify = null;
        index.Scan();
        Assert.AreEqual(first, index.FileAt());
        File.Move(Path.Combine(index.Root, first.Name), Path.Combine(index.Root, "01.mkv"));
        index.Scan();
        Assert.AreEqual(first.VariantId, index.FileAt().VariantId);
    }

    [TestMethod]
    public void DiskSwapAtSameLetterAndRecycledIdDoNotCarryProgress()
    {
        using var index = new Index();
        var stamp = new FileStamp(123, 10, "id");
        index.Identify = _ => stamp;
        File.WriteAllText(Path.Combine(index.Root, "a.mkv"), "same");
        index.Cache(index.Scan());
        var first = index.FileAt();
        stamp = stamp with { Volume = 11 };
        index.Scan();
        var second = index.FileAt();
        Assert.AreNotEqual(first.AssetId, second.AssetId);
        Assert.IsNull(second.Video);
        stamp = stamp with { CreatedUtc = 124 };
        index.Scan();
        Assert.AreNotEqual(second.VariantId, index.FileAt().VariantId);
        stamp = new FileStamp(123, 10, "id");
        index.Scan();
        Assert.AreEqual(first.VariantId, index.FileAt().VariantId);
    }

    [TestMethod]
    public void ConfirmedAbsenceKeepsHistoryButRequiresProofBeforeRestoring()
    {
        using var index = new Index();
        var path = Path.Combine(index.Root, "файл.mkv");
        var outside = Path.Combine(index.Temp.Create("Вне"), "скрыт");
        File.WriteAllText(path, "one");
        index.Cache(index.Scan());
        var first = index.FileAt();
        File.Move(path, outside);
        index.Scan();
        Assert.IsEmpty(index.Library.Browse(1)!.Children);
        index.Restart();
        File.Move(outside, path);
        index.Scan();
        Assert.AreEqual(first, index.FileAt());
        File.Move(path, outside);
        index.Scan();
        File.Copy(outside, path);
        index.Scan();
        Assert.AreEqual(first.Id, index.FileAt().Id);
        Assert.AreNotEqual(first.VariantId, index.FileAt().VariantId);
    }

    [TestMethod]
    public void HardLinksShareOnlyTheVerifiedFileAndChangingOnePathSplitsThem()
    {
        using var index = new Index();
        var path = Path.Combine(index.Root, "первое.mkv");
        var link = Path.Combine(index.Root, "второе.mkv");
        File.WriteAllText(path, "old");
        Assert.IsTrue(CreateHardLink(link, path, IntPtr.Zero));
        index.Scan();
        var original = index.Library.Browse(1)!.Children;
        Assert.AreEqual(2, original.Count);
        Assert.AreEqual(original[0].VariantId, original[1].VariantId);
        Assert.AreEqual(original[0].AssetId, original[1].AssetId);
        index.Restart();
        var third = Path.Combine(index.Root, "третье.mkv");
        Assert.IsTrue(CreateHardLink(third, path, IntPtr.Zero));
        index.Scan(changes: new(["третье.mkv"], []));
        Assert.AreEqual(1, index.Library.Browse(1)!.Children.Select(x => x.VariantId).Distinct().Count());
        File.Delete(link);
        File.Copy(path, link);
        index.Scan();
        Assert.AreEqual(2, index.Library.Browse(1)!.Children.Select(x => x.VariantId).Distinct().Count());
    }

    [TestMethod]
    public void ConflictingAccessibleNameOrAmbiguousHistoricalObjectBlocksReuse()
    {
        using var index = new Index();
        index.Identify = _ => new FileStamp(123, 10, "duplicate");
        var path = Path.Combine(index.Root, "a.mkv");
        var copy = Path.Combine(index.Root, "b.mkv");
        File.WriteAllText(path, "one");
        index.Scan();
        File.Copy(path, copy);
        index.Scan();
        var variants = index.Library.Browse(1)!.Children.Select(e => e.VariantId).ToArray();
        Assert.AreNotEqual(variants[0], variants[1]);
        File.Delete(copy);
        File.Move(path, Path.Combine(index.Root, "c.mkv"));
        index.Scan();
        Assert.DoesNotContain(index.FileAt().VariantId, variants);
    }

    [TestMethod]
    public void InterruptedAndPartiallyReadBranchesKeepBindingsAndDoNotAuthorizeTransfer()
    {
        using var index = new Index();
        var branch = index.Temp.Create(@"Видео\A");
        var path = Path.Combine(branch, "a.mkv");
        File.WriteAllText(path, "one");
        index.Cache(index.Scan());
        var id = index.Library.Browse(1)!.Children.Single().Id;
        var first = index.FileAt(directory: id);
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            index.Scan(report: _ => cancel.Cancel(), token: cancel.Token));
        Assert.AreEqual(first, index.FileAt(directory: id));

        var other = index.Temp.Create(@"Видео\B");
        index.Scan(report: status =>
        {
            if (status.Folders == 1 && Directory.Exists(branch))
            {
                File.Move(path, Path.Combine(other, "a.mkv"));
                Directory.Move(branch, branch + "-offline");
            }
        });
        Assert.AreEqual(ScanState.Partial, index.Library.Results()[1].State);
        Assert.AreEqual(first, index.FileAt(directory: id));
        var found = index.FileAt(directory: index.Library.Browse(1)!.Children.Single(e => e.Name == "B").Id);
        Assert.AreNotEqual(first.VariantId, found.VariantId);
        Assert.IsNull(found.Video);
    }

    [TestMethod]
    public void InaccessibleRootIsNotProofOfMoveAndOnlyReturningRootIsRefreshed()
    {
        using var index = new Index();
        var target = index.Temp.Create("Архив");
        Assert.IsNull(index.Store.Add(target));
        var path = Path.Combine(index.Root, "файл.mkv");
        File.WriteAllText(path, "one");
        index.Scan();
        var first = index.FileAt();
        // Даже при совпадении физических признаков отключённый корень
        // не даёт разрешения считать прежнее место свободным.
        File.Move(path, Path.Combine(target, first.Name));
        Directory.Move(index.Root, index.Root + "-offline");
        Directory.Move(target, target + "-offline");
        index.Scan();
        index.Scan(2);
        Assert.IsTrue(index.Library.Results().Values.All(x => x.State == ScanState.Unavailable));
        Directory.Move(target + "-offline", target);
        index.Scan(2);
        Assert.AreNotEqual(first.VariantId, index.FileAt(2).VariantId);
        Assert.AreEqual(first, index.FileAt());
        Assert.AreEqual(ScanState.Unavailable, index.Library.Results()[1].State);
        index.Store.SetEnabled(1, false);
        Assert.IsNull(index.Library.Browse(1));
        index.Restart();
        index.Store.SetEnabled(1, true);
        Assert.AreEqual(first, index.FileAt());
    }
}
