using Cinplex.Server.BluRay;
using Cinplex.Server.Library;
using Cinplex.Server.Pages;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class BluRayTests
{
    private const uint Minute = 60 * 45_000;

    [TestMethod]
    public void WholeClipNeedsMatchingSequenceEvenWhenOnlyOneFileIsUsed()
    {
        using var folders = new TestFolders();
        var disc = new TestDisc(folders.Create("Диск"));
        disc.Stream("00010");
        disc.Stream("00999", 1024);
        disc.Write("00020", ("00999", 0, Minute));
        var path = disc.Write("00800", ("00010", 2 * Minute, 122 * Minute));
        var original = File.ReadAllBytes(path);
        var date = File.GetLastWriteTimeUtc(path);
        var film = Analyze(disc);
        Assert.AreEqual("00800", film.Automatic);
        Assert.AreEqual(ClipExtent.Unknown, film.Playlists[0].Items.Single().Extent);
        disc.ClipInfo("00010", 2 * Minute, 122 * Minute);
        var single = Analyze(disc).Playlists[0];
        Assert.AreEqual(ClipExtent.Whole, single.Items.Single().Extent);
        Assert.AreEqual(120L * Minute, single.Duration);
        disc.ClipInfo("00010", Minute, 123 * Minute);
        Assert.AreEqual(ClipExtent.Part, Analyze(disc).Playlists[0].Items.Single().Extent);
        disc.ClipInfo("00010", Minute, 120 * Minute);
        var mismatch = Analyze(disc);
        Assert.IsNull(mismatch.Automatic);
        Assert.AreEqual(PlaylistIssue.OutsideClip, mismatch.Playlists.Single(p => p.Number == "00800").Issue);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        Assert.AreEqual(date, File.GetLastWriteTimeUtc(path));
    }

    [TestMethod]
    public void OrderedIntervalsUseUnsignedTimestampsAndRoundOnlyAfterSumming()
    {
        var data = TestDisc.Mpls(("00091", 3_900_000_000, 4_000_000_020),
            ("00007", 0, 100_000_020), ("00091", Minute, 2 * Minute));
        "0300"u8.CopyTo(data.AsSpan(4));
        var playlist = NavigationReader.ReadPlaylist("00800", data);
        CollectionAssert.AreEqual(new[] { "00091", "00007", "00091" }, playlist.Items.Select(i => i.Clip).ToArray());
        Assert.AreEqual(3_900_000_000u, playlist.Items[0].In);
        Assert.AreEqual(5, playlist.Items[1].Connection);
        Assert.AreEqual(202_700_040L, playlist.Duration);
        Assert.AreEqual("01:15:04.445", VideosModel.Timestamp(playlist.Duration));
        Assert.AreEqual(3, playlist.Chapters);
        CollectionAssert.AreEqual(new long[] { 0, 100_000_020, 200_000_040 }, playlist.ChapterMarks);
        Assert.IsFalse(playlist.HasOverlaps());
        Assert.AreEqual("00800", DiscAnalysis.Choose([playlist]).Automatic);
    }

    [TestMethod]
    public void FinalMarkIsKeptButNotCountedAsAnotherChapter()
    {
        var data = TestDisc.Mpls(("00002", 10 * Minute, 110 * Minute), ("00003", Minute, Minute + 13_500));
        var playlist = NavigationReader.ReadPlaylist("00000", data);
        Assert.AreEqual(1, playlist.Chapters);
        CollectionAssert.AreEqual(new long[] { 0, 100L * Minute }, playlist.ChapterMarks);
        Assert.AreEqual(100L * Minute + 13_500, playlist.Duration);
        var shortClip = NavigationReader.ReadPlaylist("00001", TestDisc.Mpls(("00001", 0, 13_500)));
        Assert.AreEqual(1, shortClip.Chapters);
    }

    [TestMethod]
    public void SameTimelineIsNotAnotherEditionButReorderingOrTrimmingIs()
    {
        using var folders = new TestFolders();
        var disc = new TestDisc(folders.Create("Диск"));
        disc.Stream("00001");
        disc.Stream("00002");
        disc.Write("00801", ("00002", 0, 60 * Minute), ("00001", 0, 45 * Minute));
        disc.Write("00800", ("00002", 0, 60 * Minute), ("00001", 0, 45 * Minute));
        Assert.AreEqual("00800", Analyze(disc).Automatic);
        disc.Write("00802", ("00001", 0, 45 * Minute), ("00002", 0, 60 * Minute));
        Assert.AreEqual(SelectionReason.Ambiguous, Analyze(disc).Reason);
        disc.Write("00802", ("00002", Minute, 61 * Minute), ("00001", 0, 45 * Minute));
        Assert.AreEqual(SelectionReason.Ambiguous, Analyze(disc).Reason);
        disc.Write("00802", ("00001", 0, 45 * Minute), ("00001", 0, 65 * Minute));
        Assert.AreEqual(SelectionReason.Repeated, Analyze(disc).Reason);
        Assert.IsNull(Analyze(disc).Automatic);
    }

    [TestMethod]
    public void IncompleteLongPlaylistDoesNotTurnBonusIntoFilm()
    {
        using var folders = new TestFolders();
        var disc = new TestDisc(folders.Create("Диск"));
        Assert.AreEqual(SelectionReason.Empty, Analyze(disc).Reason);
        disc.Stream("00003");
        disc.Write("00000", ("00003", 0, 2 * Minute));
        Assert.AreEqual(SelectionReason.Short, Analyze(disc).Reason);
        disc.Write("00001", ("00003", 0, 40 * Minute));
        disc.Write("00002", ("00003", 0, 40 * Minute), ("00004", 0, 70 * Minute));
        File.WriteAllBytes(Path.Combine(disc.Playlists, "00005.mpls"), [0]);
        var result = Analyze(disc);
        Assert.AreEqual(SelectionReason.Incomplete, result.Reason);
        Assert.IsNull(result.Automatic);
        Assert.AreEqual(4, result.Playlists.Length);
        var missing = result.Playlists.Single(p => p.Number == "00002");
        Assert.AreEqual(PlaylistIssue.MissingClip, missing.Issue);
        Assert.AreEqual(ClipExtent.Missing, missing.Items[1].Extent);
        Assert.AreEqual(PlaylistIssue.Invalid, result.Playlists.Single(p => p.Number == "00005").Issue);
    }

    [TestMethod]
    public void MalformedLengthsIdentifiersAndIntervalsCannotEscapeBlocks()
    {
        var valid = TestDisc.Mpls(("00011", 100, 200));
        for (var length = 0; length < valid.Length; length++)
            Assert.ThrowsExactly<InvalidDataException>(() => NavigationReader.ReadPlaylist("00001", valid[..length]));
        foreach (var index in new[] { 0, 4, 8, 12, 40, 64, 70, 74, 76, 81, 108, 112, 124, 134, 140, 144 })
        {
            var data = valid.ToArray();
            data[index] = 0xff;
            Assert.ThrowsExactly<InvalidDataException>(() => NavigationReader.ReadPlaylist("00001", data));
        }
        Assert.ThrowsExactly<InvalidDataException>(() =>
            NavigationReader.ReadPlaylist("00001", TestDisc.Mpls(("../01", 0, 10))));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            NavigationReader.ReadPlaylist("00001", TestDisc.Mpls(("00001", 11, 10))));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            NavigationReader.ReadPlaylist("00001", TestDisc.Mpls(("00001", 10, 10))));
    }

    [TestMethod]
    public void InterruptedOrPartialScanKeepsDiscUntilStructureIsActuallyGone()
    {
        using var folders = new TestFolders();
        var disc = new TestDisc(folders.Create("Фильм"));
        disc.Stream("00001");
        disc.Write("00001", ("00001", Minute, 101 * Minute));
        var store = new FolderStore(folders.Data);
        Assert.IsNull(store.Add(disc.Root));
        var source = store.List().Single();
        var library = new LibraryStore(store);
        var scanner = new MediaScanner(library);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var original = library.Browse(source.Id)!.Trail.Single();
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            scanner.Scan(source, _ => cancel.Cancel(), cancel.Token));
        Assert.AreEqual("00001", library.Browse(source.Id)!.Disc?.Main?.Number);
        scanner.Scan(source, status =>
        {
            if (status.Folders == 1 && Directory.Exists(disc.Bdmv))
                Directory.Move(disc.Bdmv, disc.Bdmv + "-offline");
        }, CancellationToken.None);
        Assert.AreEqual(ScanState.Partial, library.Results()[source.Id].State);
        Assert.AreEqual("00001", library.Browse(source.Id)!.Disc?.Main?.Number);
        Directory.CreateDirectory(disc.Bdmv);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var tree = library.Browse(source.Id)!;
        Assert.AreEqual(original.Id, tree.Trail.Single().Id);
        Assert.AreEqual(EntryKind.Folder, tree.Trail.Single().Kind);
        Assert.IsNull(tree.Disc);
    }

    [TestMethod]
    public void NonZeroClockSubPathAndDamagedSidecarsDoNotChangePlaylistTime()
    {
        using var folders = new TestFolders();
        var disc = new TestDisc(folders.Create("Диск"));
        disc.Stream("00001");
        var data = TestDisc.Mpls(("00001", Minute, 101 * Minute));
        data[87] = 3;
        data[73] = 1;
        data[15] += 10;
        data[67] += 10;
        var path = Path.Combine(disc.Playlists, "00100.mpls");
        File.WriteAllBytes(path, [.. data[..140], 0, 0, 0, 6, 0, 4, 0, 0, 0, 0, .. data[140..]]);
        disc.ClipInfo("00001", Minute, 101 * Minute, 3);
        var playlist = Analyze(disc).Playlists.Single();
        Assert.AreEqual(100L * Minute, playlist.Duration);
        Assert.AreEqual(ClipExtent.Whole, playlist.Items.Single().Extent);
        disc.ClipInfo("00001", Minute, 101 * Minute, 2);
        Assert.AreEqual(PlaylistIssue.OutsideClip, Analyze(disc).Playlists.Single().Issue);
        File.WriteAllBytes(Path.Combine(disc.Info, "00001.clpi"), [0]);
        Assert.AreEqual(ClipExtent.Unknown, Analyze(disc).Playlists.Single().Items.Single().Extent);
        File.WriteAllBytes(Path.Combine(disc.Playlists, "00101.mpls"), [0]);
        Assert.AreEqual(SelectionReason.Incomplete, Analyze(disc).Reason);
        Assert.AreEqual(100L * Minute, Analyze(disc).Playlists.First().Duration);
    }

    [TestMethod]
    public void AlternateAngleDoesNotExtendTimelineAndNonSequentialPlaybackIsFlagged()
    {
        var data = TestDisc.Mpls(("00001", 0, 90 * Minute));
        data[45] = 2;
        Assert.AreEqual(PlaylistIssue.Unsupported, NavigationReader.ReadPlaylist("00010", data).Issue);
        data[45] = 1;
        data[105] = 2;
        Assert.AreEqual(PlaylistIssue.Unsupported, NavigationReader.ReadPlaylist("00010", data).Issue);
        data[105] = 0;
        data[112] = 0;
        Assert.AreEqual(PlaylistIssue.NoVideo, NavigationReader.ReadPlaylist("00010", data).Issue);
        data[112] = 1;
        byte[] alternative = [2, 0, .. "00002M2TS"u8, 0];
        byte[] angles = [.. data[..108], .. alternative, .. data[108..]];
        angles[15] += 12;
        angles[67] += 12;
        angles[75] += 12;
        angles[86] |= 16;
        var playlist = NavigationReader.ReadPlaylist("00010", angles);
        Assert.IsTrue(playlist.MultiAngle);
        Assert.AreEqual(90L * Minute, playlist.Duration);
        Assert.AreEqual("00001", playlist.Items.Single().Clip);
        Assert.AreEqual(SelectionReason.MultiAngle, DiscAnalysis.Choose([playlist]).Reason);
    }

    [TestMethod]
    public void UpgradeRescanAndOfflineKeepTreeAndManualChoiceWithoutSilentlySwitchingVersions()
    {
        using var folders = new TestFolders();
        var root = folders.Create("Видео");
        var disc = new TestDisc(folders.Create(@"Видео\Кино"));
        File.WriteAllText(Path.Combine(root, "Эпизод.mkv"), "video");
        disc.Stream("00001");
        disc.Stream("00002");
        disc.Write("00800", ("00002", 0, 60 * Minute), ("00001", 0, 50 * Minute));
        disc.Write("00801", ("00002", 0, 60 * Minute));
        var store = new FolderStore(folders.Data);
        Assert.IsNull(store.Add(root));
        var source = store.List().Single();
        var library = new LibraryStore(store);
        void Scan() => new MediaScanner(library).Scan(source, _ => { }, CancellationToken.None);
        Scan();
        var original = library.Browse(source.Id)!.Children.ToArray();
        var id = original.Single(entry => entry.Kind == EntryKind.BluRay).Id;
        var previousStatus = library.Results()[source.Id];
        using (var db = store.Open())
        using (var command = db.CreateCommand())
        {
            // Схема предыдущей сборки без таблицы плейлистов.
            command.CommandText = "DROP TABLE bluray_discs";
            command.ExecuteNonQuery();
        }
        library = new LibraryStore(new FolderStore(folders.Data));
        Assert.AreEqual(previousStatus, library.Results()[source.Id]);
        CollectionAssert.AreEqual(original, library.Browse(source.Id)!.Children.ToArray());
        Assert.IsNull(library.Browse(source.Id, id)!.Disc);
        Scan();
        DiscDetails Read() => library.Browse(source.Id, id)!.Disc!;
        Assert.IsNull(Read().Main);
        var choice = Read().Analysis.Playlists.Single(p => p.Number == "00801");
        var key = choice.TimelineKey();
        Assert.IsFalse(library.SetPlaylist(source.Id + 1, id, choice.Number, key));
        Assert.IsTrue(library.SetPlaylist(source.Id, id, choice.Number, key));
        Scan();
        library = new LibraryStore(new FolderStore(folders.Data));
        Assert.AreEqual(choice.Number, Read().Main?.Number);
        Directory.Move(root, root + "-offline");
        Scan();
        Assert.AreEqual(ScanState.Unavailable, library.Results()[source.Id].State);
        Assert.AreEqual(choice.Number, Read().Main?.Number);
        Directory.Move(root + "-offline", root);
        store.SetEnabled(source.Id, false);
        Assert.IsFalse(library.SetPlaylist(source.Id, id, null, null));
        store.SetEnabled(source.Id, true);
        disc.Write("00801", ("00001", 0, 60 * Minute));
        Scan();
        Assert.IsNull(Read().Main);
        Assert.IsFalse(library.SetPlaylist(source.Id, id, choice.Number, key));
        File.Delete(Path.Combine(disc.Playlists, "00801.MPLS"));
        Scan();
        Assert.IsNull(Read().Main);
        Assert.AreEqual(choice.Number, Read().ManualNumber);
        Assert.IsTrue(library.SetPlaylist(source.Id, id, null, null));
        Assert.AreEqual("00800", Read().Main?.Number);
        Assert.AreEqual(2, Read().Main!.Items.Length);
        store.Remove(source.Id);
        using var verify = store.Open();
        using var count = verify.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM bluray_discs";
        Assert.AreEqual(0L, count.ExecuteScalar());
    }

    private static DiscAnalysis Analyze(TestDisc disc) =>
        DiscAnalyzer.Analyze(new DirectoryInfo(disc.Bdmv).EnumerateDirectories(), CancellationToken.None);
}
