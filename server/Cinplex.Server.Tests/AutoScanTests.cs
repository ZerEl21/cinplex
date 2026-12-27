using System.Collections.Concurrent;
using System.Net;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class AutoScanTests
{
    private static readonly ScanTiming Fast = new()
    {
        Tick = TimeSpan.FromMilliseconds(20),
        CheckRoot = TimeSpan.FromMilliseconds(150),
        Quiet = TimeSpan.FromMilliseconds(100),
        Stable = TimeSpan.FromMilliseconds(80),
        Retry = TimeSpan.FromMilliseconds(250)
    };

    internal sealed class Probe : IVideoProbe
    {
        internal readonly ConcurrentQueue<(string Name, long Size)> Calls = new();
        internal Func<CancellationToken, Task>? BeforeResult { get; set; }

        public async Task<ProbeResult> AnalyzeAsync(string path, long size, CancellationToken token)
        {
            Calls.Enqueue((Path.GetFileName(path), size));
            if (BeforeResult is { } run)
                await run(token);
            return new ProbeResult(FfprobeTests.Parse());
        }
    }

    private sealed class Library : IAsyncDisposable
    {
        internal readonly TestFolders Temp = new();
        internal readonly string Root;
        internal readonly FolderStore Store;
        internal readonly LibraryStore Index;
        internal readonly Probe Probe = new();
        internal readonly ScanQueue Queue;

        internal Library(ScanTiming? timing = null)
        {
            Root = Temp.Create("Видео");
            Store = new FolderStore(Temp.Data);
            Assert.IsNull(Store.Add(Root));
            Index = new LibraryStore(Store);
            Queue = new ScanQueue(Store, Index, Probe, timing ?? Fast);
        }

        internal async Task Start()
        {
            await Queue.StartAsync(CancellationToken.None);
            await Until(() => Queue.Sources().Single().Status is { State: ScanState.Ready, Busy: false });
        }

        internal IReadOnlyList<LibraryEntry> Children(long? parent = null) =>
            Index.Browse(1, parent)?.Children ?? [];

        internal long Seen(string path)
        {
            using var db = Store.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT seen FROM media_entries WHERE relative_path = $path";
            query.Parameters.AddWithValue("$path", path);
            return (long)query.ExecuteScalar()!;
        }

        public async ValueTask DisposeAsync()
        {
            await Queue.StopAsync(CancellationToken.None);
            Queue.Dispose();
            Temp.Dispose();
        }
    }

    private static async Task Until(Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!done())
            await Task.Delay(35, timeout.Token);
    }

    [TestMethod]
    public void WritesCannotPostponeDiscoveryOrSplitARename()
    {
        using var watch = new SourceWatch(new MediaFolder(1, "unused", true), Fast);
        var now = DateTime.UtcNow;
        watch.Changed("фильм.mkv", now, WatcherChangeTypes.Created);
        watch.Changed("старое.mkv", now, WatcherChangeTypes.Deleted);
        watch.Changed("новое.mkv", now, WatcherChangeTypes.Renamed, "старое.mkv");
        for (var i = 0; i < 10; i++)
        {
            watch.Changed("фильм.mkv", now + Fast.Tick * i / 10);
            watch.Changed("новое.mkv", now + Fast.Tick * i / 10);
        }
        var first = watch.Take(now + Fast.Tick);
        CollectionAssert.AreEquivalent(new[] { "фильм.mkv", "старое.mkv", "новое.mkv" }, first.Paths);
        Assert.AreEqual("СТАРОЕ.MKV", first.Renames["НОВОЕ.MKV"]);
    }

    [TestMethod]
    public void ChangedAloneDiscoversMissingPathAndDebouncesAnIndexedFile()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var source = store.List().Single();
        var index = new LibraryStore(store);
        var scanner = new MediaScanner(index);
        using var watch = new SourceWatch(source, Fast);
        var now = DateTime.UtcNow;
        const string known = "известный.mkv";
        const string added = @"Сезон\серия.mkv";
        File.WriteAllText(Path.Combine(root, known), "x");
        scanner.Scan(source, _ => { }, CancellationToken.None);
        temp.Create(@"Видео\Сезон");
        using var writer = File.Create(Path.Combine(root, added));
        watch.Changed(known, now);
        watch.Changed(added, now);
        watch.Changed("исчез.mkv", now);
        watch.ResolveChanges(index, now + Fast.Tick);
        watch.Changed(added, now + Fast.Tick);
        var first = watch.Take(now + Fast.Tick);
        CollectionAssert.AreEquivalent(new[] { added, "исчез.mkv" }, first.Paths);
        scanner.Scan(source, _ => { }, CancellationToken.None, first);
        var folder = index.Browse(1)!.Children.Single(e => e.IsDirectory);
        Assert.IsTrue(index.Browse(1, folder.Id)!.Children is [{ Name: "серия.mkv", Size: 0 }]);
        Assert.AreEqual(2, index.Results()[1].Videos);
        for (var i = 1; i <= 30; i++)
        {
            now += Fast.Tick;
            watch.Changed(added, now);
            watch.Changed(known, now);
            watch.ResolveChanges(index, now);
            Assert.IsEmpty(watch.Take(now).Paths);
        }
        CollectionAssert.AreEquivalent(new[] { known, added }, watch.Take(now + Fast.Quiet).Paths);
        Assert.IsEmpty(watch.Take(now + Fast.Retry).Paths);
    }

    [TestMethod]
    public async Task ContinuousDownloadAppearsWhileWritingWithoutWaitingForQuiet()
    {
        var timing = Fast with { Quiet = TimeSpan.FromSeconds(3) };
        await using var lib = new Library(timing);
        await lib.Start();
        var revision = lib.Queue.Revision;
        var path = Path.Combine(lib.Root, "загрузка.mkv");
        long? variant;
        using (var writer = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            writer.SetLength(1024 * 1024);
            writer.Position = writer.Length - 1;
            writer.WriteByte(1);
            writer.Position = 0;
            for (var i = 0; i < 40; i++)
            {
                writer.WriteByte(2);
                writer.Flush();
                await Task.Delay(25);
            }
            Assert.IsTrue(lib.Children() is [{ Name: "загрузка.mkv" }]);
            variant = lib.Children().Single().VariantId;
            Assert.IsNotNull(variant);
            Assert.IsGreaterThan(revision, lib.Queue.Revision);
            var seen = lib.Seen("загрузка.mkv");
            for (var i = 0; i < 12; i++)
            {
                writer.WriteByte(3);
                writer.Flush();
                await Task.Delay(25);
            }
            Assert.AreEqual(seen, lib.Seen("загрузка.mkv"));
            Assert.IsEmpty(lib.Probe.Calls);
        }
        await Until(() => lib.Children() is [{ Video: not null }]);
        Assert.AreEqual(variant, lib.Children().Single().VariantId);
        Assert.AreEqual(("загрузка.mkv", 1024L * 1024), lib.Probe.Calls.Single());
    }

    [TestMethod]
    public async Task BusyProbeCannotBlockSameSourceInIndexOrPanel()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        File.WriteAllText(Path.Combine(root, "долгий.mkv"), "1");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var index = new LibraryStore(store);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe { BeforeResult = token => release.Task.WaitAsync(token) };
        await using var app = LocalServer.Build(temp.Data, _ => Task.FromResult<string?>(null), probe, Fast);
        await app.StartAsync();
        try
        {
            await Until(() => probe.Calls.Count == 1);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var before = await client.GetStringAsync("/library-version");
            using (var writer = File.Create(Path.Combine(root, "торрент.2026.mkv")))
            {
                await Until(() => index.Browse(1)!.Children.Count == 2 && index.Results()[1].Videos == 2);
                Assert.IsTrue(index.Browse(1)!.Children.All(e => e.VariantId.HasValue));
                Assert.AreNotEqual(before, await client.GetStringAsync("/library-version"));
                var html = WebUtility.HtmlDecode(await client.GetStringAsync("/videos?source=1"));
                Assert.Contains("торрент.2026.mkv", html);
                var movie = index.Titles(false).Single();
                var variant = index.Card(false, movie.Id)!.Sources.Single().Variant;
                Assert.Contains($"/movies/{movie.Id}?variant={variant}", html);
                Assert.Contains("торрент", WebUtility.HtmlDecode(await client.GetStringAsync("/movies")));
                var card = WebUtility.HtmlDecode(await client.GetStringAsync($"/movies/{movie.Id}?variant={variant}"));
                Assert.Contains("торрент.2026.mkv", card);
                Assert.Contains($"data-variant-id=\"{variant}\"", card);
                Assert.DoesNotContain("В «Видео»", card);
                Assert.Contains("долгий.mkv", html);
                Assert.Contains("Видео 2", html);
                writer.WriteByte(1);
                writer.Flush();
                release.SetResult();
                await Until(() => index.Browse(1)!.Children.Any(e => e.Video is not null));
                await Task.Delay(Fast.Retry * 2);
                Assert.AreEqual(("долгий.mkv", 1L), probe.Calls.Single());
            }
            await Until(() => index.Browse(1)!.Children.Count(e => e.Video is not null) == 2);
            Assert.AreEqual(("торрент.2026.mkv", 1L), probe.Calls.Last());
            Assert.AreEqual(2, probe.Calls.Count);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [TestMethod]
    public void DebounceIsPerPathAndOverflowRequestsOneReconciliation()
    {
        using var watch = new SourceWatch(new MediaFolder(1, "unused", true), Fast);
        var now = DateTime.UtcNow;
        for (var i = 0; i < 1000; i++)
            watch.Changed("Видео.mkv", now);
        watch.Changed("другой.mkv", now + Fast.Quiet);
        watch.Changed(@"..\вне.mkv", now);
        watch.Changed(@"Каталог.!qB\файл.mkv", now);
        watch.Changed("загрузка.mkv.part", now);
        Assert.IsEmpty(watch.Take(now).Paths);
        CollectionAssert.AreEqual(new[] { "Видео.mkv" }, watch.Take(now + Fast.Quiet).Paths);
        CollectionAssert.AreEqual(new[] { "другой.mkv" }, watch.Take(now + Fast.Quiet * 2).Paths);
        for (var i = 0; i < 5000; i++)
            watch.Changed($"{i}.mkv", now);
        Assert.IsTrue(watch.Take(now + Fast.Quiet).Full);
        Assert.IsEmpty(watch.Take(now + Fast.Quiet).Paths);
    }

    [TestMethod]
    public async Task NewChangedRenamedAndRemovedFilesLeaveOtherBranchesUntouched()
    {
        await using var lib = new Library();
        var archive = lib.Temp.Create(@"Видео\Кино_100%2");
        File.WriteAllText(Path.Combine(archive, "старый.mkv"), "old");
        await lib.Start();
        var stamp = lib.Seen(@"Кино_100%2\старый.mkv");
        var movie = Path.Combine(lib.Root, "кино.MKV");
        File.WriteAllText(movie, "a");
        await Until(() => lib.Children().Any(e => e.Name == "кино.MKV" && e.Video is not null));
        var id = lib.Children().Single(e => !e.IsDirectory).Id;
        File.AppendAllText(movie, "bc");
        await Until(() => lib.Children().Any(e => e.Id == id && e.Size == 3 && e.Video is not null));
        var renamed = Path.Combine(lib.Root, "переименован.mkv");
        File.Move(movie, renamed);
        await Until(() => lib.Children() is [_, { Name: "переименован.mkv", Video: not null }]);
        File.Delete(renamed);
        await Until(() => lib.Children() is [{ Name: "Кино_100%2" }] && lib.Index.Results()[1].Videos == 1);
        Assert.AreEqual(stamp, lib.Seen(@"Кино_100%2\старый.mkv"));
        Assert.AreEqual(1, lib.Probe.Calls.Count(call => call.Name == "старый.mkv"));
        Assert.AreEqual(2, lib.Probe.Calls.Count(call => call.Name == "кино.MKV"));
        Assert.AreEqual(3, lib.Probe.Calls.Count);
    }

    [TestMethod]
    public async Task MovingAWholeSeasonCreatesAndHidesAllDescendants()
    {
        await using var lib = new Library();
        var season = lib.Temp.Create(@"Входящие\Сезон 1");
        for (var i = 1; i <= 12; i++)
            File.WriteAllText(Path.Combine(season, $"S01E{i:D2}.mkv"), "episode");
        await lib.Start();
        var show = Path.Combine(lib.Root, "Кино_100%");
        Directory.Move(lib.Temp.Create("Входящие"), show);
        await Until(() => lib.Index.Results()[1].Videos == 12 && lib.Probe.Calls.Count == 12);
        var old = lib.Children().Single().Id;
        var seasonId = lib.Children(old).Single().Id;
        Assert.AreEqual(12, lib.Children(seasonId).Count);
        // Calls фиксирует начало анализа. Переносим сезон только после
        // публикации всех результатов, иначе последний ещё не попал в кеш.
        await Until(() => lib.Children(seasonId).Count(e => e.Video != null) == 12);
        var variants = lib.Children(seasonId).Select(e => e.VariantId).ToArray();
        Assert.AreEqual(12, variants.Distinct().Count());
        Directory.Move(show, show + "2");
        await Until(() => lib.Children() is [{ Name: "Кино_100%2" }] && lib.Index.Results()[1].Videos == 12);
        Assert.IsNull(lib.Index.Browse(1, seasonId));
        var movedSeason = lib.Children(lib.Children().Single().Id).Single().Id;
        CollectionAssert.AreEqual(variants, lib.Children(movedSeason).Select(e => e.VariantId).ToArray());
        Directory.Move(show + "2", show);
        await Until(() => lib.Children() is [{ Name: "Кино_100%" }] && lib.Children(seasonId).Count == 12);
        Assert.AreEqual(old, lib.Children().Single().Id);
        Directory.Move(show, Path.Combine(lib.Temp.Create("Вне"), "Архив"));
        await Until(() => lib.Index.Results()[1] is { Videos: 0, Folders: 1 });
        Assert.IsEmpty(lib.Children());
        Assert.AreEqual(12, lib.Probe.Calls.Count);
    }

    [TestMethod]
    public async Task DiscOnlyRootAnalyzesJustTheSelectedFilmAndReusesUnchangedClips()
    {
        await using var lib = new Library();
        var disc = new TestDisc(lib.Root);
        disc.Stream("00001");
        disc.Stream("00002");
        disc.Stream("00003");
        disc.Write("00020", ("00001", 0, 120_000_000));
        disc.Write("00021", ("00002", 0, 45_000));
        await lib.Start();
        var tree = lib.Index.Browse(1)!;
        var first = tree.Trail.Single();
        Assert.AreEqual("4K", first.Video?.Quality);
        Assert.AreEqual(0, lib.Index.Results()[1].Videos);
        var second = tree.Disc!.Analysis.Playlists.Single(p => p.Number == "00021");
        Assert.IsTrue(lib.Index.SetPlaylist(1, first.Id, second.Number, second.TimelineKey()));
        Assert.IsNull(lib.Index.Browse(1)!.Trail.Single().Video);
        lib.Queue.Schedule(1);
        await Until(() => lib.Index.Browse(1)?.Trail.Single().Video?.DurationMs == 1000);
        Assert.IsTrue(lib.Index.SetPlaylist(1, first.Id, null, null));
        Assert.AreEqual(first.Video, lib.Index.Browse(1)!.Trail.Single().Video);
        CollectionAssert.AreEqual(new[] { "00001.M2TS", "00002.M2TS" }, lib.Probe.Calls.Select(c => c.Name).ToArray());
    }

    [TestMethod]
    public async Task DiscChangesRefreshTimelineAndKeepManualSelectionAndNeighbours()
    {
        await using var lib = new Library();
        var title = lib.Temp.Create(@"Видео\Диск");
        File.WriteAllText(Path.Combine(title, "интервью.mkv"), "x");
        await lib.Start();
        var id = lib.Children().Single().Id;
        // Публикуем готовый диск одним перемещением. При записи M2TS на месте
        // позднее событие записи может вызвать повторный анализ ещё до смены CLPI.
        var staged = new TestDisc(lib.Temp.Create("Подготовка"));
        staged.Stream("00001");
        var playlist = staged.Write("00020", ("00001", 0, 120_000_000));
        Directory.Move(staged.Bdmv, Path.Combine(title, Path.GetFileName(staged.Bdmv)));
        var disc = new TestDisc(title);
        var mpls = Path.Combine(disc.Playlists, Path.GetFileName(playlist));
        await Until(() => lib.Index.Browse(1, id)?.Trail.Last().Video != null);
        var main = lib.Index.Browse(1, id)!.Disc!.Main!;
        Assert.IsTrue(lib.Index.SetPlaylist(1, id, main.Number, main.TimelineKey()));
        disc.ClipInfo("00001", 0, 120_000_000);
        await Until(() => lib.Index.Browse(1, id)?.Disc?.Main?.Items[0].Extent == BluRay.ClipExtent.Whole);
        File.Delete(mpls);
        await Until(() => lib.Index.Browse(1, id)?.Disc is { ManualNumber: "00020", Main: null });
        Directory.Move(disc.Bdmv, Path.Combine(lib.Temp.Create("Вне"), "BDMV"));
        await Until(() => lib.Index.Results()[1] is { Discs: 0, Videos: 1 } && lib.Children(id).Count == 1);
        Assert.AreEqual(EntryKind.Folder, lib.Children().Single().Kind);
        CollectionAssert.AreEqual(new[] { "интервью.mkv", "00001.M2TS" }, lib.Probe.Calls.Select(c => c.Name).ToArray());
    }

    [TestMethod]
    public async Task PausedTorrentWithOnlyTailWaitsForHeaderThenShowsPreviewUntilWriterCloses()
    {
        var tools = new EmbeddedTests.Tools();
        await using var temp = new Library();
        var sample = Path.Combine(temp.Temp.Create("Образцы"), "sample.mkv");
        await tools.Make(sample, "Не использовать как название серии");
        var bytes = await File.ReadAllBytesAsync(sample);
        var path = Path.Combine(temp.Root, "Орбита.S01E02.mkv");
        using (var tail = File.Create(path))
        {
            tail.Position = bytes.Length - 256;
            tail.Write(bytes.AsSpan(^256..));
        }
        using var queue = new ScanQueue(temp.Store, temp.Index, tools, Fast);
        await queue.StartAsync(default);
        try
        {
            await Until(() => temp.Children().SingleOrDefault()?.Issue == ProbeIssue.Waiting);
            var hit = temp.Index.Search("S01E02").Episodes.Single();
            var variant = hit.Variant!.Value;
            Assert.AreEqual(0, queue.Sources().Single().Status!.Analysis!.Errors);
            var seen = temp.Seen(Path.GetFileName(path));
            await Task.Delay(Fast.Retry * 2);
            Assert.AreEqual(seen, temp.Seen(Path.GetFileName(path)));
            Assert.AreEqual(0, tools.Calls + tools.Headers);

            using (var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                writer.Write(bytes.AsSpan(0, bytes.Length / 2));
                writer.Flush();
                await Until(() => temp.Children().Single() is { Video.Width: 640, Issue: ProbeIssue.Waiting });
                var entry = temp.Index.Card(true, hit.Show.Id, variant)!.Sources.Single().Entry;
                Assert.AreEqual(variant, entry.VariantId);
                Assert.IsNull(entry.Video!.TotalBitRate);
                Assert.AreEqual("rus", entry.Tracks!.Audio.Single().Language);
                Assert.AreEqual(0, tools.Calls);
                var runs = tools.Headers;
                await Task.Delay(Fast.Retry * 2);
                Assert.AreEqual(runs, tools.Headers);
                writer.Write(bytes.AsSpan(bytes.Length / 2));
            }
            await Until(() => temp.Children().Single() is { Video.Width: 640, Issue: null });
            Assert.AreEqual(variant, temp.Children().Single().VariantId);
            Assert.AreEqual(1, tools.Calls);
        }
        finally { await queue.StopAsync(default); }
    }

    [TestMethod]
    public async Task WriterWithPreallocatedSizeDoesNotTriggerProbeOrDelayOtherFiles()
    {
        await using var lib = new Library();
        var temp = Path.Combine(lib.Root, "серия.mkv.!qB");
        File.WriteAllText(temp, "complete");
        File.WriteAllText(Path.Combine(lib.Temp.Create(@"Видео\.unwanted"), "skip.mp4"), "x");
        await lib.Start();
        Assert.IsEmpty(lib.Children());
        var path = Path.Combine(lib.Root, "копия.mkv");
        using (var writer = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
        {
            writer.SetLength(1024);
            await Until(() => lib.Children().Any(e => e.Issue == ProbeIssue.Waiting));
            for (var i = 0; i < 50; i++)
            {
                writer.Position = i * 10;
                writer.WriteByte(1);
                writer.Flush();
            }
            File.Move(temp, Path.Combine(lib.Root, "серия.mkv"));
            await Until(() => lib.Children().Any(e => e.Name == "серия.mkv" && e.Video is not null));
            lib.Queue.Schedule();
            await Until(() => lib.Queue.Sources().Single().Status?.Busy == false);
            Assert.AreEqual(("серия.mkv", 8L), lib.Probe.Calls.Single());
        }
        await Until(() => lib.Children().Count(e => e.Video is not null) == 2);
        Assert.AreEqual(("копия.mkv", 1024L), lib.Probe.Calls.Last());
        Assert.AreEqual(2, lib.Probe.Calls.Count);
    }

    [TestMethod]
    public async Task RescansDuringProbeKeepOnlyLatestRevisionAndTheRestOfTheBatch()
    {
        await using var lib = new Library();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lib.Probe.BeforeResult = token => release.Task.WaitAsync(token);
        foreach (var name in new[] { "а.mkv", "б.mkv", "в.mkv" })
            File.WriteAllText(Path.Combine(lib.Root, name), "1");
        await lib.Queue.StartAsync(CancellationToken.None);
        await Until(() => lib.Probe.Calls.Count == 1);
        var active = lib.Probe.Calls.Single().Name;
        var other = lib.Children().First(e => e.Name != active).Name;
        var untouched = lib.Children().Single(e => e.Name != active && e.Name != other).Name;
        for (var i = 2; i <= 4; i++)
        {
            File.AppendAllText(Path.Combine(lib.Root, active), "2");
            File.AppendAllText(Path.Combine(lib.Root, other), "3");
            await Until(() => lib.Children().Count(e => e.Size == i) == 2);
            var seen = lib.Seen(untouched);
            lib.Queue.Schedule(1);
            await Until(() => lib.Seen(untouched) != seen &&
                lib.Queue.Sources().Single().Status is { Videos: 3, Analysis: { Total: 3, Completed: 0 } });
        }
        File.WriteAllText(Path.Combine(lib.Root, "новое.mp4"), "4");
        await Until(() => lib.Queue.Sources().Single().Status is { Videos: 4, Analysis: { Total: 4, Completed: 0 } });
        var latest = lib.Index.Results()[1].CheckedUtc;
        release.SetResult();
        await Until(() => lib.Queue.Sources().Single().Status is { Busy: false, Analysis.Completed: 4 });
        Assert.AreEqual(latest, lib.Queue.Sources().Single().Status!.CheckedUtc);
        Assert.IsTrue(lib.Children().All(e => e.Video is not null));
        CollectionAssert.AreEquivalent(new[] { (active, 1L), (active, 4L), (other, 4L), (untouched, 1L),
            ("новое.mp4", 1L) }, lib.Probe.Calls.ToArray());
    }

    [TestMethod]
    public async Task ChangesDuringAnalysisAreRecheckedAndShutdownCancelsTheProbe()
    {
        await using var lib = new Library();
        await lib.Start();
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lib.Probe.BeforeResult = token => wait.Task.WaitAsync(token);
        var path = Path.Combine(lib.Root, "первый.mkv");
        File.WriteAllText(path, "1");
        await Until(() => !lib.Probe.Calls.IsEmpty);
        File.AppendAllText(path, "2");
        File.WriteAllText(Path.Combine(lib.Root, "второй.mp4"), "3");
        await Task.Delay(Fast.Quiet * 2);
        wait.SetResult();
        await Until(() => lib.Children().Count(e => e.Video is not null) == 2);
        Assert.AreEqual(3, lib.Probe.Calls.Count);
        Assert.AreEqual(2L, lib.Children().Single(e => e.Name == "первый.mkv").Size);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lib.Probe.BeforeResult = async token =>
        {
            using var registration = token.Register(() => stopped.TrySetResult());
            await Task.Delay(Timeout.Infinite, token);
        };
        File.WriteAllText(Path.Combine(lib.Root, "третий.mp4"), "4");
        await Until(() => lib.Probe.Calls.Count == 4);
        await lib.Queue.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(stopped.Task.IsCompleted);
        File.WriteAllText(Path.Combine(lib.Root, "четвёртый.mp4"), "5");
        await Task.Delay(Fast.Quiet * 2);
        Assert.AreEqual(3, lib.Children().Count);
    }

    [TestMethod]
    public void TemporaryReadFailureRetriesOnceEvenWhenRootReturnsBetweenChecks()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Видео");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var index = new LibraryStore(store);
        var scanner = new MediaScanner(index);
        var source = store.List().Single();
        using var watch = new SourceWatch(source, Fast);
        var now = DateTime.UtcNow;
        watch.CheckRoot(now);
        File.WriteAllText(Path.Combine(root, "ролик.mkv"), "1");
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var old = index.Browse(1)!.Children.Single();
        Directory.Move(root, root + "-offline");
        var (_, status) = scanner.Scan(source, _ => { }, CancellationToken.None,
            retry: path => watch.RetryScan(path, now));
        Assert.AreEqual(ScanState.Unavailable, status.State);
        Assert.AreEqual(old, index.Browse(1)!.Children.Single());
        Directory.Move(root + "-offline", root);
        Assert.IsFalse(watch.Take(now + Fast.Tick).Full);
        var retry = watch.Take(now + Fast.Retry);
        Assert.IsTrue(retry.Full);
        scanner.Scan(source, _ => { }, CancellationToken.None, retry);
        Assert.AreEqual(ScanState.Ready, index.Results()[1].State);
        Assert.AreEqual(old, index.Browse(1)!.Children.Single());
        Assert.IsFalse(watch.Take(now + Fast.Retry * 2).Full);
    }

    [TestMethod]
    public async Task LostRootRetainsCacheAndReconnectsWatcherUntilDisabled()
    {
        await using var lib = new Library();
        File.WriteAllText(Path.Combine(lib.Root, "фильм.mkv"), "1");
        await lib.Start();
        var old = lib.Children().Single();
        var offline = lib.Root + "-offline";
        Directory.Move(lib.Root, offline);
        await Until(() => lib.Index.Results()[1].State == ScanState.Unavailable);
        Assert.AreEqual(old, lib.Children().Single());
        File.WriteAllText(Path.Combine(offline, "ещё.mkv"), "2");
        Directory.Move(offline, lib.Root);
        await Until(() => lib.Index.Results()[1].State == ScanState.Ready &&
            lib.Children().Count(e => e.Video is not null) == 2);
        File.Delete(Path.Combine(lib.Root, "ещё.mkv"));
        await Until(() => lib.Index.Results()[1].Videos == 1);
        Assert.AreEqual(old, lib.Children().Single());
        Assert.AreEqual(2, lib.Probe.Calls.Count);
        lib.Store.SetEnabled(1, false);
        lib.Queue.Cancel(1);
        var last = lib.Index.Results()[1];
        File.WriteAllText(Path.Combine(lib.Root, "позже.mkv"), "3");
        await Task.Delay(Fast.Quiet * 3);
        Assert.AreEqual(last, lib.Index.Results()[1]);
        lib.Store.SetEnabled(1, true);
        lib.Queue.Schedule(1);
        await Until(() => lib.Children().Count(e => e.Video is not null) == 2);
    }

    [TestMethod]
    public async Task EventAfterParentWasEnumeratedSurvivesRunningScan()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Источник");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var source = store.List().Single();
        using var watch = new SourceWatch(source, Fast);
        watch.CheckRoot(DateTime.UtcNow);
        var index = new LibraryStore(store);
        var scanner = new MediaScanner(index);
        var added = false;
        scanner.Scan(source, _ =>
        {
            if (!added)
            {
                added = true;
                File.WriteAllText(Path.Combine(root, "после.mkv"), "1");
            }
        }, CancellationToken.None);
        Assert.IsEmpty(index.Browse(1)!.Children);
        ScanChanges? changes = null;
        await Until(() => (changes = watch.Take(DateTime.UtcNow)) is { Paths.Length: > 0 });
        scanner.Scan(source, _ => { }, CancellationToken.None, changes);
        Assert.AreEqual("после.mkv", index.Browse(1)!.Children.Single().Name);
    }

    [TestMethod]
    public async Task EmptyFileAndExclusiveLockWaitWithoutRepeatedScans()
    {
        await using var lib = new Library();
        var file = Path.Combine(lib.Root, "пауза.mkv");
        File.WriteAllBytes(file, []);
        await lib.Start();
        Assert.AreEqual(ProbeIssue.Waiting, lib.Children().Single().Issue);
        var first = lib.Index.Results()[1];
        using (var stream = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.WriteByte(1);
            stream.Flush();
            await Task.Delay(Fast.Retry * 3);
            Assert.AreEqual(first, lib.Index.Results()[1]);
            Assert.IsEmpty(lib.Probe.Calls);
        }
        await Until(() => lib.Children().Single().Video is not null);
        Assert.AreEqual(("пауза.mkv", 1L), lib.Probe.Calls.Single());
    }

    [TestMethod]
    public async Task DisconnectDuringAnalysisCancelsItAndReconnectRetries()
    {
        await using var lib = new Library();
        await lib.Start();
        lib.Probe.BeforeResult = token => Task.Delay(Timeout.Infinite, token);
        var path = Path.Combine(lib.Root, "проба.mkv");
        File.WriteAllText(path, "1");
        await Until(() => lib.Probe.Calls.Count == 1);
        var offline = lib.Root + "-offline";
        // Windows не даёт переместить каталог с открытым файлом внутри.
        // У самого файла есть FileShare.Delete, временно выносим его отдельно.
        var parked = Path.Combine(lib.Temp.Create("Вне"), "проба.mkv");
        File.Move(path, parked);
        Directory.Move(lib.Root, offline);
        await Until(() => lib.Index.Results()[1].State == ScanState.Unavailable);
        Assert.IsNull(lib.Children().Single().Video);
        lib.Probe.BeforeResult = null;
        File.Move(parked, Path.Combine(offline, "проба.mkv"));
        Directory.Move(offline, lib.Root);
        await Until(() => lib.Children().Single().Video is not null);
        Assert.AreEqual(2, lib.Probe.Calls.Count);
    }

    [TestMethod]
    public async Task ControlScanFindsUnreportedChangesAndKeepsCachedVideo()
    {
        // Готовим данные до запуска наблюдателя. При записи прямо в новый MKV
        // поздний Changed может вызвать ещё один анализ во время контрольного обхода.
        // Смену метки старого файла может дать только полный обход.
        await using var lib = new Library(Fast with { Tick = TimeSpan.FromSeconds(1) });
        File.WriteAllText(Path.Combine(lib.Root, "старый.mkv"), "1");
        var pending = Path.Combine(lib.Root, "новый.mkv.tmp");
        File.WriteAllText(pending, "2");
        await lib.Start();
        var now = DateTime.UtcNow;
        Assert.AreEqual(6, lib.Queue.IntervalHours);
        var revision = lib.Queue.Revision;
        lib.Queue.CheckSchedule(now.AddHours(1));
        Assert.AreEqual(revision, lib.Queue.Revision);
        lib.Queue.IntervalHours = 2;
        var stamp = lib.Seen("старый.mkv");
        File.Move(pending, Path.Combine(lib.Root, "новый.mkv"));
        lib.Queue.CheckSchedule(now.AddHours(2));
        await Until(() => lib.Children().Count(e => e.Video is not null) == 2);
        Assert.AreNotEqual(stamp, lib.Seen("старый.mkv"));
        Assert.IsGreaterThan(revision, lib.Queue.Revision);
        CollectionAssert.AreEqual(new[] { "старый.mkv", "новый.mkv" }, lib.Probe.Calls.Select(call => call.Name).ToArray());
        Assert.AreEqual(2, new FolderStore(lib.Temp.Data).ScanIntervalHours);
    }

    [TestMethod]
    public void TargetedScanStartsAtMissingParentAndHandlesLostRootWithoutClearingIndex()
    {
        using var temp = new TestFolders();
        var root = temp.Create("Источник");
        var store = new FolderStore(temp.Data);
        Assert.IsNull(store.Add(root));
        var index = new LibraryStore(store);
        var scanner = new MediaScanner(index);
        var source = store.List().Single();
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var directory = temp.Create(@"Источник\Сериал\Сезон");
        File.WriteAllText(Path.Combine(directory, "1.mkv"), "1");
        File.WriteAllText(Path.Combine(directory, "2.mkv"), "2");
        var changed = new ScanChanges([@"Сериал\Сезон\1.mkv"], []);
        var (_, status) = scanner.Scan(source, _ => { }, CancellationToken.None, changed);
        Assert.AreEqual(2, status.Videos);
        var old = index.Browse(1)!.Children.Single();
        Directory.Move(root, root + "-offline");
        scanner.Scan(source, _ => { }, CancellationToken.None, changed);
        Assert.AreEqual(ScanState.Unavailable, index.Results()[1].State);
        Assert.AreEqual(old, index.Browse(1)!.Children.Single());
    }
}
