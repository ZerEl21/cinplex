using System.Net;
using System.Text.Json;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class ClientApiTests
{
    private const string Api = "/api/v1";
    private const string Source = Api + "/sources/1";
    private readonly TestFolders temp = new();
    private readonly HttpClient client = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
    private readonly WebApplication app;
    private readonly FolderStore folders;
    private readonly LibraryStore library;
    private readonly string root;
    private readonly string file;
    private int externalRequests;

    private sealed class Offline(Action request) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            request();
            throw new HttpRequestException();
        }
    }

    public ClientApiTests()
    {
        root = temp.Create(@"private-parent\Видео");
        file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Архив")).FullName, "00017.mkv");
        File.WriteAllBytes(file, [1, 2, 3, 4, 5]);
        var timing = new ScanTiming { Stable = TimeSpan.FromHours(1), Tick = TimeSpan.FromHours(1) };
        app = LocalServer.Build(temp.Data, _ => throw new InvalidOperationException(), timing: timing,
            connections: store => new MovieConnections(store, _ => new Offline(() => Interlocked.Increment(ref externalRequests))));
        folders = app.Services.GetRequiredService<FolderStore>();
        library = app.Services.GetRequiredService<LibraryStore>();
        Assert.IsNull(folders.Add(root));
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        temp.Dispose();
        Assert.AreEqual(0, externalRequests);
    }

    private async Task Start()
    {
        await app.StartAsync();
        client.BaseAddress = new Uri(app.Urls.Single());
        Assert.IsTrue(IPAddress.IsLoopback(IPAddress.Parse(client.BaseAddress.Host)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (library.Results().GetValueOrDefault(1)?.State != ScanState.Ready)
            await Task.Delay(20, timeout.Token);
    }

    private async Task<JsonElement> Get(string path)
    {
        using var response = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.IsFalse(response.Headers.Contains("Set-Cookie"));
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync());
    }

    private async Task Missing(string path)
    {
        using var response = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual("", await response.Content.ReadAsStringAsync());
    }

    private static void Fields(JsonElement item, params string[] names) =>
        CollectionAssert.AreEquivalent(names, item.EnumerateObject().Select(field => field.Name).ToArray());

    [TestMethod]
    public async Task CatalogUsesPanelIdsAndDoesNotNeedAnalysisOrAnOnlineDisk()
    {
        foreach (var name in new[] { "Ёлки.2019.mkv", "Ёлки.2019.1080p.mkv", "Маяк.2020.mp4",
            "Орбита.S02E01.mkv", "Орбита.S02E02.mkv", "Орбита.S00E01.mkv" })
            File.WriteAllText(Path.Combine(root, name), "synthetic");
        await Start();
        var movies = library.Titles(false);
        Assert.HasCount(2, movies);
        var page = await Get(Api + "/movies?limit=1");
        Assert.IsTrue(page.GetProperty("more").GetBoolean());
        Assert.AreEqual(movies[0].Id, page.GetProperty("items")[0].GetProperty("id").GetInt64());
        page = await Get(Api + "/movies?offset=1&limit=1");
        Assert.IsFalse(page.GetProperty("more").GetBoolean());
        Assert.AreEqual(movies[1].Id, page.GetProperty("items")[0].GetProperty("id").GetInt64());
        var title = movies.Single(m => m.Name == "Ёлки");
        var movie = await Get($"{Api}/movies/{title.Id}");
        Assert.AreEqual(2, movie.GetProperty("variants").GetArrayLength());
        Assert.DoesNotContain("private-parent", movie.ToString());
        var variant = movie.GetProperty("variants")[0].GetProperty("variantId").GetInt64();
        var detail = await Get($"{Api}/variants/{variant}");
        Assert.AreEqual(title.Id, detail.GetProperty("titleId").GetInt64());
        Assert.AreEqual(JsonValueKind.Null, detail.GetProperty("analysis").ValueKind);
        var hits = (await Get(Api + "/search?q=" + Uri.EscapeDataString("елКИ 2019"))).GetProperty("items");
        Assert.AreEqual(title.Id, hits[0].GetProperty("titleId").GetInt64());
        Assert.AreEqual(3, hits.GetArrayLength());
        var show = library.Titles(true).Single();
        var seasons = (await Get($"{Api}/series/{show.Id}")).GetProperty("seasons");
        Assert.AreEqual(2, seasons[0].GetProperty("number").GetInt32());
        Assert.AreEqual(0, seasons[1].GetProperty("number").GetInt32());
        var path = $"{Api}/series/{show.Id}/seasons/2";
        var season = await Get(path);
        var first = season.GetProperty("episodes")[0];
        Assert.AreEqual(first.GetProperty("id").GetInt64(), season.GetProperty("focusEpisodeId").GetInt64());
        var hit = (await Get(Api + "/search?q=S02E02")).GetProperty("items")[0];
        Assert.AreEqual(season.GetProperty("episodes")[1].GetProperty("id").GetInt64(), hit.GetProperty("episodeId").GetInt64());
        await Missing($"{Api}/series/{show.Id}/seasons/1");
        await Missing($"{Api}/series/{title.Id}");
        await Missing($"{Api}/movies/{show.Id}");
        await Missing(Api + "/recent");
        Directory.Move(root, root + "-offline");
        Assert.AreEqual(title.Id, (await Get($"{Api}/variants/{variant}")).GetProperty("titleId").GetInt64());
        using var head = await client.SendAsync(new(HttpMethod.Head, $"/media/{variant}"));
        Assert.AreEqual(HttpStatusCode.NotFound, head.StatusCode);
        folders.SetEnabled(1, false);
        await Missing($"{Api}/movies/{title.Id}");
        await Missing($"{Api}/variants/{variant}");
        await Missing(path);
        Assert.AreEqual(0, (await Get(Api + "/search?q=2019")).GetProperty("items").GetArrayLength());
    }

    [TestMethod]
    public async Task ContinueLinksSeasonMovieAndUnknownFileToTheirOwnProgress()
    {
        foreach (var name in new[] { "Маяк.2019.mkv", "Орбита.S01E01.mkv", "Орбита.S01E02.mkv" })
            File.WriteAllText(Path.Combine(root, name), "synthetic");
        await Start();
        var movie = library.Titles(false).Single();
        var show = library.Titles(true).Single();
        var episodes = library.Card(true, show.Id)!.Sources;
        var unknown = (await FindFile()).GetProperty("variantId").GetInt64();
        var film = library.Card(false, movie.Id)!.Sources.Single().Variant;
        Assert.AreEqual(0, (await Get(Api + "/continue")).GetProperty("items").GetArrayLength());
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = $"""
            INSERT INTO watch_progress(variant_id, position_ms, watched, last_played_utc)
            VALUES ({film}, 33000, 0, 1), ({unknown}, 44000, 0, 2), ({episodes[0].Variant}, 0, 1, 3)
            """;
        command.ExecuteNonQuery();
        var items = (await Get(Api + "/continue")).GetProperty("items");
        Assert.AreEqual(3, items.GetArrayLength());
        Assert.AreEqual("season", items[0].GetProperty("kind").GetString());
        Assert.AreEqual(show.Id, items[0].GetProperty("titleId").GetInt64());
        Assert.AreEqual("video", items[1].GetProperty("kind").GetString());
        Assert.AreEqual(unknown, items[1].GetProperty("variantId").GetInt64());
        Assert.AreEqual(movie.Id, items[2].GetProperty("titleId").GetInt64());
        Assert.AreEqual(33000, items[2].GetProperty("progress").GetProperty("positionMs").GetInt64());
        var season = await Get($"{Api}/series/{show.Id}/seasons/1");
        Assert.AreEqual(episodes[1].EpisodeId, season.GetProperty("focusEpisodeId").GetInt64());
        folders.SetEnabled(1, false);
        Assert.AreEqual(0, (await Get(Api + "/continue")).GetProperty("items").GetArrayLength());
    }

    private async Task<JsonElement> FindFile()
    {
        var source = (await Get(Api + "/sources")).EnumerateArray().Single();
        Fields(source, "id", "name", "rootId", "variantId");
        Assert.AreEqual(1, source.GetProperty("id").GetInt64());
        Assert.AreEqual("Видео", source.GetProperty("name").GetString());
        var rootId = source.GetProperty("rootId").GetInt64();
        var directory = (await Get($"{Source}/directories/{rootId}"))[0];
        Fields(directory, "id", "name", "kind", "variantId");
        Assert.AreEqual("Архив", directory.GetProperty("name").GetString());
        Assert.AreEqual("folder", directory.GetProperty("kind").GetString());
        Assert.AreEqual(JsonValueKind.Null, directory.GetProperty("variantId").ValueKind);
        var id = directory.GetProperty("id").GetInt64();
        return (await Get($"{Source}/directories/{id}")).EnumerateArray().Single();
    }

    [TestMethod]
    public async Task OfflineTreeLeadsToVersionedRangeBeforeProbeOrRecognition()
    {
        File.WriteAllText(Path.Combine(root, "Фильм (2002).mp4"), "copy");
        File.WriteAllText(Path.Combine(root, "hidden.txt"), "private");
        Assert.IsNull(folders.Add(temp.Create("Отключена")));
        folders.SetEnabled(2, false);
        await Start();
        var server = await Get(Api + "/server");
        Fields(server, "name", "apiVersion");
        Assert.AreEqual(1, server.GetProperty("apiVersion").GetInt32());
        var item = await FindFile();
        Fields(item, "id", "name", "kind", "variantId");
        Assert.AreEqual("video", item.GetProperty("kind").GetString());
        var id = item.GetProperty("id").GetInt64();
        var variant = item.GetProperty("variantId").GetInt64();
        var details = await Get($"{Source}/videos/{id}");
        Fields(details, "id", "name", "variantId", "sizeBytes", "analysis", "progress");
        Assert.AreEqual(JsonValueKind.Null, details.GetProperty("progress").ValueKind);
        Assert.AreEqual("00017.mkv", details.GetProperty("name").GetString());
        Assert.AreEqual(variant, details.GetProperty("variantId").GetInt64());
        Assert.AreEqual(5, details.GetProperty("sizeBytes").GetInt64());
        Assert.AreEqual(JsonValueKind.Null, details.GetProperty("analysis").ValueKind);

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/media/{variant}"));
        Assert.AreEqual(HttpStatusCode.OK, head.StatusCode);
        var url = head.Content.Headers.ContentLocation!;
        Assert.IsFalse(url.IsAbsoluteUri);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new(1, 2);
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
        CollectionAssert.AreEqual(new byte[] { 2, 3 }, await response.Content.ReadAsByteArrayAsync());
    }

    [TestMethod]
    public async Task AnalysisIsOptionalRevisionBoundAndContainsOnlyPublicFields()
    {
        await Start();
        var item = await FindFile();
        var path = $"{Source}/videos/{item.GetProperty("id").GetInt64()}";
        var scan = new MediaScanner(library).Scan(folders.List().Single(), _ => { }, default).Scan;
        var pending = library.PendingVideos(1, scan, default).Files.Single();
        var analysis = FfprobeTests.Parse();
        analysis.Tracks.Audio[1] = analysis.Tracks.Audio[1] with
        {
            Title = "Original " + file,
            Language = @"\\private\share",
            Layout = "D:/private",
            Codec = "https://private"
        };
        var preview = ProbeResult.Failure(ProbeIssue.Waiting) with { Preview = analysis };
        Assert.IsTrue(library.TrySaveVideo(1, pending, preview, default));
        Assert.IsTrue((await Get(path)).GetProperty("analysis").GetProperty("preliminary").GetBoolean());
        analysis = analysis with { Video = analysis.Video with { DvLayer = "FEL" } };
        var final = new ProbeResult(analysis) { Metadata = new("private", [], "private", Poster: "private") };
        Assert.IsTrue(library.TrySaveVideo(1, pending, final, default));
        var details = await Get(path);
        Assert.IsFalse(details.GetRawText().Contains("private"));
        var info = details.GetProperty("analysis");
        var variant = await Get($"{Api}/variants/{pending.VariantId}");
        Assert.AreEqual(info.GetRawText(), variant.GetProperty("analysis").GetRawText());
        Fields(info, "preliminary", "container", "durationMs", "totalBitRate", "codec", "width", "height",
            "interlaced", "fps", "videoBitRate", "pq", "hdr10", "hdr10Plus", "dolbyVision", "dvProfile",
            "dvLayer", "dvSeparate", "audio", "subtitles");
        Assert.IsFalse(info.GetProperty("dvSeparate").GetBoolean());
        Assert.AreEqual("FEL", info.GetProperty("dvLayer").GetString());
        Assert.IsFalse(info.GetProperty("preliminary").GetBoolean());
        Assert.AreEqual(96000000, info.GetProperty("totalBitRate").GetInt64());
        Assert.AreEqual(74000000, info.GetProperty("videoBitRate").GetInt64());
        var audio = info.GetProperty("audio");
        Fields(audio[0], "index", "language", "title", "codec", "default", "forced", "channels",
            "layout", "bitRate", "atmosConfirmed", "pid", "firstFrameBitRate");
        Assert.AreEqual("Дубляж <test>", audio[0].GetProperty("title").GetString());
        Assert.IsTrue(audio[1].GetProperty("atmosConfirmed").GetBoolean());
        Assert.IsTrue(info.GetProperty("subtitles")[1].GetProperty("forced").GetBoolean());
        File.AppendAllText(file, "more");
        new MediaScanner(library).Scan(folders.List().Single(), _ => { }, default);
        var changed = await Get(path);
        Assert.AreEqual(pending.VariantId, changed.GetProperty("variantId").GetInt64());
        Assert.AreEqual(JsonValueKind.Null, changed.GetProperty("analysis").ValueKind);
    }

    [TestMethod]
    public async Task EntryDoesNotGrantAccessThroughAnotherSourceKindOrUnreadableParent()
    {
        Assert.IsNull(folders.Add(temp.Create("Другой")));
        await Start();
        var directory = library.Browse(1)!.Children.Single().Id;
        var id = library.Browse(1, directory)!.Children.Single().Id;
        await Missing($"{Api}/sources/2/videos/{id}");
        await Missing($"{Api}/sources/2/directories/{directory}");
        await Missing($"{Source}/directories/{id}");
        await Missing($"{Source}/videos/{directory}");
        using (var db = folders.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "UPDATE media_entries SET unreadable = 1 WHERE id = $id";
            command.Parameters.AddWithValue("$id", directory);
            command.ExecuteNonQuery();
        }
        await Missing($"{Source}/directories/{directory}");
        await Missing($"{Source}/videos/{id}");
        Assert.IsNotNull(library.Browse(1, directory));
    }

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("offline")]
    [DataRow("removed")]
    public async Task OldIdsDoNotRevealAnUnavailableSource(string change)
    {
        await Start();
        var id = (await FindFile()).GetProperty("id").GetInt64();
        var directory = library.Browse(1)!.Children.Single().Id;
        if (change == "disabled")
            folders.SetEnabled(1, false);
        else if (change == "removed")
            folders.Remove(1);
        else
            Directory.Move(root, root + "-offline");
        Assert.AreEqual(0, (await Get(Api + "/sources")).GetArrayLength());
        await Missing($"{Source}/directories/{directory}");
        await Missing($"{Source}/videos/{id}");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DiscAnalysisFollowsSelectedClipsInCatalogTreeAndPlayback(bool direct)
    {
        var disc = new TestDisc(Path.Combine(root, "Орбита (2020)"));
        const uint end = 135_000_000;
        disc.Stream("00001");
        disc.Stream("00002");
        disc.Stream("00009");
        disc.ClipInfo("00001", 0, end);
        disc.ClipInfo("00002", 0, end);
        if (direct)
            disc.Write("00020", ("00001", 0, end));
        else
            disc.Write("00020", ("00001", 45000, end), ("00002", 0, end));
        await Start();
        long Scan() => new MediaScanner(library).Scan(folders.List().Single(), _ => { }, default).Scan;
        var scan = Scan();
        var pending = library.PendingVideos(1, scan, default);
        var clips = pending.Files.Where(e => e.Kind == EntryKind.Clip).ToArray();
        Assert.AreEqual(direct ? 1 : 2, pending.Clips);
        Assert.AreEqual(pending.Clips, clips.Length);
        Assert.IsFalse(clips.Any(e => e.Name == "00009.M2TS"));
        var film = library.Titles(false).Single();
        var source = library.Card(false, film.Id)!.Sources.Single();
        var url = $"{Api}/variants/{source.Variant}";
        var analysis = FfprobeTests.Parse();
        var result = new ProbeResult(analysis with
        {
            Video = analysis.Video with { Container = "M2TS", DvSeparate = true, DvLayer = "MEL" }
        });
        foreach (var clip in clips)
        {
            Assert.AreEqual(JsonValueKind.Null, (await Get(url)).GetProperty("analysis").ValueKind);
            Assert.IsTrue(library.TrySaveVideo(1, clip, result, default));
            var fileInfo = (await Get($"{Source}/videos/{clip.Id}")).GetProperty("analysis");
            Assert.IsTrue(fileInfo.GetProperty("dvSeparate").GetBoolean());
            Assert.AreEqual("MEL", fileInfo.GetProperty("dvLayer").GetString());
        }
        var variant = await Get(url);
        Assert.AreEqual(direct ? "clip" : "bluray", variant.GetProperty("kind").GetString());
        var video = variant.GetProperty("analysis");
        Assert.AreEqual(3840, video.GetProperty("width").GetInt32());
        Assert.AreEqual(3, video.GetProperty("audio").GetArrayLength());
        Assert.AreEqual(2, video.GetProperty("subtitles").GetArrayLength());
        Assert.IsTrue(video.GetProperty("hdr10").GetBoolean());
        Assert.IsTrue(video.GetProperty("dvSeparate").GetBoolean());
        var card = library.Card(false, film.Id)!.Sources.Single();
        Assert.AreEqual("4K", card.Entry.Video?.Quality);
        Assert.AreEqual(direct ? 3000000L : 5999000L, card.Entry.Video?.DurationMs);
        Assert.AreEqual(source.Variant, card.Variant);
        foreach (var address in new[] { $"/movies/{film.Id}?variant={card.Variant}", $"/videos?source=1&directory={card.Entry.Id}" })
        {
            var html = WebUtility.HtmlDecode(await client.GetStringAsync(address));
            Assert.Contains("00020.mpls", html);
            Assert.Contains("Dolby Vision P7 MEL", html);
            Assert.Contains("<span>DV в отдельной дорожке</span>", html);
            Assert.Contains("HDR10", html);
            Assert.Contains("Atmos", html);
            Assert.Contains("PGS", html);
            Assert.DoesNotContain("Файл изменён", html);
        }
        if (!direct)
        {
            Assert.AreEqual(5999000L, video.GetProperty("durationMs").GetInt64());
            Assert.AreEqual(JsonValueKind.Null, video.GetProperty("totalBitRate").ValueKind);
        }
        Assert.IsFalse(library.PendingVideos(1, Scan(), default).Files.Any(e => e.Kind == EntryKind.Clip));
        disc.Stream("00001", 2);
        var changed = library.PendingVideos(1, Scan(), default).Files.Single(e => e.Kind == EntryKind.Clip);
        Assert.IsFalse(library.TrySaveVideo(1, clips.Single(e => e.Name == changed.Name), result, default));
        Assert.IsNull(library.Card(false, film.Id)!.Sources.Single().Entry.Video);
        Assert.IsTrue(library.TrySaveVideo(1, changed, new ProbeResult(analysis), default));
        var newCard = library.Card(false, film.Id)!.Sources.Single();
        if (!direct)
            Assert.IsNull(newCard.Entry.Video);
        else
            Assert.IsFalse(newCard.Entry.Video!.DvSeparate);
    }

    [TestMethod]
    public async Task DiscLanguagesFollowPidsInTreePanelAndVariantAfterClpiChange()
    {
        var disc = new TestDisc(Path.Combine(root, "Полёт (2021)"));
        const uint end = 135_000_000;
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, end));
        var path = Path.Combine(disc.Info, "00001.clpi");
        void Write(string code) => File.WriteAllBytes(path, TestDisc.WithLanguages(end,
            (0x1101, 0x81, code), (0x1100, 0x83, "eng"), (0x12a2, 0x90, "rus"),
            (0x1103, 0x81, "ita"), (0x12a3, 0x90, "und")));
        Write("rus");
        await Start();
        long Scan() => new MediaScanner(library).Scan(folders.List().Single(), _ => { }, default).Scan;
        var clip = library.PendingVideos(1, Scan(), default).Files.Single(e => e.Kind == EntryKind.Clip);
        var sample = FfprobeTests.Parse();
        var hd = sample.Tracks.Audio[1] with
        {
            Pid = 0x1100, Language = null, Title = null, BitRate = null, FirstFrameBitRate = 7200000
        };
        var ac3 = new Track(4, null, null, "Dolby Digital", false, false, 6, "5.1", 640000, false) { Pid = 0x1101 };
        var pgs = sample.Tracks.Subtitles[0] with { Pid = 0x12a2, Language = null };
        var result = new ProbeResult(sample with
        {
            Video = sample.Video with { Container = "M2TS" },
            Tracks = new Tracks([hd, ac3 with { Index = 2, Pid = hd.Pid }, ac3,
                ac3 with { Index = 6, Pid = 0x1103, Language = "fra" }],
                [pgs, pgs with { Index = 7, Pid = 0x12a3 }, pgs with { Index = 8, Pid = 0x1101 }])
        });
        Assert.IsTrue(library.TrySaveVideo(1, clip, result, default));
        var film = library.Titles(false).Single();
        var source = library.Card(false, film.Id)!.Sources.Single();
        Assert.AreEqual(clip.VariantId, source.Variant);
        var tracks = source.Entry.Tracks!;
        CollectionAssert.AreEqual(new[] { "eng", "eng", "rus", "fra" }, tracks.Audio.Select(t => t.Language).ToArray());
        CollectionAssert.AreEqual(new[] { "rus", null, null }, tracks.Subtitles.Select(t => t.Language).ToArray());
        foreach (var address in new[] { $"{Source}/videos/{clip.Id}", $"{Api}/variants/{source.Variant}" })
        {
            var info = (await Get(address)).GetProperty("analysis");
            var audio = info.GetProperty("audio");
            Assert.AreEqual(7200000L, audio[0].GetProperty("firstFrameBitRate").GetInt64());
            Assert.AreEqual(JsonValueKind.Null, audio[0].GetProperty("bitRate").ValueKind);
            Assert.AreEqual(0x1101, audio[2].GetProperty("pid").GetInt32());
            Assert.AreEqual("rus", audio[2].GetProperty("language").GetString());
            Assert.AreEqual("rus", info.GetProperty("subtitles")[0].GetProperty("language").GetString());
        }
        var parent = library.ClientVariant(source.Variant)!.DirectoryId;
        foreach (var address in new[] { $"/movies/{film.Id}?variant={source.Variant}",
            $"/videos?source=1&directory={parent}&video={clip.Id}" })
        {
            var html = WebUtility.HtmlDecode(await client.GetStringAsync(address));
            Assert.Contains("PID 1101", html);
            Assert.Contains("PID 12A2", html);
            Assert.Contains("7200 кбит/с (первый кадр)", html);
            Assert.Contains("Английский", html);
            Assert.Contains("Русский", html);
        }

        Write("deu");
        Assert.IsFalse(library.PendingVideos(1, Scan(), default).Files.Any(e => e.Kind == EntryKind.Clip));
        Assert.AreEqual("deu", library.ClientVariant(source.Variant)!.Entry.Tracks!.Audio[2].Language);
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..^1]);
        Scan();
        Assert.IsNull(library.ClientVariant(source.Variant)!.Entry.Tracks!.Audio[2].Language);
        Assert.AreEqual(source.Variant, library.Card(false, film.Id)!.Sources.Single().Variant);
    }

    [TestMethod]
    public async Task DiscWithoutPlaylistIsBrowsableAndM2tsHasItsOwnPlayback()
    {
        var stream = Directory.CreateDirectory(Path.Combine(root, @"Диск\BDMV\STREAM"));
        File.WriteAllBytes(Path.Combine(stream.FullName, "00001.m2ts"), [1]);
        await Start();
        var id = (await Get(Api + "/sources"))[0].GetProperty("rootId").GetInt64();
        foreach (var (name, kind) in new[] { ("Диск", "bluray"), ("BDMV", "folder"), ("STREAM", "folder"), ("00001.m2ts", "clip") })
        {
            var children = await Get($"{Source}/directories/{id}");
            var child = children.EnumerateArray().Single(entry => entry.GetProperty("name").GetString() == name);
            Assert.AreEqual(kind, child.GetProperty("kind").GetString());
            id = child.GetProperty("id").GetInt64();
            if (kind == "clip")
            {
                var details = await Get($"{Source}/videos/{id}");
                Assert.AreEqual(child.GetProperty("variantId").GetInt64(), details.GetProperty("variantId").GetInt64());
                Assert.AreEqual(JsonValueKind.Null, details.GetProperty("analysis").ValueKind);
                continue;
            }
            Assert.AreEqual(JsonValueKind.Null, child.GetProperty("variantId").ValueKind);
            await Missing($"{Source}/videos/{id}");
        }
    }

    [TestMethod]
    public async Task ClientSurfaceIsReadOnlyAndKeepsHostAndPortChecks()
    {
        await Start();
        foreach (var host in new[] { "host.invalid", "127.0.0.1:1" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api + "/sources");
            request.Headers.Host = host;
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var post = await client.PostAsync(Api + "/sources", null);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        await Missing(Api + "/settings");
        await Missing(Api + "/videos");
        await Missing(Source + "/directories/bad");
    }
}
