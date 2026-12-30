using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed partial class ArtworkTests
{
    private const string Ott = "https://avatars.mds.yandex.net/get-ott/123/abc123/";
    private const string Cdn = "https://image.tmdb.org/t/p/original/";
    private const string Pk = MovieLookup.PK;
    private const string Ku = MovieLookup.KU;
    private const string Tm = TmdbLookup.Source;
    private const string TvGallery = "/3/tv/80?language=ru-RU&append_to_response=images&include_image_language=ru,en,null";

    private static byte[] Picture(int width, int height, bool logo = false, bool empty = false)
    {
        using var bitmap = new Bitmap(width, height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(logo ? Color.Transparent : Color.DarkBlue);
            if (!empty)
                graphics.FillRectangle(Brushes.White, width / 4, height / 4, width / 2, height / 2);
        }
        using var output = new MemoryStream();
        bitmap.Save(output, logo ? ImageFormat.Png : ImageFormat.Jpeg);
        return output.ToArray();
    }

    [TestMethod]
    [DataRow(3840, 2160, true)]
    [DataRow(2800, 1575, true)]
    [DataRow(1920, 1080, true)]
    [DataRow(1919, 1080, false)]
    [DataRow(1920, 1079, false)]
    [DataRow(1344, 756, false)]
    [DataRow(1280, 720, false)]
    [DataRow(2000, 2000, false)]
    [DataRow(2400, 1800, false)]
    [DataRow(2000, 1600, false)]
    [DataRow(4800, 2700, false)]
    [DataRow(960, 540, false)]
    public void ChecksRealDimensionsBeforeDecoding(int width, int height, bool expected)
    {
        var item = new ArtworkCandidate(ArtworkRole.Backdrop, Ott + "orig", Width: 3840, Height: 2160);
        Assert.AreEqual(expected, item.Score(width, height) > 0);
        var result = ArtworkCache.Inspect(item, "image/jpeg", Picture(width, height));
        Assert.AreEqual(expected, result != null);
        if (result != null)
            Assert.AreEqual((width, height), (result.Width, result.Height));
    }

    [TestMethod]
    public void TransparentTitleWithUncompressedTextIsSafeAndDoesNotRelaxEmbeddedRules()
    {
        var logo = new ArtworkCandidate(ArtworkRole.Logo, Cdn + "title.png");
        var png = Picture(800, 75, true);
        Assert.IsNotNull(ArtworkCache.Inspect(logo, "image/png", png));
        Assert.IsNull(ArtworkCache.Inspect(logo, "image/png", Picture(800, 75, true, true)));
        using var bitmap = new Bitmap(800, 75);
        using (var g = Graphics.FromImage(bitmap))
            g.Clear(Color.White);
        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        Assert.IsNull(ArtworkCache.Inspect(logo, "image/png", output.ToArray()));
        Assert.IsNull(ArtworkCache.Inspect(logo, "image/jpeg", png));
        Assert.IsNull(ArtworkCache.Inspect(logo, "image/png", "<html>response instead of a picture</html>"u8.ToArray()));
        Assert.IsNull(ArtworkCache.Inspect(logo, "image/png", new byte[PosterExtractor.MaxBytes + 1]));
        byte[] text = [.. png[..33], 0, 0, 0, 7, .. "iTXt"u8, 65, 0, 0, 0, 0, 0, 66, 0, 0, 0, 0, .. png[33..]];
        Assert.IsNotNull(ArtworkCache.Inspect(logo, "image/png", text));
        Assert.IsFalse(PosterExtractor.Dimensions(text, out _, out _));
        text[43] = 1;
        Assert.IsNull(ArtworkCache.Inspect(logo, "image/png", text));
        Assert.IsNull(ArtworkCache.Inspect(logo, "image/png", png[..^1]));
    }

    [TestMethod]
    public void GalleryUsesLanguageShapeQualityAndStableTieBreaker()
    {
        object Item(string path, string? language, int width, int height, int count = 0) =>
            new { file_path = "/" + path, iso_639_1 = language, width, height, vote_average = 9, vote_count = count };
        var options = ArtworkLinks.Gallery(JsonSerializer.SerializeToElement(new
        {
            posters = new[] { Item("en.jpg", "en", 2000, 3000), Item("ru.jpg", "ru", 800, 1200),
                Item("ja.jpg", "ja", 800, 1200), Item("tiny.jpg", "ru", 100, 150) },
            backdrops = new[] { Item("title.jpg", "ru", 3840, 2160), Item("clean.jpg", null, 1920, 1080),
                Item("best.jpg", null, 3840, 2160, 100), Item("other.jpg", null, 3840, 2160),
                Item("square.jpg", null, 2000, 2000) },
            logos = new[] { Item("studio.svg", "ru", 800, 300), Item("en.png", "en", 800, 300),
                Item("jp.png", "ja", 800, 300), Item("es.png", "es", 1600, 600) }
        }), "ja");
        CollectionAssert.AreEqual(new[] { "ru.jpg", "ja.jpg", "en.jpg", "best.jpg", "other.jpg", "clean.jpg",
            "jp.png", "en.png" }, options.Select(c => c.Url[Cdn.Length..]).ToArray());
        Assert.IsEmpty(ArtworkLinks.Versions(Ott + "1344x756?sig=private"));
        Assert.IsEmpty(ArtworkLinks.Versions(Cdn + "../bad.jpg"));
        Assert.IsEmpty(ArtworkLinks.Versions("https://127.0.0.1/cover.jpg"));
        Assert.IsEmpty(ArtworkLinks.Versions("https://image.tmdb.org.example.org/t/p/original/cover.jpg"));
    }

    [TestMethod]
    public void OnlyKnownUnsignedOttPreviewHasAnIntermediateBackdropSize()
    {
        foreach (var prefix in new[] { Ott, "https://cdnrrviubnyuntopbez5.svc.cdn.yandex.net/get-ott/123/abc123/" })
        {
            var link = prefix + "1344x756";
            CollectionAssert.AreEqual(new[] { prefix + "orig", prefix + "3840x2160" },
                ArtworkLinks.Versions(link, ArtworkRole.Backdrop).ToArray());
            CollectionAssert.AreEqual(new[] { prefix + "orig", link }, ArtworkLinks.Versions(link, ArtworkRole.Still).ToArray());
            Assert.IsEmpty(ArtworkLinks.Versions(link + "?sig=x", ArtworkRole.Backdrop));
            Assert.IsEmpty(ArtworkLinks.Versions(link.Replace(".net/", ".net.example.org/"), ArtworkRole.Backdrop));
            var other = prefix + "1920x1080";
            CollectionAssert.AreEqual(new[] { other }, ArtworkLinks.Versions(other, ArtworkRole.Backdrop).ToArray());
        }
    }

    [TestMethod]
    public void PrimaryBackdropOutsideGalleryIsTriedBeforeAlternativesButSmallEntriesAreSkipped()
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            backdrops = new[] {
                new { file_path = "/small.jpg", width = 1919, height = 1080 },
                new { file_path = "/short.jpg", width = 1920, height = 1079 },
                new { file_path = "/wide.jpg", width = 3840, height = 2160 }
            }
        });
        var gallery = ArtworkLinks.Gallery(data, "en", primaryBackdrop: Cdn + "main.jpg");
        CollectionAssert.AreEqual(new[] { Cdn + "main.jpg", Cdn + "wide.jpg" }, gallery.Select(c => c.Url).ToArray());
        Assert.IsTrue(gallery[0].Primary);
        Assert.AreEqual(Cdn + "wide.jpg", ArtworkLinks.Gallery(data, "en", primaryBackdrop: Cdn + "short.jpg").Single().Url);
    }

    [TestMethod]
    public void MainRussianPosterWinsBeforeTrimmingGalleryButOnlyAtAdequateResolution()
    {
        var posters = Enumerable.Range(1, 17).Select(n => new
        {
            file_path = $"/p{n}.jpg",
            width = n == 1 ? 1000 : 2000,
            height = n == 1 ? 1500 : 3000,
            iso_639_1 = "ru"
        });
        var gallery = ArtworkLinks.Gallery(JsonSerializer.SerializeToElement(new { posters }), "en",
            primaryPoster: Cdn + "p1.jpg");
        Assert.HasCount(3, gallery);
        Assert.AreEqual(Cdn + "p1.jpg", gallery[0].Url);
        Assert.IsTrue(gallery[0].Score(1000, 1500) > gallery[1].Estimate);
        Assert.IsTrue(gallery[0].Score(500, 750) < gallery[1].Estimate);
        Assert.AreEqual(0, gallery[0].Score(1000, 1000));
    }

    [TestMethod]
    public void OnlySharedEpisodeIdentitiesGetStillsEvenWhenOrdersDiffer()
    {
        var one = new RemoteEpisode(1, 1, 1, "100", null, null, Still: Cdn + "1.jpg");
        var two = one with { Number = 2, Id = "200", Still = Cdn + "2.jpg" };
        var season = new SeasonSnapshot(1, null, [new("air", [one, two]), new("dvd", [two, one])],
            DateTime.UtcNow.AddDays(1));
        EpisodeBinding[] links = [
            new(1, 1, 10, 0, "", "air", "100", 1, 1), new(2, 2, 10, 0, "", "dvd", "200", 1, 2),
            new(3, 3, 11, 0, "", "dvd", "100", 1, 1), new(4, 4, 12, 0, "", null, null, null, null)];
        var match = MetadataStore.SeasonPictures(season, links).Single();
        Assert.AreEqual(11L, match.Episode);
        Assert.AreEqual(Cdn + "1.jpg", match.Url);
        Assert.IsEmpty(MetadataStore.SeasonPictures(season, [links[2] with { ExternalId = "999" }]));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }

    private static HttpResponseMessage ImageResponse(byte[] data, string mime = "image/jpeg")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        response.Content.Headers.ContentType = new(mime);
        return response;
    }

    [TestMethod]
    [DataRow("https://127.0.0.1/private")]
    [DataRow("https://st.kp.yandex.net/images/film_big/66.jpg")]
    [DataRow("https://api.themoviedb.org/3/movie/11")]
    [DataRow("https://image.tmdb.org/t/p/original/new.jpg")]
    public async Task RefusesUnexpectedRedirectEvenToAnotherAllowedHost(string target)
    {
        using var index = new Index();
        var count = 0;
        using var http = new TmdbImages(index.Store, new Handler(_ =>
        {
            count++;
            return new(HttpStatusCode.MovedPermanently) { Headers = { Location = new(target) } };
        }));
        var candidate = new ArtworkCandidate(ArtworkRole.Poster, "https://kinopoiskapiunofficial.tech/images/posters/kp/42.jpg");
        Assert.IsNull(await http.DownloadAsync(candidate.Url, candidate, 0, default));
        Assert.AreEqual(1, count);
    }

    [TestMethod]
    [DataRow("no-store")]
    [DataRow("no-cache")]
    [DataRow("must-revalidate, max-age=0")]
    public async Task ForbiddenCdnCacheIsNotPublished(string policy)
    {
        using var index = new Index();
        using var http = new TmdbImages(index.Store, new Handler(_ =>
        {
            var reply = ImageResponse(Picture(600, 900));
            reply.Headers.CacheControl = System.Net.Http.Headers.CacheControlHeaderValue.Parse(policy);
            return reply;
        }));
        var candidate = new ArtworkCandidate(ArtworkRole.Poster, Cdn + "a.jpg");
        Assert.IsNull(await http.DownloadAsync(candidate.Url, candidate, 0, default));
    }

    private sealed class Fixture
    {
        internal readonly List<string> Calls = [];
        internal bool Leaked;
        internal string? Error;
        internal bool BrokenLogo;
        internal bool NewPoster;
        internal bool Localized;
        internal bool EnglishLogo;
        internal bool NoBackupLogo;
        internal bool BackupOffline;
        internal int MainWidth;
        internal int BackgroundWidth = 1920;
        internal int PkWidth = 2800;
        internal int FallbackWidth = 3840;
        internal bool Series;
        internal bool Conflict;
        internal bool OmitTmdbId;
        internal int Remaining = 200;
        internal bool NoApi;
        internal string? ImagePolicy;
        internal Action? BeforeImage;
        internal HttpMessageHandler? Model;
        internal HttpMessageHandler? Images;
        internal readonly string Poster = Cdn + "cover.jpg";
        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

        internal MovieConnections Build(Index index) => new(index.Store, name =>
            name == TmdbImages.Source && Images != null ? Images :
            name == LlmConnection.Source && Model != null ? Model : new Handler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            var path = request.RequestUri.PathAndQuery;
            lock (Calls)
                Calls.Add(name + path);
            if (name == TmdbImages.Source)
            {
                Leaked |= request.Headers.Contains("X-API-KEY") || request.Headers.Authorization != null;
                BeforeImage?.Invoke();
                if (url == Ott + "orig" && Error != null)
                    return Error switch
                    {
                        "large" => ImageResponse(new byte[PosterExtractor.MaxBytes + 1]),
                        "dimensions" => ImageResponse(Picture(6666, 3750)),
                        "pixels" => ImageResponse(Picture(4800, 2700)),
                        "offline" => new(HttpStatusCode.ServiceUnavailable),
                        _ => new(HttpStatusCode.NotFound)
                    };
                if (url == Ott + "3840x2160")
                    return ImageResponse(Picture(FallbackWidth, FallbackWidth * 9 / 16));
                if (url == Ott + "1344x756")
                    return ImageResponse(Picture(1344, 756));
                if (url == Ott + "orig")
                    return ImageResponse(Picture(PkWidth, PkWidth * 9 / 16));
                if (url == Cdn + "background.jpg")
                    return ImageResponse(Picture(BackgroundWidth, BackgroundWidth * 9 / 16));
                if (url == Cdn + "main.jpg")
                    return ImageResponse(Picture(MainWidth, MainWidth * 9 / 16));
                if (url == Cdn + "title.png")
                    return BrokenLogo ? new(HttpStatusCode.BadGateway) : ImageResponse(Picture(800, 75, true), "image/png");
                if (url == Ott + "800x75")
                {
                    var logo = ImageResponse(Picture(800, 75, true), "image/png");
                    if (ImagePolicy != null)
                        logo.Headers.CacheControl = System.Net.Http.Headers.CacheControlHeaderValue.Parse(ImagePolicy);
                    return logo;
                }
                if (url == Cdn + "other.jpg" && Localized)
                    return Error == "poster" ? new(HttpStatusCode.ServiceUnavailable) : ImageResponse(Picture(800, 1200));
                if (url == Poster || url == Cdn + "other.jpg")
                    return ImageResponse(Picture(NewPoster ? 800 : 600, NewPoster ? 1200 : 900));
                return new(HttpStatusCode.NotFound);
            }
            if (name == Tm && path == "/3/authentication")
                return Json(new { success = true });
            if (path == "/v1.5/token")
                return Json(new { requestsLimit = 200, requestsRemaining = Remaining, ttl = 7200 });
            if (path == "/api/v2.2/films/301")
                return Json(new { kinopoiskId = 301 });
            if (NoApi || name == Ku && BackupOffline)
                return new(HttpStatusCode.ServiceUnavailable);
            if (name == Tm && path.StartsWith("/3/tv/80/season/1?", StringComparison.Ordinal))
                return Json(new
                {
                    season_number = 1,
                    poster_path = "/cover.jpg",
                    episodes = new[] { new { show_id = 80, season_number = 1, episode_number = 1, id = 123, still_path = "/background.jpg" } }
                });
            if (name == Tm && path is "/3/movie/80?language=ru-RU&append_to_response=images&include_image_language=ru,en,null"
                or TvGallery)
                return Json(new
                {
                    id = 80,
                    original_language = "en",
                    poster_path = Localized ? "/other.jpg" : null,
                    backdrop_path = MainWidth > 0 ? "/main.jpg" : null,
                    images = new
                    {
                        posters = new[]
                        {
                            new { file_path = NewPoster ? "/other.jpg" : "/cover.jpg", iso_639_1 = "ru", width = 2000, height = 3000 },
                            new { file_path = "/other.jpg", iso_639_1 = "ru", width = 800, height = 1200 }
                        },
                        backdrops = new[]
                        {
                            new { file_path = "/background.jpg", width = BackgroundWidth, height = BackgroundWidth * 9 / 16 },
                            new { file_path = "/main.jpg", width = MainWidth > 0 ? 3840 : 0, height = 2160 }
                        },
                        logos = new[] { new { file_path = "/title.png", iso_639_1 = EnglishLogo ? "en" : "ru", width = 800, height = 75 } }
                    }
                });
            var film = new
            {
                name = "Маяк",
                nameRu = "Маяк",
                alternativeName = "Beacon",
                nameOriginal = "Beacon",
                year = 2019,
                id = 42,
                kinopoiskId = 42,
                type = name == Pk ? Series ? "tv-series" : "movie" : "FILM",
                seasonsInfo = new[] { new { number = 1 } },
                description = "Описание",
                imdbId = "tt0000123",
                externalId = new { imdb = "tt0000123", tmdb = OmitTmdbId ? (int?)null : Conflict ? 81 : 80 },
                poster = new { url = Poster },
                posterUrl = Poster,
                logoUrl = NoBackupLogo ? null : Ott + "800x75",
                coverUrl = Ott + "1344x756",
                backdrop = new { url = PkWidth == 0 ? null : Ott + "1344x756" },
                logo = new { url = Cdn + "title.png" }
            };
            return path.Contains('?') ? Json(new { docs = new[] { film }, items = new[] { film } }) : Json(film);
        }), interval: TimeSpan.Zero);

        internal async Task<MetadataStore> Prepare(Index index, MovieConnections clients, params string[] services)
        {
            foreach (var source in services)
                Assert.IsNull(await clients.Find(source)!.CheckAsync("synthetic", default));
            var first = clients.Find(services[0])!;
            var store = new MetadataStore(index.Store, first.Name, clients);
            store.Reconcile(default);
            var job = store.Take(DateTime.UtcNow, first.Revision!.Value)!;
            var result = first.Name == Tm ? new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019,
                ExpiresUtc: DateTime.UtcNow.AddMonths(6), Imdb: "tt0000123", Tmdb: "80") :
                await first.FetchAsync(job.Request, default);
            Assert.IsInstanceOfType<MatchedTitle>(result);
            Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, first));
            Calls.Clear();
            return store;
        }
    }

    private static async Task Run(Index index, MovieConnections clients, bool force = true)
    {
        if (force)
            index.Sql("UPDATE artwork_jobs SET next_utc = 0");
        var worker = new ArtworkWorker(index.Store, clients, () => { });
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            do
            {
                worker.Tick(DateTime.UtcNow, 0, timeout.Token);
                await Task.Delay(20, timeout.Token);
            }
            while (index.Sql("SELECT 1 FROM artwork_jobs WHERE next_utc = 0") != null);
        }
        finally { await worker.StopAsync(); }
    }

    [TestMethod]
    [DataRow("Sea: Beacon", false)]
    [DataRow("Свет маяка", false)]
    [DataRow("Sea: Beacon", true)]
    public async Task LateMovieTitleKeepsVerifiedImagesDuringRecheckAndUpgrade(string embedded, bool upgrade)
    {
        using var index = new Index();
        index.Add(1, "Sea.Beacon.2019.BDRemux.mkv");
        var pending = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        var api = new Fixture();
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm, Pk);
        await Run(index, clients);
        var original = index.Movie.Title;
        Assert.AreEqual(Pk, original.BackgroundImage!.Provider);
        Assert.IsNotNull(original.Logo);
        var analysis = new ProbeResult(FfprobeTests.Parse())
        {
            Metadata = new(embedded + " (2019) BDRemux", [], "Ready", Poster: new string('A', 64))
        };
        if (upgrade)
            index.Sql("UPDATE metadata_snapshots SET original_name = 'Sea: Beacon'");
        Assert.IsTrue(index.Library.TrySaveVideo(1, pending, analysis, default));
        if (upgrade)
        {
            // Состояние версии 8. Карточка стала локальной, но проверенная
            // связь и изображения ещё хранятся под тем же ID.
            index.Sql("""
                UPDATE recognition_results SET rules_version=8, recognized=0, decision='ConflictingTitle', reason='LocalPoster';
                UPDATE titles SET year=NULL, signature='local:' || (SELECT variant_id FROM catalog_links);
                UPDATE metadata_inputs SET active=0, dirty=0, movie_search=NULL;
                """);
            Assert.IsEmpty(index.Movies);
            index.Restart();
            Assert.AreEqual(1, index.Library.BackfillCatalog(default).Sum());
            store = new MetadataStore(index.Store, Tm, clients);
        }
        void Check()
        {
            var title = index.Movie.Title;
            Assert.AreEqual(original.Id, title.Id);
            Assert.AreEqual(original.Backdrop, title.Backdrop);
            Assert.AreEqual(original.Logo, title.Logo);
            Assert.AreEqual(original.PosterUrl, title.PosterUrl);
            Assert.AreEqual(pending.VariantId, index.Movie.Sources.Single().Variant);
            Assert.IsNotNull(index.Library.Artwork(title.Id, "Backdrop", -1, 0,
                title.Backdrop!.Split('/').Last(), () => { }));
        }
        Check();
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var revision = clients.Tmdb.Revision!.Value;
        var job = store.Take(now, revision);
        if (upgrade)
        {
            Assert.IsNull(job);
            Assert.IsEmpty(index.Library.BackfillCatalog(default));
        }
        else
        {
            Assert.IsNotNull(job);
            Assert.AreEqual(embedded, job.Request.Title.Name);
            Assert.AreEqual(new ExternalId(Tm, "80"), job.Request.KnownId);
            Check();
            Assert.IsTrue(store.Complete(job, new RetryLater(), now, clients.Tmdb));
            Check();
            var retry = store.Take(now.AddHours(1), revision)!;
            Assert.IsTrue(store.Complete(retry, new NoMatch(Rejection.Conflict, Issue: MatchIssue.Name),
                now.AddHours(1), clients.Tmdb));
        }
        index.Scan(1);
        store.Reconcile(default);
        Check();
        Assert.IsNull(store.Take(now.AddHours(2), revision));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public async Task ManualRefreshReplacesFreshPosterAndRechecksIndefiniteBackdrop()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm, Pk);
        await Run(index, clients);
        var card = index.Movie.Title;
        Assert.AreEqual(Pk, card.BackgroundImage!.Provider);
        api.Calls.Clear();
        api.NewPoster = true;
        Assert.IsTrue(store.RequestRefresh());
        store.Reconcile(default);
        var job = store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
        var match = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019,
            ExpiresUtc: DateTime.UtcNow.AddMonths(6), Imdb: "tt0000123", Tmdb: "80");
        Assert.IsTrue(store.Complete(job, match, DateTime.UtcNow, clients.Tmdb));
        Assert.AreEqual(card.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.AreEqual(card.BackgroundImage, index.Movie.Title.BackgroundImage);
        await Run(index, clients, false);
        Assert.IsTrue(api.Calls.Any(c => c.Contains("append_to_response=images")));
        Assert.IsTrue(api.Calls.Any(c => c.EndsWith("/orig")));
        Assert.IsTrue(api.Calls.Any(c => c.EndsWith("/title.png")));
        Assert.AreNotEqual(card.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.AreEqual(Pk, index.Movie.Title.BackgroundImage!.Provider);
        Assert.IsFalse(store.Progress().Busy);
        Assert.AreEqual(1, store.Progress().Updated);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ManualRefreshDoesNotWaitForUnavailableBackupGallery(bool english)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { EnglishLogo = english, BackupOffline = true };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm, Pk, Ku);
        Assert.IsTrue(store.RequestRefresh());
        store.Reconcile(default);
        var job = store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
        var match = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019,
            ExpiresUtc: DateTime.UtcNow.AddMonths(6), Imdb: "tt0000123", Tmdb: "80");
        Assert.IsTrue(store.Complete(job, match, DateTime.UtcNow, clients.Tmdb));
        Assert.IsTrue(store.Progress() is { Busy: true, Updated: 1, Pending: 0, ArtworkPending: 1 });
        Assert.IsFalse(store.RequestRefresh());
        await Run(index, clients, false);

        Assert.AreEqual(english, api.Calls.Any(c => c.StartsWith(Ku)));
        Assert.AreEqual(Tm, index.Movie.Title.CoverImage!.Provider);
        Assert.AreEqual(Tm, index.Movie.Title.LogoImage!.Provider);
        Assert.AreEqual(Pk, index.Movie.Title.BackgroundImage!.Provider);
        var done = store.Progress();
        Assert.IsTrue(done is { Busy: false, Updated: 1, ArtworkPending: 0 });
        Assert.AreEqual(english, done.ArtworkRetryUtc.HasValue);
        Assert.AreEqual(english ? 1L : 0L, index.Sql("SELECT failures FROM artwork_jobs"));
        if (!english)
            return;

        api.BackupOffline = false;
        api.Calls.Clear();
        Assert.AreEqual(index.Sql("SELECT next_utc FROM artwork_jobs"), done.ArtworkRetryUtc!.Value.Ticks);
        index.Sql("UPDATE metadata_connections SET resume_utc = 0 WHERE provider = 'unofficial'");
        index.Restart();
        using var restored = api.Build(index);
        await Run(index, restored);
        Assert.AreEqual(Ku, index.Movie.Title.LogoImage!.Provider);
        Assert.IsFalse(api.Calls.Any(c => c.EndsWith("/cover.jpg") || c.EndsWith("/orig") || c.Contains("search")));
        Assert.AreEqual(0L, index.Sql("SELECT COUNT(*) FROM artwork_jobs WHERE manual_utc IS NOT NULL"));
        Assert.IsNull(store.Progress().ArtworkRetryUtc);
    }

    [TestMethod]
    [DataRow(Pk, null, 2800)]
    [DataRow(Pk, "404", 0)]
    [DataRow(Pk, "large", 3840)]
    [DataRow(Pk, "dimensions", 3840)]
    [DataRow(Pk, "pixels", 3840)]
    [DataRow(Ku, null, 0)]
    [DataRow(Tm, null, 1920)]
    public async Task EachProviderWorksAloneAndRetainsOfflineChoices(string source, string? failure, int width)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var original = index.Movie;
        var api = new Fixture { Error = failure };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, source);
        await Run(index, clients);
        Assert.IsFalse(api.Leaked);
        Assert.AreEqual(width == 0 ? 2L : 3L, index.Sql("SELECT count(*) FROM artwork_files"));
        Assert.AreEqual(width, index.Movie.Title.BackgroundImage?.Width ?? 0);
        Assert.IsTrue(api.Calls.All(c => c.StartsWith(TmdbImages.Source) || source == Tm));
        Assert.IsFalse(api.Calls.Any(c => c.EndsWith("1344x756")));
        Assert.AreEqual(source == Pk, api.Calls.Any(c => c.EndsWith("/orig")));
        Assert.AreEqual(width == 3840, api.Calls.Any(c => c.EndsWith("/3840x2160")));
        if (width == 3840)
            Assert.IsTrue(api.Calls.FindIndex(c => c.EndsWith("/orig")) < api.Calls.FindIndex(c => c.EndsWith("/3840x2160")));
        var title = index.Movie.Title;
        Assert.AreEqual(original.Title.Id, title.Id);
        Assert.AreEqual(original.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
        Assert.StartsWith("/artwork/", title.PosterUrl);
        Assert.IsNotNull(title.Logo);
        Assert.AreEqual(width > 0, title.Backdrop != null);
        api.Calls.Clear();
        index.Scan(1);
        store.Reconcile(default);
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow.AddSeconds(5)));
        index.Restart();
        Assert.AreEqual(title.PosterUrl, index.Movie.Title.PosterUrl);
        if (width == 3840)
            await Run(index, clients);
        Assert.IsEmpty(api.Calls);
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PurgeTmdbRespectsTheImageHostAndSurvivesRestart(bool legacy)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Pk);
        await Run(index, clients);
        var card = index.Movie.Title;
        var poster = card.PosterUrl.Split('/').Last();
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM artwork_files WHERE provider = 'poiskkino' AND tmdb_image = 1"));
        Assert.IsNotNull(index.Store.Artwork.Read(poster));
        if (legacy)
            index.Sql("UPDATE artwork_files SET tmdb_image = NULL");
        else
            index.Sql("DELETE FROM artwork_galleries");
        Assert.IsTrue(clients.Tmdb.Toggle(false, remove: true));
        Assert.IsNull(index.Library.Artwork(card.Id, "Poster", -1, 0, poster, () => { }));
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM artwork_files"));
        Assert.AreEqual(card.Backdrop, index.Movie.Title.Backdrop);
        Assert.AreEqual(Pk, index.Movie.Title.Credits?.Name);
        index.Restart();
        using var again = api.Build(index);
        api.Calls.Clear();
        await Run(index, again);
        Assert.IsFalse(api.Calls.Any(c => c.Contains("/t/p/")));
        Assert.IsNull(index.Store.Artwork.Read(poster));
        Assert.IsTrue(again.Tmdb.TmdbRemoved);
        Assert.IsNull(await again.Tmdb.CheckAsync("restored", default));
        Assert.IsFalse(again.Tmdb.TmdbRemoved);
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public async Task RemoveTmdbRequeuesFallbackAndPreservesWatchState()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var source = index.Movie.Sources.Single();
        index.Sql("INSERT INTO home_devices(name, approved_utc, token_hash) VALUES ('TV', 1, randomblob(32))");
        using (var video = index.Library.OpenVideo(source.Variant)!)
        {
            var session = index.Library.StartWatching(source.Variant, video.Version, 1)!;
            Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(source.Variant, 1,
                new(session.SessionId, 1, 123456, 3600000, WatchEvent.Exit)));
        }
        var api = new Fixture();
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm, Pk);
        await Run(index, clients);
        var before = index.Movie.Title;
        Assert.AreEqual(Tm, before.Credits?.Name);
        Assert.IsTrue(clients.Tmdb.Toggle(false));
        Assert.AreEqual(before.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.IsNull(await clients.Tmdb.CheckAsync("replacement", default));
        Assert.AreEqual(before.PosterUrl, index.Movie.Title.PosterUrl);
        var late = store.TakeArtwork(DateTime.UtcNow.AddSeconds(5))!;
        Assert.IsNotNull(late);
        Assert.IsTrue(clients.Tmdb.Toggle(false, remove: true));
        Assert.IsFalse(store.ArtworkCurrent(late, DateTime.UtcNow));
        Assert.IsNull(index.Sql("SELECT 1 FROM metadata_snapshots WHERE provider = 'tmdb'"));
        Assert.IsNull(index.Sql("SELECT 1 FROM artwork_galleries WHERE provider = 'tmdb'"));
        Assert.IsNull(index.Sql("SELECT 1 FROM metadata_jobs WHERE provider = 'tmdb'"));
        var pk = new MetadataStore(index.Store, Pk, clients);
        pk.Reconcile(default);
        var next = pk.Take(DateTime.UtcNow, clients.Primary.Revision!.Value)!;
        Assert.IsNotNull(next);
        Assert.IsTrue(pk.Complete(next, await clients.Primary.FetchAsync(next.Request, default),
            DateTime.UtcNow, clients.Primary));
        Assert.AreEqual(Pk, index.Movie.Title.Credits?.Name);
        Assert.AreEqual(before.Id, index.Movie.Title.Id);
        Assert.AreEqual(source.Variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual(123456L, index.Movie.Sources.Single().Entry.Progress?.PositionMs);
        Assert.AreEqual(123456L, index.Library.ClientVideo(1, source.Entry.Id)?.Progress?.PositionMs);
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public async Task PurgeTmdbKeepsCacheBytesWithAnIndependentReference()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Pk);
        await Run(index, clients);
        var backdrop = index.Movie.Title.Backdrop!.Split('/').Last();
        var poster = index.Movie.Title.PosterUrl.Split('/').Last();
        // Два источника прислали одинаковый файл. Удаляется только связь с CDN.
        index.Sql("""
            UPDATE artwork_files SET file_key = (SELECT file_key FROM artwork_files WHERE role = 'Backdrop')
            WHERE role = 'Logo'
            """);
        Assert.IsTrue(clients.Tmdb.Toggle(false, remove: true));
        await Run(index, clients);
        Assert.IsNull(index.Store.Artwork.Read(poster));
        Assert.IsNotNull(index.Store.Artwork.Read(backdrop));
        Assert.IsNotNull(index.Library.Artwork(index.Movie.Title.Id, "Backdrop", -1, 0, backdrop, () => { }));
    }

    [TestMethod]
    public async Task PurgeTmdbRemovesSeasonDataButKeepsTheLocalEpisode()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.S01E01.mkv");
        index.Scan(1);
        var source = index.Show.Sources.Single();
        var api = new Fixture { Series = true };
        using var clients = api.Build(index);
        Assert.IsNull(await clients.Tmdb.CheckAsync("synthetic", default));
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var job = store.Take(now, clients.Tmdb.Revision!.Value)!;
        var title = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019, ExpiresUtc: now.AddMonths(6));
        var episode = new RemoteEpisode(1, 1, 1, "123", "Начало", null, Still: Cdn + "background.jpg");
        var season = new SeasonSnapshot(1, null, [new(EpisodeMatcher.Standard, [episode])],
            now.AddMonths(6), Posters: [new(ArtworkRole.Season, api.Poster)]);
        Assert.IsTrue(store.Complete(job, new MatchedSeries(title, new([1], [], "Year"), [season]), now, clients.Tmdb));
        await Run(index, clients);
        var key = index.Show.Sources.Single().Still!.Split('/').Last();
        Assert.IsTrue(clients.Tmdb.Toggle(false, remove: true));
        store.Reconcile(default);
        await Run(index, clients);
        Assert.IsNull(index.Sql("SELECT 1 FROM metadata_seasons"));
        Assert.IsNull(index.Sql("SELECT 1 FROM metadata_episode_links"));
        Assert.IsNull(index.Sql("SELECT 1 FROM artwork_files"));
        Assert.IsNull(index.Store.Artwork.Read(key));
        var after = index.Show.Sources.Single();
        Assert.AreEqual((source.EpisodeId, source.Variant), (after.EpisodeId, after.Variant));
        Assert.IsNull(after.ExternalEpisode);
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public async Task CachedKinopoiskImagesKeepTheirOwnLifetimeAcrossTmdbUpdates()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { EnglishLogo = true, ImagePolicy = "max-age=86400" };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm, Pk, Ku);
        await Run(index, clients);
        var card = index.Movie.Title;
        Assert.AreEqual(Ku, card.LogoImage!.Provider);
        Assert.AreEqual(Pk, card.BackgroundImage!.Provider);
        Assert.AreEqual(Tm, card.CoverImage!.Provider);
        Assert.AreEqual(2L, index.Sql($"""
            SELECT count(*) FROM artwork_files WHERE provider <> 'tmdb'
                AND expires_utc = {DateTime.MaxValue.Ticks} AND refresh_utc = expires_utc
            """));
        Assert.AreEqual(2L, index.Sql($"""
            SELECT count(*) FROM artwork_galleries WHERE provider <> 'tmdb' AND expires_utc = {DateTime.MaxValue.Ticks}
            """));
        api.Calls.Clear();
        index.Restart();
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow.AddDays(149)));
        // Наступил срок проверки афиши. TMDB поменял основную, старая ещё доступна.
        api.Localized = true;
        index.Sql("UPDATE artwork_files SET refresh_utc = 0 WHERE role = 'Poster'");
        await Run(index, clients);
        Assert.HasCount(2, api.Calls);
        Assert.Contains("/3/movie/80?", api.Calls[0]);
        Assert.EndsWith("/cover.jpg", api.Calls[1]);
        Assert.AreEqual((card.Backdrop, card.Logo), (index.Movie.Title.Backdrop, index.Movie.Title.Logo));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public async Task DirectTmdbFilesHaveDeadlinesEvenWhenLinkedByPoiskKino()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Pk);
        var start = DateTime.UtcNow;
        await Run(index, clients);
        var later = DateTime.UtcNow.AddMonths(7);
        var choice = store.TakeArtwork(start.AddDays(151))!;
        Assert.IsNull(store.TakeArtwork(start.AddDays(149)));
        Assert.AreEqual(DateTime.MaxValue, choice.Until);
        foreach (var art in choice.Choices)
        {
            Assert.AreEqual(Pk, art.Provider);
            if (art.Role == ArtworkRole.Backdrop)
                Assert.AreEqual(DateTime.MaxValue, art.Refresh);
            else
            {
                Assert.IsTrue(art.Refresh >= start.AddDays(150) && art.Refresh <= DateTime.UtcNow.AddDays(150));
                Assert.IsTrue(art.Until >= start.AddMonths(6) && art.Until <= DateTime.UtcNow.AddMonths(6));
            }
        }
        var title = index.Movie.Title;
        Assert.IsTrue(store.Expire(later));
        Assert.IsNull(index.Movie.Title.Logo);
        Assert.IsNull(index.Movie.Title.CoverImage);
        Assert.AreEqual(title.Backdrop, index.Movie.Title.Backdrop);
        Assert.AreEqual(title.Name, index.Movie.Title.Name);
    }

    [TestMethod]
    public async Task OldShortDeadlineIsHonoredOnceAndReplacementSurvivesRestartAndRepair()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { ImagePolicy = "must-revalidate, max-age=86400" };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Ku);
        await Run(index, clients);
        var title = index.Movie.Title;
        Assert.IsNotNull(title.Logo);
        var key = title.Logo.Split('/').Last();
        var until = (long)index.Sql("SELECT expires_utc FROM artwork_files WHERE role = 'Logo'")!;
        Assert.IsTrue(new DateTime(until) < DateTime.UtcNow.AddDays(1));
        index.Restart();
        Assert.AreEqual(until, index.Sql("SELECT next_utc FROM artwork_jobs"));
        Assert.IsTrue(store.Expire(new DateTime(until, DateTimeKind.Utc)));
        Assert.IsNull(index.Movie.Title.Logo);
        api.ImagePolicy = "max-age=86400";
        api.Calls.Clear();
        await Run(index, clients);
        Assert.HasCount(1, api.Calls);
        Assert.AreEqual(title.Logo, index.Movie.Title.Logo);
        index.Restart();
        Assert.AreEqual(DateTime.MaxValue.Ticks, index.Sql("SELECT expires_utc FROM artwork_files WHERE role = 'Logo'"));
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow.AddDays(149)));
        File.Delete(Path.Combine(index.Store.Artwork.DirectoryPath, key));
        index.Store.Artwork.Prune(index.Store);
        Assert.IsNull(index.Movie.Title.Logo);
        api.Calls.Clear();
        await Run(index, clients);
        Assert.HasCount(1, api.Calls);
        Assert.AreEqual(title.Logo, index.Movie.Title.Logo);
        Assert.IsNotNull(index.Library.Artwork(title.Id, "Logo", -1, 0, key, () => { }));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BrokenLogoDoesNotBreakOtherRolesOrTriggerSearch(bool backup)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { BrokenLogo = true };
        using var clients = api.Build(index);
        await api.Prepare(index, clients, backup ? [Pk, Ku] : [Pk]);
        await Run(index, clients);
        var title = index.Movie.Title;
        Assert.IsNotNull(title.NetworkPoster);
        Assert.IsNotNull(title.Backdrop);
        Assert.AreEqual("Маяк", title.Name);
        Assert.AreEqual(backup, title.Logo != null);
        Assert.AreEqual(backup ? 1 : 0, api.Calls.Count(c => c == Ku + "/api/v2.2/films/42"));
        Assert.IsFalse(api.Calls.Any(c => c.Contains('?')));
    }

    [TestMethod]
    public async Task FullHdPoiskKinoWinsOverPrimary4KWithoutLosingRussianPostersOrRepeatingSearch()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { MainWidth = 3840, PkWidth = 1920 };
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Tm, Pk);
        await Run(index, clients);
        Assert.AreEqual(Pk, index.Sql("SELECT provider FROM artwork_files WHERE role = 'Backdrop'"));
        Assert.AreEqual(1920, index.Movie.Title.BackgroundImage!.Width);
        Assert.IsFalse(api.Calls.Any(c => c.EndsWith("/main.jpg") || c.EndsWith("/background.jpg")));
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM artwork_files WHERE provider = 'tmdb' AND language = 'ru'"));
        Assert.IsTrue(api.Calls.Any(c => c.Contains("externalId.imdb=tt0000123")));
        Assert.IsFalse(api.Calls.Any(c => c.Contains("search")));
        api.Calls.Clear();
        // Перепроверка афиш сериалов не должна заново ставить в очередь фильмы 5.6.2.
        index.Sql("UPDATE artwork_jobs SET selection_version = 2");
        var due = index.Sql("SELECT next_utc FROM artwork_jobs");
        index.Restart();
        Assert.AreEqual(due, index.Sql("SELECT next_utc FROM artwork_jobs"));
        await Run(index, clients);
        Assert.IsEmpty(api.Calls);
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("small")]
    [DataRow("dimensions")]
    [DataRow("offline")]
    [DataRow("quota")]
    [DataRow("conflict")]
    public async Task TmdbPrimaryIsFallbackOnlyWhenPoiskKinoCannotProvideBackdrop(string reason)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture
        {
            PkWidth = reason == "missing" ? 0 : 1280,
            MainWidth = 2560,
            BackgroundWidth = 3840,
            Error = reason is "dimensions" or "offline" ? reason : null,
            FallbackWidth = 1280,
            Remaining = reason == "quota" ? 20 : 200,
            Conflict = reason == "conflict"
        };
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Tm, Pk, Ku);
        await Run(index, clients);
        var image = index.Movie.Title.BackgroundImage!;
        Assert.AreEqual((Tm, 2560), (image.Provider, image.Width));
        Assert.IsFalse(api.Calls.Any(c => c.StartsWith(Ku) || c.EndsWith("1344x756") || c.EndsWith("background.jpg")));
        Assert.AreEqual(reason != "quota", api.Calls.Any(c => c.StartsWith(Pk)));
        Assert.AreEqual(reason == "dimensions", api.Calls.Any(c => c.EndsWith("/3840x2160")));
        var original = api.Calls.FindIndex(c => c.EndsWith("/orig"));
        Assert.AreEqual(reason is "dimensions" or "offline" or "small", original >= 0);
        Assert.IsTrue(original < api.Calls.FindIndex(c => c.EndsWith("/main.jpg")));
        Assert.AreEqual(reason is "quota" or "offline" ? 1L : 0L, index.Sql("SELECT failures FROM artwork_jobs"));
        Assert.IsFalse(api.Leaked);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SeriesUsesPoiskKinoViaTmdbIdWithoutChangingTitleOrEpisode(bool missingId)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.S01E01.mkv");
        index.Scan(1);
        var api = new Fixture { Series = true, MainWidth = 3840, PkWidth = 1920, OmitTmdbId = missingId, Localized = true };
        using var clients = api.Build(index);
        Assert.IsNull(await clients.Tmdb.CheckAsync("synthetic", default));
        Assert.IsNull(await clients.Primary.CheckAsync("synthetic", default));
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var job = store.Take(now, clients.Tmdb.Revision!.Value)!;
        var title = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019, ExpiresUtc: now.AddMonths(6), Tmdb: "80");
        Assert.IsTrue(store.Complete(job, new MatchedSeries(title, new([1], [], "Year"), []), now, clients.Tmdb));
        var before = index.Show.Sources.Single();
        await Run(index, clients);
        var show = index.Show;
        Assert.AreEqual(missingId ? Tm : Pk, show.Title.BackgroundImage!.Provider);
        Assert.AreEqual(Tm, show.Title.CoverImage!.Provider);
        Assert.AreEqual(800, show.Title.CoverImage.Width);
        Assert.Contains(Tm + TvGallery, api.Calls);
        Assert.IsFalse(api.Calls.Any(c => c.EndsWith("/cover.jpg")));
        Assert.AreEqual(Tm, show.Title.LogoImage!.Provider);
        Assert.AreEqual("Маяк", show.Title.Name);
        Assert.AreEqual(before.EpisodeId, show.Sources.Single().EpisodeId);
        Assert.IsTrue(api.Calls.Any(c => c.EndsWith("externalId.tmdb=80&isSeries=true")));
        Assert.IsFalse(api.Calls.Any(c => c.Contains("search")));
        Assert.AreEqual(missingId, api.Calls.Any(c => c.EndsWith("main.jpg")));
        Assert.AreEqual(!missingId, api.Calls.Any(c => c.EndsWith("/orig")));
    }

    [TestMethod]
    public async Task NoUsableBackdropLeavesCardNeutralWithoutTryingUnofficialOrRepeatingOnRestart()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { PkWidth = 0, BackgroundWidth = 1280, EnglishLogo = true };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm, Pk, Ku);
        await Run(index, clients);
        var title = index.Movie.Title;
        Assert.IsNull(title.Backdrop);
        Assert.AreEqual(Ku, title.LogoImage!.Provider);
        Assert.AreEqual(Tm, title.CoverImage!.Provider);
        Assert.IsFalse(api.Calls.Any(c => c.EndsWith("background.jpg") || c.EndsWith("orig")));
        index.Restart();
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow.AddSeconds(5)));
        Assert.IsNull(index.Movie.Title.Backdrop);
    }

    [TestMethod]
    public async Task UpgradeKeepsValidTmdbUntilSuccessfulRetryAndUsesCachedKpId()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { MainWidth = 3840, EnglishLogo = true, PkWidth = 1920 };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm, Ku);
        await Run(index, clients);
        var old = index.Movie.Title;
        var key = old.Backdrop!.Split('/').Last();
        Assert.IsNull(await clients.Primary.CheckAsync("synthetic", default));
        index.Sql($"""
            ALTER TABLE artwork_jobs DROP COLUMN selection_version;
            UPDATE artwork_jobs SET next_utc = {DateTime.UtcNow.AddDays(1).Ticks};
            """);
        api.Calls.Clear();
        index.Restart();
        Assert.AreEqual(0L, index.Sql("SELECT next_utc FROM artwork_jobs"));
        api.Error = "404";
        await Run(index, clients);
        CollectionAssert.AreEqual(new[] { Pk + "/v1.5/movie/42", TmdbImages.Source + "/get-ott/123/abc123/orig" }, api.Calls);
        Assert.AreEqual(1L, index.Sql("SELECT failures FROM artwork_jobs"));
        Assert.AreEqual(old.Backdrop, index.Movie.Title.Backdrop);
        Assert.IsNotNull(index.Library.Artwork(old.Id, "Backdrop", -1, 0, key, () => { }));
        index.Restart();
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow.AddSeconds(5)));
        api.Error = null;
        api.Calls.Clear();
        await Run(index, clients);
        Assert.HasCount(1, api.Calls);
        Assert.EndsWith("/orig", api.Calls[0]);
        var current = index.Movie.Title;
        Assert.AreEqual((old.Id, old.PosterUrl, old.Logo), (current.Id, current.PosterUrl, current.Logo));
        Assert.AreEqual(Pk, current.BackgroundImage!.Provider);
        Assert.IsNull(index.Library.Artwork(old.Id, "Backdrop", -1, 0, key, () => { }));
        index.Restart();
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow.AddSeconds(5)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CachedKinopoiskPlaceholderIsRemovedOnceAndOnlyBackdropIsRepaired(bool retryPending)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { MainWidth = 3840, PkWidth = 1920 };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm, Pk);
        await Run(index, clients);
        var old = index.Movie.Title;
        Assert.AreEqual(Pk, old.BackgroundImage!.Provider);
        var original = old.Backdrop!.Split('/').Last();
        var placeholder = ArtworkCache.KinopoiskBackdropPlaceholder;
        Assert.IsTrue(ArtworkCache.ValidKey(placeholder));
        Assert.AreNotEqual(original, placeholder);
        var due = DateTime.UtcNow.AddMinutes(30).Ticks;
        // Старая версия уже приняла заглушку. Для миграции достаточно
        // сохранённого SHA-256, сам файл в тестовый набор не входит.
        index.Sql($"""
            UPDATE artwork_files SET file_key = '{placeholder}' WHERE role = 'Backdrop';
            UPDATE artwork_jobs SET next_utc = {due}, failures = {(retryPending ? 1 : 0)};
            """);
        index.Restart();
        Assert.IsNull(index.Movie.Title.Backdrop);
        Assert.IsNull(index.Library.Artwork(old.Id, "Backdrop", -1, 0, placeholder, () => { }));
        Assert.AreEqual(retryPending ? due : 0L, index.Sql("SELECT next_utc FROM artwork_jobs"));
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM artwork_files"));
        Assert.AreEqual(old.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.AreEqual(old.Logo, index.Movie.Title.Logo);

        api.Calls.Clear();
        api.NoApi = true;
        api.PkWidth = 1280;
        await Run(index, clients, force: retryPending);
        CollectionAssert.AreEqual(new[] { TmdbImages.Source + "/get-ott/123/abc123/orig",
            TmdbImages.Source + "/t/p/original/main.jpg" }, api.Calls);
        var updated = index.Movie.Title;
        Assert.AreEqual((Tm, 3840), (updated.BackgroundImage!.Provider, updated.BackgroundImage.Width));
        Assert.AreEqual((old.Id, old.PosterUrl, old.Logo), (updated.Id, updated.PosterUrl, updated.Logo));
        Assert.AreEqual(0L, index.Sql("SELECT failures FROM artwork_jobs"));
        index.Restart();
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow.AddSeconds(5)));
        Assert.AreEqual(updated.Backdrop, index.Movie.Title.Backdrop);
    }

    [TestMethod]
    [DataRow(1919, 1080)]
    [DataRow(1920, 1079)]
    [DataRow(1344, 756)]
    public async Task UpgradeClosesLowResolutionUrlEvenOfflineAndRepairsOnlyBackdrop(int width, int height)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { MainWidth = 1920, BackgroundWidth = 3840 };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm);
        await Run(index, clients);
        var old = index.Movie.Title;
        var key = old.Backdrop!.Split('/').Last();
        index.Sql($"""
            UPDATE artwork_files SET width = {width}, height = {height} WHERE role = 'Backdrop';
            UPDATE artwork_galleries SET candidates = json_set(candidates, '$[2].Width', {width}, '$[2].Height', {height});
            """);
        Assert.IsNull(index.Library.Artwork(old.Id, "Backdrop", -1, 0, key, () => { }));
        index.Restart();
        Assert.IsNull(index.Movie.Title.Backdrop);
        Assert.IsNull(index.Library.Artwork(old.Id, "Backdrop", -1, 0, key, () => { }));
        Assert.AreEqual(0L, index.Sql("SELECT next_utc FROM artwork_jobs"));
        api.NoApi = true;
        api.Calls.Clear();
        await Run(index, clients);
        Assert.HasCount(1, api.Calls);
        Assert.EndsWith("background.jpg", api.Calls[0]);
        var updated = index.Movie.Title;
        Assert.AreEqual(3840, updated.BackgroundImage!.Width);
        Assert.AreEqual((old.Id, old.PosterUrl, old.Logo), (updated.Id, updated.PosterUrl, updated.Logo));
        index.Restart();
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow.AddSeconds(5)));
    }

    [TestMethod]
    public async Task CurrentSelectionOnlyEmbeddedFallbackAndRepairWithoutProbe()
    {
        using var index = new Index();
        var tools = new EmbeddedTests.Tools();
        await tools.Make(Path.Combine(index.Root(1), "Маяк.2019.mkv"), null,
            ("poster.jpg", Picture(600, 900), "image/jpeg"));
        await EmbeddedTests.Analyze(index, tools);
        var original = index.Movie.Title;
        Assert.IsNotNull(original.Poster);
        var api = new Fixture();
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm);
        await Run(index, clients);
        Assert.IsNull(index.Library.MoviePoster(original.Id, original.Poster));
        var title = index.Movie.Title;
        var old = title.PosterUrl.Split('/').Last();
        Assert.IsNotNull(index.Library.Artwork(title.Id, "Poster", -1, 0, old, () => { }));
        Assert.IsNull(index.Library.Artwork(title.Id, "Logo", -1, 0, old, () => { }));
        var path = Path.Combine(index.Store.Artwork.DirectoryPath, old);
        File.WriteAllText(path, "corrupt");
        Assert.IsNull(index.Library.Artwork(title.Id, "Poster", -1, 0, old, () => { }));
        Assert.AreEqual(original.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.IsNotNull(index.Library.MoviePoster(original.Id, original.Poster));
        api.Calls.Clear();
        api.NoApi = true;
        await Run(index, clients);
        Assert.HasCount(1, api.Calls);
        Assert.AreEqual(title.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.AreEqual(1, tools.Calls);
        api.NoApi = false;
        api.NewPoster = true;
        index.Sql("DELETE FROM artwork_galleries; UPDATE artwork_files SET refresh_utc = 0 WHERE role = 'Poster'");
        await Run(index, clients);
        Assert.AreNotEqual(title.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.IsNull(index.Library.Artwork(title.Id, "Poster", -1, 0, old, () => { }));
        Assert.AreEqual(title.Logo, index.Movie.Title.Logo);
        var current = index.Movie.Title.PosterUrl;
        clients.Tmdb.Toggle(false);
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null), tools);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var html = await client.GetStringAsync("/movies/" + title.Id);
            Assert.Contains(current, html);
            Assert.Contains(title.Logo!, html);
            Assert.Contains(title.Backdrop!, html);
            var text = WebUtility.HtmlDecode(html);
            Assert.Contains($"<h1 class=\"with-logo\">{title.Name}</h1>", text);
            Assert.Contains("Название · TMDB", text);
            Assert.Contains("TMDB · 1920 × 1080", text);
            Assert.DoesNotContain("image.tmdb.org", html);
            Assert.DoesNotContain("synthetic", html);
            var response = await client.GetAsync(current);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("image/jpeg", response.Content.Headers.ContentType?.MediaType);
            var json = await client.GetFromJsonAsync<JsonElement>("/api/v1/movies/" + title.Id);
            var card = json.GetProperty("card");
            const string images = "/api/v1/images";
            Assert.AreEqual(images + current, card.GetProperty("title").GetProperty("poster").GetString());
            Assert.AreEqual(images + title.Logo, card.GetProperty("logo").GetString());
            Assert.AreEqual(images + title.Backdrop, card.GetProperty("backdrop").GetString());
            foreach (var url in new[] { current, title.Logo!, title.Backdrop! })
                CollectionAssert.AreEqual(await client.GetByteArrayAsync(url), await client.GetByteArrayAsync(images + url));
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(images + title.PosterUrl)).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(title.PosterUrl)).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(original.PosterUrl)).StatusCode);
            index.Store.SetEnabled(1, false);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(current)).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync(images + current)).StatusCode);
        }
        finally { await app.StopAsync(); }
        store.Expire(DateTime.UtcNow.AddMonths(7));
        index.Store.Artwork.Prune(index.Store);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_files"));
        Assert.IsEmpty(Directory.EnumerateFiles(index.Store.Artwork.DirectoryPath));
    }

    [TestMethod]
    public async Task StaleGenerationOrImageRouteCannotPublish()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm);
        var job = store.TakeArtwork(DateTime.UtcNow.AddSeconds(2))!;
        Assert.IsTrue(store.ArtworkCurrent(job, DateTime.UtcNow));
        index.Sql("INSERT INTO metadata_connections(provider, revision, enabled, allowance, remaining, reset_utc) VALUES ('tmdb-images',1,0,0,0,0)");
        Assert.IsFalse(store.FinishArtwork(job, DateTime.UtcNow, DateTime.UtcNow.AddDays(1), false));
        var invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.BeforeImage = () =>
        {
            index.Store.SetEnabled(1, false);
            invalidated.TrySetResult();
        };
        var worker = new ArtworkWorker(index.Store, clients, () => { });
        worker.Tick(DateTime.UtcNow.AddSeconds(2), 0, default);
        await invalidated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync();
        Assert.IsTrue(api.Calls.Any(c => c.StartsWith(TmdbImages.Source)));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_files"));
        Assert.IsFalse(store.ArtworkCurrent(job, DateTime.UtcNow));
    }

    [TestMethod]
    [DataRow(1920, 1920)]
    [DataRow(1280, 3840)]
    [DataRow(960, 3840)]
    public async Task OriginalMainBackdropWinsOnlyWhenActualDimensionsReachFullHd(int actual, int expected)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { MainWidth = actual, BackgroundWidth = 3840 };
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Tm);
        await Run(index, clients);
        Assert.AreEqual(expected, index.Movie.Title.BackgroundImage!.Width);
        Assert.IsTrue(api.Calls.Any(c => c.EndsWith("/original/main.jpg")));
        Assert.AreEqual(actual < 1920, api.Calls.Any(c => c.EndsWith("/original/background.jpg")));
    }

    [TestMethod]
    [DataRow(false, false, Tm)]
    [DataRow(true, false, Ku)]
    [DataRow(true, true, Tm)]
    public async Task EnglishLogoCanBeReplacedByDistinctUnofficialLogo(bool english, bool missing, string winner)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { EnglishLogo = english, NoBackupLogo = missing, MainWidth = 1280 };
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Tm, Ku);
        await Run(index, clients);
        Assert.AreEqual(winner, index.Movie.Title.LogoImage!.Provider);
        Assert.AreEqual(Tm, index.Movie.Title.CoverImage!.Provider);
        Assert.AreEqual(1920, index.Movie.Title.BackgroundImage!.Width);
        Assert.AreEqual(english, api.Calls.Any(c => c.Contains("imdbId=")));
        Assert.IsFalse(api.Leaked);
        if (winner == Ku)
            Assert.AreEqual(DBNull.Value, index.Sql("SELECT language FROM artwork_files WHERE role = 'Logo'"));
    }

    [TestMethod]
    [DataRow("upgrade")]
    [DataRow("due")]
    [DataRow("unchanged")]
    [DataRow("offline")]
    [DataRow("poster")]
    [DataRow("disabled")]
    public async Task LegacySeriesRechecksRussianPosterOnceAndKeepsOtherArtwork(string mode)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.S01E01.mkv");
        index.Scan(1);
        var api = new Fixture { Series = true };
        using (var setup = api.Build(index))
        {
            Assert.IsNull(await setup.Tmdb.CheckAsync("synthetic", default));
            var store = new MetadataStore(index.Store, Tm, setup);
            store.Reconcile(default);
            var now = DateTime.UtcNow;
            var job = store.Take(now, setup.Tmdb.Revision!.Value)!;
            var title = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019, ExpiresUtc: now.AddMonths(6));
            var episode = new RemoteEpisode(1, 1, 1, "123", "Начало", null, Still: Cdn + "background.jpg");
            var season = new SeasonSnapshot(1, null, [new(EpisodeMatcher.Standard, [episode])],
                now.AddMonths(6), Posters: [new(ArtworkRole.Season, api.Poster)]);
            Assert.IsTrue(store.Complete(job, new MatchedSeries(title, new([1], [], "Year"), [season]), now, setup.Tmdb));
            await Run(index, setup);
            if (mode == "disabled")
                Assert.IsTrue(setup.Tmdb.Toggle(false));
        }
        var original = index.Show;
        var old = original.Title;
        Assert.AreEqual(600, old.CoverImage!.Width);
        // В старой галерее Primary уже есть, но у афиш он всегда false.
        index.Sql("""
            UPDATE artwork_jobs SET selection_version = 2;
            UPDATE artwork_files SET score = 9450 WHERE role = 'Poster';
            UPDATE artwork_galleries SET candidates = json_remove(candidates, '$[1]') WHERE season = -1;
            """);
        if (mode == "due")
            index.Sql("UPDATE artwork_files SET refresh_utc = 0 WHERE role = 'Poster'");
        const string due = "SELECT next_utc FROM artwork_jobs WHERE season = -1";
        const string seasonDue = "SELECT next_utc FROM artwork_jobs WHERE season = 1";
        var scheduled = index.Sql(seasonDue);
        api.Calls.Clear();
        api.Localized = mode != "unchanged";
        api.NoApi = mode == "offline";
        api.Error = mode;
        index.Restart();
        if (mode == "disabled")
        {
            Assert.AreNotEqual(0L, index.Sql(due));
            using var enabled = api.Build(index);
            Assert.IsTrue(enabled.Tmdb.Toggle(true));
        }
        Assert.AreEqual(0L, index.Sql(due));
        if (mode != "disabled")
            Assert.AreEqual(scheduled, index.Sql(seasonDue));
        Assert.AreEqual(old.PosterUrl, index.Show.Title.PosterUrl);
        using (var clients = api.Build(index))
            await Run(index, clients, force: false);
        if (mode is "offline" or "poster")
        {
            Assert.AreEqual(old.PosterUrl, index.Show.Title.PosterUrl);
            var retry = index.Sql(due);
            Assert.AreNotEqual(0L, retry);
            Assert.AreEqual(1L, index.Sql("SELECT failures FROM artwork_jobs WHERE season = -1"));
            index.Restart();
            Assert.AreEqual(retry, index.Sql(due));
            api.NoApi = false;
            api.Error = null;
            api.Calls.Clear();
            index.Sql("UPDATE artwork_jobs SET next_utc = 0 WHERE season = -1");
            using var next = api.Build(index);
            if (mode == "offline")
                Assert.IsNull(await next.Tmdb.CheckAsync("synthetic", default));
            api.Calls.Clear();
            await Run(index, next, force: false);
        }
        var expected = new List<string>();
        if (mode != "poster")
            expected.Add(Tm + TvGallery);
        if (mode != "unchanged")
            expected.Add(TmdbImages.Source + "/t/p/original/other.jpg");
        CollectionAssert.AreEqual(expected, api.Calls);
        var updated = index.Show;
        Assert.AreEqual(mode == "unchanged", old.PosterUrl == updated.Title.PosterUrl);
        Assert.AreEqual((old.Id, old.Logo, old.Backdrop), (updated.Title.Id, updated.Title.Logo, updated.Title.Backdrop));
        Assert.AreEqual(original.Seasons[1].Poster, updated.Seasons[1].Poster);
        Assert.AreEqual(original.Sources.Single().Still, updated.Sources.Single().Still);
        Assert.AreEqual("Начало", updated.Sources.Single().ExternalEpisode?.Name);
        index.Restart();
        Assert.AreNotEqual(0L, index.Sql(due));
        Assert.AreEqual(updated.Title.PosterUrl, index.Show.Title.PosterUrl);
    }

    [TestMethod]
    public async Task LegacyMovieRechecksOnlyGalleryAndPreferredPosterOnce()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Tm);
        await Run(index, clients);
        var old = index.Movie.Title;
        index.Sql("""
            UPDATE artwork_galleries SET candidates = json_remove(candidates, '$[0].Primary', '$[1].Primary');
            UPDATE artwork_files SET score = 9450 WHERE role = 'Poster';
            """);
        index.Restart();
        Assert.AreEqual(old.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.AreEqual(0L, index.Sql("SELECT next_utc FROM artwork_jobs"));
        api.Calls.Clear();
        api.Localized = true;
        api.NewPoster = true;
        await Run(index, clients);
        Assert.HasCount(2, api.Calls);
        Assert.Contains("language=ru-RU", api.Calls[0]);
        Assert.EndsWith("/other.jpg", api.Calls[1]);
        var updated = index.Movie.Title;
        Assert.AreNotEqual(old.PosterUrl, updated.PosterUrl);
        Assert.AreEqual(old.Backdrop, updated.Backdrop);
        Assert.AreEqual(old.Logo, updated.Logo);
        index.Restart();
        Assert.AreNotEqual(0L, index.Sql("SELECT next_utc FROM artwork_jobs"));
        Assert.AreEqual(updated.PosterUrl, index.Movie.Title.PosterUrl);
    }

    [TestMethod]
    public async Task FullOrUnwritableCacheLeavesTextAndRetriesFromGallery()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Pk);
        var directory = index.Store.Artwork.DirectoryPath;
        Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
        File.WriteAllText(directory, "not a directory");
        await Run(index, clients);
        Assert.IsNull(index.Movie.Title.NetworkPoster);
        Assert.AreEqual("Маяк", index.Movie.Title.Name);
        Assert.AreEqual(1L, index.Sql("SELECT failures FROM artwork_jobs"));
        File.Delete(directory);
        await Run(index, clients);
        Assert.IsNotNull(index.Movie.Title.NetworkPoster);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(temp, "unfinished");
        index.Store.Artwork.Prune(index.Store);
        Assert.IsFalse(File.Exists(temp));
        Assert.AreEqual(3, Directory.GetFiles(directory).Length);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnofficialPosterRedirectTriesFullSizeOnlyOnKnownPublicPaths(bool full)
    {
        using var index = new Index();
        const string prefix = "https://avatars.mds.yandex.net/get-kinopoisk-image/4321/abc123/";
        const string intermediate = "https://st.kp.yandex.net/images/film_big/42.jpg";
        const string start = "https://kinopoiskapiunofficial.tech/images/posters/kp/42.jpg";
        var destinations = new List<string>();
        using var cdn = new TmdbImages(index.Store, new Handler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            destinations.Add(url);
            Assert.IsFalse(req.Headers.Contains("X-API-KEY"));
            Assert.IsNull(req.Headers.Authorization);
            return url switch
            {
                start => new(HttpStatusCode.MovedPermanently) { Headers = { Location = new(intermediate) } },
                intermediate => new(HttpStatusCode.Found) { Headers = { Location = new(prefix + "x1000") } },
                prefix + "orig" when full => ImageResponse(Picture(1200, 1800)),
                prefix + "x1000" => ImageResponse(Picture(667, 1000)),
                _ => new(HttpStatusCode.NotFound)
            };
        }));
        var file = await cdn.DownloadAsync(start, new(ArtworkRole.Poster, start), 0, default);
        Assert.AreEqual(full ? 1200 : 667, file!.Image.Width);
        Assert.AreEqual(full ? 3 : 4, destinations.Count);
        Assert.AreEqual(prefix + "orig", destinations[2]);
        CollectionAssert.AreEqual(new[] { prefix + "orig", prefix + "600x900" },
            ArtworkLinks.Versions(prefix + "600x900").ToArray());
        Assert.IsEmpty(ArtworkLinks.Versions(prefix + "600x900?signature=hidden"));
    }

    [TestMethod]
    public async Task QueueBackfillsLegacyLinkWithoutTitleSearchAndUsesOriginalIfApiIsUnavailable()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        await api.Prepare(index, clients, Pk);
        index.Sql("""
            DROP TABLE artwork_galleries;
            DROP TABLE artwork_files;
            DROP TABLE artwork_jobs;
            DROP TABLE artwork_budget;
            """);
        index.Restart();
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM artwork_jobs"));
        api.NoApi = true;
        using var queue = new MetadataQueue(index.Store, () => { }, null, clients);
        await queue.StartAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (index.Movie.Title.Backdrop == null)
                await Task.Delay(30, timeout.Token);
        }
        finally { await queue.StopAsync(default); }
        CollectionAssert.AreEqual(new[] { Pk + "/v1.5/movie/42", TmdbImages.Source + "/get-ott/123/abc123/orig" }, api.Calls);
        Assert.AreEqual("Маяк", index.Movie.Title.Name);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SeasonUsesCurrentBindingAndLosesStaleStillImmediately(bool legacy)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.S01E01.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index);
        Assert.IsNull(await clients.Tmdb.CheckAsync("synthetic", default));
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var revision = clients.Tmdb.Revision!.Value;
        var job = store.Take(DateTime.UtcNow, revision)!;
        var now = DateTime.UtcNow;
        var title = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019, ExpiresUtc: now.AddMonths(6), Tmdb: "80");
        Assert.IsTrue(store.Complete(job, new MatchedSeries(title, new([1], [], "Year"), []), now, clients.Tmdb));
        var season = store.Take(now, revision)!;
        var start = index.Show.Sources.Single();
        var episode = new RemoteEpisode(1, 1, 1, "123", "Начало", null, Still: legacy ? null : Cdn + "background.jpg");
        var snapshot = new SeasonSnapshot(1, null, [new(EpisodeMatcher.Standard, [episode])],
            now.AddMonths(6), Posters: legacy ? null : [new(ArtworkRole.Season, api.Poster)]);
        Assert.IsTrue(store.Complete(season, new SeasonResult([snapshot]), now, clients.Tmdb));
        await Run(index, clients);
        var card = index.Show;
        Assert.AreEqual(legacy ? 1 : 0, api.Calls.Count(c => c.Contains("/tv/80/season/1?")));
        Assert.IsNotNull(card.Seasons[1].Poster);
        var item = card.Sources.Single();
        Assert.AreEqual(start.EpisodeId, item.EpisodeId);
        Assert.AreEqual(start.Variant, item.Variant);
        Assert.IsNotNull(item.Still);
        Assert.IsNull(item.ExternalEpisode!.Still);
        var key = item.Still.Split('/').Last();
        Assert.IsNotNull(index.Library.Artwork(job.Title, "Still", 1, item.EpisodeId!.Value, key, () => { }));
        index.Sql("UPDATE metadata_jobs SET next_attempt_utc = 0 WHERE kind = 'Season'");
        var update = store.Take(now, revision)!;
        var missing = snapshot with { Orders = [new(EpisodeMatcher.Standard, [])] };
        Assert.IsTrue(store.Complete(update, new SeasonResult([missing]), now, clients.Tmdb));
        Assert.IsNull(index.Show.Sources.Single().Still);
        Assert.IsNull(index.Library.Artwork(job.Title, "Still", 1, item.EpisodeId.Value, key, () => { }));
    }
}
