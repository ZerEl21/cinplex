using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class VariantMigrationTests
{
    private static object? Execute(FolderStore store, string sql)
    {
        using var db = store.Open();
        using var query = db.CreateCommand();
        query.CommandText = sql;
        return query.ExecuteScalar();
    }

    internal const string Stage45 = """
        DROP TABLE metadata_episode_links;
        DROP TABLE metadata_season_translations;
        DROP TABLE metadata_seasons;
        DROP TABLE metadata_series;
        DROP TABLE metadata_connections;
        DROP TRIGGER metadata_insert;
        DROP TRIGGER metadata_delete;
        DROP TRIGGER metadata_enabled;
        DROP TRIGGER metadata_written;
        DROP TABLE metadata_jobs;
        DROP TABLE metadata_links;
        DROP TABLE metadata_snapshots;
        DROP TABLE metadata_refresh;
        DROP TABLE metadata_inputs;
        """;

    internal const string Stage43 = Stage45 + """
        DROP TABLE catalog_links;
        DROP TABLE recognition_keys;
        DROP TABLE recognition_results;
        DROP TABLE episodes;
        DROP TABLE title_names;
        DROP TABLE titles;
        """;

    private const string PreviousSchema = Stage43 + """
        DROP TABLE asset_locations;
        DROP TABLE variant_sources;
        DROP TABLE watch_progress;
        DROP TABLE video_variants;
        DROP TABLE assets;
        """;

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void UpgradeResumesBetweenBatchesAndRetainsTreeSettingsProbeAndDisc(bool stage32)
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        var disc = new TestDisc(temp.Create(@"Видео\Кино"));
        disc.Stream("00001");
        disc.ClipInfo("00001", 0, 120_000_000);
        disc.Write("00020", ("00001", 0, 120_000_000));
        File.WriteAllText(Path.Combine(root, "Эпизод.mkv"), "ok");
        File.WriteAllText(Path.Combine(root, "00017.mkv"), "invalid");
        var store = new FolderStore(temp.Data) { ScanIntervalHours = 17 };
        Assert.IsNull(store.Add(root));
        Assert.IsNull(store.Add(temp.Create("Отключено")));
        var original = new LibraryStore(store);
        var source = store.List()[0];
        var (scan, _) = new MediaScanner(original).Scan(source, _ => { }, default);
        foreach (var video in original.PendingVideos(1, scan, default).Files)
        {
            var result = video.Name == "Эпизод.mkv" ? new ProbeResult(FfprobeTests.Parse())
                : ProbeResult.Failure(ProbeIssue.Invalid);
            Assert.IsTrue(original.TrySaveVideo(1, video, result, default));
        }
        var entries = original.Browse(1)!.Children;
        var movie = entries.Single(e => e.IsDirectory);
        var episode = entries.Single(e => e.Video is not null);
        var playlist = original.Browse(1, movie.Id)!.Disc!.Main!;
        Assert.IsTrue(original.SetPlaylist(1, movie.Id, playlist.Number, playlist.TimelineKey()));
        var before = original.Results()[1];
        store.SetEnabled(2, false);

        // Данные прежней версии без таблиц 4.3. Скрытые записи и отключённый
        // корень должны получить свои варианты без обращения к путям.
        Execute(store, PreviousSchema + """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 300)
            INSERT INTO media_entries(source_id, path_key, parent_key, relative_path, kind, size,
                                      modified_utc, seen, present)
            SELECT 2, i || '.MKV', '', i || '.mkv', 'Video', 42, 100, 1, i % 2 FROM n;
            INSERT INTO scan_results VALUES (2, 'Partial', 100, 1, 150, 0, 3);
            """ + (stage32 ? """
            ALTER TABLE video_analysis DROP COLUMN data_revision;
            ALTER TABLE media_entries DROP COLUMN data_revision;
            """ : ""));
        Directory.Move(root, root + "-offline");

        var upgraded = new FolderStore(temp.Data);
        var library = new LibraryStore(upgraded);
        using var stop = new CancellationTokenSource();
        using (var import = library.Backfill(stop.Token).GetEnumerator())
        {
            Assert.IsTrue(import.MoveNext());
            Assert.AreEqual(256, import.Current);
            Assert.AreEqual(256L, Execute(upgraded, "SELECT COUNT(*) FROM asset_locations"));
            Assert.IsNotNull(library.Browse(1)!.Children.Single(e => e.Id == episode.Id).VariantId);
            stop.Cancel();
            Assert.ThrowsExactly<OperationCanceledException>(() => import.MoveNext());
        }
        var partial = library.Browse(1)!.Children.Single(e => e.Id == episode.Id);
        Assert.AreEqual(256L, Execute(upgraded, "SELECT COUNT(*) FROM video_variants"));

        for (var restart = 0; restart < 2; restart++)
        {
            upgraded = new FolderStore(temp.Data);
            library = new LibraryStore(upgraded);
            var published = library.Backfill(default).Sum();
            Assert.AreEqual(restart == 0 ? 48 : 0, published);
            Assert.AreEqual(17, upgraded.ScanIntervalHours);
            Assert.AreEqual(source, upgraded.List()[0]);
            Assert.IsFalse(upgraded.List()[1].Enabled);
            Assert.AreEqual(before, library.Results()[1]);
            Assert.AreEqual(3, library.Results()[2].Errors);
            Assert.IsNull(library.Browse(2));
            Assert.AreEqual(304L, Execute(upgraded, "SELECT COUNT(*) FROM asset_locations"));
            Assert.AreEqual(304L, Execute(upgraded, "SELECT COUNT(*) FROM assets"));
            Assert.AreEqual(304L, Execute(upgraded, "SELECT COUNT(*) FROM video_variants"));
            Assert.IsNull(Execute(upgraded, "PRAGMA foreign_key_check"));
            Assert.AreEqual("ok", Execute(upgraded, "PRAGMA integrity_check"));
            Assert.AreEqual(partial, library.Browse(1)!.Children.Single(e => e.Id == episode.Id));
            var current = library.Browse(1, video: episode.Id)!.Children;
            Assert.AreEqual(3, current.Single(e => e.Id == episode.Id).Tracks!.Audio.Length);
            Assert.AreEqual(ProbeIssue.Invalid, current.Single(e => e.Name == "00017.mkv").Issue);
            Assert.AreEqual("00020", library.Browse(1, movie.Id)!.Disc!.ManualNumber);
            var clip = (long)Execute(upgraded, """
                SELECT l.variant_id FROM asset_locations l JOIN media_entries e ON e.id = l.entry_id
                WHERE e.kind = 'Clip'
                """)!;
            Assert.AreEqual(clip, current.Single(e => e.Id == movie.Id).VariantId);
        }

        Directory.Move(root + "-offline", root);
        var restored = new MediaScanner(library).Scan(source, _ => { }, default);
        Assert.IsEmpty(library.PendingVideos(1, restored.Scan, default).Files);
        Assert.AreEqual(partial, library.Browse(1)!.Children.Single(e => e.Id == episode.Id));
        Assert.AreEqual(304L, Execute(upgraded, "SELECT COUNT(*) FROM video_variants"));
        Assert.AreEqual(4L, Execute(upgraded, "SELECT COUNT(*) FROM assets WHERE file_id IS NOT NULL"));
    }

    [TestMethod]
    public async Task StartupScansAvailableLegacyDiscAndBackfillsDisabledTreeWithoutProbingCachedVideo()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        var disc = new TestDisc(root);
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 120_000_000));
        File.WriteAllText(Path.Combine(root, "Эпизод.mkv"), "ok");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        Assert.IsNull(store.Add(temp.Create("Отключено")));
        store.SetEnabled(2, false);
        var old = new LibraryStore(store);
        var (scan, _) = new MediaScanner(old).Scan(store.List()[0], _ => { }, default);
        // Раньше в кеш попадал только соседний MKV.
        var cached = old.PendingVideos(1, scan, default).Files.Single(e => e.Kind == EntryKind.Video);
        Assert.IsTrue(old.TrySaveVideo(1, cached, new ProbeResult(FfprobeTests.Parse()), default));
        var tree = old.Browse(1)!;
        var main = tree.Disc!.Main!;
        Assert.IsTrue(old.SetPlaylist(1, tree.Trail.Single().Id, main.Number, main.TimelineKey()));
        Execute(store, PreviousSchema + """
            INSERT INTO media_entries(source_id, path_key, parent_key, relative_path, kind, size,
                                      modified_utc, seen) VALUES (2, 'OLD.MKV', '', 'old.mkv', 'Video', 10, 123, 10);
            """);

        var upgraded = new FolderStore(temp.Data);
        var library = new LibraryStore(upgraded);
        var probe = new AutoScanTests.Probe();
        using var queue = new ScanQueue(upgraded, library, probe, new ScanTiming { Stable = TimeSpan.Zero });
        await queue.StartAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((long)Execute(upgraded, "SELECT COUNT(*) FROM asset_locations")! < 4 ||
                queue.Sources()[0].Status?.Analysis is not { Completed: 2 })
                await Task.Delay(20, timeout.Token);

            var current = library.Browse(1, video: cached.Id)!;
            Assert.AreEqual("00020", current.Disc!.ManualNumber);
            Assert.IsNotNull(current.Trail.Single().VariantId);
            Assert.IsTrue(current.Children.Any(e => e.Id == cached.Id && e.VariantId.HasValue && e.Tracks is not null));
            Assert.AreEqual("00001.M2TS", probe.Calls.Single().Name);
            Assert.AreEqual("4K", current.Trail.Single().Video?.Quality);
            Assert.AreEqual(1L, Execute(upgraded, "SELECT COUNT(*) FROM assets WHERE created_utc IS NULL"));
        }
        finally
        {
            await queue.StopAsync(default);
        }
    }

    [TestMethod]
    public void FailureDuringSchemaUpgradeRollsBackEarlierDdlAndCanBeRetried()
    {
        using var temp = new TestFolders();
        var store = new FolderStore(temp.Data) { ScanIntervalHours = 21 };
        Assert.IsNull(store.Add(temp.Create("Кино")));
        Execute(store, PreviousSchema + "CREATE TABLE asset_locations(entry_id INTEGER PRIMARY KEY);");
        Assert.ThrowsExactly<SqliteException>(() => new FolderStore(temp.Data));
        Assert.IsNull(Execute(store, "SELECT name FROM sqlite_schema WHERE name = 'assets'"));
        Assert.AreEqual(21, store.ScanIntervalHours);
        Execute(store, "DROP TABLE asset_locations");
        var repaired = new FolderStore(temp.Data);
        Assert.AreEqual(21, repaired.ScanIntervalHours);
        Assert.AreEqual(store.List().Single(), repaired.List().Single());
        Assert.AreEqual(0L, Execute(repaired, "SELECT COUNT(*) FROM assets"));
    }
}
