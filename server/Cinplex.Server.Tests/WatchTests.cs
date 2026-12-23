using Cinplex.Server.Library;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class WatchTests
{
    private static LibraryEntry FileEntry(Index index, int root = 1) =>
        index.Library.Browse(root)!.Children.Single(e => e.Kind == EntryKind.Video);

    private static void Devices(Index index) => index.Sql("""
        INSERT INTO home_devices(name, approved_utc, token_hash)
        VALUES ('TV', 1, randomblob(32)), ('TV 2', 2, randomblob(32))
        """);

    private static WatchSession Start(Index index, long variant, long device = 1)
    {
        using var video = index.Library.OpenVideo(variant);
        Assert.IsNotNull(video);
        return index.Library.StartWatching(variant, video.Version, device)!;
    }

    [TestMethod]
    [DataRow(3_300_000L, 2_804_999L, false)]
    [DataRow(3_300_000L, 2_805_000L, true)]
    [DataRow(3_600_000L, 3_239_999L, false)]
    [DataRow(3_600_000L, 3_240_000L, true)]
    [DataRow(7_200_000L, 6_480_000L, true)]
    [DataRow(21_600_000L, 19_440_000L, true)]
    [DataRow(0L, 1_000_000L, false)]
    public void ThresholdOnlyOnExit(long duration, long position, bool watched)
    {
        using var index = new Index();
        Devices(index);
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var id = FileEntry(index).VariantId!.Value;
        var session = Start(index, id);
        Assert.IsNull(FileEntry(index).Progress);
        var update = new WatchUpdate(session.SessionId, 1, position, duration, WatchEvent.Save);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1, update));
        Assert.IsFalse(index.Movie.Sources.Single().Entry.Progress!.Watched);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1, update with { Sequence = 2, Event = WatchEvent.Exit }));
        var state = FileEntry(index).Progress!;
        Assert.AreEqual(watched, state.Watched);
        Assert.AreEqual(watched ? 0L : position, state.PositionMs);
        Assert.AreEqual(state, index.Movie.Sources.Single().Entry.Progress);
        Assert.AreEqual(state, index.Library.ClientVideo(1, FileEntry(index).Id)!.Progress);
        Assert.AreEqual(state.PositionMs, Start(index, id).PositionMs);
    }

    [TestMethod]
    public void RewatchGracePeriodThenNewProgressAndInterruptedStop()
    {
        using var index = new Index();
        Devices(index);
        index.Add(1, "00017.mkv");
        index.Scan(1);
        var id = FileEntry(index).VariantId!.Value;
        WatchResult Finish(long ms, WatchEvent kind) => index.Library.ReportWatching(id, 1,
            new(Start(index, id).SessionId, 1, ms, 0, kind));
        Assert.AreEqual(WatchResult.Unchanged, Finish(29_999, WatchEvent.Exit));
        Assert.IsNull(FileEntry(index).Progress);
        Assert.AreEqual(WatchResult.Saved, Finish(50_000, WatchEvent.Ended));
        var watched = FileEntry(index).Progress!;
        Assert.IsTrue(watched.Watched);
        Assert.AreEqual(WatchResult.Unchanged, Finish(29_999, WatchEvent.Exit));
        Assert.AreEqual(watched, FileEntry(index).Progress);
        var session = Start(index, id);
        Assert.AreEqual(0L, session.PositionMs);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1,
            new(session.SessionId, 1, 30_000, 31_000, WatchEvent.Stop)));
        Assert.IsFalse(FileEntry(index).Progress!.Watched);
        Assert.AreEqual(30_000L, FileEntry(index).Progress!.PositionMs);
        Assert.AreEqual(WatchResult.Saved, Finish(10_000, WatchEvent.Ended));
        Assert.IsTrue(FileEntry(index).Progress!.Watched);
    }

    [TestMethod]
    public void RemovingWatchedIsSharedWithTreeAndDoesNotEraseANewResumePoint()
    {
        using var index = new Index();
        Devices(index);
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var id = FileEntry(index).VariantId!.Value;
        var ended = new WatchUpdate(Start(index, id).SessionId, 1, 0, 0, WatchEvent.Ended);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1, ended));
        var clear = ended with { SessionId = Start(index, id).SessionId, Event = WatchEvent.Unwatched };
        Assert.IsFalse((clear with { PositionMs = 30_000 }).Valid);
        Assert.IsFalse((clear with { DurationMs = 60_000 }).Valid);
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 2, clear));
        Assert.IsTrue(index.Movie.Sources.Single().Entry.Progress!.Watched);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1, clear));
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, clear with { Sequence = 2 }));
        index.Restart();
        Assert.IsNull(index.Movie.Sources.Single().Entry.Progress);
        Assert.IsNull(FileEntry(index).Progress);
        Assert.IsEmpty(index.Library.ContinueWatching());
        var rewatch = Start(index, id, 2);
        Assert.AreEqual(0L, rewatch.PositionMs);
        var point = new WatchUpdate(rewatch.SessionId, 1, 45_000, 0, WatchEvent.Save);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 2, point));
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, clear));
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 2,
            clear with { SessionId = rewatch.SessionId, Sequence = 2 }));
        Assert.AreEqual(45_000L, index.Library.ContinueWatching().Single().Progress!.PositionMs);
    }

    [TestMethod]
    public void MigrationRestartReorderSeekBackAndSecondDevice()
    {
        using var index = new Index();
        Devices(index);
        index.Add(1, "00017.mkv");
        index.Scan(1);
        var id = FileEntry(index).VariantId!.Value;
        index.Sql("DROP TABLE watch_progress");
        index.Restart();
        var first = Start(index, id);
        var old = new WatchUpdate(first.SessionId, 1, 1_200_000, 0, WatchEvent.Save);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1, old));
        index.Restart();
        var rewind = old with { Sequence = 3, PositionMs = 42_000 };
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1, rewind));
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, rewind));
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, old with { Sequence = 2 }));
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 2, old with { Sequence = 4 }));
        var second = Start(index, id, 2);
        Assert.AreEqual(42_000L, second.PositionMs);
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, old with { Sequence = 5 }));
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 2,
            old with { SessionId = second.SessionId, Event = WatchEvent.Ended }));
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 2,
            rewind with { SessionId = second.SessionId }));
        Assert.IsTrue(FileEntry(index).Progress!.Watched);
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM watch_progress"));
        Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public void RenameRecognitionCopiesSourceOutageRevisionAndReplacement()
    {
        using var index = new Index();
        Devices(index);
        var original = index.Add(1, "00017.mkv");
        index.Scan(1);
        var id = FileEntry(index).VariantId!.Value;
        var start = Start(index, id);
        var save = new WatchUpdate(start.SessionId, 1, 50_000, 0, WatchEvent.Save);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1, save));
        Assert.AreEqual("video", index.Library.ContinueWatching().Single().Kind);
        var renamed = Path.Combine(index.Root(1), "Маяк.2019.mkv");
        File.Move(original, renamed);
        index.Scan(1);
        var movie = index.Library.ContinueWatching().Single();
        Assert.AreEqual("movie", movie.Kind);
        Assert.AreEqual(id, movie.VariantId);
        Assert.AreEqual(index.Movie.Title.Id, movie.TitleId);
        Assert.AreEqual(50_000L, movie.Progress!.PositionMs);
        index.Add(2, "Маяк.2019.mp4");
        index.Scan(2);
        index.Scan(1);
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, save with { Sequence = 2 }));
        var sources = index.Movie.Sources;
        Assert.AreEqual(50_000L, sources.Single(s => s.Variant == id).Entry.Progress!.PositionMs);
        Assert.IsNull(sources.Single(s => s.Variant != id).Entry.Progress);
        var next = Start(index, id);
        File.AppendAllText(renamed, "more");
        index.Scan(1);
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, save with { SessionId = next.SessionId }));
        Assert.AreEqual(id, FileEntry(index).VariantId);
        var current = Start(index, id);
        index.Store.SetEnabled(1, false);
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, save with { SessionId = current.SessionId }));
        index.Store.SetEnabled(1, true);
        index.Scan(1);
        Assert.AreEqual(50_000L, Start(index, id).PositionMs);
        File.Move(renamed, renamed + ".old");
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        Assert.AreNotEqual(id, FileEntry(index).VariantId);
        Assert.IsNull(FileEntry(index).Progress);
    }

    [TestMethod]
    public void MkvDownloadKeepsSessionAcrossIndexUpdatesAndRejectsReplacement()
    {
        using var index = new Index();
        Devices(index);
        const string name = "Маяк.2019.mkv";
        var path = index.Add(1, name);
        File.WriteAllBytes(path, []);
        index.Scan(1);
        var variant = FileEntry(index).VariantId!.Value;
        using var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        writer.SetLength(65536);
        writer.Position = 65535;
        writer.WriteByte(1);
        writer.Flush();
        Assert.IsNull(index.Library.OpenVideo(variant));
        writer.Position = 0;
        writer.Write([0x1A, 0x45, 0xDF, 0xA3]);
        writer.Flush();
        using var opened = index.Library.OpenVideo(variant);
        Assert.IsNotNull(opened);
        Assert.IsNotNull(opened.Version.Download);
        index.Scan(1);
        var session = index.Library.StartWatching(variant, opened.Version, 1)!;
        var point = new WatchUpdate(session.SessionId, 1, 45_000, 120_000, WatchEvent.Save);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(variant, 1, point));
        writer.Position = 4096;
        writer.Write(new byte[61440]);
        writer.Dispose();
        var changes = new ScanChanges([name], []);
        changes.Writes[name] = DateTime.UtcNow;
        new MediaScanner(index.Library).Scan(index.Store.List()[0], _ => { }, default, changes);
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(variant, 1, point with { Sequence = 2, PositionMs = 60_000 }));
        Assert.AreEqual(variant, FileEntry(index).VariantId);
        Assert.AreEqual(60_000L, FileEntry(index).Progress!.PositionMs);
        Assert.AreEqual(FileEntry(index).Progress, index.Movie.Sources.Single().Entry.Progress);
        Assert.AreEqual(60_000L, index.Library.ContinueWatching().Single().Progress!.PositionMs);
        File.Move(path, path + ".old");
        File.Copy(path + ".old", path);
        Assert.IsNull(index.Library.OpenVideo(variant, opened.Version));
        index.Scan(1);
        Assert.AreNotEqual(variant, FileEntry(index).VariantId);
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(variant, 1, point with { Sequence = 3 }));
        Assert.IsNull(FileEntry(index).Progress);
    }

    [TestMethod]
    public void EpisodesInOneFileShareProgress()
    {
        using var index = new Index();
        Devices(index);
        index.Add(1, "Орбита.S01E01-E03.mkv");
        index.Scan(1);
        var id = FileEntry(index).VariantId!.Value;
        var start = Start(index, id);
        index.Library.ReportWatching(id, 1, new(start.SessionId, 1, 55_000, 0, WatchEvent.Save));
        var series = index.Show.Sources;
        Assert.AreEqual(3, series.Count);
        Assert.IsTrue(series.All(item => item.Entry.Progress == FileEntry(index).Progress));
        Assert.AreEqual(55_000L, series[0].Entry.Progress!.PositionMs);
        Assert.AreEqual(1, index.Library.ContinueWatching().Single().Season);
        index.Library.ReportWatching(id, 1, new(start.SessionId, 2, 0, 0, WatchEvent.Ended));
        Assert.IsEmpty(index.Library.ContinueWatching());
    }

    [TestMethod]
    public void OneItemPerStartedSeasonAndReturnAfterNewEpisode()
    {
        using var index = new Index();
        Devices(index);
        index.Add(1, "Орбита.S01E01.mkv");
        index.Add(1, "Орбита.S01E02.mkv");
        index.Add(1, "Орбита.S02E01.mkv");
        index.Add(2, "Орбита.S01E01.mkv");
        index.Scan(1);
        index.Scan(2);
        var library = index.Library;
        CatalogSource Episode(int number, int season = 1) =>
            index.Show.Sources.Single(s => s.SourceId == 1 && s.Season == season && s.Episode == number);
        void Watch(CatalogSource item, WatchEvent action)
        {
            var start = Start(index, item.Variant);
            Assert.AreEqual(WatchResult.Saved, library.ReportWatching(item.Variant, 1, new(start.SessionId, 1, 40_000, 0, action)));
        }
        SeasonProgress Progress() => SeasonProgress.From(index.Show.Sources.Where(s => s.Season == 1)
            .Select(s => new EpisodePoint(s.EpisodeId!.Value, s.Episode!.Value, s.Entry.Progress)));
        Assert.IsEmpty(library.ContinueWatching());
        Assert.AreEqual(Episode(1).EpisodeId, Progress().FocusEpisodeId);
        Watch(Episode(1), WatchEvent.Save);
        Assert.AreEqual(1, library.ContinueWatching().Single().Season);
        Assert.AreEqual(Episode(1).EpisodeId, Progress().FocusEpisodeId);
        Watch(Episode(1), WatchEvent.Ended);
        Assert.AreEqual(1, library.ContinueWatching().Single().Season);
        Assert.AreEqual(Episode(2).EpisodeId, Progress().FocusEpisodeId);
        Watch(Episode(2), WatchEvent.Save);
        Watch(Episode(1, 2), WatchEvent.Save);
        Assert.HasCount(2, library.ContinueWatching());
        Watch(Episode(2), WatchEvent.Ended);
        Assert.AreEqual(2, library.ContinueWatching().Single().Season);
        Assert.AreEqual(Episode(1).EpisodeId, Progress().FocusEpisodeId);
        index.Add(1, "Орбита.S01E04.mkv");
        index.Scan(1);
        index.Restart();
        Assert.HasCount(2, index.Library.ContinueWatching());
        Assert.AreEqual(Episode(4).EpisodeId, Progress().FocusEpisodeId);
    }
}
