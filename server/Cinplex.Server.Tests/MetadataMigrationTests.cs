using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Microsoft.Data.Sqlite;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class MetadataMigrationTests
{
    [TestMethod]
    public void Upgrade523RetriesOnlyIncompleteYearlessTmdbSearchOnce()
    {
        using var index = new Index();
        foreach (var name in new[] { "Закат", "Маяк", "Тени" })
        {
            var disc = new TestDisc(index.Temp.Create($@"Видео\{name}"));
            disc.Stream("00001");
            disc.Write("00020", ("00001", 0, 6617861 * 45));
        }
        index.Scan(1);
        var client = new TestProvider(TmdbLookup.Source);
        var store = new MetadataStore(index.Store, client.Name);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var good = store.Take(now, 1)!;
        var partial = store.Take(now, 1)!;
        var ambiguous = store.Take(now, 1)!;
        var miss = new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.IncompleteSearch);
        var fields = TestProvider.Match with { Id = new(TmdbLookup.Source, "80"), ExpiresUtc = now.AddMonths(6) };
        Assert.IsTrue(store.Complete(good, fields, now, client));
        Assert.IsTrue(store.Complete(partial, miss, now, client));
        Assert.IsTrue(store.Complete(ambiguous, miss with { Issue = MatchIssue.MultipleCandidates }, now, client));
        index.Sql("UPDATE metadata_jobs SET lookup_version = 2");
        index.Restart();
        store = new(index.Store, client.Name);
        var retry = store.Take(now, 1)!;
        Assert.AreEqual(partial.Title, retry.Title);
        Assert.IsTrue(store.Complete(retry, miss, now, client));
        index.Restart();
        store = new(index.Store, client.Name);
        Assert.IsNull(store.Take(now.AddDays(1), 1));
        Assert.AreEqual(fields, store.Snapshot(good.Title, now)!.Fields);
        Assert.AreEqual((long)MovieLookup.LookupVersion, index.Sql($"SELECT lookup_version FROM metadata_jobs WHERE title_id={partial.Title}"));
        Assert.AreEqual(2L, index.Sql($"SELECT lookup_version FROM metadata_jobs WHERE title_id={ambiguous.Title}"));
    }

    [TestMethod]
    public void Upgrade52RetriesOnlyOldMissesAndPreservesReadyMovies()
    {
        using var index = new Index();
        foreach (var name in new[] { "Закат", "Маяк", "Тени" })
            index.Add(1, $"{name}.2019.mkv");
        index.Scan(1);
        var client = new TestProvider(MovieLookup.PK);
        var store = new MetadataStore(index.Store, client.Name);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var good = store.Take(now, 1)!;
        Assert.IsTrue(store.Complete(good, TestProvider.Match, now, client));
        var expired = store.Take(now, 1)!;
        var blocked = store.Take(now, 1)!;
        Assert.IsTrue(store.Complete(expired, new NoMatch(), now, client));
        Assert.IsTrue(store.Complete(blocked, new NoMatch(Rejection.Conflict), now, client));
        index.Sql("""
            ALTER TABLE metadata_jobs DROP COLUMN lookup_version;
            ALTER TABLE metadata_jobs DROP COLUMN match_issue;
            """);
        var before = Snapshot(index);
        index.Restart();
        store = new(index.Store, client.Name);
        CollectionAssert.AreEquivalent(new[] { expired.Title, blocked.Title },
            new[] { store.Take(now, 1)!.Title, store.Take(now, 1)!.Title });
        Assert.IsNull(store.Take(now, 1));
        store.Recover();
        foreach (var issue in new[] { MatchIssue.Name, MatchIssue.SecondName })
        {
            var miss = store.Take(now, 1)!;
            Assert.IsTrue(store.Complete(miss, new NoMatch(Rejection.Conflict, Issue: issue), now, client));
            Assert.AreEqual(issue.ToString(), index.Sql($"SELECT match_issue FROM metadata_jobs WHERE title_id={miss.Title}"));
        }
        index.Restart();
        store = new(index.Store, client.Name);
        Assert.IsNull(store.Take(now.AddDays(1), 1));
        Assert.AreEqual(TestProvider.Match, store.Snapshot(good.Title, now)!.Fields);
        Assert.AreEqual(before, Snapshot(index));
    }

    [TestMethod]
    public void Upgrade51PreservesJobsAndFieldsAndDoesNotActivateConnections()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var client = new TestProvider();
        var store = new MetadataStore(index.Store, client.Name);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var job = store.Take(now, 1)!;
        Assert.IsTrue(store.Complete(job, TestProvider.Match, now, client));
        var before = Snapshot(index);
        index.Sql("""
            DROP TABLE metadata_connections;
            DROP INDEX metadata_by_external;
            ALTER TABLE metadata_jobs DROP COLUMN candidates;
            ALTER TABLE metadata_jobs DROP COLUMN translation;
            ALTER TABLE metadata_jobs DROP COLUMN match_issue;
            ALTER TABLE metadata_jobs DROP COLUMN lookup_version;
            ALTER TABLE metadata_snapshots DROP COLUMN imdb_id;
            ALTER TABLE metadata_snapshots DROP COLUMN backdrop;
            """);
        for (int i = 0; i < 2; i++)
        {
            index.Restart();
            Assert.AreEqual(before, Snapshot(index));
            Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
            Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_connections"));
            Assert.AreEqual("Ready", index.Sql("SELECT status FROM metadata_jobs"));
            Assert.AreEqual(TestProvider.Match, new MetadataStore(index.Store, client.Name).Snapshot(job.Title, now)!.Fields);
        }
    }

    [TestMethod]
    public void Upgrade45ResumesOfflineAndPreservesCatalogProbeAndPinnedPlaylist()
    {
        using var index = new Index();
        index.Store.ScanIntervalHours = 23;
        var disc = new TestDisc(index.Temp.Create(@"Видео\Путь (2010)"));
        disc.Stream("00001");
        disc.ClipInfo("00001", 0, 120_000_000);
        disc.Write("00020", ("00001", 0, 120_000_000));
        for (int i = 1; i <= 67; i++)
            index.Add(1, $"Маяк.{1900 + i}.mkv");
        index.Add(1, "Юг.S01E03E01.mkv");
        index.Add(2, "Юг.S02E02.mkv");
        index.Add(2, "Скрытый.2020.mp4");
        var scan = index.Scan(1);
        index.Scan(2);
        var file = index.Library.PendingVideos(1, scan, default).Files.Single(f => f.Name.StartsWith("Юг"));
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, new ProbeResult(FfprobeTests.Parse())
        {
            Metadata = new("Юг (2016) S01E03E01", [], "None")
        }, default));
        var folder = index.Library.Browse(1)!.Children.Single(e => e.IsDirectory);
        var main = index.Library.Browse(1, folder.Id)!.Disc!.Main!;
        Assert.IsTrue(index.Library.SetPlaylist(1, folder.Id, main.Number, main.TimelineKey()));
        index.Store.SetEnabled(2, false);
        var show = index.Show;
        var movies = index.Movies;
        Assert.HasCount(68, movies);
        var before = Snapshot(index);
        index.Sql(VariantMigrationTests.Stage45);
        var root = index.Root(1);
        Directory.Move(root, root + "-offline");

        index.Restart();
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_inputs"));
        var client = new TestProvider();
        var store = new MetadataStore(index.Store, client.Name);
        using var stop = new CancellationTokenSource();
        long cursor = 0;
        Assert.AreEqual(64, store.Backfill(ref cursor, stop.Token));
        var first = store.Take(DateTime.UtcNow, 1)!;
        Assert.IsTrue(store.Complete(first, TestProvider.Match, DateTime.UtcNow, client));
        var interrupted = store.Take(DateTime.UtcNow, 1)!;
        stop.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => store.Backfill(ref cursor, stop.Token));

        for (int i = 0; i < 2; i++)
        {
            index.Restart();
            cursor = 0;
            store = new(index.Store, client.Name);
            store.Recover();
            Assert.AreEqual(i == 0 ? 5 : 0, store.Backfill(ref cursor, default));
            Assert.AreEqual(0, store.Reconcile(default));
            Assert.AreEqual(69L, index.Sql("SELECT count(*) FROM metadata_jobs"));
            Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_jobs WHERE status = 'Ready'"));
            Assert.AreEqual(TestProvider.Match, store.Snapshot(first.Title, DateTime.UtcNow)!.Fields);
            var retry = store.Take(DateTime.UtcNow, 1)!;
            Assert.AreEqual(interrupted.Title, retry.Title);
            Assert.AreNotEqual(interrupted.Run, retry.Run);
            Assert.IsFalse(store.Complete(interrupted, TestProvider.Match, DateTime.UtcNow, client));
            Assert.AreEqual(before, Snapshot(index));
            Assert.AreEqual(23, index.Store.ScanIntervalHours);
            Assert.IsFalse(index.Store.List()[1].Enabled);
            Assert.AreEqual("00020", index.Library.Browse(1, folder.Id)!.Disc!.ManualNumber);
            CollectionAssert.AreEqual(movies, index.Movies);
            Assert.AreEqual(show.Title, index.Show.Title);
            Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
            Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
        }
    }

    private static string Snapshot(Index index) => (string)index.Sql("""
        SELECT json_array(
            (SELECT json_group_array(json_array(entry_id, asset_id, variant_id) ORDER BY entry_id) FROM asset_locations),
            (SELECT json_group_array(json_array(id, redirect_id) ORDER BY id) FROM video_variants),
            (SELECT json_group_array(json_array(entry_id, ordinal, title_id, episode_id, variant_id)
                 ORDER BY entry_id, ordinal) FROM catalog_links),
            (SELECT json_group_array(json_array(entry_id, revision, evidence, reason) ORDER BY entry_id)
                 FROM recognition_results),
            (SELECT json_group_array(json_array(video, tracks, embedded) ORDER BY entry_id) FROM video_analysis),
            (SELECT json_group_array(json_array(manual_number, manual_key, analysis)) FROM bluray_discs))
        """)!;

    [TestMethod]
    public void SchemaFailureRollsBackAndNextStartupCanRetry()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var before = Snapshot(index);
        index.Sql(VariantMigrationTests.Stage45 + "CREATE TABLE metadata_snapshots(broken INTEGER)");
        Assert.ThrowsExactly<SqliteException>(index.Restart);
        Assert.IsNull(index.Sql("SELECT name FROM sqlite_schema WHERE name LIKE 'metadata_%' AND name <> 'metadata_snapshots'"));
        Assert.AreEqual(before, Snapshot(index));
        index.Sql("DROP TABLE metadata_snapshots");
        index.Restart();
        Assert.AreEqual(before, Snapshot(index));
        Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }
}
