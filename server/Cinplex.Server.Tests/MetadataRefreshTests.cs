using System.Net;
using System.Text.RegularExpressions;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    [TestMethod]
    public async Task RefreshButtonRunsThroughPanelAndExistingQueue()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture
        {
            Respond = (_, path) => path.Contains("/search/") ? Json(Search(80)) :
                path.Contains("append_to_response=images") ? Json(new { id = 80, original_language = "en", images = new { } })
                : Json(Details())
        };
        using (var setup = api.Build(index.Store))
            Assert.IsNull(await setup.Tmdb.CheckAsync(Key, default));
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null), connections: api.Build);
        await app.StartAsync();
        try
        {
            await Until(() => index.Sql("SELECT 1 FROM artwork_jobs WHERE selection_version >= 3 AND failures = 0") is 1L);
            api.Requests.Clear();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var html = await client.GetStringAsync("/refresh");
            var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            using var result = await client.PostAsync("/refresh?handler=RefreshMetadata",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
            result.EnsureSuccessStatusCode();
            var store = new MetadataStore(index.Store, Tm);
            await Until(() => store.Progress() is { Busy: false, Updated: 1 });
            var done = WebUtility.HtmlDecode(await client.GetStringAsync("/refresh"));
            Assert.Contains("Обработано 1 из 1", done);
            Assert.Contains("Обновлено 1", done);
            Assert.AreEqual(1, api.Requests.Count(r => r.Path.Contains("/search/movie")));
            Assert.AreEqual(1, api.Requests.Count(r => r.Path.Contains("append_to_response=images")));

            var retry = DateTime.UtcNow.AddMinutes(10);
            index.Sql($"""
                UPDATE artwork_jobs SET manual_utc = {DateTime.UtcNow.Ticks}, failures = 1, next_utc = {retry.Ticks};
                """);
            var deferred = WebUtility.HtmlDecode(await client.GetStringAsync("/refresh"));
            Assert.Contains("Осталось 1 из 1", deferred);
            Assert.Contains("Обновление отложено", deferred);
            Assert.DoesNotContain("Обновление завершено", deferred);
            Assert.Contains("Обновлено 1", deferred);
            Assert.Contains($"Повторная проверка изображений в фоне с {retry.ToLocalTime():dd.MM HH:mm:ss}", deferred);
            Assert.DoesNotContain("проверьте подключения", deferred);
            var button = Regex.Match(deferred, """<button[^>]*id="refresh-metadata"[^>]*>""");
            Assert.IsTrue(button.Success);
            Assert.DoesNotContain("disabled", button.Value);

            // После повторного разбора имени старая запись могла выбыть из каталога.
            index.Sql("UPDATE metadata_inputs SET active = 0; UPDATE metadata_refresh SET state = 'Searching'");
            var skipped = WebUtility.HtmlDecode(await client.GetStringAsync("/refresh"));
            Assert.Contains("Пропущено после изменения каталога 1", skipped);
            Assert.DoesNotContain("Без совпадения", skipped);
            Assert.DoesNotContain("Повторная проверка изображений", skipped);
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    public async Task RefreshProgressCountsCardsOnceAndRetainsDeferredModelWork()
    {
        using var index = new Index();
        foreach (var name in new[] { "Маяк", "Туман", "Озеро", "Свет", "Город", "Дом", "Поезд" })
            index.Add(1, name + ".2019.mkv");
        index.Scan(1);
        var api = new Fixture();
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        Assert.IsTrue(store.RequestRefresh());
        index.Sql("""
            UPDATE metadata_refresh SET state = 'Matched';
            INSERT INTO artwork_jobs(title_id, manual_utc, improve_stage, improve_manual)
            SELECT title_id, CASE WHEN n > 4 THEN 1 END,
                CASE WHEN n <= 2 THEN 'Done' WHEN n = 3 THEN 'LogoSent'
                     WHEN n = 4 THEN 'Backdrop' ELSE 'Waiting' END, 1
            FROM (SELECT title_id, row_number() OVER (ORDER BY title_id) AS n FROM metadata_refresh);
            INSERT INTO artwork_jobs(title_id, season, manual_utc)
                SELECT MAX(title_id), 1, 1 FROM metadata_refresh;
            INSERT INTO metadata_connections(provider, revision, enabled, allowance, remaining, reset_utc,
                llm_artwork, requests) VALUES ('llm', 1, 1, 100, 0, 3155378975999999999, 1, 100);
            """);
        Assert.IsTrue(store.Progress() is { Total: 7, Pending: 0, Updated: 7, ImagesLeft: 3,
            WaitingForImages: 3, Backdrops: 1, Logos: 1, ArtworkSent: 1, Remaining: 5, Busy: true });
        index.Sql("""
            UPDATE artwork_jobs SET manual_utc = NULL, improve_stage = CASE WHEN season = -1 THEN 'Logo' END;
            """);
        Assert.IsTrue(store.Progress() is { ImagesLeft: 0, Logos: 7, Improvements: 0, Remaining: 7, Busy: false });
        index.Sql("UPDATE metadata_connections SET reset_utc = 0 WHERE provider = 'llm'");
        Assert.IsTrue(store.Progress() is { Remaining: 7, Busy: true, Improvements: 7 });
    }

    [TestMethod]
    public async Task ManualRefreshHonorsReserveAndSurvivesRetryAndRestart()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (s, path) => Fixture.Kinopoisk(s, path) };
        using (var setup = api.Build(index.Store))
        {
            Assert.IsNull(await setup.Primary.CheckAsync(Key, default));
            index.Sql("UPDATE metadata_connections SET remaining=10 WHERE provider='poiskkino'");
        }
        using (var limited = api.Build(index.Store))
        {
            var store = new MetadataStore(index.Store, Pk, limited);
            Assert.IsTrue(store.RequestRefresh());
            store.Reconcile(default);
            Assert.IsNull(store.Take(DateTime.UtcNow, limited.Primary.Revision!.Value));
            Assert.IsTrue(store.Progress() is { Busy: true, Limited: true });
        }
        index.Sql("UPDATE metadata_connections SET remaining=120 WHERE provider='poiskkino'");
        index.Restart();
        using var clients = api.Build(index.Store);
        var next = new MetadataStore(index.Store, Pk, clients);
        var now = DateTime.UtcNow;
        var job = next.Take(now, clients.Primary.Revision!.Value)!;
        Assert.IsTrue(job.Manual);
        Assert.IsTrue(next.Complete(job, new RetryLater(TimeSpan.FromMinutes(3)), now, clients.Primary));
        Assert.IsFalse(next.RequestRefresh());
        Assert.IsTrue(next.Progress() is { Retry: true, Busy: true });
        Assert.IsNull(next.Take(now.AddMinutes(2), clients.Primary.Revision.Value));
        job = next.Take(now.AddMinutes(4), clients.Primary.Revision.Value)!;
        Assert.IsTrue(job.Manual);
        var result = await clients.Primary.FetchAsync(job.Request, default);
        Assert.IsTrue(next.Complete(job, result, now.AddMinutes(4), clients.Primary));
        Assert.AreEqual(Pk, index.Movie.Title.Credits?.Name);
    }

    [TestMethod]
    public async Task RefreshChecksEveryLocalSeasonWithoutRefetchingTheFirst()
    {
        using var index = new Index();
        index.Add(1, "Orbit.S01E02.mkv");
        index.Add(1, "Orbit.S06E02.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (service, path) => SeriesAnswer(service, path) };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        await RunSeries(index, clients, 2);
        var store = new MetadataStore(index.Store, Tm, clients);
        Assert.IsTrue(store.RequestRefresh());
        api.Requests.Clear();
        store.Reconcile(default);
        for (var n = 0; n < 2; n++)
        {
            var job = store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
            Assert.IsTrue(job.Manual);
            Assert.AreEqual(n == 0 ? -1 : 6, job.Request.Series?.Season);
            var result = await clients.Tmdb.FetchAsync(job.Request, default);
            Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, clients.Tmdb));
            index.Scan(1);
            store.Reconcile(default);
        }
        Assert.AreEqual(2, api.Requests.Count(r => r.Path.Contains("/season/")));
        Assert.AreEqual(3L, index.Sql("SELECT count(*) FROM artwork_jobs WHERE manual_utc IS NOT NULL"));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_jobs WHERE manual"));
        Assert.IsTrue(store.Progress() is { Updated: 1, ArtworkPending: 1, Busy: true });
        var retry = DateTime.UtcNow.AddMinutes(7);
        index.Sql($"UPDATE artwork_jobs SET failures=1, next_utc={retry.Ticks} WHERE season=6");
        Assert.IsTrue(store.Progress().Busy);
        index.Sql($"UPDATE artwork_jobs SET failures=1, next_utc={retry.AddMinutes(1).Ticks} WHERE season<>6");
        var deferred = store.Progress();
        Assert.IsFalse(deferred.Busy);
        Assert.AreEqual(retry, deferred.ArtworkRetryUtc);
        Assert.IsTrue(store.RequestRefresh());
        Assert.IsFalse(store.RequestRefresh());
        Assert.IsNull(store.Progress().ArtworkRetryUtc);
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(6, 13)]
    public async Task OriginalSeasonWithOnlyTmdbRetriesOldRefusalOnce(int season, int count)
    {
        using var index = new Index();
        for (var n = 1; n <= count; n++)
            index.Add(1, $"Orbit.S{season:D2}E{n:D2}.mkv");
        index.Scan(1);
        var before = index.Show;
        var api = new Fixture { Respond = (service, path) => SeriesAnswer(service, path) };
        using (var setup = api.Build(index.Store))
        {
            Assert.IsNull(await setup.Tmdb.CheckAsync(Key, default));
            var store = new MetadataStore(index.Store, Tm, setup);
            store.Reconcile(default);
            index.Sql("""
                UPDATE metadata_jobs SET lookup_version = 3, status = 'NoMatch', next_attempt_utc = NULL,
                    reason = 'Ambiguous', match_issue = 'Confirmation'
                WHERE provider = 'tmdb' AND kind = 'Title';
                """);
        }
        api.Requests.Clear();
        index.Restart();
        using var clients = api.Build(index.Store);
        await RunSeries(index, clients);
        Assert.AreEqual("OriginalSeason", index.Sql("SELECT json_extract(info,'$.Basis') FROM metadata_series"));
        Assert.AreEqual(before.Title.Id, index.Show.Title.Id);
        CollectionAssert.AreEqual(before.Sources.Select(s => (s.Variant, s.EpisodeId)).ToArray(),
            index.Show.Sources.Select(s => (s.Variant, s.EpisodeId)).ToArray());
        Assert.IsTrue(index.Show.Sources.All(s => s.ExternalEpisode != null));
        Assert.IsTrue(api.Requests.All(x => x.Source == Tm));
        Assert.AreEqual(1, api.Requests.Count(x => x.Path.Contains("/season/")));
        index.Restart();
        index.Scan(1);
        using var again = api.Build(index.Store);
        var next = new MetadataStore(index.Store, Tm, again);
        next.Reconcile(default);
        Assert.IsNull(next.Take(DateTime.UtcNow, again.Tmdb.Revision!.Value));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RefreshRematchesFromIndexAndPublishesOnlyConfirmedReplacement(bool ambiguous)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Add(1, "Маяк.2019-trailer.mkv");
        index.Scan(1);
        var original = index.Movie;
        var variant = original.Sources.First().Variant;
        index.Sql("INSERT INTO home_devices(name, approved_utc, token_hash) VALUES ('TV', 1, randomblob(32))");
        using (var video = index.Library.OpenVideo(variant))
        {
            Assert.IsNotNull(video);
            var session = index.Library.StartWatching(variant, video.Version, 1)!;
            Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(variant, 1,
                new(session.SessionId, 1, 73_295, 0, ambiguous ? WatchEvent.Ended : WatchEvent.Exit)));
        }
        var progress = index.Movie.Sources.First().Entry.Progress;
        var api = new Fixture
        {
            Respond = (_, path) => path.Contains("/search/") ? Json(ambiguous ? Search(81, 82) : Search(81)) :
                Json(Details(path.Contains("/82?") ? 82 : 81, imdb: "tt0000456"))
        };
        using var clients = api.Build(index.Store);
        var store = new MetadataStore(index.Store, Tm, clients);
        Assert.IsFalse(store.RequestRefresh());
        var client = clients.Tmdb;
        Assert.IsNull(await client.CheckAsync(Key, default));
        Assert.IsNull(await clients.Primary.CheckAsync(Key, default));
        store.Reconcile(default);
        MetadataJob Take() => store.Take(DateTime.UtcNow, client.Revision!.Value)!;
        var first = Take();
        var old = new MatchedTitle(new(Tm, "80"), "Старый маяк", "Beacon", 2019, ETag: "old",
            Imdb: "tt0000123", Tmdb: "80", ExpiresUtc: DateTime.UtcNow.AddMonths(6));
        Assert.IsTrue(store.Complete(first, old, DateTime.UtcNow, client));
        index.Sql("UPDATE metadata_jobs SET next_attempt_utc = 0 WHERE provider = 'tmdb'");
        var late = Take();
        var picture = store.TakeArtwork(DateTime.UtcNow.AddMinutes(1))!;
        Assert.IsTrue(store.RequestRefresh());
        Assert.IsFalse(store.RequestRefresh());
        Assert.IsFalse(store.ArtworkCurrent(picture, DateTime.UtcNow));
        Assert.IsFalse(store.Complete(late, old, DateTime.UtcNow, client));
        Assert.AreEqual("Старый маяк", index.Movie.Title.Name);
        Directory.Move(index.Root(1), index.Root(1) + "-offline");
        index.Restart();
        store = new(index.Store, Tm, clients);
        Assert.AreEqual(1, store.Progress().Pending);
        store.Reconcile(default);
        var fresh = Take();
        Assert.IsTrue(fresh.Manual);
        Assert.IsFalse(fresh.Request.Priority);
        Assert.IsNull(fresh.Request.KnownId);
        Assert.IsNull(fresh.Request.Imdb);
        Assert.IsNull(fresh.Request.Tmdb);
        Assert.IsNull(fresh.Request.ETag);
        Assert.IsNull(fresh.Request.Previous);
        Assert.AreEqual("Старый маяк", index.Movie.Title.Name);
        Assert.IsFalse(store.RequestRefresh());
        api.Requests.Clear();
        var result = await client.FetchAsync(fresh.Request, default);
        Assert.Contains("/search/movie", api.Requests.First().Path);
        Assert.IsTrue(store.Complete(fresh, result, DateTime.UtcNow, client));
        Assert.AreEqual(ambiguous ? "80" : "81", store.Snapshot(fresh.Title, DateTime.UtcNow)!.Fields.Id.Value);
        if (!ambiguous)
        {
            Assert.IsTrue(store.Progress().Busy);
            var art = store.TakeArtwork(DateTime.UtcNow)!;
            Assert.IsNotNull(art.ManualUtc);
            Assert.IsTrue(store.FinishArtwork(art, DateTime.UtcNow, DateTime.UtcNow.AddDays(1), false));
        }
        Assert.IsFalse(store.Progress().Busy);
        Assert.AreEqual(ambiguous ? 1 : 0, store.Progress().Ambiguous);
        Assert.AreEqual(ambiguous ? 0 : 1, store.Progress().Updated);
        Assert.AreEqual(original.Title.Id, index.Movie.Title.Id);
        Assert.AreEqual(variant, index.Movie.Sources.First().Variant);
        Assert.AreEqual(progress, index.Movie.Sources.First().Entry.Progress);
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ManualRefreshReadsFreshSeasonAndTranslationOnce(bool dated)
    {
        using var index = new Index();
        var year = dated ? ".2018" : "";
        index.Add(1, $"Orbit{year}.S01E01.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (s, path) => SeasonNamesAnswer(s, path, "primary") };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        Assert.IsNull(await clients.Primary.CheckAsync(Key, default));
        var store = new MetadataStore(index.Store, Tm, clients);
        using var queue = new MetadataQueue(index.Store, () => { }, null, clients, loadArtwork: false);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT 1 FROM metadata_jobs WHERE kind='SeasonNames' AND status='Ready'") is 1L);
            var source = index.Show.Sources.Single();
            api.Requests.Clear();
            Assert.IsTrue(store.RequestRefresh());
            await Until(() => api.Requests.Any(r => r.Path.Contains("/season?")) &&
                index.Sql("SELECT count(*) FROM metadata_jobs WHERE manual") is 0L);
            Assert.AreEqual(1, api.Requests.Count(r => r.Path.Contains("/search/tv")));
            Assert.AreEqual(1, api.Requests.Count(r => r.Path.Contains("/season/1?")));
            Assert.AreEqual(1, api.Requests.Count(r => r.Path.Contains("/season?")));
            Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM artwork_jobs WHERE manual_utc IS NOT NULL"));
            Assert.AreEqual(source.EpisodeId, index.Show.Sources.Single().EpisodeId);
            Assert.AreEqual("Имя 1", index.Show.Sources.Single().EpisodeName);
        }
        finally { await queue.StopAsync(default); }
    }
}
