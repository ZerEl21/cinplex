using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    private static object Tv(int id = 80, int year = 2018, string name = "Orbit", bool groups = false) => new
    {
        id,
        name = "Орбита",
        original_name = name,
        first_air_date = $"{year}-01-01",
        external_ids = new { imdb_id = "tt0000123", tvdb_id = 45 },
        overview = "Описание сериала",
        seasons = new[] { 0, 1, 6 }.Select(s => new { season_number = s }),
        episode_groups = new { results = groups ? new[] { new { id = "abcd" } } : [] }
    };

    private static object TvSearch(params object[] shows) =>
        new { results = shows, total_pages = 1, total_results = shows.Length };

    private static object TvSeason(int season, int count = 14, string? block = null, bool named = false) => new
    {
        season_number = season,
        name = $"Сезон {season}",
        overview = "Описание сезона",
        episodes = Enumerable.Range(1, count).Select(i => new
        {
            season_number = season,
            episode_number = i,
            show_id = 80,
            id = 100 + 100 * season + i,
            name = i == 1 && block != null ? block : i switch { 1 => "Рассвет", 2 => "Встреча", _ => named ? $"Возвращение {i}" : $"Эпизод {i}" },
            overview = $"Сюжет {i}",
            air_date = "2021-01-02"
        }).Where(e => block == null || e.episode_number != 3)
    };

    private static object KpShow(string source, string mode = "")
    {
        var imdb = mode == "imdb" ? "tt0999999" : "tt0000123";
        return new
        {
            id = 42,
            kinopoiskId = 42,
            year = mode == "year" ? 2017 : 2018,
            name = "Орбита",
            nameRu = "Орбита",
            nameOriginal = "Orbit",
            alternativeName = "Orbit",
            type = source == Pk ? "tv-series" : "MINI_SERIES",
            serial = false,
            isSeries = true,
            externalId = new { imdb, tmdb = 80 },
            imdbId = imdb,
            description = "Сериал КП",
            seasonsInfo = new[] { new { number = 1 }, new { number = 6 } }
        };
    }

    private static HttpResponseMessage SeriesAnswer(string source, string path, string mode = "")
    {
        if (source == Tm)
        {
            if (path.Contains("search/tv"))
                return Json(TvSearch(Tv()));
            if (path.Contains("/season/"))
                return Json(TvSeason(int.Parse(Regex.Match(path, @"/season/([0-9]+)").Groups[1].Value)));
            return Json(Tv());
        }
        var show = KpShow(source, mode);
        if (path.Contains("movie/search"))
        {
            if (mode is "partial" or "rival")
            {
                var entries = Enumerable.Range(1, 250).Select(i => i == 42 ? show : new
                {
                    id = i,
                    type = "tv-series",
                    name = i == 10 && mode == "rival" ? "Орбита" : "Other"
                });
                return Json(new { total = 1000, pages = 4, docs = entries });
            }
            return Json(new { total = 1, docs = new[] { show } });
        }
        if (path.Contains("/season?"))
        {
            var number = int.Parse(Regex.Match(path, "number=([0-9]+)").Groups[1].Value);
            return Json(new
            {
                docs = new[] { new { number, movieId = 42, episodes = new[]
                    { new { number = 2, name = "Серия 2", description = "Сюжет КП", airDate = "2021-01-02T00:00:00Z" } } } }
            });
        }
        if (path.EndsWith("/seasons"))
            return Json(new
            {
                total = 2,
                items = new[] { 1, 6 }.Select(number => new
                {
                    number,
                    episodes = new[] { new { seasonNumber = number, episodeNumber = 2, nameRu = "Глава", synopsis = "Сюжет КП" } }
                })
            });
        return path.Contains("films?") ? Json(new { total = 1, items = new[] { show } }) : Json(show);
    }

    private static async Task RunSeries(Index index, MovieConnections clients, int seasons = 1)
    {
        using var queue = new MetadataQueue(index.Store, () => { }, null, clients);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT count(*) FROM metadata_jobs WHERE kind='Season' AND status='Ready'") is long n &&
                n == seasons || index.Sql("SELECT 1 FROM metadata_jobs WHERE status IN ('Retry','NoMatch')") is 1L);
        }
        finally { await queue.StopAsync(default); }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("partial")]
    [DataRow("rival")]
    [DataRow("year")]
    [DataRow("imdb")]
    public async Task SeriesIndependentConfirmationAndFreshSeason(string mode)
    {
        using var index = new Index();
        for (var n = 1; n <= 13; n++)
            index.Add(1, $"Орбита.S06E{n:D2}.2021.GroupTag.mkv");
        index.Scan(1);
        var original = index.Show;
        Assert.IsNull(original.Title.Year);
        // Проверяем именно сверку сериала, русские имена уже есть у всех выпусков.
        var api = new Fixture
        {
            Respond = (source, path) => source == Tm && path.Contains("/season/6?")
                ? Json(TvSeason(6, named: true)) : SeriesAnswer(source, path, mode)
        };
        using var clients = api.Build(index.Store);
        foreach (var client in clients.Providers)
            Assert.IsNull(await client.CheckAsync(Key, default));
        api.Requests.Clear();
        await RunSeries(index, clients);
        Assert.IsTrue(api.Requests.All(x => !x.Path.Contains("2021") && !x.Path.Contains("GroupTag") && !x.Path.Contains("2018")));
        var show = index.Show;
        Assert.AreEqual(original.Title.Id, show.Title.Id);
        if (mode is "rival" or "year" or "imdb")
        {
            Assert.IsNull(show.Title.Credits?.Name);
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_links"));
            return;
        }
        Assert.AreEqual(2018, show.Title.Year);
        Assert.AreEqual(Tm, show.Title.Credits?.Name);
        Assert.AreEqual("Сезон 6", show.Seasons[6].Name);
        Assert.IsTrue(show.Sources.All(s => s.ExternalEpisode?.Number == s.Episode));
        Assert.HasCount(13, show.Sources);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_jobs WHERE kind = 'SeasonNames'"));
        Assert.AreEqual(1, api.Requests.Count(x => x.Path.Contains("/season/6?")));
        Assert.HasCount(mode == "partial" ? 7 : 5, api.Requests);
        var ids = show.Sources.Select(s => (s.Variant, s.EpisodeId)).ToArray();
        index.Restart();
        index.Add(1, "Орбита.S06E14.2021.GroupTag.mkv");
        index.Scan(1);
        index.Scan(1);
        using var again = api.Build(index.Store);
        var store = new MetadataStore(index.Store, Tm, again);
        store.Reconcile(default);
        Assert.IsNull(store.Take(DateTime.UtcNow, again.Tmdb.Revision!.Value));
        Assert.AreEqual(14, index.Show.Sources.Last().ExternalEpisode?.Number);
        CollectionAssert.AreEqual(ids, index.Show.Sources.Take(13).Select(s => (s.Variant, s.EpisodeId)).ToArray());
        var refresh = store.Take(DateTime.UtcNow.AddDays(151), again.Tmdb.Revision.Value);
        Assert.IsNotNull(refresh);
        Assert.AreEqual(-1, refresh.Request.Series?.Season);
        Assert.AreEqual("80", refresh.Request.KnownId?.Value);
        Assert.IsTrue(store.Expire(DateTime.UtcNow.AddMonths(6).AddMinutes(1)));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_episode_links"));
        Assert.IsNull(index.Show.Title.Year);
        Assert.AreEqual(14, index.Show.Title.Episodes);
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    [DataRow(Tm, 4)]
    [DataRow(Pk, 4)]
    [DataRow(Ku, 3)]
    public async Task SeriesEachProviderAloneAndTwoSparseSeasons(string provider, int expected)
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S01E02.mkv");
        index.Add(2, "Orbit.2018.S06E02.mkv");
        index.Scan(2);
        index.Scan(1);
        var api = new Fixture { Respond = (source, path) => SeriesAnswer(source, path) };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Find(provider)!.CheckAsync(Key, default));
        api.Requests.Clear();
        await RunSeries(index, clients, 2);
        Assert.AreEqual(provider, index.Show.Title.Credits?.Name);
        Assert.AreEqual(2, index.Show.Title.Episodes);
        Assert.IsTrue(index.Show.Sources.All(s => s.ExternalEpisode != null));
        Assert.IsTrue(index.Show.Sources.All(s => s.EpisodeName != "Серия 2"));
        Assert.HasCount(expected, api.Requests);
        if (provider != Tm)
        {
            var later = DateTime.UtcNow.AddYears(2);
            var store = new MetadataStore(index.Store, provider, clients);
            Assert.IsFalse(store.Expire(later));
            Assert.IsNull(store.Take(later, clients.Find(provider)!.Revision!.Value));
            Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM metadata_episode_links"));
            Assert.IsTrue(index.Show.Sources.All(s => s.ExternalEpisode != null));
        }
    }

    [TestMethod]
    public async Task SeriesLateResponseAndNewSeasonFromUpdatedIndex()
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S06E02.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (source, path) => SeriesAnswer(source, path) };
        using var clients = api.Build(index.Store);
        var tm = clients.Tmdb;
        Assert.IsNull(await tm.CheckAsync(Key, default));
        api.Requests.Clear();
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        MetadataJob Take() => store.Take(DateTime.UtcNow, tm.Revision!.Value)!;
        var title = Take();
        Assert.IsTrue(store.Complete(title, await tm.FetchAsync(title.Request, default), DateTime.UtcNow, tm));
        var job = Take();
        Assert.AreEqual(6, job.Request.Series?.Season);
        var answer = await tm.FetchAsync(job.Request, default);
        index.Add(2, "Orbit.2018.S00E02.mkv");
        index.Scan(2);
        Assert.IsFalse(store.Complete(job, answer, DateTime.UtcNow, tm));
        store.Recover();
        store.Reconcile(default);
        Assert.IsNull(index.Show.Sources.First().ExternalEpisode);
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_links"));
        await RunSeries(index, clients, 2);
        Assert.AreEqual(1, api.Requests.Count(r => r.Path.Contains("/search/tv?")));
        Assert.AreEqual(0, index.Show.Sources.First().ExternalEpisode?.Season);
        Assert.AreEqual(2, index.Show.Title.Episodes);
    }

    [TestMethod]
    public async Task SeriesBlockKeepsAllOriginalLinksInPanel()
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S01E01E03.mkv");
        index.Scan(1);
        var before = index.Show;
        var api = new Fixture
        {
            Respond = (source, path) =>
            path.Contains("/season/") ? Json(TvSeason(1, 3, "Серии 1 и 3")) : SeriesAnswer(source, path)
        };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        await RunSeries(index, clients);
        Assert.IsTrue(clients.Tmdb.Toggle(false));
        Assert.HasCount(1, index.Library.Search("серии 1 и 3").Episodes);
        Assert.AreEqual(before.Sources.Single(s => s.Ordinal == 1).EpisodeId,
            index.Library.Search("S01E03").Episodes.Single().EpisodeId);
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null),
            new Ffprobe(null, TimeSpan.FromSeconds(1)));
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var season = JsonSerializer.Deserialize<JsonElement>(
                await client.GetStringAsync($"/api/v1/series/{before.Title.Id}/seasons/1"));
            var block = season.GetProperty("episodes").EnumerateArray().Single();
            Assert.AreEqual(block.GetProperty("id").GetInt64(), season.GetProperty("focusEpisodeId").GetInt64());
            Assert.DoesNotContain("description", season.GetRawText());
            Assert.DoesNotContain("description", await client.GetStringAsync($"/api/v1/series/{before.Title.Id}"));
            Assert.AreEqual(before.Sources[0].Variant,
                block.GetProperty("variants").EnumerateArray().Single().GetProperty("variantId").GetInt64());
            CollectionAssert.AreEqual(before.Sources.Select(s => s.EpisodeId!.Value).ToArray(),
                block.GetProperty("members").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).ToArray());
            foreach (var source in before.Sources)
            {
                var html = WebUtility.HtmlDecode(await client.GetStringAsync(
                    $"/series/{before.Title.Id}?variant={source.Variant}&episode={source.EpisodeId}"));
                Assert.Contains($"id=\"episode-{source.EpisodeId}\"", html);
                Assert.Contains($"id=\"variant-{source.Variant}-{source.EpisodeId}\"", html);
                Assert.Contains("Серии 1, 3", html);
                Assert.Contains("aria-expanded=\"true\"", html);
                Assert.DoesNotContain("Сюжет", html);
                Assert.DoesNotContain("Описание", html);
                Assert.AreEqual(1, Regex.Matches(html, "data-variant-id=").Count);
            }
        }
        finally { await app.StopAsync(); }
    }
}
