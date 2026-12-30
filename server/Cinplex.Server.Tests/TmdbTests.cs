using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinplex.Server.Metadata;
using Cinplex.Server.Recognition;
using Cinplex.Server.Sources;
using Microsoft.Extensions.DependencyInjection;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed partial class TmdbTests
{
    private const string Key = "synthetic-token-for-local-tests";
    private const string Api = "https://media.example.org/first/fake-private-api/a";
    private const string Images = "https://media.example.org/second/fake-private-images/b/";
    private const string Tm = TmdbLookup.Source;
    private const string Pk = MovieLookup.PK;
    private const string Ku = MovieLookup.KU;

    private static object Details(int id = 80, string? text = "Русское описание", string imdb = "tt0000123", bool russian = true) => new
    {
        id,
        title = russian ? "Маяк" : "The Lighthouse",
        original_title = "The Lighthouse",
        release_date = "2019-10-12",
        imdb_id = imdb,
        overview = text,
        external_ids = new { imdb_id = imdb },
        alternative_titles = new { titles = new[] { new { title = russian ? "Маяк у моря" : "Маяк" } } },
        translations = new { translations = new[] { new { iso_639_1 = "ru", data = new { title = russian ? "Свет вдали" : "The Lighthouse" } } } }
    };

    private static object Search(params int[] ids) => new
    {
        total_pages = 1,
        results = ids.Select(id => new { id, release_date = "2019-10-12" })
    };

    private static MetadataRequest Query(string title = "Маяк", string? alternate = null, params IdHint[] ids) =>
        new(new("Movie", title, alternate, 2019, ids), null, null, null);

    private static Task<MovieResponse> Reply(object data) =>
        Task.FromResult(new MovieResponse(JsonSerializer.SerializeToElement(data), DateTime.UtcNow.AddDays(1)));

    [TestMethod]
    [DataRow("http://example.org/a/")]
    [DataRow("https://127.0.0.1/")]
    [DataRow("https://[::1]/")]
    [DataRow("https://user@example.org/")]
    [DataRow("https://example.org/a?x=3")]
    [DataRow("https://example.org/a#x")]
    [DataRow("https://example.org/api/3/")]
    [DataRow("https://example.org/a//b")]
    [DataRow("https://example.org/a/../b/")]
    [DataRow("https://example.org/a/%2e%2e/b")]
    [DataRow("https://example.org/a/%2f%2fb")]
    [DataRow("https://image.tmdb.org/")]
    public void RejectsUnsafeApiPrefixes(string url) => Assert.IsNull(TmdbRoutes.Parse(url, false));

    [TestMethod]
    public void OnlyPublicAddressesAndKnownImagePaths()
    {
        foreach (var ip in new[] { "127.0.0.1", "10.5.0.1", "::ffff:192.168.0.1", "169.254.169.254", "::1", "fe80::1", "fc00::1" })
            Assert.IsFalse(TmdbRoutes.Public(IPAddress.Parse(ip)));
        Assert.IsTrue(TmdbRoutes.Public(IPAddress.Parse("1.1.1.1")));
        var root = TmdbRoutes.Parse(Images.TrimEnd('/'), true)!;
        const string path = "t/p/original/test-123.png";
        Assert.AreEqual(Images + path, TmdbRoutes.Image(root, TmdbRoutes.Images + path)!.AbsoluteUri);
        foreach (var bad in new[] { "//example.org", "https://image.tmdb.org.example.org/" + path,
            TmdbRoutes.Images + path + "?key=x", TmdbRoutes.Images + "t/p/original/../a.jpg",
            TmdbRoutes.Images + "t/p/original/a.svg", TmdbRoutes.Images + "t/p/w101/test.jpg" })
            Assert.IsNull(TmdbRoutes.Image(root, bad));
        Assert.IsNull(TmdbRoutes.Parse(Images + "t/p/", true));
    }

    [TestMethod]
    [DataRow("hit", 2)]
    [DataRow("fallback", 3)]
    [DataRow("folder", 4)]
    [DataRow("known", 1)]
    [DataRow("ambiguous", 3)]
    public async Task IndependentMovieNamesStopAtFirstVerifiedResult(string mode, int count)
    {
        var query = Query(mode is "hit" or "ambiguous" ? "The Lighthouse" : "Beacon");
        query = query with
        {
            Title = query.Title with { FallbackNames = [new(mode == "folder" ? "Old Name" : "Маяк"), new("Свет вдали")] },
            KnownId = mode == "known" ? new(Tm, "80") : null
        };
        var requests = new List<string>();
        var result = await TmdbLookup.FindAsync(query, path =>
        {
            requests.Add(Uri.UnescapeDataString(path));
            if (path.StartsWith("3/movie/"))
                return Reply(Details(path.StartsWith("3/movie/81?") ? 81 : 80));
            if (mode == "ambiguous")
                return Reply(Search(80, 81));
            return Reply(path.Contains("Beacon") || path.Contains("Old%20Name") ? Search() : Search(80));
        });
        Assert.HasCount(count, requests);
        if (mode == "ambiguous")
            Assert.AreEqual(Rejection.Ambiguous, ((NoMatch)result).Reason);
        else
            Assert.AreEqual(new ExternalId(Tm, "80"), ((MatchedTitle)result).Id);
        if (mode != "known")
            Assert.Contains("query=" + query.Title.Name + "&", requests[0]);
        if (mode == "folder")
            Assert.Contains("query=Свет вдали&", requests[2]);
    }

    [TestMethod]
    [DataRow("Маяк", null)]
    [DataRow("Свет вдали", "The Lighthouse")]
    [DataRow("Маяк у моря", "The Lighthouse")]
    public async Task OriginalAliasAndTranslatedNames(string title, string? alternate)
    {
        var requests = new List<string>();
        var match = (MatchedTitle)await TmdbLookup.FindAsync(Query(title, alternate), path =>
        {
            requests.Add(path);
            return Reply(path.StartsWith("3/search/") ? Search(80) : Details());
        });
        Assert.HasCount(2, requests);
        Assert.Contains("primary_release_year=2019", requests[0]);
        Assert.Contains(Uri.EscapeDataString(title), requests[0]);
        Assert.StartsWith("3/movie/80?", requests[1]);
        Assert.AreEqual(new ExternalId(Tm, "80"), match.Id);
        Assert.AreEqual("tt0000123", match.Imdb);
        Assert.AreEqual("Маяк", match.Name);
    }

    [TestMethod]
    public async Task ChecksIdsAndMovieTypeBeforeUsingAnyText()
    {
        var requests = new List<string>();
        Task<MovieResponse> Get(string path)
        {
            requests.Add(path);
            return Reply(path.StartsWith("3/find/") ? new { movie_results = new[] { new { id = 80 } } } : Details());
        }
        var result = await TmdbLookup.FindAsync(Query() with { Imdb = "tt0000123" }, Get);
        Assert.IsInstanceOfType<MatchedTitle>(result);
        Assert.StartsWith("3/find/tt0000123?external_source=imdb_id", requests[0]);
        requests.Clear();
        var byId = Query() with { Tmdb = "80", Imdb = "tt0000123" };
        Assert.IsInstanceOfType<MatchedTitle>(await TmdbLookup.FindAsync(byId, Get));
        Assert.HasCount(1, requests);
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(byId with { Imdb = "tt0000001" }, Get));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(byId, _ => Reply(new { id = 80, first_air_date = "2019-10-12" })));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(byId with { Title = byId.Title with { Year = 2018 } }, Get));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(byId with { Title = byId.Title with { Alternate = "The Lighthouse 2" } }, Get));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(byId, _ => Reply(Details(81))));
        requests.Clear();
        foreach (var title in new[] { byId.Title with { Year = null }, byId.Title with { Kind = "Series" },
            byId.Title with { Name = @"D:\Private\Movie" } })
            Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(byId with { Title = title }, Get));
        Assert.IsEmpty(requests);
    }

    [TestMethod]
    public async Task IncompleteResultsAndNamesakesDoNotWinByRank()
    {
        var ambiguous = await TmdbLookup.FindAsync(Query(), path =>
            Reply(path.StartsWith("3/search/") ? Search(80, 81) : Details(path.StartsWith("3/movie/80") ? 80 : 81)));
        Assert.AreEqual(Rejection.Ambiguous, ((NoMatch)ambiguous).Reason);
        var truncated = await TmdbLookup.FindAsync(Query(), _ => Reply(new { total_pages = 2, results = new[] { new { id = 80 } } }));
        Assert.AreEqual(Rejection.Incomplete, ((NoMatch)truncated).Reason);
    }

    private static HttpResponseMessage Json(object content) => new(HttpStatusCode.OK) { Content = JsonContent.Create(content) };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }

    private sealed class Fixture
    {
        internal readonly ConcurrentQueue<(string Source, string Path)> Requests = new();
        internal Func<string, string, HttpResponseMessage>? Respond;
        internal Action<HttpRequestMessage>? Inspect;

        internal MovieConnections Build(FolderStore store) => Build(store, null);

        internal MovieConnections Build(FolderStore store, TimeProvider? clock) => new(store, name => new Handler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            Assert.DoesNotContain(Key, url);
            if (name == Tm)
            {
                Assert.AreEqual("Bearer " + Key, request.Headers.Authorization?.ToString());
                Assert.IsFalse(request.Headers.Contains("X-API-KEY"));
            }
            else
                Assert.IsNull(request.Headers.Authorization);
            if (name == TmdbImages.Source)
                Assert.IsFalse(request.Headers.Contains("X-API-KEY"));
            if (url.EndsWith("/token"))
                return Json(new { requestsLimit = 200, requestsRemaining = 200, ttl = 7200 });
            if (url.EndsWith("/films/301"))
                return Json(new { kinopoiskId = 301 });
            Requests.Enqueue((name, url));
            if (url.EndsWith("/unavailable/3/authentication"))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (url.EndsWith("3/authentication"))
                return Json(new { success = true });
            Inspect?.Invoke(request);
            return Respond!(name, url);
        }), clock, interval: TimeSpan.Zero);

        internal static HttpResponseMessage Kinopoisk(string name, string url, string imdb = "tt0000123")
        {
            var film = new
            {
                id = 42,
                kinopoiskId = 42,
                year = 2019,
                type = name == Pk ? "movie" : "FILM",
                name = "Маяк",
                nameRu = "Маяк",
                alternativeName = "The Lighthouse",
                nameOriginal = "The Lighthouse",
                externalId = new { imdb, tmdb = 80 },
                imdbId = imdb,
                description = "Описание из КП"
            };
            return url.Contains('?') ? Json(new { docs = new[] { film }, items = new[] { film } }) : Json(film);
        }
    }

    private static async Task Until(Func<bool> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!done())
            await Task.Delay(20, limit.Token);
    }

    [TestMethod]
    [DataRow("complete", true, true, Tm)]
    [DataRow("complete", false, false, Tm)]
    [DataRow("gap", true, true, Tm)]
    [DataRow("gap", true, false, Tm)]
    [DataRow("gap", false, true, Tm)]
    [DataRow("missing", true, true, Pk)]
    [DataRow("offline", true, true, Pk)]
    [DataRow("conflict", true, false, null)]
    public async Task PriorityAndFallback(string mode, bool pk, bool ku, string? winner)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.1080p.mkv");
        index.Add(1, "Маяк.S01E02.mkv");
        index.Scan(1);
        var original = index.Movie;
        var api = new Fixture
        {
            Respond = (name, url) => name != Tm ? Fixture.Kinopoisk(name, url, mode == "conflict" ? "tt0999999" : "tt0000123") :
                url.Contains("/search/tv?") ? Json(TvSearch()) :
                mode == "offline" ? new(HttpStatusCode.ServiceUnavailable) :
                url.Contains("/search/") ? Json(mode == "missing" ? Search() : Search(80)) :
                Json(Details(text: mode == "complete" ? "Русский текст" : "English fallback", russian: mode != "conflict"))
        };
        using var services = api.Build(index.Store);
        if (pk)
            Assert.IsNull(await services.Primary.CheckAsync(Key, default));
        if (ku)
            Assert.IsNull(await services.Backup.CheckAsync(Key, default));
        Assert.IsNull(await services.Tmdb.CheckAsync(Key, default));
        api.Requests.Clear();
        // Считаем только запросы сопоставления. Собственные обращения галерей
        // зависят от того, успела ли очередь перейти к графике до StopAsync.
        using var queue = new MetadataQueue(index.Store, () => { }, null, services, loadArtwork: false);
        await queue.StartAsync(default);
        try
        {
            await Until(() => winner == null ?
                index.Sql("SELECT reason FROM metadata_jobs WHERE provider='poiskkino'") is "Conflict" :
                index.Movie.Title.Credits?.Name == winner);
            Assert.AreEqual(original.Title.Id, index.Movie.Title.Id);
            Assert.AreEqual(original.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
            Assert.AreEqual(winner, index.Movie.Title.Credits?.Name);
            Assert.AreEqual(Tm, api.Requests.First().Source);
            if (mode == "gap")
                Assert.IsTrue(api.Requests.All(r => r.Source == Tm));
            if (winner == Pk)
                Assert.AreEqual("80", index.Sql("SELECT tmdb_id FROM metadata_snapshots WHERE provider='poiskkino'"));
            if (mode == "offline")
                Assert.AreEqual(Problem.Offline, services.Tmdb.Info.Problem);
            else
                await Until(() => index.Sql("""
                    SELECT j.status FROM metadata_jobs j JOIN titles t ON t.id = j.title_id
                    WHERE t.kind = 'Series' AND j.provider = 'tmdb'
                    """) is "NoMatch");
            index.Scan(1);
        }
        finally { await queue.StopAsync(default); }
        // У одноимённого сериала свой поиск даже при единственном TMDB.
        var tvSearches = api.Requests.Count(r => r.Path.Contains("/search/tv?"));
        Assert.IsTrue(mode == "offline" ? tvSearches <= 1 : tvSearches == 1);
        var requests = api.Requests.Where(r => !r.Path.Contains("/search/tv?")).ToArray();
        // При противоречии IMDb уже в списке детали не запрашиваем.
        Assert.HasCount(mode is "complete" or "gap" ? 2 : 3, requests);
        Assert.IsTrue(requests.All(r => !r.Path.Contains("1080p")));
        index.Restart();
        using var again = api.Build(index.Store);
        var first = new MetadataStore(index.Store, Tm, again);
        first.Reconcile(default);
        foreach (var service in again.Providers.Where(p => p.Revision.HasValue))
            Assert.IsNull(new MetadataStore(index.Store, service.Name, again).Take(DateTime.UtcNow, service.Revision!.Value));
        Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public async Task DifferentRussianNamesNeedMatchingOriginalAndImdb()
    {
        var request = Query("Свет вдали") with { Imdb = "tt0000123", VerifiedOriginal = "The Lighthouse", Tmdb = "80" };
        async Task<MetadataResult> Lookup(MetadataRequest input) =>
            await MovieLookup.FindAsync(Pk, input, async path =>
            {
                using var result = Fixture.Kinopoisk(Pk, path);
                return new MovieResponse(await result.Content.ReadFromJsonAsync<JsonElement>(), DateTime.UtcNow.AddDays(1));
            });
        Assert.IsInstanceOfType<MatchedTitle>(await Lookup(request));
        Assert.IsInstanceOfType<NoMatch>(await Lookup(request with { Imdb = "tt0123456" }));
        Assert.IsInstanceOfType<NoMatch>(await Lookup(request with { VerifiedOriginal = "Unrelated" }));
        Assert.IsInstanceOfType<NoMatch>(await Lookup(request with { Tmdb = "81" }));
    }

    [TestMethod]
    public async Task TranslationRequiresTwoExternalIdsAndTheOriginal()
    {
        var translation = new MovieTranslation("42", "tt0000123", "The Lighthouse", "80");
        var request = Query("Другое название") with { Translation = translation };
        var match = await TmdbLookup.FindAsync(request, _ => Reply(Details()));
        Assert.IsInstanceOfType<MatchedTitle>(match);
        foreach (var other in new[] { translation with { Tmdb = "81" }, translation with { Original = "Different" },
            translation with { Imdb = "tt0000456" }, translation with { Tmdb = null } })
            Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(request with { Translation = other }, _ => Reply(Details())));
    }

    [TestMethod]
    [DataRow(401, "Key")]
    [DataRow(403, "Forbidden")]
    [DataRow(429, "Rate")]
    [DataRow(503, "Offline")]
    [DataRow(302, "InvalidResponse")]
    [DataRow(200, "InvalidResponse")]
    public async Task ProblemOnCustomApiNeverSwitchesToDirect(int code, string problem)
    {
        using var index = new Index();
        var api = new Fixture
        {
            Respond = (_, _) =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("<html>") };
                response.Headers.RetryAfter = new(TimeSpan.FromMinutes(10));
                response.Headers.Location = new Uri(TmdbRoutes.Api);
                return response;
            }
        };
        using var services = api.Build(index.Store);
        var tmdb = services.Tmdb;
        Assert.IsNull(await tmdb.CheckAsync(Key, default, Api));
        Assert.IsNull(await services.Primary.CheckAsync(Key, default));
        var result = (RetryLater)await tmdb.FetchAsync(Query() with { Configuration = tmdb.Revision!.Value }, default);
        Assert.AreEqual(problem, result.Reason);
        Assert.AreEqual(0, tmdb.Availability);
        Assert.AreEqual(2, services.Primary.Availability);
        Assert.HasCount(2, api.Requests);
        Assert.IsTrue(api.Requests.All(r => r.Path.StartsWith(Api + "/3/")));
        index.Restart();
        using var again = api.Build(index.Store);
        Assert.AreEqual(tmdb.Info, again.Tmdb.Info);
        if (code == 429)
            Assert.IsTrue(again.Tmdb.Info.Resume > DateTime.UtcNow.AddMinutes(9));
    }

    [TestMethod]
    public async Task AddressChangeCancelsOutstandingPublication()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (_, url) => url.Contains("/search/") ? Json(Search(80)) : Json(Details()) };
        using var clients = api.Build(index.Store);
        var tmdb = clients.Tmdb;
        Assert.IsNull(await tmdb.CheckAsync(Key, default));
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var job = store.Take(DateTime.UtcNow, tmdb.Revision!.Value)!;
        var match = await tmdb.FetchAsync(job.Request, default);
        Assert.IsInstanceOfType<MatchedTitle>(match);
        Assert.IsNull(await tmdb.CheckAsync(null, default, Api));
        Assert.IsFalse(store.Complete(job, match, DateTime.UtcNow, tmdb));
        Assert.IsNull(index.Movie.Title.Credits);
        store.Recover();
        var next = store.Take(DateTime.UtcNow, tmdb.Revision!.Value)!;
        Assert.IsTrue(store.Complete(next, await tmdb.FetchAsync(next.Request, default), DateTime.UtcNow, tmdb));
        Assert.AreEqual(Tm, index.Movie.Title.Credits?.Name);
        Assert.IsNull(store.Take(DateTime.UtcNow.AddDays(149), tmdb.Revision!.Value));
        var refresh = store.Take(DateTime.UtcNow.AddDays(150).AddHours(1), tmdb.Revision!.Value)!;
        Assert.AreEqual(new ExternalId(Tm, "80"), refresh.Request.KnownId);
        Assert.IsTrue(store.Complete(refresh, new RetryLater(), DateTime.UtcNow.AddDays(150).AddHours(1), tmdb));
        Assert.AreEqual(Tm, index.Movie.Title.Credits?.Name);
        Assert.IsTrue(store.Expire(DateTime.UtcNow.AddMonths(6)));
        Assert.IsNull(index.Movie.Title.Credits);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_links"));
    }

    [TestMethod]
    public async Task Ready521MoviesRemainLocalToTheIndexOnUpgrade()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (name, url) => Fixture.Kinopoisk(name, url) };
        using (var initial = api.Build(index.Store))
        {
            Assert.IsNull(await initial.Primary.CheckAsync(Key, default));
            var store = new MetadataStore(index.Store, Pk, initial);
            store.Reconcile(default);
            var job = store.Take(DateTime.UtcNow, initial.Primary.Revision!.Value)!;
            var found = await initial.Primary.FetchAsync(job.Request, default);
            Assert.IsTrue(store.Complete(job, found, DateTime.UtcNow, initial.Primary));
        }
        var original = index.Movie;
        index.Sql("""
            ALTER TABLE metadata_snapshots DROP COLUMN tmdb_id;
            ALTER TABLE metadata_connections DROP COLUMN api_base;
            ALTER TABLE metadata_connections DROP COLUMN requests;
            """);
        index.Restart();
        using var services = api.Build(index.Store);
        Assert.IsNull(await services.Tmdb.CheckAsync(Key, default));
        var tmdb = new MetadataStore(index.Store, Tm, services);
        long after = 0;
        Assert.AreEqual(1, tmdb.Backfill(ref after, default));
        Assert.IsNull(tmdb.Take(DateTime.UtcNow, services.Tmdb.Revision!.Value));
        Assert.AreEqual(original.Title, index.Movie.Title);
        Assert.AreEqual(original.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
        Assert.IsNull(await services.Primary.CheckAsync(null, default));
    }

    [TestMethod]
    public async Task ProtectedPrefixesSaveTogetherAndCheckIndependently()
    {
        using var index = new Index();
        var api = new Fixture();
        using var picture = new Bitmap(3840, 2160);
        using var jpeg = new MemoryStream();
        picture.Save(jpeg, ImageFormat.Jpeg);
        api.Respond = (name, url) =>
        {
            if (name == TmdbImages.Source)
            {
                if (url.Contains("incorrect"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") };
                var content = new ByteArrayContent(jpeg.ToArray());
                content.Headers.ContentType = new("image/jpeg");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            return url.Contains("/search/") ? Json(Search(80)) : Json(Details());
        };
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null), connections: api.Build);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var html = await client.GetStringAsync("/settings/metadata");
            Assert.Contains("API Read Access Token", html);
            Assert.Contains("This product uses TMDB and the TMDB APIs but is not endorsed, certified, or otherwise approved by TMDB.", html);
            Assert.Contains(TmdbRoutes.Api, html);
            Assert.Contains(TmdbRoutes.Images, html);
            Assert.DoesNotContain("Адрес сохранён", WebUtility.HtmlDecode(html));
            Assert.AreEqual(2, Regex.Matches(html, """<input type="url"[^>]+id="tmdb-(?:address|images)"[^>]*>""").Count);
            Assert.DoesNotContain("saveApi", html);
            // Переключатели задач модели не относятся к сохранению адресов TMDB.
            var tmdbForm = Regex.Match(html, """id="provider-tmdb".*?</details>""", RegexOptions.Singleline);
            Assert.IsTrue(tmdbForm.Success);
            Assert.DoesNotContain("type=\"checkbox\"", tmdbForm.Value);
            Assert.IsTrue((await client.GetStringAsync("/tmdb.svg")).StartsWith("<svg"));
            var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            async Task<string> Post(string action, string? url = null, string? images = null, string? key = null)
            {
                using var result = await client.PostAsync("/settings/metadata", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["provider"] = Tm,
                    ["action"] = action,
                    ["__RequestVerificationToken"] = token,
                    ["address"] = url ?? "",
                    ["images"] = images ?? "",
                    ["key"] = key ?? ""
                }));
                result.EnsureSuccessStatusCode();
                var body = WebUtility.HtmlDecode(await result.Content.ReadAsStringAsync());
                Assert.DoesNotContain(Key, body);
                return body;
            }
            var settings = app.Services.GetRequiredService<MovieConnections>();
            var images = await Post("save", Api, Images);
            Assert.Contains(Images, images);
            Assert.AreEqual(Api + "/", settings.Tmdb.TmdbApiAddress);
            Assert.IsFalse(settings.Tmdb.Info.Saved);
            Assert.IsFalse(settings.Tmdb.TmdbRemoved);
            Assert.IsFalse(settings.Tmdb.Info.Enabled);
            Assert.Contains("Проверьте полный HTTPS", await Post("save", Api, "http://example.org", Key));
            Assert.IsFalse(settings.Tmdb.Info.Saved);
            Assert.AreEqual(Images, settings.Images.PanelAddress.Url);
            var saved = await Post("save", Api + "/first/", Images + "incorrect/", Key);
            Assert.Contains("Основной источник", saved);
            Assert.Contains("Настройки сохранены", saved);
            Assert.AreEqual(Key, settings.Tmdb.ReadKeyForPanel());
            Assert.AreEqual(Api + "/first/", settings.Tmdb.TmdbApiAddress);
            Assert.AreEqual(Images + "incorrect/", settings.Images.PanelAddress.Url);
            Assert.IsEmpty(api.Requests);

            var checkedPage = await Post("check");
            Assert.Contains("Проверка пройдена", checkedPage);
            Assert.Contains("Не удалось проверить ответ", checkedPage);
            Assert.AreEqual(Api + "/first/3/authentication", api.Requests.First().Path);
            Assert.StartsWith(Images + "incorrect/t/p/original/", api.Requests.Last().Path);
            var version = settings.Tmdb.Revision;
            Assert.Contains("Проверьте полный HTTPS", await Post("save", "http://example.org", Images, Key + "-new"));
            Assert.AreEqual(version, settings.Tmdb.Revision);
            Assert.AreEqual(Key, settings.Tmdb.ReadKeyForPanel());
            Assert.AreEqual(Images + "incorrect/", settings.Images.PanelAddress.Url);

            await Post("save", Api + "/unavailable/", Images);
            var failed = await Post("check");
            Assert.Contains("Проверка пройдена", failed);
            Assert.Contains(Api + "/unavailable/", failed);
            Assert.IsNotNull(settings.Tmdb.Info.Problem);
            Assert.AreEqual(Key, settings.Tmdb.ReadKeyForPanel());
            Assert.AreEqual(Images, settings.Images.PanelAddress.Url);
            var current = await Post("save", Api, Images);
            Assert.Contains($"value=\"{Api}/\"", current);
            Assert.Contains($"value=\"{Images}\"", current);
            Assert.DoesNotContain("fake-private", await client.GetStringAsync("/movies"));
            Assert.AreEqual(2, Regex.Matches(await Post("check"), "Проверка пройдена").Count);
            Assert.AreEqual(0L, index.Sql("""
                SELECT count(*) FROM metadata_connections WHERE instr(CAST(secret AS TEXT),'fake-private') > 0
                    OR instr(CAST(api_base AS TEXT),'fake-private') > 0 OR instr(CAST(secret AS TEXT),'synthetic-token') > 0
                """));
        }
        finally { await app.StopAsync(); }

        index.Restart();
        using var again = api.Build(index.Store);
        var tmdb = again.Tmdb;
        Assert.IsTrue(tmdb.Info.Custom);
        Assert.AreEqual(Api + "/", tmdb.TmdbApiAddress);
        Assert.AreEqual(Images, again.Images.PanelAddress.Url);
        Assert.IsTrue(again.Images.PanelAddress.Saved);
        Assert.IsNull(await again.Images.CheckAsync(null, default));
        Assert.StartsWith(Images + "t/p/original/", api.Requests.Last().Path);
        var result = await tmdb.FetchAsync(Query() with { Configuration = tmdb.Revision!.Value }, default);
        Assert.IsInstanceOfType<MatchedTitle>(result);
        Assert.StartsWith(Api + "/3/search/movie?query=" + Uri.EscapeDataString("Маяк") + "&", api.Requests.ToArray()[^2].Path);
        Assert.StartsWith(Api + "/3/movie/80?", api.Requests.Last().Path);
        Assert.AreEqual(4, tmdb.Info.Requests);
        Assert.IsTrue(tmdb.Toggle(false));
        Assert.IsNull(await tmdb.CheckAsync(null, default, TmdbRoutes.Api));
        Assert.IsFalse(tmdb.Info.Enabled);
        Assert.AreEqual(TmdbRoutes.Api + "3/authentication", api.Requests.Last().Path);
        Assert.IsTrue(tmdb.Toggle(false, true));
        Assert.IsFalse(tmdb.Info.Saved);
        Assert.AreEqual(TmdbRoutes.Api, tmdb.TmdbApiAddress);
        Assert.AreEqual(Images, again.Images.PanelAddress.Url);
        Assert.IsNull(await again.Images.CheckAsync(TmdbRoutes.Images, default));
        Assert.AreEqual(TmdbRoutes.Images, again.Images.PanelAddress.Url);
        Assert.IsTrue(again.Images.PanelAddress.Saved);
    }

    [TestMethod]
    public async Task KeysAreReturnedOnlyOnExplicitProtectedPostForOneProvider()
    {
        using var index = new Index();
        var fixture = new Fixture();
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null), connections: fixture.Build);
        await app.StartAsync();
        try
        {
            var connections = app.Services.GetRequiredService<MovieConnections>();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            foreach (var provider in connections.Providers)
                Assert.IsNull(await provider.CheckAsync(provider.Name == Tm ? Key : Key + provider.Name, default));
            var html = WebUtility.HtmlDecode(await client.GetStringAsync("/settings/metadata?provider=tmdb&action=show"));
            Assert.DoesNotContain(Key, html);
            Assert.AreEqual(4, Regex.Matches(html, "class=\"show-key\"").Count);
            Assert.AreEqual(3, Regex.Matches(html, "placeholder=\"••••••••••••\"").Count);
            Assert.DoesNotContain("saved-key", html);
            var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            Task<HttpResponseMessage> Show(string provider, string verification) => client.PostAsync("/settings/metadata",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["provider"] = provider,
                    ["action"] = "show",
                    ["__RequestVerificationToken"] = verification
                }));
            using var denied = await Show(Tm, "");
            Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            using var images = await Show(TmdbImages.Source, token);
            Assert.AreEqual(HttpStatusCode.BadRequest, images.StatusCode);
            Assert.IsTrue(connections.Backup.Toggle(false));
            fixture.Requests.Clear();
            foreach (var provider in connections.Providers)
            {
                var before = provider.Info;
                using var result = await Show(provider.Name, token);
                Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
                Assert.IsTrue(result.Headers.CacheControl?.NoStore == true);
                Assert.AreEqual("text/plain", result.Content.Headers.ContentType?.MediaType);
                Assert.AreEqual(provider.Name == Tm ? Key : Key + provider.Name, await result.Content.ReadAsStringAsync());
                Assert.AreEqual(before, provider.Info);
            }
            Assert.IsEmpty(fixture.Requests);
            Assert.Contains("Удалить токен и данные TMDB", html);
            using var removal = await client.PostAsync("/settings/metadata", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["provider"] = Tm,
                ["action"] = "remove",
                ["__RequestVerificationToken"] = token
            }));
            removal.EnsureSuccessStatusCode();
            Assert.Contains("Очистить данные TMDB", WebUtility.HtmlDecode(await removal.Content.ReadAsStringAsync()));
            using var removed = await Show(Tm, token);
            Assert.AreEqual(HttpStatusCode.NotFound, removed.StatusCode);
            Assert.DoesNotContain(Key, await client.GetStringAsync("/settings/metadata"));
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    public void UnreadableAddressesDoNotLookLikeDefaultRoutes()
    {
        using var index = new Index();
        index.Sql("""
            INSERT INTO metadata_connections(provider, revision, enabled, secret, api_base, allowance, remaining, reset_utc)
            VALUES ('tmdb', 1, 0, x'01', x'02', 0, 0, 0), ('tmdb-images', 1, 0, x'03', NULL, 0, 0, 0);
            """);
        using var services = new Fixture().Build(index.Store);
        Assert.IsNull(services.Tmdb.TmdbApiAddress);
        Assert.IsNull(services.Images.PanelAddress.Url);
    }
}
