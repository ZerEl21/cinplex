using System.Text.Json;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Cinplex.Server.Recognition;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class MetadataStoreTests
{
    private readonly TestProvider client = new();
    private static readonly DateTime Now = new(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);

    private MetadataStore Prepare(Index index)
    {
        var store = new MetadataStore(index.Store, client.Name);
        store.Reconcile(default);
        return store;
    }

    [TestMethod]
    public void OneRequestPerEligibleTitleAndNoReleaseOrPathInInput()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.[kp-44].[imdb-tt0001234].BDRemux.1080p.x264-GRP.mkv");
        index.Add(1, "Маяк.2019-трейлер.mkv");
        index.Add(1, "Маяк.2019.Directors.Cut.mkv");
        index.Add(1, "Север.S01E03E01.2020.mkv");
        index.Add(1, "Север.S01E01.mkv");
        index.Add(1, "Неизвестный.mkv");
        index.Add(1, "Обложка.mkv");
        index.Add(2, "Север.S02E04.mkv");
        var disc = new TestDisc(index.Temp.Create(@"Видео\Диск"));
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 120_000_000));
        var scan = index.Scan(1);
        index.Scan(2);
        var pending = index.Library.PendingVideos(1, scan, default).Files.Single(f => f.Name == "Обложка.mkv");
        Assert.IsTrue(index.Library.TrySaveVideo(1, pending, new(FfprobeTests.Parse())
        {
            Metadata = new(null, [], "Ready", Poster: new string('A', 64))
        }, default));
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM recognition_results WHERE reason IN ('LocalPoster','LocalDisc')"));
        var store = Prepare(index);
        var movie = index.Movies.Single(t => t.Year == 2019);
        var job = store.Take(Now, 1, movie.Id)!;
        Assert.AreEqual(movie.Id, job.Title);
        var query = job.Request.Title;
        Assert.AreEqual("Маяк", query.Name);
        Assert.AreEqual(2019, query.Year);
        CollectionAssert.AreEqual(new IdHint[] { new("imdb", "tt0001234"), new("kinopoisk", "44") }, query.Hints);
        var text = JsonSerializer.Serialize(job.Request);
        foreach (var part in new[] { "GRP", "1080p", ".mkv", "BDRemux", "Evidence", "ContainerTitle", "Path", "variant" })
            Assert.DoesNotContain(part, text);
        Assert.IsTrue(store.Complete(job, TestProvider.Match, Now, client));
        var show = store.Take(Now, 1, index.Show.Title.Id)!;
        Assert.AreEqual("Series", show.Request.Title.Kind);
        Assert.IsNull(show.Request.Title.Year);
        Assert.AreEqual("Север", show.Request.Title.Name);
        Assert.IsTrue(store.Complete(show, TestProvider.Match, Now, client));
        var local = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var candidate = store.Take(Now, 1)!;
            Assert.IsNull(candidate.Request.Title.Year);
            Assert.IsTrue(candidate.Request.Title.DurationMs >= YearlessLookup.MinimumMs);
            local.Add(candidate.Request.Title.Name);
            Assert.IsTrue(store.Complete(candidate, new NoMatch(Rejection.Ambiguous), Now, client));
        }
        CollectionAssert.AreEquivalent(new[] { "Диск", "Обложка" }, local);
        Assert.IsNull(store.Take(Now, 1));
        Assert.AreEqual(4L, index.Sql("SELECT count(*) FROM metadata_jobs"));
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        Assert.AreEqual(movie, index.Movies.Single(t => t.Id == movie.Id));
        index.Scan(1);
        index.Scan(2);
        Assert.AreEqual(0, store.Reconcile(default));

        index.Add(2, "Север.S03E01.mkv");
        index.Add(2, "Маяк.2019.mkv");
        index.Scan(2);
        store.Reconcile(default);
        Assert.IsNull(store.Take(Now.AddDays(100), 1));
        Assert.AreEqual(4, index.Show.Title.Episodes);
        Assert.AreEqual(3, index.Movies.Single(t => t.Id == movie.Id).Variants);
        Assert.AreEqual(new MetadataSnapshot(client.Name, "Movie", Now, TestProvider.Match), store.Snapshot(movie.Id, Now));
        Assert.AreEqual(new MetadataSnapshot(client.Name, "Series", Now, TestProvider.Match), store.Snapshot(show.Title, Now));
    }

    [TestMethod]
    public void LateTagMergesThenSplitsWithoutPublishingPreviousResponse()
    {
        using var index = new Index();
        var path = index.Add(1, "Маяк.2019.mkv");
        index.Add(2, "The.Lighthouse.2019.mkv");
        var file = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        index.Scan(2);
        var store = Prepare(index);
        var first = store.Take(Now, 1)!;
        var second = store.Take(Now, 1)!;
        Assert.IsTrue(store.Complete(second, TestProvider.Match, Now, client));
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, new(FfprobeTests.Parse())
        {
            Metadata = new("The Lighthouse (2019)", [], "None")
        }, default));
        Assert.AreEqual(2, index.Movie.Title.Variants);
        Assert.IsNull(store.Snapshot(second.Title, Now));
        Assert.IsFalse(store.Complete(first, TestProvider.Match, Now, client));
        store.Recover(first.Run);
        store.Reconcile(default);
        var merged = store.Take(Now, 1)!;
        Assert.AreEqual("The Lighthouse", merged.Request.Title.Alternate);
        Assert.IsNull(merged.Request.KnownId);
        File.AppendAllText(path, "changed");
        index.Scan(1);
        Assert.HasCount(2, index.Movies);
        store.Reconcile(default);
        Assert.IsFalse(store.Complete(merged, TestProvider.Match, Now, client));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    [DataRow("write")]
    [DataRow("replace")]
    [DataRow("rename")]
    [DataRow("missing")]
    [DataRow("remove")]
    [DataRow("disable")]
    [DataRow("configuration")]
    public void StaleAttemptCannotPublishEvenIfSameInputReturns(string change)
    {
        using var index = new Index();
        const string name = "Маяк.2019.mkv";
        var file = index.Add(1, name);
        index.Scan(1);
        var store = Prepare(index);
        var job = store.Take(Now, 1)!;
        var original = index.Movie.Sources.Single().Entry;
        switch (change)
        {
            case "write":
                var changes = new ScanChanges([name], []);
                changes.Writes.Add(name, Now);
                new MediaScanner(index.Library).Scan(index.Store.List()[0], _ => { }, default, changes);
                Assert.AreEqual(original, index.Movie.Sources.Single().Entry);
                break;
            case "replace":
                var replacement = Path.Combine(index.Temp.Create("Другие"), name);
                File.WriteAllText(replacement, "synthetic");
                File.SetCreationTimeUtc(replacement, File.GetCreationTimeUtc(file));
                File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(file));
                File.Move(file, replacement + ".old");
                File.Move(replacement, file);
                index.Scan(1);
                Assert.AreNotEqual(original.VariantId, index.Movie.Sources.Single().Variant);
                break;
            case "rename":
                File.Move(file, Path.Combine(index.Root(1), "Маяк.2019.1080p.mkv"));
                index.Scan(1);
                break;
            case "missing":
                File.Delete(file);
                index.Scan(1);
                break;
            case "remove":
                index.Store.Remove(1);
                break;
            case "disable":
                index.Store.SetEnabled(1, false);
                index.Store.SetEnabled(1, true);
                break;
            case "configuration":
                client.Revision = 2;
                break;
        }
        store.Reconcile(default);
        Assert.IsFalse(store.Complete(job, TestProvider.Match, Now, client));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        store.Recover(job.Run);
        if (change is "missing" or "remove")
            Assert.IsNull(store.Take(Now, 1));
        else
            Assert.AreEqual(job.Title, store.Take(Now, client.Revision!.Value)!.Title);
    }

    [TestMethod]
    public void SwitchingEquivalentPlaylistRejectsOldAttemptEvenWithSameVariant()
    {
        using var index = new Index();
        var disc = new TestDisc(index.Temp.Create(@"Видео\Путь (2010)"));
        disc.Stream("00001");
        disc.Write("00010", ("00001", 0, 120_000_000));
        disc.Write("00020", ("00001", 0, 120_000_000));
        index.Scan(1);
        var item = index.Movie.Sources.Single();
        var main = index.Library.Browse(1, item.Entry.Id)!.Disc!.Main!;
        var store = Prepare(index);
        var job = store.Take(Now, 1)!;
        Assert.IsTrue(index.Library.SetPlaylist(1, item.Entry.Id, "00020", main.TimelineKey()));
        Assert.AreEqual(item.Variant, index.Movie.Sources.Single().Variant);
        store.Reconcile(default);
        Assert.IsFalse(store.Complete(job, TestProvider.Match, Now, client));
        Assert.AreEqual("00020", index.Movie.Sources.Single().Playlist);
    }

    [TestMethod]
    public void RetryUsesKnownIdAndValidatorsAndPreservesOnlyUnexpiredSnapshot()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var store = Prepare(index);
        var job = store.Take(Now, 1)!;
        var match = TestProvider.Match with
        {
            RefreshUtc = Now.AddDays(2),
            ExpiresUtc = Now.AddDays(3),
            LastModifiedUtc = Now.AddDays(-1)
        };
        Assert.IsTrue(store.Complete(job, match, Now, client));
        Assert.IsNull(store.Take(Now.AddDays(1), 1));
        var refresh = store.Take(Now.AddDays(2), 1)!;
        Assert.AreEqual(match.Id, refresh.Request.KnownId);
        Assert.AreEqual(match.LastModifiedUtc, refresh.Request.LastModifiedUtc);
        Assert.AreEqual(match.ETag, refresh.Request.ETag);
        Assert.IsTrue(store.Complete(refresh, new RetryLater(TimeSpan.FromHours(2)), Now.AddDays(2), client));
        Assert.AreEqual(match, store.Snapshot(job.Title, Now.AddDays(2))!.Fields);
        Assert.IsNull(store.Take(Now.AddHours(49), 1));
        Assert.IsNull(store.Snapshot(job.Title, Now.AddDays(3)));
        Assert.IsTrue(store.Expire(Now.AddDays(3)));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        var retry = store.Take(Now.AddDays(3), 1)!;
        Assert.IsNull(retry.Request.ETag);
        Assert.AreEqual(match.Id, retry.Request.KnownId);
    }

    [TestMethod]
    public void IndefiniteSnapshotIsReleasedOnlyAfterLastLink()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Add(1, "Башня.2019.mkv");
        index.Scan(1);
        var store = Prepare(index);
        var match = TestProvider.Match with { ExpiresUtc = DateTime.MaxValue };
        var first = store.Take(Now, 1)!;
        var second = store.Take(Now, 1)!;
        Assert.IsTrue(store.Complete(first, match, Now, client));
        Assert.IsTrue(store.Complete(second, match, Now, client));
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        index.Sql($"DELETE FROM metadata_links WHERE title_id = {first.Title}");
        Assert.AreEqual(match, store.Snapshot(second.Title, Now.AddYears(2))!.Fields);
        index.Sql($"DELETE FROM metadata_links WHERE title_id = {second.Title}");
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public void IndependentProvidersReuseOnlyTheirOwnVerifiedSnapshotAndEnabledInputs()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var first = Prepare(index);
        var id = index.Movie.Title.Id;
        var secondClient = new TestProvider("another");
        var second = new MetadataStore(index.Store, secondClient.Name);
        long after = 0;
        Assert.AreEqual(1, second.Backfill(ref after, default));
        var secondMatch = TestProvider.Match with { Name = "Второй источник" };
        Assert.IsTrue(first.Complete(first.Take(Now, 1)!, TestProvider.Match, Now, client));
        Assert.IsTrue(second.Complete(second.Take(Now, 1)!, secondMatch, Now, secondClient));
        Assert.AreEqual(TestProvider.Match, first.Snapshot(id, Now)!.Fields);
        Assert.AreEqual(secondMatch, second.Snapshot(id, Now)!.Fields);
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM metadata_jobs"));
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM metadata_links"));
        var root = index.Root(1);
        Directory.Move(root, root + "-offline");
        index.Scan(1);
        Assert.AreEqual(ScanState.Unavailable, index.Library.Results()[1].State);
        Assert.IsNotNull(first.Snapshot(id, Now));
        index.Store.SetEnabled(1, false);
        Assert.IsNull(first.Snapshot(id, Now));
        first.Reconcile(default);
        Assert.IsNull(second.Snapshot(id, Now));
        index.Store.SetEnabled(1, true);
        first.Reconcile(default);
        Assert.AreEqual(TestProvider.Match, first.Snapshot(id, Now)!.Fields);
        Assert.AreEqual(secondMatch, second.Snapshot(id, Now)!.Fields);
        Assert.IsNull(first.Take(Now, 1));
        Assert.IsNull(second.Take(Now, 1));
    }

    [TestMethod]
    public void OpenAndNewTitlesCanPassOldWorkWithoutLosingIt()
    {
        using var index = new Index();
        index.Add(1, "Первый.2019.mkv");
        index.Add(1, "Второй.2020.mkv");
        index.Add(1, "Третий.2021.mkv");
        index.Scan(1);
        index.Sql(VariantMigrationTests.Stage45);
        index.Restart();
        var store = new MetadataStore(index.Store, client.Name);
        long after = 0;
        Assert.AreEqual(3, store.Backfill(ref after, default));
        var opened = index.Movies.Max(t => t.Id);
        index.Add(1, "Четвёртый.2022.mkv");
        index.Add(1, "Пятый.2023.mkv");
        index.Scan(1);
        Assert.AreEqual(2, store.Reconcile(default));
        Assert.AreEqual(opened, store.Take(Now, 1, opened)!.Title);
        Assert.IsTrue(store.Take(Now, 1)!.Request.Title.Year >= 2022);
        Assert.IsTrue(store.Take(Now, 1, oldest: true)!.Request.Title.Year < 2022);
    }

    [TestMethod]
    public void FailedSnapshotWriteCannotLeaveAPartialBinding()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var store = Prepare(index);
        var job = store.Take(Now, 1)!;
        index.Sql("""
            CREATE TRIGGER reject_snapshot BEFORE INSERT ON metadata_snapshots
            BEGIN SELECT RAISE(ABORT, 'synthetic'); END;
            """);
        Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() =>
            store.Complete(job, TestProvider.Match, Now, client));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_links"));
        Assert.AreEqual("Running", index.Sql("SELECT status FROM metadata_jobs"));
        index.Sql("DROP TRIGGER reject_snapshot");
        store.Recover();
        Assert.IsTrue(store.Complete(store.Take(Now, 1)!, TestProvider.Match, Now, client));
    }

    [TestMethod]
    public void NegativeResultSurvivesRescanButNewRulesOrHintAllowImmediateAttempt()
    {
        using var index = new Index();
        var file = index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var store = Prepare(index);
        var job = store.Take(Now, 1)!;
        Assert.IsTrue(store.Complete(job, new NoMatch(), Now, client));
        index.Scan(1);
        store.Reconcile(default);
        Assert.IsNull(store.Take(Now.AddHours(23), 1));
        index.Sql("UPDATE metadata_inputs SET rules_version = 0");
        long after = 0;
        Assert.AreEqual(1, store.Backfill(ref after, default));
        Assert.IsTrue(store.Complete(store.Take(Now, 1)!, new NoMatch(), Now, client));
        File.Move(file, Path.Combine(index.Root(1), "Маяк.2019.[kp-44].mkv"));
        index.Scan(1);
        store.Reconcile(default);
        Assert.AreEqual("44", store.Take(Now, 1)!.Request.Title.Hints.Single().Value);
    }
}
