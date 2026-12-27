using System.Net;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    private static object YearlessDetails(int runtime = 105, int id = 80, int year = 2019,
        string original = "The Lighthouse", string imdb = "tt0000123") => new
        {
            id,
            title = "Маяк",
            original_title = original,
            alternative_titles = new { titles = new[] { new { title = "Свет вдали" } } },
            release_date = $"{year}-01-01",
            overview = "Описание фильма",
            imdb_id = imdb,
            runtime
        };

    private static MetadataRequest Undated(long ms = 6300000, string name = "The Lighthouse") =>
        new(new("Movie", name, null, null, [], ms), null, null, null);

    [TestMethod]
    [DataRow(6300000L, 105, "MatchedTitle")]
    [DataRow(6420000L, 105, "MatchedTitle")]
    [DataRow(6420001L, 105, "MatchedTitle")]
    [DataRow(6617861L, 105, "MatchedTitle")]
    [DataRow(6617861L, 110, "MatchedTitle")]
    [DataRow(3600000L, 57, "MatchedTitle")]
    [DataRow(3600001L, 57, "NoMatch")]
    [DataRow(7200000L, 114, "MatchedTitle")]
    [DataRow(7200001L, 114, "NoMatch")]
    [DataRow(9000001L, 144, "NoMatch")]
    [DataRow(3600000L, 56, "NoMatch")]
    [DataRow(6300000L, 0, "NoMatch")]
    public async Task YearlessDurationBounds(long ms, int runtime, string expected)
    {
        var result = await TmdbLookup.FindAsync(Undated(ms), url =>
            url.Contains("/search/") ? Reply(Search(80)) : Reply(YearlessDetails(runtime)));
        Assert.AreEqual(expected, result.GetType().Name);
    }

    [TestMethod]
    [DataRow("", "NoMatch")]
    [DataRow("invalid", "NoMatch")]
    [DataRow("tt0000123", "MatchedTitle")]
    public async Task ExtendedDurationRequiresValidImdbForOriginalTmdbTitle(string imdb, string expected)
    {
        var result = await TmdbLookup.FindAsync(Undated(6617861), url =>
            url.Contains("/search/") ? Reply(Search(80)) : Reply(YearlessDetails(imdb: imdb)));
        Assert.AreEqual(expected, result.GetType().Name);
    }

    [TestMethod]
    [DataRow(Pk)]
    [DataRow(Ku)]
    public async Task ExtendedDurationStillRequiresConfirmationOutsideTmdb(string provider)
    {
        using var index = new Index();
        var api = new Fixture { Respond = (source, path) => YearlessKp(source, path) };
        using var clients = api.Build(index.Store);
        var client = clients.Find(provider)!;
        Assert.IsNull(await client.CheckAsync(Key, default));
        var request = Undated(6617861) with { Configuration = client.Revision!.Value };
        Assert.IsInstanceOfType<NeedsConfirmation>(await client.FetchAsync(request, default));
    }

    [TestMethod]
    [DataRow(false, 105)]
    [DataRow(true, 180)]
    [DataRow(false, 0)]
    public async Task YearlessRemakeEvenWithVeryDifferentOrAbsentDurationIsAmbiguous(bool reverse, int runtime)
    {
        var result = await TmdbLookup.FindAsync(Undated(), url => url.Contains("/search/")
            ? Reply(reverse ? Search(81, 80) : Search(80, 81)) :
            Reply(url.Contains("/81?") ? YearlessDetails(runtime, 81, 1984, imdb: "tt0000081") : YearlessDetails()));
        Assert.AreEqual(Rejection.Ambiguous, ((NoMatch)result).Reason);
    }

    [TestMethod]
    public async Task YearlessConfirmationUsesTheNameThatActuallyMatched()
    {
        var query = Undated(name: "Другой перевод");
        query = query with { Title = query.Title with { FallbackNames = [new("Маяк")] } };
        var result = await TmdbLookup.FindAsync(query, path =>
            path.Contains("/search/") ? Reply(Search(80)) : Reply(YearlessDetails()));
        var check = (NeedsConfirmation)result;
        Assert.AreEqual("Маяк", check.CheckedTitle!.Name);
        Assert.IsNull(check.CheckedTitle.FallbackNames);
        Assert.AreEqual(query.Title.DurationMs, check.CheckedTitle.DurationMs);
    }

    [TestMethod]
    public async Task YearlessNamesAndIdsMustBeComplete()
    {
        Task<MovieResponse> Get(string path) => path.Contains("/search/") ? Reply(Search(80)) : Reply(YearlessDetails());
        Assert.IsInstanceOfType<NeedsConfirmation>(await TmdbLookup.FindAsync(Undated(name: "Маяк"), Get));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(Undated(name: "Lighthouse"), Get));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(Undated(name: "The Lighthouse 2"), Get));
        var input = Undated();
        var pair = input.Title with { Alternate = "Маяк" };
        Assert.IsInstanceOfType<MatchedTitle>(await TmdbLookup.FindAsync(input with { Title = pair }, Get));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(input with { Title = pair with { Alternate = "Иное" } }, Get));
        var hint = pair with { Hints = [new("tmdb", "80"), new("imdb", "tt0000081")] };
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(input with { Title = hint }, Get));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(input, _ => Reply(new { total_pages = 2, results = new[] { new { id = 80 } } })));
        Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(input, _ => Reply(Search(80, 81, 82, 83))));
        foreach (var name in new[] { @"D:\Private", "https://example.org", "1234" })
            Assert.IsInstanceOfType<NoMatch>(await TmdbLookup.FindAsync(Undated(name: name), _ => throw new AssertFailedException()));
    }

    private static HttpResponseMessage YearlessKp(string source, string path, string imdb = "tt0000123")
    {
        var film = new
        {
            id = 42,
            kinopoiskId = 42,
            year = 2019,
            type = source == Pk ? "movie" : "FILM",
            name = "Маяк",
            nameRu = "Маяк",
            alternativeName = "The Lighthouse",
            nameOriginal = "The Lighthouse",
            names = new[] { new { name = "Свет вдали" } },
            nameEn = "Distant light",
            externalId = new { imdb, tmdb = 80 },
            imdbId = imdb,
            description = "Описание КП",
            movieLength = 105,
            filmLength = 105
        };
        return path.Contains('?') ? Json(new { total = 1, docs = new[] { film }, items = new[] { film } }) : Json(film);
    }

    [TestMethod]
    [DataRow(Tm)]
    [DataRow(Pk)]
    [DataRow(Ku)]
    public async Task YearlessFileWaitsForProbeThenKeepsOneCardWithinProviderRetention(string provider)
    {
        using var index = new Index();
        index.Add(1, "The.Lighthouse.1080p.mkv");
        var scan = index.Scan(1);
        var api = new Fixture
        {
            Respond = (source, path) => source != Tm ? YearlessKp(source, path) :
                path.Contains("/search/") ? Json(Search(80)) : Json(YearlessDetails())
        };
        using var services = api.Build(index.Store);
        var client = services.Find(provider)!;
        Assert.IsNull(await client.CheckAsync(Key, default));
        api.Requests.Clear();
        var store = new MetadataStore(index.Store, provider, services);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        Assert.IsNull(store.Take(now, client.Revision!.Value));
        var file = index.Library.PendingVideos(1, scan, default).Files.Single();
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, new ProbeResult(FfprobeTests.Parse())
        {
            Metadata = new(null, [], "None")
        }, default));
        store.Reconcile(default);
        var job = store.Take(now, client.Revision.Value)!;
        Assert.AreEqual(6300125L, job.Request.Title.DurationMs);
        Assert.IsEmpty(index.Library.Search("lighthouse").Titles);
        Assert.AreEqual(file.VariantId, index.Library.Search("lighthouse").Files.Single().Variant);
        Assert.IsEmpty(index.Movies);
        Assert.IsEmpty(index.Library.Browse(1)!.Cards);
        Assert.IsNull(index.Library.MovieForVariant(file.VariantId!.Value));
        var result = await client.FetchAsync(job.Request, default);
        Assert.IsInstanceOfType<MatchedTitle>(result);
        Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, client));
        Assert.HasCount(2, api.Requests);
        Assert.IsTrue(api.Requests.All(r => !r.Path.Contains("year") && !r.Path.Contains("1080p")));
        Assert.AreEqual(2019, index.Movie.Title.Year);
        Assert.AreEqual("Маяк", index.Movie.Title.Name);
        Assert.AreEqual(file.VariantId, index.Movie.Sources.Single().Variant);
        Assert.AreEqual(job.Title, index.Library.MovieForVariant(file.VariantId.Value));
        var alias = provider == Ku ? "distant light" : "свет вдали";
        Assert.AreEqual(job.Title, index.Library.Search(alias).Titles.Single().Title.Id);
        Assert.HasCount(1, index.Library.Browse(1)!.Cards);
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM titles WHERE year IS NULL"));
        Assert.AreEqual(0L, index.Sql("SELECT recognized FROM recognition_results"));
        index.Scan(1);
        store.Reconcile(default);
        Assert.IsNull(store.Take(now.AddDays(1), client.Revision.Value));
        if (provider != Tm)
        {
            index.Restart();
            store = new MetadataStore(index.Store, provider, services);
            Assert.IsFalse(store.Expire(now.AddYears(2)));
            Assert.IsNull(store.Take(now.AddYears(2), client.Revision.Value));
            Assert.AreEqual(job.Title, index.Library.Search(alias).Titles.Single().Title.Id);
            Assert.AreEqual(file.VariantId, index.Movie.Sources.Single().Variant);
            Assert.HasCount(2, api.Requests);
            return;
        }
        Assert.IsTrue(store.Expire(now.AddMonths(7)));
        Assert.IsEmpty(index.Library.Search(alias).Titles);
        Assert.IsEmpty(index.Library.Search("lighthouse").Titles);
        Assert.IsEmpty(index.Movies);
        Assert.IsEmpty(index.Library.Browse(1)!.Cards);
        Assert.IsNull(index.Library.Card(false, job.Title));
    }

    [TestMethod]
    public async Task YearlessUpgradeKeepsReadyMovieAndAddsOnlyTheMissingSearch()
    {
        using var index = new Index();
        index.Add(1, "The.Lighthouse.mkv");
        index.Add(1, "Маяк.2019.mkv");
        var scan = index.Scan(1);
        var file = index.Library.PendingVideos(1, scan, default).Files.Single(f => f.Name.StartsWith("The."));
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, new(FfprobeTests.Parse()), default));
        var api = new Fixture { Respond = (_, path) => path.Contains("/search/") ? Json(Search(80)) : Json(YearlessDetails()) };
        using var services = api.Build(index.Store);
        var tm = services.Tmdb;
        Assert.IsNull(await tm.CheckAsync(Key, default));
        api.Requests.Clear();
        var store = new MetadataStore(index.Store, Tm, services);
        store.Reconcile(default);
        var known = index.Movie;
        var job = store.Take(DateTime.UtcNow, tm.Revision!.Value, known.Title.Id)!;
        Assert.IsTrue(store.Complete(job, await tm.FetchAsync(job.Request, default), DateTime.UtcNow, tm));
        var before = store.Snapshot(known.Title.Id, DateTime.UtcNow);
        Assert.IsNotNull(before);
        // В версии 4 у обычного файла без года и постера не было связи.
        index.Sql("""
            DELETE FROM catalog_links WHERE entry_id IN (SELECT entry_id FROM recognition_results WHERE decision='MissingYear');
            DELETE FROM recognition_keys WHERE entry_id IN (SELECT entry_id FROM recognition_results WHERE decision='MissingYear');
            UPDATE recognition_results SET last_title_id=NULL WHERE decision='MissingYear';
            DELETE FROM titles WHERE year IS NULL;
            UPDATE recognition_results SET rules_version=4;
            """);
        index.Restart();
        Assert.AreEqual(2, index.Library.BackfillCatalog(default).Sum());
        store = new MetadataStore(index.Store, Tm, services);
        store.Reconcile(default);
        var newJob = store.Take(DateTime.UtcNow, tm.Revision.Value)!;
        Assert.IsNull(newJob.Request.Title.Year);
        Assert.IsTrue(store.Complete(newJob, await tm.FetchAsync(newJob.Request, default), DateTime.UtcNow, tm));
        Assert.HasCount(2, index.Movies);
        Assert.AreNotEqual(newJob.Title, known.Title.Id);
        Assert.AreEqual(known.Sources.Single().Variant, index.Library.Card(false, known.Title.Id)!.Sources.Single().Variant);
        Assert.AreEqual(file.VariantId, index.Library.Card(false, newJob.Title)!.Sources.Single().Variant);
        Assert.IsNull(store.Take(DateTime.UtcNow.AddDays(1), tm.Revision.Value));
        Assert.HasCount(4, api.Requests);
        Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DiscWithYearRestoresOneInitialBeforeLookupAndRechecksOnlyOnXmlChange(bool upgrade)
    {
        using var index = new Index();
        var disc = new TestDisc(index.Temp.Create(@"Видео\T_LIGHTHOUSE_2019_UHD_HDR_EUR"));
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 6300000 * 45));
        var dl = Directory.CreateDirectory(Path.Combine(disc.Bdmv, "META", "DL")).FullName;
        void Write(string lang, string label) => File.WriteAllText(Path.Combine(dl, $"bdmt_{lang}.xml"), $"""
            <disclib xmlns:di="urn:BDA:bdmv;discinfo">
            <di:discinfo><di:title><di:name>{label}</di:name></di:title></di:discinfo></disclib>
            """);
        Write("deu", "Blu-ray");
        index.Scan(1);
        var original = index.Movie.Sources.Single();
        Assert.AreEqual("T LIGHTHOUSE", index.Movie.Title.Name);
        Write("eng", "The Lighthouse");
        if (upgrade)
        {
            // В старой базе XML уже прочитан, но в поиске осталось сокращение.
            index.Sql("""
                UPDATE bluray_discs SET analysis = json_set(analysis, '$.DiscNames', json_array('The Lighthouse'));
                UPDATE recognition_results SET rules_version = 7 WHERE kind = 'BluRay';
                """);
            index.Restart();
            Assert.AreEqual(1, index.Library.BackfillCatalog(default).Sum());
        }
        else
            index.Scan(1, @"T_LIGHTHOUSE_2019_UHD_HDR_EUR\bdmv\META\DL\bdmt_eng.xml");
        Assert.AreEqual("The Lighthouse", index.Movie.Title.Name);
        Assert.AreEqual(2019, index.Movie.Title.Year);
        Assert.AreEqual(original.Variant, index.Movie.Sources.Single().Variant);
        var store = new MetadataStore(index.Store, "test");
        store.Reconcile(default);
        var job = store.Take(DateTime.UtcNow, 1)!;
        Assert.AreEqual("The Lighthouse", job.Request.Title.Name);
        Assert.IsNull(job.Request.Title.Alternate);
        Assert.IsNull(job.Request.Title.DiscNames);
        Assert.IsInstanceOfType<MatchedTitle>(await TmdbLookup.FindAsync(job.Request, url =>
            url.Contains("/search/") ? Reply(Search(80)) : Reply(YearlessDetails())));
        var revision = "SELECT revision FROM recognition_results WHERE kind='BluRay'";
        var before = index.Sql(revision);
        index.Scan(1);
        Assert.AreEqual(before, index.Sql(revision));
        Write("fra", "Tall Lighthouse");
        index.Scan(1);
        Assert.AreEqual("T LIGHTHOUSE", index.Movie.Title.Name);
        Assert.IsFalse(store.IsCurrent(job));
        Write("fra", "Blu-ray");
        Write("eng", "The Lighthouse 2");
        index.Scan(1);
        Assert.AreEqual("T LIGHTHOUSE", index.Movie.Title.Name);
        Assert.AreEqual(original.Variant, index.Movie.Sources.Single().Variant);
    }

    [TestMethod]
    public async Task YearlessDiscChecksXmlLocallyAndRejectsLateResponses()
    {
        using var index = new Index();
        var disc = new TestDisc(index.Temp.Create(@"Видео\Маяк"));
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 6300000 * 45));
        disc.Write("00021", ("00001", 0, 6300000 * 45));
        var dl = Directory.CreateDirectory(Path.Combine(disc.Bdmv, "META", "DL")).FullName;
        void Write(string title) => File.WriteAllText(Path.Combine(dl, "bdmt_eng.xml"), $"""
            <disclib xmlns="urn:BDA:bdmv;disclib" xmlns:di="urn:BDA:bdmv;discinfo">
            <di:discinfo><di:title><di:name>{title}</di:name></di:title></di:discinfo></disclib>
            """);
        File.WriteAllText(Path.Combine(dl, "bdmt_rus.xml"), "<!DOCTYPE a [<!ENTITY x 'test'>]><a>&x;</a>");
        File.WriteAllText(Path.Combine(dl, "bdmt_fra.xml"), "<broken>");
        Write("The Lighthouse");
        index.Scan(1);
        var src = index.Movie.Sources.Single();
        var main = index.Library.Browse(1, src.Entry.Id)!.Disc!.Main!;
        var store = new MetadataStore(index.Store, "test");
        store.Reconcile(default);
        var job = store.Take(DateTime.UtcNow, 1)!;
        CollectionAssert.AreEqual(new[] { "The Lighthouse" }, job.Request.Title.DiscNames);
        Task<MovieResponse> Get(string path)
        {
            Assert.DoesNotContain("Lighthouse", path);
            return path.Contains("/search/") ? Reply(Search(80)) : Reply(YearlessDetails());
        }
        Assert.IsInstanceOfType<MatchedTitle>(await TmdbLookup.FindAsync(job.Request, Get));
        Assert.IsTrue(index.Library.SetPlaylist(1, src.Entry.Id, "00021", main.TimelineKey()));
        store.Reconcile(default);
        Assert.IsFalse(store.Complete(job, TestProvider.Match, DateTime.UtcNow, new TestProvider()));
        store.Recover(job.Run);
        var next = store.Take(DateTime.UtcNow, 1)!;
        Write("Another Movie");
        index.Scan(1);
        store.Reconcile(default);
        Assert.IsFalse(store.Complete(next, TestProvider.Match, DateTime.UtcNow, new TestProvider()));
        var changed = store.Take(DateTime.UtcNow, 1)!;
        var rejected = (NoMatch)await TmdbLookup.FindAsync(changed.Request, Get);
        Assert.AreEqual(MatchIssue.SecondName, rejected.Issue);
        Assert.AreEqual(src.Variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual("00021", index.Movie.Sources.Single().Playlist);
    }

    [TestMethod]
    public void YearlessSkipsShortVideoExtraAndAmbiguousDisc()
    {
        using var index = new Index();
        index.Add(1, "The.Lighthouse.mkv");
        index.Add(1, "The.Lighthouse-trailer.mkv");
        var disc = new TestDisc(index.Temp.Create(@"Видео\Маяк"));
        disc.Stream("00001");
        disc.Write("00001", ("00001", 0, 6300000 * 45));
        disc.Write("00002", ("00001", 0, 6600000 * 45));
        var scan = index.Scan(1);
        foreach (var file in index.Library.PendingVideos(1, scan, default).Files)
        {
            var sample = FfprobeTests.Parse();
            if (!file.Name.Contains("trailer"))
                sample = sample with { Video = sample.Video with { DurationMs = YearlessLookup.MinimumMs - 1 } };
            Assert.IsTrue(index.Library.TrySaveVideo(1, file, new(sample), default));
        }
        var store = new MetadataStore(index.Store, "test");
        store.Reconcile(default);
        Assert.IsNull(store.Take(DateTime.UtcNow, 1));
        Assert.IsEmpty(index.Movies);
        Assert.IsEmpty(index.Library.Browse(1)!.Cards);
    }

    [TestMethod]
    public async Task Upgrade87RetriesUnconfirmedMovieOnceWithoutReopeningSeriesOrRemake()
    {
        using var index = new Index();
        foreach (var name in new[] { "The.Lighthouse", "Another.Movie" })
        {
            var disc = new TestDisc(index.Temp.Create($@"Видео\{name}"));
            disc.Stream("00001");
            disc.Write("00020", ("00001", 0, 6617861 * 45));
        }
        index.Add(1, "Orbit.S01E01.mkv");
        index.Scan(1);
        var movie = index.Library.Card(false, index.Movies.Single(m => m.Name == "The Lighthouse").Id)!;
        var api = new Fixture { Respond = (_, path) => path.Contains("/search/") ? Json(Search(80)) : Json(YearlessDetails()) };
        using (var setup = api.Build(index.Store))
        {
            Assert.IsNull(await setup.Tmdb.CheckAsync(Key, default));
            new MetadataStore(index.Store, Tm, setup).Reconcile(default);
            index.Sql($"""
                UPDATE metadata_jobs SET lookup_version = 4, status = 'NoMatch', next_attempt_utc = NULL,
                    reason = 'Ambiguous', match_issue = CASE WHEN title_id IN ({movie.Title.Id}, {index.Show.Title.Id})
                        THEN 'Confirmation' ELSE 'MultipleCandidates' END
                WHERE provider = 'tmdb' AND kind = 'Title';
                """);
            Assert.AreEqual(3L, index.Sql("SELECT count(*) FROM metadata_jobs WHERE lookup_version = 4"));
        }
        api.Requests.Clear();
        index.Restart();
        using var clients = api.Build(index.Store);
        var tm = clients.Tmdb;
        var store = new MetadataStore(index.Store, Tm, clients);
        var job = store.Take(DateTime.UtcNow, tm.Revision!.Value)!;
        Assert.AreEqual(movie.Title.Id, job.Title);
        var result = await tm.FetchAsync(job.Request, default);
        Assert.IsInstanceOfType<MatchedTitle>(result);
        Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, tm));
        Assert.HasCount(2, api.Requests);
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM metadata_jobs WHERE lookup_version = 4 AND status = 'NoMatch'"));
        index.Restart();
        index.Scan(1);
        store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        Assert.IsNull(store.Take(DateTime.UtcNow.AddDays(1), tm.Revision.Value));
        var card = index.Library.Card(false, job.Title)!;
        Assert.AreEqual(2019, card.Title.Year);
        Assert.AreEqual(movie.Sources.Single().Variant, card.Sources.Single().Variant);
        Assert.AreEqual("00020", card.Sources.Single().Playlist);
        Assert.AreEqual(6617861L * 45, card.Sources.Single().Duration);
    }

    [TestMethod]
    [DataRow("direct")]
    [DataRow("check")]
    [DataRow("conflict")]
    [DataRow("remake")]
    [DataRow("only")]
    [DataRow("extended")]
    public async Task YearlessDiscPreservesSelectionAndChecksTheOtherCatalogWhenNeeded(string mode)
    {
        using var index = new Index();
        var translated = mode is "check" or "conflict";
        var disc = new TestDisc(index.Temp.Create(translated ? @"Видео\Маяк" : @"Видео\The.Lighthouse"));
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 6617861 * 45));
        index.Scan(1);
        var original = index.Movie;
        var api = new Fixture
        {
            Respond = (name, url) => name != Tm ? YearlessKp(name, url, mode == "conflict" ? "tt0999999" : "tt0000123") :
                url.Contains("/search/") ? Json(mode == "remake" ? Search(80, 81) : Search(80)) :
                Json(url.Contains("/81?") ? YearlessDetails(170, 81, 1984) : YearlessDetails(mode == "direct" ? 110 : 105))
        };
        using var services = api.Build(index.Store);
        Assert.IsNull(await services.Tmdb.CheckAsync(Key, default));
        if (mode != "only")
            Assert.IsNull(await services.Primary.CheckAsync(Key, default));
        api.Requests.Clear();
        using var queue = new MetadataQueue(index.Store, () => { }, null, services);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT status FROM metadata_jobs WHERE provider='tmdb'") is "Ready" or "NoMatch");
        }
        finally { await queue.StopAsync(default); }
        var matched = mode is "check" or "direct" or "extended" or "only";
        Assert.AreEqual(matched ? 2019 : (int?)null, index.Movie.Title.Year);
        Assert.AreEqual(matched ? Tm : null, index.Movie.Title.Credits?.Name);
        Assert.AreEqual(original.Title.Id, index.Movie.Title.Id);
        Assert.AreEqual(original.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual("00020", index.Movie.Sources.Single().Playlist);
        Assert.AreEqual(6617861L * 45, index.Movie.Sources.Single().Duration);
        Assert.AreEqual(0L, index.Sql("SELECT recognized FROM recognition_results WHERE kind='BluRay'"));
        Assert.HasCount(translated ? 4 : mode == "remake" ? 3 : 2, api.Requests);
        if (!translated)
            Assert.IsTrue(api.Requests.All(r => r.Source == Tm));
        Assert.IsTrue(api.Requests.All(r => !r.Path.Contains("year") && !r.Path.Contains("imdb=")));
        if (mode == "check")
        {
            index.Restart();
            index.Scan(1);
            var store = new MetadataStore(index.Store, Tm, services);
            store.Reconcile(default);
            Assert.IsNull(store.Take(DateTime.UtcNow.AddDays(30), services.Tmdb.Revision!.Value));
            Assert.AreEqual(2019, index.Movie.Title.Year);
            Directory.Move(disc.Root, Path.Combine(index.Root(1), "Another Movie"));
            index.Scan(1);
            store.Reconcile(default);
            Assert.IsNull(index.Movie.Title.Credits);
            Assert.AreEqual("Another Movie", store.Take(DateTime.UtcNow, services.Tmdb.Revision.Value)!.Request.Title.Name);
        }
    }
}
