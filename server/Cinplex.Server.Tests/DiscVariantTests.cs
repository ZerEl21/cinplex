using Cinplex.Server.BluRay;
using Cinplex.Server.Library;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class DiscVariantTests
{
    private const uint End = 120_000_000;

    private sealed class Index : IDisposable
    {
        internal readonly TestFolders Temp = new();
        internal TestDisc Disc { get; }
        internal readonly MediaFolder Source;
        internal LibraryStore Library;

        internal Index(bool direct = false)
        {
            Disc = new TestDisc(Temp.Create(@"Видео\Фильм"));
            Disc.Stream("00001");
            Disc.Write("00020", ("00001", 0, End));
            var store = new FolderStore(Temp.Data);
            Assert.IsNull(store.Add(direct ? Disc.Bdmv : Temp.Create("Видео")));
            Source = store.List().Single();
            Library = new(store);
        }

        internal void Scan(ScanChanges? changes = null) =>
            new MediaScanner(Library).Scan(Source, _ => { }, default, changes);

        internal LibraryEntry Movie => Library.Browse(1)!.Children.Single(e => e.Kind == EntryKind.BluRay);
        internal DiscDetails Details => Library.Browse(1, Movie.Id)!.Disc!;
        internal LibraryEntry Clip(string name = "00001")
        {
            var disc = Library.Browse(1)!.Trail.Single().Kind == EntryKind.BluRay ? Library.Browse(1)! :
                Library.Browse(1, Library.Browse(1, Movie.Id)!.Children.Single(e => e.Name == "bdmv").Id)!;
            var streams = disc.Children.Single(e => e.Name == "STREAM");
            return Library.Browse(1, streams.Id)!.Children.Single(e => e.Name == name + ".M2TS");
        }

        internal void Choose(string? number)
        {
            var choice = Details.Analysis.Playlists.SingleOrDefault(p => p.Number == number);
            Assert.IsTrue(Library.SetPlaylist(1, Movie.Id, number, choice?.TimelineKey()));
        }

        public void Dispose() => Temp.Dispose();
    }

    [TestMethod]
    public void EquivalentNumbersAndManualSwitchUseTimelineAndClipBindingsImmediately()
    {
        using var index = new Index();
        var disc = index.Disc;
        disc.Write("00021", ("00001", 0, End));
        disc.Stream("00002");
        disc.Write("00022", ("00002", 0, End / 2), ("00001", 0, End / 2));
        disc.ClipInfo("00001", 0, End);
        disc.ClipInfo("00002", 0, End / 2);
        index.Scan();
        Assert.IsNull(index.Movie.VariantId);
        Assert.IsNotNull(index.Movie.AssetId);
        index.Choose("00022");
        var composite = index.Movie.VariantId;
        Assert.IsNotNull(composite);
        Assert.AreNotEqual(index.Clip().VariantId, composite);
        Assert.AreNotEqual(index.Clip("00002").VariantId, composite);
        index.Choose("00020");
        var movie = index.Movie;
        Assert.AreNotEqual(movie.AssetId, index.Clip().AssetId);
        Assert.AreEqual(index.Clip().VariantId, movie.VariantId);
        Assert.AreEqual(movie, index.Library.Browse(1, movie.Id)!.Trail.Last());
        index.Choose("00021");
        Assert.AreEqual(movie.VariantId, index.Movie.VariantId);
        index.Choose(null);
        Assert.IsNull(index.Movie.VariantId);
        index.Choose("00022");
        Assert.AreEqual(composite, index.Movie.VariantId);
        var file = Path.Combine(disc.Playlists, "00022.MPLS");
        File.Delete(file);
        index.Scan();
        Assert.IsNull(index.Movie.VariantId);
        Assert.AreEqual("00022", index.Details.ManualNumber);
        index.Choose(null);
        Assert.AreEqual(movie.VariantId, index.Movie.VariantId);
    }

    [TestMethod]
    public void LateClpiRedirectsOldIdAndContradictionRestoresIndependentTimeline()
    {
        using var index = new Index();
        index.Scan();
        var unknown = index.Movie.VariantId!.Value;
        var direct = index.Clip().VariantId!.Value;
        Assert.AreNotEqual(unknown, direct);
        using var db = new FolderStore(index.Temp.Data).Open();
        using var history = db.CreateCommand();
        history.CommandText = """
            INSERT INTO watch_progress(variant_id, position_ms, watched, last_played_utc)
            VALUES ($movie, 42000, 0, 20), ($direct, 0, 1, 10)
            """;
        history.Parameters.AddWithValue("$movie", unknown);
        history.Parameters.AddWithValue("$direct", direct);
        history.ExecuteNonQuery();
        Assert.IsTrue(index.Clip().Progress!.Watched);
        Assert.AreEqual(42000L, index.Movie.Progress!.PositionMs);
        var disc = index.Disc;
        disc.ClipInfo("00001", 0, End);
        var changed = new ScanChanges([@"Фильм\bdmv\CLIPINF\00001.clpi"], []);
        index.Scan(changed);
        index.Library = new(new FolderStore(index.Temp.Data));
        Assert.AreEqual(direct, index.Movie.VariantId);
        Assert.AreEqual(direct, index.Library.ResolveVariant(unknown));
        Assert.AreEqual(direct, index.Library.ResolveVariant(direct));

        Assert.AreEqual(index.Movie.Progress, index.Clip().Progress);
        Assert.AreEqual(42000L, index.Clip().Progress!.PositionMs);
        history.CommandText = "INSERT INTO home_devices(name, approved_utc, token_hash) VALUES ('TV', 1, randomblob(32))";
        history.ExecuteNonQuery();
        using (var file = index.Library.OpenVideo(direct))
            Assert.AreEqual(42000L, index.Library.StartWatching(direct, file!.Version, 1)!.PositionMs);
        history.CommandText = "UPDATE watch_progress SET last_played_utc = 30 WHERE variant_id = $direct";
        history.ExecuteNonQuery();
        Assert.IsTrue(index.Movie.Progress!.Watched);
        disc.ClipInfo("00001", 0, End + 1);
        index.Scan(changed);
        Assert.AreEqual(ClipExtent.Part, index.Details.Main!.Items.Single().Extent);
        Assert.AreEqual(unknown, index.Movie.VariantId);
        Assert.AreEqual(unknown, index.Library.ResolveVariant(unknown));
        Assert.AreEqual(42000L, index.Movie.Progress!.PositionMs);
        Assert.IsTrue(index.Clip().Progress!.Watched);
        disc.ClipInfo("00001", 0, End);
        index.Scan();
        Assert.AreEqual(direct, index.Movie.VariantId);
        disc.ClipInfo("00001", 0, End - 1);
        index.Scan();
        Assert.IsNull(index.Movie.VariantId);
        Assert.AreEqual(unknown, index.Library.ResolveVariant(unknown));
        File.Delete(Path.Combine(disc.Info, "00001.clpi"));
        index.Scan();
        Assert.AreEqual(unknown, index.Movie.VariantId);
    }

    [TestMethod]
    public void RemovingWatchedOnFullClipHidesOlderMoviePointUntilTimelinesSplit()
    {
        using var index = new Index();
        index.Scan();
        var movie = index.Movie.VariantId!.Value;
        var clip = index.Clip().VariantId!.Value;
        using var db = new FolderStore(index.Temp.Data).Open();
        using var history = db.CreateCommand();
        history.CommandText = """
            INSERT INTO home_devices(name, approved_utc, token_hash) VALUES ('TV', 1, randomblob(32));
            INSERT INTO watch_progress(variant_id, position_ms, watched, last_played_utc)
            VALUES ($movie, 42000, 0, 10), ($clip, 0, 1, 20)
            """;
        history.Parameters.AddWithValue("$movie", movie);
        history.Parameters.AddWithValue("$clip", clip);
        history.ExecuteNonQuery();
        index.Disc.ClipInfo("00001", 0, End);
        index.Scan();
        Assert.IsTrue(index.Movie.Progress!.Watched);
        using var file = index.Library.OpenVideo(clip);
        var session = index.Library.StartWatching(clip, file!.Version, 1)!;
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(clip, 1,
            new(session.SessionId, 1, 0, 0, WatchEvent.Unwatched)));
        Assert.IsNull(index.Movie.Progress);
        Assert.IsNull(index.Clip().Progress);
        Assert.IsEmpty(index.Library.ContinueWatching());
        index.Disc.ClipInfo("00001", 0, End + 1);
        index.Scan();
        Assert.AreEqual(42000L, index.Movie.Progress!.PositionMs);
        Assert.IsNull(index.Clip().Progress);
    }

    [TestMethod]
    public void MontageKeepsOrderUsesClipClockAndRejectsChangedSource()
    {
        using var index = new Index();
        var disc = index.Disc;
        var path = disc.Stream("00002");
        disc.Write("00020", ("00002", 45_000, 135_000), ("00001", 0, End), ("00002", 180_000, 270_000));
        disc.ClipInfo("00001", 0, End);
        index.Scan();
        var id = index.Movie.VariantId!.Value;
        Assert.IsNull(index.Library.PrepareDisc(id, default));
        disc.ClipInfo("00002", 45_000, 500_000);
        index.Scan();
        var plan = index.Library.PrepareDisc(id, default)!;
        Assert.AreEqual(id, index.Movie.VariantId);
        Assert.AreNotEqual(id, plan.Parts[0].ClipId);
        var first = index.Clip("00002").VariantId!.Value;
        CollectionAssert.AreEqual(new[] { first, index.Clip().VariantId!.Value, first },
            plan.Parts.Select(p => p.ClipId).ToArray());
        CollectionAssert.AreEqual(new long[] { 0, 0, 135_000 }, plan.Parts.Select(p => p.Start45).ToArray());
        CollectionAssert.AreEqual(new long[] { 90_000, End, 90_000 }, plan.Parts.Select(p => p.Duration45).ToArray());
        using var db = new FolderStore(index.Temp.Data).Open();
        using var device = db.CreateCommand();
        device.CommandText = "INSERT INTO home_devices(name, approved_utc, token_hash) VALUES ('TV', 1, randomblob(32))";
        device.ExecuteNonQuery();
        var session = index.Library.StartWatching(id, plan.Version, 1)!;
        var point = new WatchUpdate(session.SessionId, 1, 50_000, 0, WatchEvent.Save);
        index.Scan();
        Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(id, 1, point));
        Assert.AreEqual(50_000, index.Movie.Progress!.PositionMs);
        Assert.IsNull(index.Clip("00002").Progress);
        File.AppendAllText(path, "new");
        Assert.IsNull(index.Library.PrepareDisc(id, default));
        index.Scan();
        Assert.AreEqual(WatchResult.Stale, index.Library.ReportWatching(id, 1, point with { Sequence = 2 }));
        Assert.IsNull(index.Library.StartWatching(id, plan.Version, 1));
    }

    [TestMethod]
    public void ReplacingOneClipInCompositeChangesMovieEvenWithSameTimelineAndManualChoice()
    {
        using var index = new Index();
        var disc = index.Disc;
        var stream = disc.Stream("00002");
        disc.Write("00020", ("00001", 0, End), ("00002", 0, End));
        index.Scan();
        index.Choose("00020");
        var movie = index.Movie;
        var old = index.Clip("00002");
        var parked = Path.Combine(index.Temp.Create("Вне"), "old");
        File.Move(stream, parked);
        disc.Stream("00002");
        File.SetLastWriteTimeUtc(stream, File.GetLastWriteTimeUtc(parked));
        index.Scan(new([@"Фильм\bdmv\STREAM\00002.M2TS"], []));
        Assert.AreEqual(movie.AssetId, index.Movie.AssetId);
        Assert.AreEqual("00020", index.Details.ManualNumber);
        Assert.AreNotEqual(old.AssetId, index.Clip("00002").AssetId);
        Assert.IsNotNull(index.Movie.VariantId);
        Assert.AreNotEqual(movie.VariantId, index.Movie.VariantId);
        File.Move(parked, stream, true);
        index.Scan();
        Assert.AreEqual(movie, index.Movie);
    }

    [TestMethod]
    public void MovingDiscKeepsManualLockAndDifferentDiscAtSamePlaceDoesNotInheritIt()
    {
        using var index = new Index();
        index.Scan();
        index.Choose("00020");
        var first = index.Movie;
        var original = index.Disc.Root;
        var next = original + " 2";
        Directory.Move(original, next);
        index.Library = new(new FolderStore(index.Temp.Data));
        index.Scan();
        var moved = index.Movie;
        Assert.AreNotEqual(first.Id, moved.Id);
        Assert.AreEqual(first.AssetId, moved.AssetId);
        Assert.AreEqual(first.VariantId, moved.VariantId);
        Assert.AreEqual("00020", index.Details.ManualNumber);
        var changed = new TestDisc(next);
        changed.Write("00020", ("00001", 1, End));
        Directory.Move(next, original);
        index.Scan();
        Assert.AreEqual("00020", index.Details.ManualNumber);
        Assert.IsNull(index.Movie.VariantId);
        Assert.IsNull(index.Details.Main);
        index.Disc.Write("00020", ("00001", 0, End));
        index.Scan();
        Assert.AreEqual(first, index.Movie);

        Directory.Move(original, index.Temp.Create("Вне") + @"\старый");
        var other = new TestDisc(original);
        other.Stream("00001");
        other.Write("00020", ("00001", 0, End));
        index.Scan();
        Assert.AreEqual(first.Id, index.Movie.Id);
        Assert.AreNotEqual(first.AssetId, index.Movie.AssetId);
        Assert.AreNotEqual(first.VariantId, index.Movie.VariantId);
        Assert.IsNull(index.Details.ManualNumber);
    }

    [TestMethod]
    public void DirectBdmvRootSharesWholeClipAndDisappearingPlaylistClearsActiveVariant()
    {
        using var index = new Index(direct: true);
        index.Disc.ClipInfo("00001", 0, End);
        index.Scan();
        var variant = index.Library.Browse(1)!.Trail.Single().VariantId;
        Assert.IsNotNull(variant);
        Assert.AreEqual(variant, index.Clip().VariantId);
        File.Delete(Path.Combine(index.Disc.Playlists, "00020.MPLS"));
        index.Scan();
        Assert.IsNull(index.Library.Browse(1)!.Trail.Single().VariantId);
        Assert.AreEqual(variant, index.Clip().VariantId);
    }
}
