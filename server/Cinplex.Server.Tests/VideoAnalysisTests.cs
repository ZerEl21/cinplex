using System.Net;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class VideoAnalysisTests
{
    private sealed class Stub(Func<string, CancellationToken, Task<ProbeResult>> run) : IVideoProbe
    {
        internal List<string> Calls { get; } = [];

        public Task<ProbeResult> AnalyzeAsync(string path, long size, CancellationToken token)
        {
            Calls.Add(Path.GetFileName(path));
            return run(path, token);
        }
    }

    private static Task<ProbeResult> Success() => Task.FromResult(new ProbeResult(FfprobeTests.Parse()));

    private static async Task<AnalysisProgress?> ScanAsync(LibraryStore library, MediaFolder source, IVideoProbe probe,
        CancellationToken token = default)
    {
        var (scan, status) = new MediaScanner(library).Scan(source, _ => { }, token);
        if (status.State is not (ScanState.Ready or ScanState.Partial))
            return null;
        var files = new Queue<long>();
        var analyzer = new VideoAnalyzer(library, probe, source, (_, id) => files.Enqueue(id));
        analyzer.Update(scan, status.Videos, token);
        while (files.TryDequeue(out var id))
            await analyzer.AnalyzeAsync(id, token);
        return analyzer.Progress;
    }

    [TestMethod]
    [DataRow("MEL")]
    [DataRow("FEL")]
    [DataRow(null)]
    public async Task OnlyLegacyProfileSevenGetsOneLayerCheckWithoutReplacingCachedAnalysis(string? layer)
    {
        using var index = new CatalogTests.Index();
        index.Add(1, "Movie.mkv");
        index.Add(1, "Other.mkv");
        var source = index.Store.List()[0];
        await ScanAsync(index.Library, source, new Stub((_, _) => Success()));
        var id = index.Library.Browse(1)!.Children.Single(e => e.Name == "Movie.mkv").Id;
        index.Sql($"""
            UPDATE video_analysis SET video = json_remove(video, '$.DvLayer');
            UPDATE video_analysis SET video = json_set(video, '$.DvProfile', 8) WHERE entry_id <> {id};
            """);
        const string snapshot = """
            SELECT group_concat(entry_id || tracks || embedded || json_remove(video, '$.DvLayer'))
            FROM video_analysis ORDER BY entry_id
            """;
        var before = index.Sql(snapshot);
        var failed = new Stub((_, _) => Task.FromResult(ProbeResult.Failure(ProbeIssue.Timeout)));
        await ScanAsync(index.Library, source, failed);
        CollectionAssert.AreEqual(new[] { "Movie.mkv" }, failed.Calls);
        Assert.AreEqual(before, index.Sql(snapshot));
        var analysis = FfprobeTests.Parse();
        var probe = new Stub((_, _) => Task.FromResult(new ProbeResult(analysis with
        {
            Video = analysis.Video with { DvLayer = layer, Width = 1 },
            Tracks = new Tracks([], []),
            Embedded = new("Changed", [])
        })));
        await ScanAsync(index.Library, source, probe);
        index.Restart();
        await ScanAsync(index.Library, source, probe);
        CollectionAssert.AreEqual(new[] { "Movie.mkv" }, probe.Calls);
        Assert.AreEqual(before, index.Sql(snapshot));
        var movie = index.Library.Browse(1, video: id)!.Children.Single(e => e.Id == id);
        Assert.AreEqual(layer, movie.Video!.DvLayer);
    }

    [TestMethod]
    public async Task RecheckLegacyDiscTracksOnceWithoutReplacingTheVideoOrOtherFiles()
    {
        using var index = new CatalogTests.Index();
        index.Add(1, "Other.mkv");
        var source = index.Store.List()[0];
        var disc = new TestDisc(Path.Combine(source.Path, "Фильм (2020)"));
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 120_000_000));
        File.WriteAllBytes(Path.Combine(disc.Info, "00001.clpi"),
            TestDisc.WithLanguages(120_000_000, (0x1101, 0x81, "rus")));
        await ScanAsync(index.Library, source, new Stub((_, _) => Success()));
        var clip = index.Library.Titles(false).Select(t => index.Library.Card(false, t.Id)!)
            .SelectMany(c => c.Sources).Single(s => s.Entry.Kind == EntryKind.BluRay);
        index.Sql("""
            UPDATE video_analysis SET tracks = json_remove(tracks, '$.Audio[0].Pid', '$.Subtitles[0].Pid');
            """);
        var failed = new Stub((_, _) => Task.FromResult(ProbeResult.Failure(ProbeIssue.Timeout)));
        await ScanAsync(index.Library, source, failed);
        CollectionAssert.AreEqual(new[] { "00001.M2TS" }, failed.Calls);
        var before = index.Library.ClientVariant(clip.Variant)!.Entry;
        Assert.AreEqual(3, before.Tracks!.Audio.Length);
        var sample = FfprobeTests.Parse();
        var probe = new Stub((_, _) => Task.FromResult(new ProbeResult(sample with
        {
            Video = sample.Video with { Width = 1 },
            Tracks = new Tracks([sample.Tracks.Audio[1] with { Pid = 0x1101, Language = null }], [])
        })));
        await ScanAsync(index.Library, source, probe);
        index.Restart();
        await ScanAsync(index.Library, source, probe);
        CollectionAssert.AreEqual(new[] { "00001.M2TS" }, probe.Calls);
        var after = index.Library.ClientVariant(clip.Variant)!.Entry;
        Assert.AreEqual(before.Video, after.Video);
        Assert.AreEqual("rus", after.Tracks!.Audio.Single().Language);
        Assert.AreEqual(0x1101, after.Tracks.Audio.Single().Pid);
    }

    [TestMethod]
    public async Task UpgradeAndRestartKeepManualPlaylistAndOnlyNewOrChangedFilesAreProbed()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        var movie = Path.Combine(root, "Эпизод.mkv");
        File.WriteAllText(movie, "one");
        var disc = new TestDisc(temp.Create(@"Видео\Фильм"));
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 120_000_000));
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        Assert.IsNull(store.Add(temp.Create("Отключено")));
        store.SetEnabled(2, false);
        var source = store.List()[0];
        var library = new LibraryStore(store);
        new MediaScanner(library).Scan(source, _ => { }, CancellationToken.None);
        var tree = library.Browse(source.Id)!;
        var id = tree.Children.Single(e => e.IsDirectory).Id;
        var file = tree.Children.Single(e => !e.IsDirectory);
        var playlist = library.Browse(source.Id, id)!.Disc!.Main!;
        Assert.IsTrue(library.SetPlaylist(source.Id, id, playlist.Number, playlist.TimelineKey()));
        var status = library.Results()[source.Id];
        using (var db = store.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "DROP TABLE video_analysis";
            command.ExecuteNonQuery();
        }

        var upgraded = new FolderStore(temp.Data);
        library = new LibraryStore(upgraded);
        Assert.AreEqual(source, upgraded.List()[0]);
        Assert.IsFalse(upgraded.List()[1].Enabled);
        Assert.AreEqual(status, library.Results()[source.Id]);
        Assert.AreEqual("00020", library.Browse(source.Id, id)!.Disc!.ManualNumber);

        var probe = new Stub((_, _) => Success());
        Assert.AreEqual(new AnalysisProgress(2, 2), await ScanAsync(library, source, probe));
        Assert.AreEqual("4K", library.Browse(source.Id, id)!.Trail.Last().Video?.Quality);

        // Модель базы 3.1 уже содержит анализ, но ещё не знает интервала проверки.
        using (var db = upgraded.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "DROP TABLE scan_settings; DROP INDEX entries_by_scan; DROP INDEX analysis_issues";
            command.ExecuteNonQuery();
        }
        var current = new FolderStore(temp.Data);
        library = new LibraryStore(current);
        Assert.AreEqual(6, current.ScanIntervalHours);
        Assert.AreEqual(source, current.List()[0]);
        Assert.IsFalse(current.List()[1].Enabled);
        Assert.AreEqual("00020", library.Browse(source.Id, id)!.Disc!.ManualNumber);
        Assert.AreEqual(3, library.Browse(source.Id, video: file.Id)!.Children.Single(e => e.Id == file.Id).Tracks?.Audio.Length);
        await ScanAsync(library, source, probe);
        CollectionAssert.AreEquivalent(new[] { "Эпизод.mkv", "00001.M2TS" }, probe.Calls);
        probe.Calls.Clear();
        LibraryEntry Read() => library.Browse(source.Id, video: file.Id)!.Children.Single(e => e.Id == file.Id);
        Assert.AreEqual("4K", Read().Video?.Quality);
        Assert.AreEqual(3, Read().Tracks?.Audio.Length);
        Assert.IsNull(library.Browse(source.Id)!.Children.Single(e => e.Id == file.Id).Tracks);
        Assert.AreEqual("00020", library.Browse(source.Id, id)!.Disc!.ManualNumber);

        // Версия 3.2 хранит готовые характеристики и интервал, но ещё без ревизий.
        current.ScanIntervalHours = 17;
        var before = library.Results()[source.Id];
        using (var db = current.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = VariantMigrationTests.Stage45 + """
                ALTER TABLE video_analysis DROP COLUMN data_revision;
                ALTER TABLE media_entries DROP COLUMN data_revision;
                """;
            command.ExecuteNonQuery();
        }
        for (var restart = 0; restart < 2; restart++)
        {
            current = new FolderStore(temp.Data);
            library = new LibraryStore(current);
            Assert.AreEqual(17, current.ScanIntervalHours);
            Assert.AreEqual(source, current.List()[0]);
            Assert.IsFalse(current.List()[1].Enabled);
            Assert.AreEqual(before, library.Results()[source.Id]);
            Assert.AreEqual(3, Read().Tracks?.Audio.Length);
            Assert.AreEqual("00020", library.Browse(source.Id, id)!.Disc!.ManualNumber);
        }
        await ScanAsync(library, source, probe);
        Assert.IsEmpty(probe.Calls);

        File.SetLastWriteTimeUtc(movie, File.GetLastWriteTimeUtc(movie).AddMinutes(1));
        await ScanAsync(library, source, probe);
        var modified = File.GetLastWriteTimeUtc(movie);
        File.WriteAllText(movie, "updated");
        File.SetLastWriteTimeUtc(movie, modified);
        File.WriteAllText(Path.Combine(root, "Новый.mp4"), "new");
        await ScanAsync(library, source, probe);
        CollectionAssert.AreEqual(new[] { "Эпизод.mkv", "Эпизод.mkv", "Новый.mp4" }, probe.Calls);

        Directory.Move(root, root + "-offline");
        Assert.IsNull(await ScanAsync(library, source, probe));
        Assert.AreEqual(ScanState.Unavailable, library.Results()[source.Id].State);
        Assert.AreEqual(3, Read().Tracks?.Audio.Length);
        Directory.Move(root + "-offline", root);
        await ScanAsync(library, source, probe);
        Assert.AreEqual(3, probe.Calls.Count);
        store.Remove(source.Id);
        using var verify = store.Open();
        using var count = verify.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM video_analysis";
        Assert.AreEqual(0L, count.ExecuteScalar());
        Assert.AreEqual("updated", File.ReadAllText(movie));
    }

    [TestMethod]
    public async Task LegacyInvalidMkvWithBlankStartIsRetriedOnceAndKeepsItsEpisode()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        var path = Path.Combine(root, "Орбита.S01E02.mkv");
        File.WriteAllText(path, "old");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var library = new LibraryStore(store);
        var source = store.List().Single();
        var bad = new Stub((_, _) => Task.FromResult(ProbeResult.Failure(ProbeIssue.Invalid)));
        await ScanAsync(library, source, bad);
        var before = library.Search("S01E02").Episodes.Single();
        using (var db = store.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "ALTER TABLE video_analysis DROP COLUMN preview";
            command.ExecuteNonQuery();
        }
        var timestamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path, new byte[3]);
        File.SetLastWriteTimeUtc(path, timestamp);
        library = new LibraryStore(new FolderStore(temp.Data));
        Assert.AreEqual(ProbeIssue.Waiting, library.Browse(1)!.Children.Single().Issue);
        Assert.AreEqual(new AnalysisProgress(1, 1), await ScanAsync(library, source, bad));
        Assert.HasCount(1, bad.Calls);
        File.WriteAllText(path, "bad");
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.AreEqual(new AnalysisProgress(1, 1, 1), await ScanAsync(library, source, bad));
        library = new LibraryStore(new FolderStore(temp.Data));
        await ScanAsync(library, source, bad);
        Assert.HasCount(2, bad.Calls);
        Assert.AreEqual(ProbeIssue.Invalid, library.Browse(1)!.Children.Single().Issue);
        Assert.AreEqual(before, library.Search("S01E02").Episodes.Single());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ResumedWriteWithIdenticalAttributesRefreshesEvenPermanentCache(bool invalid)
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        var path = Path.Combine(root, "дозагрузка.mkv");
        File.WriteAllText(path, "old");
        var time = File.GetLastWriteTimeUtc(path);
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var library = new LibraryStore(store);
        var source = store.List().Single();
        var probe = new Stub((_, _) => invalid ? Task.FromResult(ProbeResult.Failure(ProbeIssue.Invalid)) : Success());
        var scanner = new MediaScanner(library);
        var (scan, _) = scanner.Scan(source, _ => { }, CancellationToken.None);
        var original = library.PendingVideos(source.Id, scan, CancellationToken.None).Files.Single();
        await ScanAsync(library, source, probe);
        await ScanAsync(library, source, probe);
        Assert.AreEqual(1, probe.Calls.Count);
        var cached = library.Browse(1)!.Children.Single();
        Assert.IsTrue(invalid ? cached.Issue == ProbeIssue.Invalid : cached.Video is not null);
        using var watch = new SourceWatch(source, new ScanTiming());
        var now = DateTime.UtcNow;
        File.WriteAllText(path, "new");
        File.SetLastWriteTimeUtc(path, time);
        watch.Changed(cached.Name, now);
        watch.ResolveChanges(library, now.AddSeconds(1));
        Assert.IsEmpty(watch.Take(now.AddSeconds(1)).Paths);
        var changes = watch.Take(now.AddSeconds(3));
        scanner.Scan(source, _ => { }, CancellationToken.None, changes);
        var current = library.Browse(1)!.Children.Single();
        Assert.AreEqual(cached.Id, current.Id);
        Assert.AreEqual(cached.Size, current.Size);
        Assert.AreEqual(cached.ModifiedUtc, current.ModifiedUtc);
        Assert.IsNull(current.Video);
        Assert.IsNull(current.Issue);
        Assert.IsFalse(library.TrySaveVideo(source.Id, original, await Success(), CancellationToken.None));
        var refreshed = new Stub((_, _) => Success());
        Assert.AreEqual(new AnalysisProgress(1, 1), await ScanAsync(library, source, refreshed));
        await ScanAsync(library, source, refreshed);
        Assert.AreEqual(1, refreshed.Calls.Count);
        Assert.IsNotNull(library.Browse(1)!.Children.Single().Video);
    }

    [TestMethod]
    public async Task RenameDuringAWriteDoesNotCarryStaleAnalysisToTheNewName()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        var path = Path.Combine(root, "до.mkv");
        File.WriteAllText(path, "old");
        var time = File.GetLastWriteTimeUtc(path);
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var source = store.List().Single();
        var library = new LibraryStore(store);
        var probe = new Stub((_, _) => Success());
        await ScanAsync(library, source, probe);
        File.WriteAllText(path, "new");
        File.SetLastWriteTimeUtc(path, time);
        File.Move(path, Path.Combine(root, "после.mkv"));
        using var watch = new SourceWatch(source, new ScanTiming());
        var now = DateTime.UtcNow;
        watch.Changed("до.mkv", now);
        watch.Changed("до.mkv", now, WatcherChangeTypes.Deleted);
        watch.Changed("после.mkv", now, WatcherChangeTypes.Renamed, "до.mkv");
        new MediaScanner(library).Scan(source, _ => { }, CancellationToken.None, watch.Take(now));
        Assert.IsTrue(library.Browse(1)!.Children is [{ Name: "после.mkv", Video: null }]);
        await ScanAsync(library, source, probe);
        CollectionAssert.AreEqual(new[] { "до.mkv", "после.mkv" }, probe.Calls);
    }

    [TestMethod]
    public async Task SameLengthReplacementWithRestoredDatesDuringProbeCannotPublishOldVideo()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Папка");
        var file = Path.Combine(root, "ролик.mkv");
        File.WriteAllText(file, "old");
        var next = Path.Combine(temp.Create("Вне"), "замена.mkv");
        File.WriteAllText(next, "new");
        File.SetLastWriteTimeUtc(next, File.GetLastWriteTimeUtc(file));
        File.SetCreationTimeUtc(next, File.GetCreationTimeUtc(file));
        var folders = new FolderStore(temp.Data);
        Assert.IsNull(folders.Add(root));
        var library = new LibraryStore(folders);
        var source = folders.List().Single();
        await ScanAsync(library, source, new Stub((_, _) =>
        {
            File.Move(file, next + ".old");
            File.Move(next, file);
            return Success();
        }));
        var previous = library.Browse(1)!.Children.Single();
        Assert.AreEqual(ProbeIssue.Changed, previous.Issue);
        Assert.IsNull(previous.Video);
        await ScanAsync(library, source, new Stub((_, _) => Success()));
        var current = library.Browse(1)!.Children.Single();
        Assert.AreNotEqual(previous.VariantId, current.VariantId);
        Assert.IsNotNull(current.Video);
    }

    [TestMethod]
    public async Task ReplacementDuringProbeIsDiscardedAndTransientFailuresRecover()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Тест");
        var path = Path.Combine(root, "a.mkv");
        File.WriteAllText(path, "old");
        File.WriteAllText(Path.Combine(root, "b.mkv"), "bad");
        File.WriteAllText(Path.Combine(root, "c.mkv"), "ok");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var source = store.List().Single();
        var library = new LibraryStore(store);
        var probe = new Stub((name, _) =>
        {
            if (name == path)
                File.WriteAllText(path, "longer");
            if (Path.GetFileName(name) == "b.mkv")
                return Task.FromResult(ProbeResult.Failure(ProbeIssue.Invalid));
            return Success();
        });
        Assert.AreEqual(new AnalysisProgress(3, 3, 2), await ScanAsync(library, source, probe));
        var entries = library.Browse(source.Id)!.Children;
        Assert.AreEqual(ProbeIssue.Changed, entries[0].Issue);
        Assert.IsNull(entries[0].Video);
        Assert.AreEqual(ProbeIssue.Invalid, entries[1].Issue);
        Assert.IsNotNull(entries[2].Video);
        probe = new Stub((_, _) => Success());
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await ScanAsync(library, source, probe);
            Assert.AreEqual(ProbeIssue.Unavailable, library.Browse(source.Id)!.Children[0].Issue);
            Assert.IsEmpty(probe.Calls);
        }
        Assert.AreEqual(new AnalysisProgress(3, 3, 1), await ScanAsync(library, source, probe));
        CollectionAssert.AreEqual(new[] { "a.mkv" }, probe.Calls);
        Assert.IsNotNull(library.Browse(source.Id)!.Children[0].Video);

        File.WriteAllText(path, "replaced");
        var missing = new Ffprobe(null, TimeSpan.FromSeconds(1));
        Assert.IsTrue((await ScanAsync(library, source, missing))!.MissingTool);
        entries = library.Browse(source.Id)!.Children;
        Assert.IsNull(entries[0].Video);
        Assert.IsNotNull(entries[2].Video);
        await ScanAsync(library, source, probe);
        Assert.AreEqual(2, probe.Calls.Count);
    }

    [TestMethod]
    public async Task StaleRevisionOrDisabledSourceCannotPublishAndCancellationResumesOnRestart()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Тест");
        File.WriteAllText(Path.Combine(root, "a.mkv"), "a");
        File.WriteAllText(Path.Combine(root, "b.mkv"), "b");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var source = store.List().Single();
        var library = new LibraryStore(store);
        using var cancel = new CancellationTokenSource();
        var calls = 0;
        var probe = new Stub((_, _) =>
        {
            if (++calls == 2)
                cancel.Cancel();
            return Success();
        });
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => ScanAsync(library, source, probe, cancel.Token));
        Assert.AreEqual(1, library.Browse(source.Id)!.Children.Count(e => e.Video is not null));
        var scanner = new MediaScanner(library);
        var (first, _) = scanner.Scan(source, _ => { }, CancellationToken.None);
        var file = library.PendingVideos(source.Id, first, CancellationToken.None).Files.Single();
        var (next, _) = scanner.Scan(source, _ => { }, CancellationToken.None);
        Assert.AreEqual(file, library.PendingVideos(source.Id, next, CancellationToken.None).Files.Single());
        var result = await Success();
        File.AppendAllText(Path.Combine(root, file.Name), "more");
        var (changed, _) = scanner.Scan(source, _ => { }, CancellationToken.None);
        Assert.IsFalse(library.TrySaveVideo(source.Id, file, result, CancellationToken.None));
        var newer = library.PendingVideos(source.Id, changed, CancellationToken.None).Files.Single();
        store.SetEnabled(source.Id, false);
        Assert.IsFalse(library.TrySaveVideo(source.Id, newer, result, CancellationToken.None));
        store.SetEnabled(source.Id, true);
        probe = new Stub((_, _) => Success());
        await ScanAsync(new LibraryStore(new FolderStore(temp.Data)), source, probe);
        CollectionAssert.AreEqual(new[] { file.Name }, probe.Calls);
    }

    [TestMethod]
    public async Task SlowProbeAllowsOtherScansAndPanelReadsAndStopsWithSource()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        File.WriteAllText(Path.Combine(root, "Проба.mkv"), "video");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Stub(async (_, token) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                stopped.SetResult();
            }
            return await Success();
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var app = LocalServer.Build(temp.Data, _ => Task.FromResult<string?>(null), probe);
        await app.StartAsync(timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            var queue = app.Services.GetRequiredService<ScanQueue>();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var html = WebUtility.HtmlDecode(await client.GetStringAsync("/videos?source=1", timeout.Token));
            Assert.Contains("Анализ видео 0 из 1", html);
            Assert.Contains("Проба.mkv", html);
            Assert.IsNull(store.Add(temp.Create("Новая")));
            queue.Schedule();
            var library = new LibraryStore(store);
            while (!library.Results().ContainsKey(2))
                await Task.Delay(20, timeout.Token);
            store.SetEnabled(1, false);
            queue.Cancel(1);
            await stopped.Task.WaitAsync(timeout.Token);
            Assert.AreEqual(1, probe.Calls.Count);
            Assert.IsNull(library.Browse(1));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [TestMethod]
    [DataRow(null, "Dolby Vision P7")]
    [DataRow("FEL", "Dolby Vision P7 FEL")]
    [DataRow("MEL", "Dolby Vision P7 MEL")]
    public async Task PanelShowsOnlySelectedTracksAndKeepsCachedDataWithoutFfprobe(string? layer, string expectedBadge)
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        File.WriteAllText(Path.Combine(root, "Проба.mkv"), "video");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var library = new LibraryStore(store);
        var analysis = FfprobeTests.Parse();
        var cached = analysis with { Video = analysis.Video with { DvLayer = layer } };
        await ScanAsync(library, store.List()[0], new Stub((_, _) => Task.FromResult(new ProbeResult(cached))));
        var file = library.Browse(1)!.Children.Single();
        File.WriteAllText(Path.Combine(root, "Другой.mkv"), "new");
        await using var app = LocalServer.Build(temp.Data, _ => Task.FromResult<string?>(null),
            new Ffprobe(null, TimeSpan.FromSeconds(1)));
        await app.StartAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            async Task<string> Page(string query) => await client.GetStringAsync("/videos?source=1" + query, timeout.Token);
            string listing;
            do
            {
                listing = WebUtility.HtmlDecode(await Page(""));
                if (!listing.Contains("запустить ffprobe"))
                    await Task.Delay(25, timeout.Token);
            } while (!listing.Contains("запустить ffprobe"));
            Assert.Contains($">{expectedBadge}</span>", listing);
            Assert.DoesNotContain("Дубляж", listing);
            Assert.DoesNotContain("Дубляж", WebUtility.HtmlDecode(await Page("&video=123456")));
            var raw = await Page($"&video={file.Id}");
            Assert.DoesNotContain("<test>", raw);
            var html = WebUtility.HtmlDecode(raw);
            foreach (var expected in new[] { "Дубляж <test>", "Atmos", "3840 × 1608", "23,976", "74 Мбит/с",
                         "96 Мбит/с", "Принудительные", "PGS", "Русский", "01:45:00.125" })
                Assert.Contains(expected, html);
            Assert.DoesNotContain(root, html);
            Assert.Contains("Сведения о файле", html);
            Assert.Contains($"#row-{file.Id}", html);
            Assert.DoesNotContain("Другой.mkv", html);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
