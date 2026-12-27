using System.Net;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    // Дата премьеры в другом регионе отличается. Выпуск с тем же номером
    // уже сопоставлен, сезон пересекает границу календарного года.
    private static HttpResponseMessage SeasonNamesAnswer(string service, string path, string mode)
    {
        if (service == Tm && path.Contains("/season/"))
            return Json(new
            {
                season_number = 1,
                air_date = "2021-12-30",
                episodes = Enumerable.Range(1, 5).Select(i => new
                {
                    show_id = 80,
                    id = 200 + i,
                    season_number = 1,
                    episode_number = i,
                    name = i == 2 ? "Готовое название" : mode == "ready" ? $"Имя {i}" : $"Эпизод {i}",
                    overview = mode == "ready" ? "" : "Сюжет TMDB",
                    air_date = i == 1 ? "2021-12-30" : "2022-01-15"
                })
            });
        if (path.Contains("movie?externalId.imdb="))
            return Json(new { total = 1, docs = new[] { KpShow(Pk) } });
        if (path.Contains("/season?"))
            return Json(new
            {
                docs = new[] { new
                {
                    movieId = 42,
                    number = 1,
                    episodes = Enumerable.Range(1, 5).Select(i => new
                    {
                        number = i,
                        name = mode == "missing" ? null : i == 2 ? "Готовое название" : $"Имя {i}",
                        description = $"Сюжет PK {i}",
                        airDate = "2021-12-31T00:00:00Z"
                    })
                } }
            });
        if (path.EndsWith("/seasons"))
            return Json(new
            {
                total = 1,
                items = new[] { new
                {
                    number = 1,
                    episodes = Enumerable.Range(1, 5).Select(i => new
                    {
                        seasonNumber = 1,
                        episodeNumber = i,
                        nameRu = i == 2 ? "Готовое название" : $"Имя {i}",
                        synopsis = $"Сюжет KU {i}",
                        releaseDate = i == 1 ? "2021-12-31" : null
                    })
                } }
            });
        return SeriesAnswer(service, path, mode);
    }

    [TestMethod]
    [DataRow("partial", "PK", 6)]
    [DataRow("summary", "PK", 6)]
    [DataRow("ready", "TMDB", 3)]
    [DataRow("primary", "PK", 6)]
    [DataRow("missing", "KU", 7)]
    public async Task SeriesRequestsOnlyMissingNamesAndOneSeasonPerService(string mode, string expected, int count)
    {
        using var index = new Index();
        var year = mode is "partial" or "summary" ? "" : ".2018";
        foreach (var i in Enumerable.Range(1, 5))
            index.Add(1, $"Orbit{year}.S01E{i:D2}.GroupTag.mkv");
        index.Scan(1);
        var before = index.Show;
        var api = new Fixture { Respond = (service, path) => SeasonNamesAnswer(service, path, mode) };
        using var clients = api.Build(index.Store);
        foreach (var client in clients.Providers)
            Assert.IsNull(await client.CheckAsync(Key, default));
        api.Requests.Clear();
        // Считаем запросы за названиями без параллельной загрузки галерей.
        using var queue = new MetadataQueue(index.Store, () => { }, null, clients, loadArtwork: false);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Show.Sources.All(s => s.ExternalEpisode?.Name != null) ||
                index.Sql("SELECT 1 FROM metadata_jobs WHERE status IN ('Retry','NoMatch')") is 1L);
        }
        finally { await queue.StopAsync(default); }
        var card = index.Show;
        Assert.AreEqual(2018, card.Title.Year);
        Assert.AreEqual(2021, card.Seasons[1].StartYear);
        Assert.HasCount(count, api.Requests);
        Assert.AreEqual(expected == "TMDB" ? null : expected == "PK" ? Pk : Ku,
            index.Sql("SELECT source FROM metadata_season_translations LIMIT 1"));
        Assert.AreEqual(0L, index.Sql("""
            SELECT count(*) FROM (SELECT snapshot FROM metadata_seasons UNION ALL
                SELECT snapshot FROM metadata_season_translations) WHERE instr(snapshot, '"Description"') > 0
            """));
        foreach (var item in card.Sources)
        {
            var n = item.Episode!.Value;
            Assert.AreEqual(before.Sources[n - 1].EpisodeId, item.EpisodeId);
            Assert.AreEqual(before.Sources[n - 1].Variant, item.Variant);
            Assert.AreEqual((200 + n).ToString(), item.ExternalEpisode!.Id);
            Assert.AreEqual(n == 2 ? "Готовое название" : $"Имя {n}", item.EpisodeName);
        }
        index.Restart();
        index.Scan(1);
        using var again = api.Build(index.Store);
        foreach (var client in again.Providers)
        {
            var store = new MetadataStore(index.Store, client.Name, again);
            store.Reconcile(default);
            Assert.IsNull(store.Take(DateTime.UtcNow, client.Revision!.Value));
        }
        Assert.AreEqual(card.Sources[0].EpisodeName, index.Show.Sources[0].EpisodeName);
    }

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("primaryChanged")]
    [DataRow("newInput")]
    public async Task SeriesNamesDiscardLateSeasonAfterChange(string mode)
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S01E01.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (service, path) => SeasonNamesAnswer(service, path, "missing") };
        using var clients = api.Build(index.Store);
        foreach (var client in clients.Providers)
            Assert.IsNull(await client.CheckAsync(Key, default));
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var tm = clients.Tmdb;
        MetadataJob Take() => store.Take(DateTime.UtcNow, tm.Revision!.Value)!;
        foreach (var step in new[] { -1, 1 })
        {
            var job = Take();
            Assert.AreEqual(step, job.Request.Series?.Season);
            Assert.IsTrue(store.Complete(job, await tm.FetchAsync(job.Request, default), DateTime.UtcNow, tm));
        }
        var pending = Take();
        Assert.IsTrue(pending.Request.Series!.NamesOnly);
        var answer = await clients.SeasonNamesAsync(Tm, pending.Request, default);
        Assert.IsInstanceOfType<SeasonTranslation>(answer);
        if (mode == "newInput")
        {
            index.Add(2, "Orbit.2018.S01E02.mkv");
            index.Scan(2);
        }
        else
            Assert.IsTrue((mode == "disabled" ? clients.Backup : clients.Primary).Toggle(false));
        Assert.IsFalse(store.Complete(pending, answer, DateTime.UtcNow, tm));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_season_translations"));
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_seasons"));
    }

    [TestMethod]
    [DataRow("ready", 0)]
    [DataRow("primary", 1)]
    public async Task UpgradeRemovesPlotsAndQueuesOnlyMissingNames(string mode, int expected)
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S01E01.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (service, path) => SeasonNamesAnswer(service, path, mode) };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        await RunSeries(index, clients);
        var before = index.Show.Sources.Single();
        var bindings = index.Sql("SELECT bindings FROM metadata_episode_links");
        index.Sql("""
            UPDATE metadata_snapshots SET description = 'Старый сюжет';
            UPDATE metadata_seasons SET snapshot = json_set(snapshot, '$.Description', 'Сезон',
                '$.Orders[0].Episodes[0].Description', 'Серия');
            DELETE FROM metadata_jobs WHERE kind = 'SeasonNames';
            INSERT INTO metadata_jobs (title_id, provider, season, kind, status, priority, next_attempt_utc)
                SELECT title_id, provider, season, 'SeasonText', 'Pending', 1, 0 FROM metadata_seasons;
            """);
        for (var pass = 0; pass < 2; pass++)
        {
            index.Restart();
            Assert.AreEqual(0L, index.Sql("SELECT count(description) FROM metadata_snapshots"));
            Assert.DoesNotContain("Description", (string)index.Sql("SELECT snapshot FROM metadata_seasons")!);
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_jobs WHERE kind = 'SeasonText'"));
            Assert.AreEqual((long)expected, index.Sql("SELECT count(*) FROM metadata_jobs WHERE kind = 'SeasonNames'"));
            Assert.AreEqual(bindings, index.Sql("SELECT bindings FROM metadata_episode_links"));
            var after = index.Show.Sources.Single();
            Assert.AreEqual((before.EpisodeId, before.Variant, before.EpisodeName),
                (after.EpisodeId, after.Variant, after.EpisodeName));
            Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
        }
    }

    [TestMethod]
    public async Task SeriesYearInSeasonNavigationWithOnlyLaterLocalEpisode()
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S01E05.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (service, path) => SeasonNamesAnswer(service, path, "ready") };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        await RunSeries(index, clients);
        clients.Tmdb.Toggle(false);
        var show = index.Show;
        Assert.AreEqual(1, show.Title.Episodes);
        Assert.AreEqual(2021, show.Seasons[1].StartYear);
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null),
            new Ffprobe(null, TimeSpan.FromSeconds(1)));
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var html = WebUtility.HtmlDecode(await client.GetStringAsync($"/series/{show.Title.Id}"));
            Assert.Contains("2018", html);
            Assert.Contains("<h2>Сезон 1</h2>", html);
            Assert.Contains("<span class=\"year\">2021</span>", html);
            Assert.DoesNotContain("Другой сезон", html);
            Assert.DoesNotContain("2021-12-30", html);
            Assert.DoesNotContain("2022-01-15", html);
        }
        finally { await app.StopAsync(); }
    }
}
