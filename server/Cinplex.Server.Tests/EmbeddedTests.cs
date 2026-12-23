using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Recognition;
using Cinplex.Server.Sources;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class EmbeddedTests
{
    internal sealed class Tools : IVideoProbe
    {
        private readonly Ffprobe probe;
        private readonly string ffmpeg;
        internal int Calls, Headers;
        internal VideoAnalysis? Last;

        internal Tools()
        {
            var path = Ffprobe.Find(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH"));
            ffmpeg = Path.Combine(Path.GetDirectoryName(path) ?? "", "ffmpeg.exe");
            if (path == null || !File.Exists(ffmpeg))
                Assert.Inconclusive("Для проверки вложений нужны ffmpeg и ffprobe.");
            probe = new Ffprobe(path, TimeSpan.FromSeconds(15));
        }

        public async Task<ProbeResult> AnalyzeAsync(string path, long size, CancellationToken token)
        {
            Calls++;
            var result = await probe.AnalyzeAsync(path, size, token);
            Last = result.Analysis;
            return result;
        }

        public Task<ProbeResult> ReadHeadersAsync(string path, long size, CancellationToken token)
        {
            Headers++;
            return probe.ReadHeadersAsync(path, size, token);
        }

        internal async Task Make(string path, string? title, params (string Name, byte[] Bytes, string Mime)[] files)
        {
            using var temp = new TestFolders();
            var start = new ProcessStartInfo(ffmpeg)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                ArgumentList = { "-v", "error", "-f", "lavfi", "-i", "color=s=640x360:r=24:d=1",
                    "-f", "lavfi", "-i", "sine=d=1" }
            };
            void Add(params string[] args)
            {
                foreach (var arg in args)
                    start.ArgumentList.Add(arg);
            }
            bool mp4 = path.EndsWith(".mp4", StringComparison.Ordinal);
            if (mp4)
            {
                var cover = Path.Combine(temp.Create("Files"), "cover.jpg");
                File.WriteAllBytes(cover, files.Single().Bytes);
                Add("-i", cover, "-map", "0:v", "-map", "1:a", "-map", "2:v",
                    "-c:v:1", "copy", "-disposition:v:1", "attached_pic");
            }
            Add("-c:v:0", "mpeg4", "-c:a", "aac", "-metadata:s:a:0", "language=rus", "-metadata:s:a:0", "title=Тон");
            if (title != null)
                Add("-metadata", "title=" + title);
            for (int i = 0; !mp4 && i < files.Length; i++)
            {
                var file = Path.Combine(temp.Create("Files"), $"{i}.bin");
                File.WriteAllBytes(file, files[i].Bytes);
                Add("-attach", file, $"-metadata:s:t:{i}", "filename=" + files[i].Name,
                    $"-metadata:s:t:{i}", "mimetype=" + files[i].Mime);
            }
            Add(path);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            Assert.AreEqual(0, process.ExitCode);
        }
    }

    private static byte[] ImageBytes(Color color, bool png = false, int width = 600, int height = 900)
    {
        using var bitmap = new Bitmap(width, height);
        using (var g = Graphics.FromImage(bitmap))
            g.Clear(color);
        using var stream = new MemoryStream();
        bitmap.Save(stream, png ? ImageFormat.Png : ImageFormat.Jpeg);
        return stream.ToArray();
    }

    internal static async Task Analyze(Index index, IVideoProbe tools, int source = 1, params string[] paths)
    {
        var scan = index.Scan(source, paths);
        var queue = new Queue<long>();
        var worker = new VideoAnalyzer(index.Library, tools, index.Store.List()[source - 1], (_, id) => queue.Enqueue(id));
        worker.Update(scan, index.Library.Results()[source].Videos, default);
        while (queue.TryDequeue(out var id))
            await worker.AnalyzeAsync(id, default);
        Assert.IsFalse(worker.Progress.Failed);
        Assert.IsFalse(worker.Progress.Busy);
    }

    [TestMethod]
    public async Task RealMkvSkipsCorruptOversizedUnknownAndUnmarkedAttachmentsAndServesOnlyCurrentJpeg()
    {
        var tools = new Tools();
        using var index = new Index();
        var path = Path.Combine(index.Root(1), "2. Тайна озера.mkv");
        var png = ImageBytes(Color.Purple, true);
        await tools.Make(path, "Lake Mystery (2002) UHD BDRemux 2160p HDR",
            ("poster.jpg", [1, 2, 3], "image/jpeg"),
            ("poster.jpeg", new byte[PosterExtractor.MaxBytes + 1], "image/jpeg"),
            ("screenshot.png", png, "image/png"),
            ("report.pdf", "Not an image"u8.ToArray(), "application/pdf"),
            ("../poster.png", png, "image/png"),
            ("Cover.jpg", ImageBytes(Color.Gold), "image/jpeg"),
            ("small_cover.png", png, "image/png"));
        var length = new FileInfo(path).Length;
        var modified = File.GetLastWriteTimeUtc(path);
        await Analyze(index, tools);
        Assert.IsNotNull(tools.Last);
        Assert.AreEqual(640, tools.Last.Video.Width);
        Assert.AreEqual("Тон", tools.Last.Tracks.Audio.Single().Title);
        Assert.IsTrue(tools.Last.Embedded.Pictures.Any(p => p.Name == "Cover.jpg" && p.Attached));
        var movie = index.Movie;
        Assert.AreEqual("Тайна озера", movie.Title.Name);
        Assert.AreEqual("Lake Mystery", movie.Title.Alternate);
        Assert.AreEqual(2002, movie.Title.Year);
        Assert.AreEqual("Container", index.Sql("SELECT source FROM title_names WHERE role = 'Alternate'"));
        Assert.AreEqual("PairedNames", index.Sql("SELECT reason FROM recognition_results"));
        Assert.AreEqual("Container", index.Sql("SELECT json_extract(evidence, '$[#-1].Source') FROM recognition_results"));
        Assert.AreEqual(7L, index.Sql("SELECT json_extract(embedded, '$.Selected') FROM video_analysis"));
        Assert.IsNotNull(movie.Title.Poster);
        Assert.AreEqual(length, new FileInfo(path).Length);
        Assert.AreEqual(modified, File.GetLastWriteTimeUtc(path));
        Assert.IsFalse(File.Exists(Path.Combine(index.Root(1), "poster.png")));
        await Analyze(index, tools);
        Assert.AreEqual(1, tools.Calls);
        Assert.AreEqual(0, tools.Headers);

        await using var server = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null), tools);
        await server.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
            var url = movie.Title.PosterUrl;
            Assert.Contains(url, await client.GetStringAsync("/movies"));
            Assert.Contains(url, await client.GetStringAsync($"/movies/{movie.Title.Id}"));
            using var response = await client.GetAsync(url);
            Assert.AreEqual("image/jpeg", response.Content.Headers.ContentType?.MediaType);
            using var image = new Bitmap(await response.Content.ReadAsStreamAsync());
            Assert.AreEqual(new Size(400, 600), image.Size);
            Assert.IsGreaterThan(200, (int)image.GetPixel(10, 10).R);
            Assert.IsLessThan(30, (int)image.GetPixel(10, 10).B);
            foreach (var bad in new[] { url + "0", "/posters/1/cinplex.db", $"/posters/999/{movie.Title.Poster}" })
                Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(bad)).StatusCode);
            index.Store.SetEnabled(1, false);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    [DataRow("poster.jpg", true)]
    [DataRow("small_COVER.png", true)]
    [DataRow("Front-Cover.jpeg", true)]
    [DataRow("Folder.jpg", true)]
    [DataRow("ПОСТЕР.png", true)]
    [DataRow("cover_land.jpg", false)]
    [DataRow("snapshot.png", false)]
    [DataRow("logo.jpg", false)]
    [DataRow("poster.jpg.exe", false)]
    [DataRow("..\\cover.jpg", false)]
    [DataRow("broken", false)]
    [DataRow("wide", false)]
    [DataRow("limit", false)]
    public async Task OnlyValidMarkedCoverCanCreateLocalMovie(string name, bool allowed)
    {
        var tools = new Tools();
        using var index = new Index();
        bool png = name.EndsWith(".png", StringComparison.Ordinal);
        var bytes = name switch
        {
            "broken" => [0xff, 0xd8, 0, 0, 0],
            "wide" => ImageBytes(Color.Green, width: 900, height: 600),
            "limit" => ImageBytes(Color.Green, width: 100, height: 6001),
            _ => ImageBytes(Color.Teal, png)
        };
        var filename = name.Contains('.') ? name : "Cover.jpg";
        await tools.Make(Path.Combine(index.Root(1), "Предел.mkv"), null,
            (filename, bytes, png ? "image/png" : "image/jpeg"));
        await Analyze(index, tools);
        Assert.AreEqual(allowed, index.Movies.Count == 1, name);
        var entry = index.Library.Browse(1)!.Children.Single();
        Assert.AreEqual(640, entry.Video?.Width);
        if (allowed)
        {
            Assert.IsNull(index.Movie.Title.Year);
            Assert.IsNull(index.Movie.Title.Alternate);
            Assert.IsNotNull(index.Movie.Title.Poster);
            Assert.AreEqual("LocalPoster", index.Sql("SELECT reason FROM recognition_results"));
            Assert.AreEqual(0L, index.Sql("SELECT recognized FROM recognition_results"));
        }
        await Analyze(index, tools);
        Assert.AreEqual(1, tools.Calls);
    }

    [TestMethod]
    public async Task IdenticalPostersStaySeparateUntilRenameThenReconcileAcrossRootsAndSurviveLossAndReplacement()
    {
        var tools = new Tools();
        using var index = new Index();
        var first = Path.Combine(index.Root(1), "Море.mkv");
        var second = Path.Combine(index.Root(2), "Море.mkv");
        await tools.Make(first, null, ("poster.png", ImageBytes(Color.Coral, true), "image/png"));
        File.Copy(first, second);
        await Analyze(index, tools);
        var local = index.Movie;
        var source = local.Sources.Single();
        var key = local.Title.Poster!;
        await Analyze(index, tools, 2);
        Assert.HasCount(2, index.Movies);
        Assert.AreEqual(1, index.Movies.Select(m => m.Poster).Distinct().Count());
        File.Move(first, first = Path.Combine(index.Root(1), "Море.2020.mkv"));
        await Analyze(index, tools);
        var refined = index.Library.Card(false, local.Title.Id)!;
        Assert.IsNotNull(refined);
        Assert.AreEqual(2020, refined.Title.Year);
        Assert.AreEqual(source.Variant, refined.Sources.Single().Variant);
        Assert.AreEqual(source.Entry.AssetId, refined.Sources.Single().Entry.AssetId);
        File.Move(second, Path.Combine(index.Root(2), "Море.2020.MVO.mkv"));
        await Analyze(index, tools, 2);
        Assert.AreEqual(2, index.Movie.Title.Variants);
        Assert.AreEqual(local.Title.Id, index.Movie.Title.Id);
        Assert.AreEqual(2, tools.Calls);
        index.Store.SetEnabled(2, false);
        var away = Path.Combine(index.Temp.Create("Away"), "parked");
        File.Move(first, away);
        index.Scan(1);
        Assert.IsEmpty(index.Movies);
        Assert.IsNull(index.Library.MoviePoster(local.Title.Id, key));
        File.Move(away, first);
        index.Restart();
        await Analyze(index, tools);
        Assert.AreEqual(local.Title.Id, index.Movie.Title.Id);
        Assert.AreEqual(source.Variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual(2, tools.Calls);
        File.Delete(Directory.GetFiles(Path.Combine(index.Temp.Data, "cache", "posters")).Single());
        await Analyze(index, tools);
        Assert.AreEqual(2, tools.Calls);
        Assert.AreEqual(0, tools.Headers);
        Assert.IsNotNull(index.Library.MoviePoster(local.Title.Id, key));
        File.Move(first, away);
        await tools.Make(first, "Море (2020)", ("Cover.jpg", ImageBytes(Color.Blue), "image/jpeg"));
        index.Scan(1);
        Assert.IsNull(index.Movie.Title.Poster);
        Assert.AreNotEqual(source.Variant, index.Movie.Sources.Single().Variant);
        await Analyze(index, tools);
        Assert.AreNotEqual(key, index.Movie.Title.Poster);
        Assert.IsNull(index.Library.MoviePoster(local.Title.Id, key));
        Assert.AreEqual(3, tools.Calls);
    }

    [TestMethod]
    public async Task RepeatedAttachmentNameChoosesLargerAndRecordsItsActualIndex()
    {
        var tools = new Tools();
        using var index = new Index();
        await tools.Make(Path.Combine(index.Root(1), "Озеро.mkv"), "Озеро (2018)",
            ("Cover.jpg", ImageBytes(Color.Blue, width: 120, height: 180), "image/jpeg"),
            ("Cover.jpg", ImageBytes(Color.Gold), "image/jpeg"));
        await Analyze(index, tools);
        var title = index.Movie.Title;
        using var data = new MemoryStream(index.Library.MoviePoster(title.Id, title.Poster!)!);
        using var poster = new Bitmap(data);
        Assert.AreEqual(new Size(400, 600), poster.Size);
        Assert.AreEqual(3L, index.Sql("SELECT json_extract(embedded, '$.Selected') FROM video_analysis"));
    }

    [TestMethod]
    public async Task BrokenCacheDoesNotLoseMetadataAndThumbnailRegeneratesWithoutAnotherProcess()
    {
        var tools = new Tools();
        using var index = new Index();
        await tools.Make(Path.Combine(index.Root(1), "Лес.mkv"), "Лес (2017)",
            ("Cover.jpg", ImageBytes(Color.ForestGreen), "image/jpeg"));
        var cache = Path.Combine(index.Temp.Data, "cache");
        File.WriteAllText(cache, "synthetic path conflict");
        await Analyze(index, tools);
        var first = index.Movie;
        Assert.AreEqual(2017, first.Title.Year);
        Assert.IsNull(first.Title.Poster);
        Assert.AreEqual(640, first.Sources.Single().Entry.Video?.Width);
        Assert.AreEqual("CacheError", index.Sql("SELECT json_extract(embedded, '$.Cover') FROM video_analysis"));
        File.Delete(cache);
        await Analyze(index, tools);
        var key = index.Movie.Title.Poster!;
        var poster = Path.Combine(cache, "posters", key + ".jpg");
        File.WriteAllText(poster, "corrupt");
        Assert.IsNull(index.Library.MoviePoster(first.Title.Id, key));
        await Analyze(index, tools);
        Assert.IsNotNull(index.Library.MoviePoster(first.Title.Id, key));
        Assert.AreEqual(1, tools.Calls);
        Assert.AreEqual(0, tools.Headers);
        index.Store.Remove(1);
        Assert.IsNull(index.Library.MoviePoster(first.Title.Id, key));
        index.Restart();
        Assert.IsFalse(File.Exists(poster));
    }

    [TestMethod]
    public async Task CancelAfterProbeDropsPostersAndTitleAndNextRunFinishes()
    {
        using var index = new Index();
        var tools = new Tools();
        await tools.Make(Path.Combine(index.Root(1), "Море.mkv"), "Море (2022)",
            ("Cover.jpg", ImageBytes(Color.Blue), "image/jpeg"));
        using var stop = new CancellationTokenSource();
        long place = 0;
        var worker = new VideoAnalyzer(index.Library, new CancelProbe(tools, stop), index.Store.List()[0],
            (_, id) => place = id);
        worker.Update(index.Scan(1), 1, default);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => worker.AnalyzeAsync(place, stop.Token));
        Assert.IsEmpty(index.Movies);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM video_analysis"));
        Assert.IsFalse(Directory.Exists(Path.Combine(index.Temp.Data, "cache")));
        index.Restart();
        await Analyze(index, tools);
        Assert.AreEqual(2022, index.Movie.Title.Year);
        Assert.IsNotNull(index.Movie.Title.Poster);
    }

    private sealed class CancelProbe(Tools tools, CancellationTokenSource stop) : IVideoProbe
    {
        public async Task<ProbeResult> AnalyzeAsync(string path, long size, CancellationToken token)
        {
            var result = await tools.AnalyzeAsync(path, size, token);
            stop.Cancel();
            return result;
        }
    }

    [TestMethod]
    public async Task Upgrade44PreservesTechnicalCacheMplsAndIdsAndResumesHeadersOnly()
    {
        var tools = new Tools();
        using var index = new Index();
        index.Store.ScanIntervalHours = 19;
        var disc = new TestDisc(index.Temp.Create(@"Видео\Лес (2010)"));
        disc.Stream("00001");
        disc.ClipInfo("00001", 0, 120_000_000);
        disc.Write("00020", ("00001", 0, 120_000_000));
        var root = index.Root(1);
        await tools.Make(Path.Combine(root, "Маяк.2019.mkv"), "The Lighthouse (2019)",
            ("Cover.jpg", ImageBytes(Color.Teal), "image/jpeg"));
        await tools.Make(Path.Combine(root, "Юг.S01E02.mkv"), "Юг (2016) S01E02");
        index.Add(1, "bad.mkv");
        index.Add(2, "Юг.S02E02.mkv");
        var scan = index.Scan(1);
        index.Scan(2);
        var directory = index.Library.Browse(1)!.Children.Single(e => e.IsDirectory).Id;
        var main = index.Library.Browse(1, directory)!.Disc!.Main!;
        Assert.IsTrue(index.Library.SetPlaylist(1, directory, main.Number, main.TimelineKey()));
        index.Store.SetEnabled(2, false);
        foreach (var file in index.Library.PendingVideos(1, scan, default).Files)
            Assert.IsTrue(index.Library.TrySaveVideo(1, file, file.Name == "bad.mkv" ?
                ProbeResult.Failure(ProbeIssue.Invalid) : new ProbeResult(FfprobeTests.Parse()), default));
        var show = index.Show;
        var movie = index.Movies.Single(t => t.Year == 2019);
        const string tech = "SELECT group_concat(coalesce(video || tracks, issue)) FROM video_analysis ORDER BY entry_id";
        const string ids = "SELECT group_concat(entry_id || ':' || asset_id || ':' || variant_id) FROM asset_locations ORDER BY entry_id";
        var bytes = index.Sql(tech);
        var before = index.Sql(ids);
        index.Sql(VariantMigrationTests.Stage45 + """
            UPDATE recognition_results SET rules_version=2, evidence=json_remove(evidence, '$[#-1]')
                WHERE embedded_revision IS NOT NULL;
            UPDATE recognition_results SET rules_version=2;
            ALTER TABLE recognition_results DROP COLUMN last_title_id;
            ALTER TABLE recognition_results DROP COLUMN embedded_revision;
            ALTER TABLE video_analysis DROP COLUMN embedded;
            ALTER TABLE media_folders DROP COLUMN analysis_generation;
            DROP INDEX recognition_by_variant;
            """);
        index.Restart();
        Assert.IsGreaterThan(0, index.Library.BackfillCatalog(default).Sum());
        var queue = new Queue<long>();
        var source = index.Store.List()[0];
        var worker = new VideoAnalyzer(index.Library, tools, source, (_, id) => queue.Enqueue(id));
        worker.Update(index.Scan(1), 3, default);
        Assert.HasCount(2, queue);
        await worker.AnalyzeAsync(queue.Dequeue(), default);
        worker.Cancel();
        await worker.AnalyzeAsync(queue.Dequeue(), default);
        Assert.AreEqual(1, tools.Headers);
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM video_analysis WHERE embedded IS NOT NULL"));
        index.Restart();
        await Analyze(index, new Ffprobe(null, TimeSpan.FromSeconds(1)));
        Assert.AreEqual(bytes, index.Sql(tech));
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM video_analysis WHERE embedded IS NOT NULL"));
        var pending = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        Assert.IsTrue(pending.HeadersOnly);
        Assert.IsTrue(index.Library.TrySaveVideo(1, pending, ProbeResult.Failure(ProbeIssue.Timeout), default));
        Assert.AreEqual(bytes, index.Sql(tech));
        index.Restart();
        await Analyze(index, tools);
        index.Restart();
        await Analyze(index, tools);
        Assert.AreEqual(2, tools.Headers);
        Assert.AreEqual(0, tools.Calls);
        Assert.AreEqual(bytes, index.Sql(tech));
        Assert.AreEqual(before, index.Sql(ids));
        Assert.AreEqual(19, index.Store.ScanIntervalHours);
        Assert.IsFalse(index.Store.List()[1].Enabled);
        Assert.AreEqual("00020", index.Library.Browse(1, directory)!.Disc!.ManualNumber);
        Assert.AreEqual(show.Title.Id, index.Show.Title.Id);
        Assert.AreEqual(show.Sources.Single().EpisodeId, index.Show.Sources.Single().EpisodeId);
        Assert.AreEqual(2016, index.Show.Title.Year);
        var updated = index.Library.Card(false, movie.Id)!;
        Assert.AreEqual("The Lighthouse", updated.Title.Alternate);
        Assert.IsNotNull(updated.Title.Poster);
        Assert.AreEqual("4K", updated.Sources.Single().Entry.Video?.Quality);
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
        Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
    }

    [TestMethod]
    public async Task RealMp4UsesOnlyCovrAndKeepsVideoAndTitle()
    {
        var tools = new Tools();
        using var index = new Index();
        await tools.Make(Path.Combine(index.Root(1), "River.mp4"), "River (2018)",
            ("poster.jpg", ImageBytes(Color.Green), "image/jpeg"));
        await Analyze(index, tools);
        Assert.AreEqual(640, index.Movie.Sources.Single().Entry.Video?.Width);
        Assert.AreEqual(2018, index.Movie.Title.Year);
        Assert.IsNotNull(index.Movie.Title.Poster);
    }
}
