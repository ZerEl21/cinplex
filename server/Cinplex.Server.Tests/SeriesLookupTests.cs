using System.Text.Json;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Recognition;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    private static MetadataRequest SeriesQuery(TitleQuery title, params EpisodeFile[] files) =>
        new(title, null, null, null) { Series = new(files) };

    [TestMethod]
    [DataRow("year", true)]
    [DataRow("names", true)]
    [DataRow("id", true)]
    [DataRow("episodes", true)]
    [DataRow("same", true)]
    [DataRow("template", true)]
    [DataRow("missingPosition", false)]
    [DataRow("noTotal", false)]
    [DataRow("noImdb", false)]
    [DataRow("competition", false)]
    [DataRow("partial", false)]
    [DataRow("wrongSeason", false)]
    [DataRow("wrongId", false)]
    [DataRow("wrongYear", false)]
    [DataRow("wrongAlias", false)]
    [DataRow("wrongType", false)]
    [DataRow("path", false)]
    public async Task SeriesRequiresIndependentEvidenceAndCompatibleDetails(string mode, bool accepted)
    {
        IdHint[] ids = mode switch
        {
            "id" => [new("tmdb", "80")],
            "wrongId" => [new("tmdb", "80"), new("imdb", "tt0000456")],
            _ => []
        };
        var names = mode switch { "names" => "Орбита", "wrongAlias" => "Другая орбита", _ => null };
        int? year = mode switch { "year" => 2018, "wrongYear" => 2017, _ => null };
        var input = new TitleQuery("Series", mode == "path" ? @"D:\Private" : "Orbit", names, year, ids);
        var season = mode == "wrongSeason" ? 7 : 6;
        string? Label(int n) => mode switch
        {
            "episodes" => n == 1 ? "Рассвет" : "Встреча",
            "same" => "Рассвет",
            "template" => $"Серия {n}",
            _ => null
        };
        var query = SeriesQuery(input, new(season, [1], 0, Label(1), Year: 2021),
            new(season, [mode == "missingPosition" ? 15 : 2], 0, Label(2), Year: 2021));
        var paths = new List<string>();
        var result = await SeriesLookup.FindAsync(Tm, query, path =>
        {
            paths.Add(path);
            if (path.Contains("search/tv"))
                return Reply(mode switch
                {
                    "competition" => TvSearch(Tv(), Tv(81, 2004)),
                    "noTotal" => new { total_pages = 1, results = new[] { Tv() } },
                    "partial" => new { total_pages = 2, total_results = 21, results = new[] { Tv() } },
                    _ => TvSearch(Tv())
                });
            return Reply(path.Contains("/season/") ? TvSeason(6) : mode == "wrongType" ? Details() :
                mode == "noImdb" ? new
                {
                    id = 80,
                    original_name = "Orbit",
                    first_air_date = "2018-01-01",
                    seasons = new[] { new { season_number = 6 } }
                } : Tv());
        });
        Assert.AreEqual(accepted, result is MatchedSeries);
        Assert.IsTrue(paths.All(p => !p.Contains("2021")));
        if (mode == "year")
            Assert.Contains("first_air_date_year=2018", paths[0]);
        if (mode == "path")
            Assert.IsEmpty(paths);
        if (mode == "episodes")
            Assert.AreEqual("Episodes", ((MatchedSeries)result).Info.Basis);
        if (mode is "same" or "template")
            Assert.AreEqual("OriginalSeason", ((MatchedSeries)result).Info.Basis);
    }

    [TestMethod]
    public async Task SeriesEpisodeIdConfirmsSplitSeasonWithoutReplacingLocalNumber()
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S06E02.[tmdbep-1234567].mkv");
        index.Scan(1);
        var original = index.Show.Sources.Single();
        var api = new Fixture
        {
            Respond = (_, path) => path.Contains("search/tv") ? Json(TvSearch(Tv())) :
                path.Contains("/season/") ? Json(TvSeason(6)) :
                path.Contains("/episode_group/") ? Json(new
                {
                    id = "abcd",
                    groups = new[] { new { order = 6, episodes = new[]
                    {
                        new { id = 1234567, order = 1, season_number = 5, episode_number = 10, name = "Развязка" }
                    } } }
                }) : Json(Tv(groups: true))
        };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        api.Requests.Clear();
        await RunSeries(index, clients);
        var source = index.Show.Sources.Single();
        Assert.AreEqual(original.EpisodeId, source.EpisodeId);
        Assert.AreEqual(original.Variant, source.Variant);
        Assert.AreEqual(6, source.Season);
        Assert.AreEqual(2, source.Episode);
        Assert.AreEqual(5, source.ExternalEpisode?.Season);
        Assert.AreEqual(10, source.ExternalEpisode?.Number);
        Assert.AreEqual("Развязка", source.EpisodeName);
        Assert.HasCount(4, api.Requests);
    }

    [TestMethod]
    public async Task SeriesLateDistinctTitleCanProveIdentityWithoutAnotherSeasonRequest()
    {
        using var index = new Index();
        index.Add(1, "Орбита.S06E01.Рассвет.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (source, path) => SeriesAnswer(source, path) };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        api.Requests.Clear();
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var first = store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
        var candidate = (NeedsSeriesConfirmation)await clients.Tmdb.FetchAsync(first.Request, default);
        Assert.IsTrue(store.Complete(first, await clients.ConfirmSeriesAsync(first.Request, candidate.Candidate, default),
            DateTime.UtcNow, clients.Tmdb));
        Assert.IsNull(index.Show.Title.Credits?.Name);
        api.Requests.Clear();
        index.Add(1, "Орбита.S06E02.Встреча.mkv");
        index.Scan(1);
        store.Reconcile(default);
        await RunSeries(index, clients);
        Assert.AreEqual("Орбита", index.Show.Title.Name);
        Assert.HasCount(3, api.Requests);
        Assert.AreEqual(1, api.Requests.Count(r => r.Path.Contains("/season/6?")));
        File.Delete(Path.Combine(index.Root(1), "Орбита.S06E02.Встреча.mkv"));
        index.Scan(1);
        store.Reconcile(default);
        Assert.IsNull(index.Show.Title.Credits?.Name);
        Assert.IsNull(index.Show.Sources.Single().ExternalEpisode);
    }

    [TestMethod]
    public async Task SeriesOnlyTwoKinopoiskClientsDoNotConfirmOneName()
    {
        using var index = new Index();
        index.Add(1, "Орбита.S06E02.2021.GroupTag.mkv");
        index.Add(1, "Орбита.S06E03.2021.GroupTag.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (source, path) => SeriesAnswer(source, path) };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Primary.CheckAsync(Key, default));
        Assert.IsNull(await clients.Backup.CheckAsync(Key, default));
        api.Requests.Clear();
        var store = new MetadataStore(index.Store, Pk, clients);
        store.Reconcile(default);
        Assert.IsNull(store.Take(DateTime.UtcNow, clients.Primary.Revision!.Value));
        Assert.IsNull(index.Show.Title.Year);
        Assert.IsEmpty(api.Requests);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        var tm = new MetadataStore(index.Store, Tm, clients);
        long after = 0;
        Assert.AreEqual(1, tm.Backfill(ref after, default));
        var job = tm.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
        var hit = (NeedsSeriesConfirmation)await clients.Tmdb.FetchAsync(job.Request, default);
        var confirmed = await clients.ConfirmSeriesAsync(job.Request, hit.Candidate, default);
        Assert.IsInstanceOfType<MatchedSeries>(confirmed);
        clients.Primary.Toggle(false);
        Assert.IsFalse(tm.Complete(job, confirmed, DateTime.UtcNow, clients.Tmdb));
        Assert.IsNull(index.Show.Title.Credits?.Name);
    }

    [TestMethod]
    public async Task SeriesBackfillsPreviousSchemaWithoutScanning()
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S06E02.mkv");
        index.Scan(1);
        var original = index.Show;
        var api = new Fixture { Respond = (source, path) => SeriesAnswer(source, path) };
        using (var setup = api.Build(index.Store))
            Assert.IsNull(await setup.Tmdb.CheckAsync(Key, default));
        index.Sql("""
            DROP TABLE metadata_episode_links;
            DROP TABLE metadata_season_translations;
            DROP TABLE metadata_seasons;
            DROP TABLE metadata_series;
            ALTER TABLE metadata_inputs DROP COLUMN episode_fingerprint;
            UPDATE metadata_inputs SET dirty = 0, active = 1, rules_version = 1;
            """);
        Directory.Move(index.Root(1), index.Root(1) + "-offline");
        index.Restart();
        using var clients = api.Build(index.Store);
        api.Requests.Clear();
        await RunSeries(index, clients);
        Assert.HasCount(3, api.Requests);
        Assert.AreEqual(original.Title.Id, index.Show.Title.Id);
        Assert.AreEqual(original.Sources.Single().Variant, index.Show.Sources.Single().Variant);
        Assert.AreEqual(original.Sources.Single().EpisodeId, index.Show.Sources.Single().EpisodeId);
        Assert.AreEqual(2, index.Show.Sources.Single().ExternalEpisode?.Number);
        Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SeriesStudioUpgradeRebindsCachedSeasonWithoutReadingVideo(bool watched)
    {
        using var index = new Index();
        index.Add(1, "Orbit.S01E01.1080p.rus.LostFilm.TV.mkv");
        index.Add(1, "Другое видео.mkv");
        index.Scan(1);
        var original = index.Show;
        var source = original.Sources.Single();
        index.Sql("""
            INSERT INTO home_devices(name, approved_utc, token_hash) VALUES ('TV', 1, randomblob(32));
            UPDATE recognition_results SET evidence = json_set(json_remove(evidence, '$[0].ReleaseGroup'),
                '$[0].EpisodeTitle', 'LostFilm TV') WHERE decision = 'NumberedEpisode';
            UPDATE episodes SET name = 'LostFilm TV';
            """);
        using (var video = index.Library.OpenVideo(source.Variant))
        {
            Assert.IsNotNull(video);
            var session = index.Library.StartWatching(source.Variant, video.Version, 1)!;
            Assert.AreEqual(WatchResult.Saved, index.Library.ReportWatching(source.Variant, 1,
                new(session.SessionId, 1, 73_295, 0, watched ? WatchEvent.Ended : WatchEvent.Exit)));
        }
        var progress = index.Show.Sources.Single().Entry.Progress!;
        Assert.AreEqual(watched, progress.Watched);
        Assert.AreEqual(watched ? 0L : 73_295L, progress.PositionMs);

        // Сначала получаем настоящий отказ сопоставления по признакам версии 5.
        var api = new Fixture
        {
            Respond = (provider, path) => provider == Tm && path.Contains("/season/") ? Json(new
            {
                season_number = 1,
                episodes = new[] { new
                {
                    season_number = 1, episode_number = 1, show_id = 80, id = 201, name = "Пан или пропал",
                    overview = "Сюжет первой серии", still_path = "/frame1.jpg"
                } }
            }) : SeriesAnswer(provider, path)
        };
        using (var clients = api.Build(index.Store))
        {
            Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
            Assert.IsNull(await clients.Primary.CheckAsync(Key, default));
            await RunSeries(index, clients);
        }
        const string reason = "SELECT json_extract(bindings, '$[0].Reason') FROM metadata_episode_links";
        Assert.AreEqual("Mismatch", index.Sql(reason));
        Assert.IsNull(index.Show.Sources.Single().ExternalEpisode);
        index.Sql("UPDATE recognition_results SET rules_version = 5");
        api.Requests.Clear();

        var root = index.Root(1);
        Directory.Move(root, root + "-offline");
        index.Restart();
        Assert.AreEqual(2, index.Library.BackfillCatalog(default).Sum());
        Check(2); // Сериал и отдельный кандидат в фильмы без года.

        Directory.Move(root + "-offline", root);
        index.Restart();
        Assert.IsEmpty(index.Library.BackfillCatalog(default));
        index.Scan(1);
        Check(0);
        Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));

        void Check(int changed)
        {
            using var next = api.Build(index.Store);
            var store = new MetadataStore(index.Store, Tm, next);
            Assert.AreEqual(changed, store.Reconcile(default));
            var card = index.Show;
            var current = card.Sources.Single();
            Assert.AreEqual(original.Title.Id, card.Title.Id);
            Assert.AreEqual((source.Entry.Id, source.Entry.AssetId, source.EpisodeId, source.Variant),
                (current.Entry.Id, current.Entry.AssetId, current.EpisodeId, current.Variant));
            Assert.AreEqual(progress, current.Entry.Progress);
            var tree = index.Library.Browse(1)!.Children.Single(e => e.Id == source.Entry.Id);
            Assert.AreEqual(source.Variant, tree.VariantId);
            Assert.AreEqual(progress, tree.Progress);
            Assert.AreEqual("Matched", index.Sql(reason));
            Assert.AreEqual("LostFilm.TV", index.Sql("""
                SELECT json_extract(evidence, '$[0].ReleaseGroup') FROM recognition_results WHERE decision='NumberedEpisode'
                """));
            Assert.AreEqual(0L, index.Sql("SELECT count(name) FROM episodes"));
            Assert.AreEqual("Пан или пропал", current.EpisodeName);
            Assert.AreEqual(1, current.ExternalEpisode?.Number);
            Assert.AreEqual(source.EpisodeId, index.Sql("""
                SELECT json_extract(candidates, '$[0].Episode') FROM artwork_galleries WHERE season = 1
                """));
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM video_analysis"));
            Assert.IsNull(store.Take(DateTime.UtcNow, next.Tmdb.Revision!.Value));
            Assert.IsNull(new MetadataStore(index.Store, Pk, next).Take(DateTime.UtcNow, next.Primary.Revision!.Value));
            Assert.IsEmpty(api.Requests);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RepeatedReleaseLabelUsesCommonEpisodesBeforeProbeAndAfterUpgrade(bool swap)
    {
        using var index = new Index();
        for (var n = 1; n <= 7; n++)
            index.Add(1, $"Orbit.2018.S01E{n:D2}.GroupTag.mkv");
        index.Scan(1);
        var before = index.Show.Sources.Select(s => (s.EpisodeId, s.Variant)).ToArray();
        var group = new
        {
            id = "abcd",
            groups = new[] { new
            {
                order = 1,
                episodes = Enumerable.Range(1, 7).Select(n => new
                {
                    order = (swap && n <= 2 ? 3 - n : n) - 1,
                    id = 200 + n,
                    show_id = 80,
                    season_number = 1,
                    episode_number = n,
                    still_path = $"/frame{n}.jpg"
                })
            } }
        };
        var api = new Fixture
        {
            Respond = (_, path) => path.Contains("search/tv") ? Json(TvSearch(Tv())) :
                path.Contains("/season/") ? Json(TvSeason(1, 7)) :
                path.Contains("/episode_group/") ? Json(group) : Json(Tv(groups: true))
        };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        api.Requests.Clear();
        await RunSeries(index, clients);
        Assert.HasCount(1, api.Requests.Where(r => r.Path.Contains("/episode_group/")).ToArray());
        Check();

        // Снимок 5.6 содержит только стандартную схему и отказ по всем номерам.
        // Моделируем уже обработанную графику, чтобы запрос галереи
        // не зависел от времени между двумя запусками очереди.
        index.Sql($"""
            UPDATE metadata_seasons SET snapshot = json_set(json_remove(snapshot, '$.Orders[1]'),
                '$.IncompleteOrders', json('true'));
            UPDATE metadata_episode_links SET bindings = '[]';
            UPDATE artwork_jobs SET next_utc = {DateTime.UtcNow.AddDays(1).Ticks};
            """);
        index.Restart();
        using var next = api.Build(index.Store);
        api.Requests.Clear();
        await RunSeries(index, next);
        Assert.Contains("/episode_group/abcd", api.Requests.Single().Path);
        Check();
        index.Restart();
        index.Scan(1);
        new MetadataStore(index.Store, Tm, next).Reconcile(default);
        Assert.IsNull(new MetadataStore(index.Store, Tm, next).Take(DateTime.UtcNow, next.Tmdb.Revision!.Value));
        Check();

        void Check()
        {
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM video_analysis"));
            var sources = index.Show.Sources;
            CollectionAssert.AreEqual(before, sources.Select(s => (s.EpisodeId, s.Variant)).ToArray());
            foreach (var source in sources)
                Assert.AreEqual(swap && source.Episode <= 2 ? null : source.Episode,
                    source.ExternalEpisode?.Number);
            Assert.AreEqual(swap ? 0 : 1, index.Library.Search("орбита встреча").Episodes.Count);
            Assert.AreEqual(swap ? 5L : 7L, index.Sql("""
                SELECT count(*) FROM artwork_galleries g, json_each(g.candidates) p
                WHERE g.season=1 AND json_extract(p.value, '$.Episode') > 0
                """));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SeriesFireflyDifferentSourcesAndNoTitles(bool named)
    {
        using var index = new Index();
        string Label(string name) => named ? "." + name : "";
        index.Add(1, $"Orbit.2018.S01E01{Label("Ограбление поезда")}.mkv");
        index.Add(1, $"Orbit.2018.S01E02{Label("Западня")}.mkv");
        index.Add(2, $"Orbit.2018.S01E01{Label("Серенити")}.mkv");
        index.Add(2, $"Orbit.2018.S01E02{Label("Ограбление поезда")}.mkv");
        index.Scan(1);
        index.Scan(2);
        var before = index.Show;
        object E(int id, int episode, string title, int order) => new
        {
            id,
            order,
            show_id = 80,
            season_number = 1,
            episode_number = episode,
            name = title,
            overview = "Сюжет " + title
        };
        var train = E(1048594, 1, "Ограбление поезда", 1);
        var bush = E(1048595, 2, "Западня", 2);
        var serenity = E(1048593, 11, "Серенити", 0);
        var api = new Fixture
        {
            Respond = (_, path) => path.Contains("search/tv") ? Json(TvSearch(Tv())) :
                path.Contains("/season/") ? Json(new { season_number = 1, episodes = new[] { train, bush, serenity } }) :
                path.Contains("/episode_group/") ? Json(new
                {
                    id = "abcd",
                    groups = new[] { new { order = 1, episodes = new[] { serenity, train, bush } } }
                }) : Json(Tv(groups: true))
        };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        api.Requests.Clear();
        await RunSeries(index, clients);
        Assert.AreEqual("Орбита", index.Show.Title.Name);
        Assert.AreEqual(before.Title.Id, index.Show.Title.Id);
        Assert.AreEqual(4, index.Show.Title.Variants);
        Assert.AreEqual(2, index.Show.Title.Episodes);
        Assert.IsTrue(index.Show.Sources.All(s => s.ExternalEpisode == null));
        Assert.HasCount(4, api.Requests);
        var bindings = JsonSerializer.Deserialize<EpisodeBinding[]>((string)index.Sql("SELECT bindings FROM metadata_episode_links")!)!;
        foreach (var b in bindings)
        {
            var local = before.Sources.Single(s => s.Variant == b.Variant && s.EpisodeId == b.Episode);
            var expected = (local.SourceId, local.Episode) switch
            {
                (1, 1) or (2, 2) => "1048594",
                (1, 2) => "1048595",
                _ => "1048593"
            };
            Assert.AreEqual(named ? expected : null, b.ExternalId);
            Assert.AreEqual(named ? "Matched" : "AmbiguousOrder", b.Reason);
        }
        index.Store.SetEnabled(2, false);
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        if (named)
            Assert.AreEqual("Ограбление поезда", index.Show.Sources.First().ExternalEpisode?.Name);
        Assert.IsNull(store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value));
    }
}
