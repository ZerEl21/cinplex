using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    private static MetadataRequest DatedMovie(long? ms) =>
        new(new("Movie", "The Crossing", null, 2026, [], ms), null, null, null);

    private static object DatedResults(int extra = 11, int pages = 1) => new
    {
        total_pages = pages,
        total_results = extra + 3,
        results = Enumerable.Range(1, extra + 3).Reverse().Select(id => new
        {
            id, original_title = id <= 3 ? "The Crossing" : $"The Crossing Part {id}",
            release_date = "2026-03-01"
        })
    };

    private static object DatedDetails(int id, int? runtime) => new
    {
        id, title = "Переправа", original_title = "The Crossing", runtime,
        release_date = "2026-03-01", imdb_id = $"tt{id:D7}"
    };

    [TestMethod]
    [DataRow(173, 86, 93, 1)]
    [DataRow(86, 173, 93, 2)]
    [DataRow(86, 93, 173, 3)]
    [DataRow(173, 173, 93, 0)]
    [DataRow(173, 165, 93, 0)]
    [DataRow(173, 86, 0, 0)]
    [DataRow(173, 86, null, 0)]
    [DataRow(176, 86, 93, 0)]
    public async Task TmdbNamesakesUseAllExactOriginalsOnCompletePage(int first, int second, int? third, int expected)
    {
        var calls = new List<string>();
        var result = await TmdbLookup.FindAsync(DatedMovie(10_356_992), path =>
        {
            calls.Add(path);
            return Reply(path.Split('?')[0] switch
            {
                "3/search/movie" => DatedResults(),
                "3/movie/1" => DatedDetails(1, first),
                "3/movie/2" => DatedDetails(2, second),
                "3/movie/3" => DatedDetails(3, third),
                _ => throw new AssertFailedException()
            });
        });
        Assert.HasCount(4, calls);
        Assert.IsTrue(calls.All(p => !p.Contains("10356") && !p.Contains("runtime")));
        if (expected == 0)
            Assert.IsTrue(result is NoMatch { Reason: Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates });
        else
        {
            Assert.IsTrue(result is MatchedTitle { ByDuration: true });
            Assert.AreEqual(expected.ToString(), ((MatchedTitle)result).Id.Value);
        }
    }

    [TestMethod]
    public async Task NamesakesCannotBypassMissingPagesOrOtherExactMatches()
    {
        var request = DatedMovie(10_356_992);
        var truncated = await TmdbLookup.FindAsync(request, _ => Reply(DatedResults(pages: 2)));
        Assert.IsTrue(truncated is NoMatch { Reason: Rejection.Incomplete });
        var fourth = await TmdbLookup.FindAsync(request, path => Reply(path.Contains("/search/")
            ? new { total_pages = 1, results = Enumerable.Range(1, 4).Select(id =>
                new { id, original_title = "The Crossing", release_date = "2026-03-01" }) }
            : DatedDetails(path[8] - '0', path.Contains("/1?") ? 173 : 90)));
        Assert.IsInstanceOfType<NoMatch>(fourth);
        var single = await TmdbLookup.FindAsync(request, path => Reply(path.Contains("/search/")
            ? new { total_pages = 1, results = new[] { new { id = 1 } } } : DatedDetails(1, null)));
        Assert.IsTrue(single is MatchedTitle { ByDuration: false });
    }

    [TestMethod]
    [DataRow("poiskkino", false)]
    [DataRow("unofficial", false)]
    [DataRow("poiskkino", true)]
    public async Task KpNamesakesCheckAllPagesAndDetails(string provider, bool duplicate)
    {
        var pk = provider == Pk;
        object Hit(int id) => new
        {
            id, kinopoiskId = id, year = 2026, type = pk ? "movie" : "FILM",
            name = id > 3 ? "Other" : "The Crossing", nameRu = "The Crossing",
            movieLength = id == 2 ? 173 : 86, filmLength = id == 2 ? 173 : 86
        };
        var calls = new List<string>();
        var result = await MovieLookup.FindAsync(provider, DatedMovie(10_356_992), path =>
        {
            calls.Add(path);
            if (!path.Contains('?'))
                return Reply(Hit(int.Parse(path.Split('/')[1])));
            if (!pk)
                return Reply(new { items = new[] { Hit(1), Hit(2), Hit(3) } });
            if (path.EndsWith("limit=50"))
                return Reply(new { docs = new[] { Hit(1), Hit(2) }, total = 4, pages = 2 });
            var page = path.Contains("&page=") ? path[^1] - '0' : 1;
            return Reply(new { docs = new[] { Hit(duplicate && page == 4 ? 1 : page) }, total = 4, pages = 4, page });
        });
        if (duplicate)
            Assert.IsInstanceOfType<NoMatch>(result);
        else
            Assert.IsTrue(result is MatchedTitle { Id.Value: "2", ByDuration: true });
        Assert.HasCount(pk ? duplicate ? 5 : 8 : 4, calls);
    }

    [TestMethod]
    public void NamesakePreviewRetriesLateMissOnceAndFinalDurationCanChangeWinner()
    {
        using var index = new Index();
        index.Add(1, "The.Crossing.2026.Hybrid.2160p.DV.HDR10P.mkv");
        var file = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        var original = index.Movie;
        var client = new TestProvider(Tm);
        var store = new MetadataStore(index.Store, Tm);
        var now = DateTime.UtcNow;
        store.Reconcile(default);
        var initial = store.Take(now, 1)!;
        Assert.IsNull(initial.Request.Title.DurationMs);
        var miss = new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
        Assert.IsTrue(store.Complete(initial, miss, now, client));
        var sample = FfprobeTests.Parse();
        var preview = ProbeResult.Failure(ProbeIssue.Waiting) with { Preview = sample };
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, preview, default));
        store.Reconcile(default);
        var again = store.Take(now, 1)!;
        Assert.AreEqual(6_300_125L, again.Request.Title.DurationMs);
        var matched = TestProvider.Match with { Id = new(Tm, "12"), Year = 2026, ByDuration = true };
        Assert.IsTrue(store.Complete(again, matched, now, client));
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, preview, default));
        store.Reconcile(default);
        Assert.IsNull(store.Take(now, 1));
        Assert.IsTrue(index.Library.TrySaveVideo(1, file,
            new(sample with { Video = sample.Video with { DurationMs = 10_356_992 } }) { Metadata = null }, default));
        store.Reconcile(default);
        var final = store.Take(now, 1)!;
        Assert.AreEqual(10_356_992L, final.Request.Title.DurationMs);
        Assert.IsNull(final.Request.KnownId);
        Assert.IsNull(store.Snapshot(final.Title, now));
        Assert.IsTrue(store.Complete(final, matched with { Id = new(Tm, "23") }, now, client));
        index.Restart();
        index.Scan(1);
        store = new(index.Store, Tm);
        store.Reconcile(default);
        Assert.IsNull(store.Take(now, 1));
        Assert.AreEqual(original.Title.Id, index.Movie.Title.Id);
        Assert.AreEqual(original.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual("23", store.Snapshot(final.Title, now)!.Fields.Id.Value);
    }

    [TestMethod]
    [DataRow(100, 102, 93, true)]
    [DataRow(100, 102, 94, false)]
    [DataRow(100, 103, 93, false)]
    [DataRow(200, 200, 190, false)]
    [DataRow(200, 200, 189, true)]
    public void NamesakeWindowIsInclusiveOnlyForTheWinner(int local, int winner, int other, bool accept)
    {
        var title = DatedMovie(local * 60_000L).Title;
        var first = TestProvider.Match with { Year = title.Year, RuntimeMinutes = winner };
        var second = first with { Id = new("imdb", "tt0000456"), RuntimeMinutes = other };
        var selected = MovieLookup.ByDuration(title, [first, second]);
        Assert.AreEqual(accept ? first.Id : null, selected?.Id);
    }

    [TestMethod]
    public void NamesakeStaleResponseAndDisagreeingCopiesCannotSelectOneMovie()
    {
        using var index = new Index();
        index.Add(1, "The.Crossing.2026.1080p.mkv");
        var file = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        var client = new TestProvider(Tm);
        var store = new MetadataStore(index.Store, Tm);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var initial = store.Take(now, 1)!;
        var sample = FfprobeTests.Parse();
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, new(sample) { Metadata = null }, default));
        var miss = new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
        Assert.IsFalse(store.Complete(initial, miss, now, client));
        store.Recover(initial.Run);
        store.Reconcile(default);
        var current = store.Take(now, 1)!;
        Assert.AreEqual(sample.Video.DurationMs, current.Request.Title.DurationMs);
        Assert.IsTrue(store.Complete(current, TestProvider.Match with { Year = 2026, ByDuration = true }, now, client));
        index.Add(2, "The.Crossing.2026.2160p.mkv");
        var copy = index.Library.PendingVideos(2, index.Scan(2), default).Files.Single();
        var other = sample with { Video = sample.Video with { DurationMs = 10_356_992 } };
        Assert.IsTrue(index.Library.TrySaveVideo(2, copy, new(other) { Metadata = null }, default));
        store.Reconcile(default);
        var both = store.Take(now, 1)!;
        Assert.AreEqual(current.Title, both.Title);
        Assert.IsNull(both.Request.Title.DurationMs);
        Assert.IsNull(store.Snapshot(current.Title, now));
        Assert.IsTrue(store.Complete(both, miss, now, client));
        Assert.IsNull(store.Take(now, 1));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NamesakeFallbackDoesNotCancelTmdbRetryOrSkipArtwork(bool manual)
    {
        using var index = new Index();
        index.Add(1, "The.Crossing.2026.Hybrid.2160p.DV.HDR10P.mkv");
        var file = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        var sample = FfprobeTests.Parse();
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, ProbeResult.Failure(ProbeIssue.Waiting) with
        {
            Preview = sample with { Video = sample.Video with { DurationMs = 10_356_992 } }
        }, default));
        var api = new Fixture
        {
            Respond = (_, path) => path.Contains("/search/movie") ? Json(DatedResults()) :
                path.Contains("/movie/1?") ? Json(DatedDetails(1, 86)) :
                path.Contains("/movie/2?") ? Json(DatedDetails(2, 173)) : Json(DatedDetails(3, 93))
        };
        using var clients = api.Build(index.Store);
        foreach (var client in clients.Providers)
            Assert.IsNull(await client.CheckAsync(Key, default));
        api.Requests.Clear();
        var tm = new MetadataStore(index.Store, Tm, clients);
        var pk = new MetadataStore(index.Store, Pk, clients);
        var ku = new MetadataStore(index.Store, Ku, clients);
        if (manual)
            Assert.IsTrue(tm.RequestRefresh());
        tm.Reconcile(default);
        var now = DateTime.UtcNow;
        var first = tm.Take(now, clients.Tmdb.Revision!.Value)!;
        Assert.IsTrue(tm.Complete(first, new RetryLater(TimeSpan.FromMinutes(2), "Offline"), now, clients.Tmdb));
        var fallback = pk.Take(now, clients.Primary.Revision!.Value)!;
        Assert.IsTrue(pk.Complete(fallback, new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates),
            now, clients.Primary));
        Assert.IsNull(ku.Take(now, clients.Backup.Revision!.Value));
        Assert.IsNull(tm.Take(now.AddMinutes(1), first.Configuration));
        var due = now.AddMinutes(2);
        var retry = tm.Take(due, first.Configuration)!;
        Assert.AreEqual(manual, retry.Manual);
        var result = await clients.Tmdb.FetchAsync(retry.Request, default);
        Assert.IsTrue(tm.Complete(retry, result, due, clients.Tmdb));
        Assert.AreEqual("2", tm.Snapshot(first.Title, due)!.Fields.Id.Value);
        Assert.AreEqual("Переправа", index.Movie.Title.Name);
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM artwork_jobs"));
        Assert.IsNull(ku.Take(due, clients.Backup.Revision.Value));
        Assert.HasCount(4, api.Requests);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void NamesakeUpgradeRestoresOnlyCancelledTmdbRetry(bool cancelled)
    {
        using var index = new Index();
        index.Add(1, "The.Crossing.2026.mkv");
        index.Scan(1);
        var client = new TestProvider(Tm);
        var store = new MetadataStore(index.Store, Tm);
        var now = DateTime.UtcNow;
        store.Reconcile(default);
        var job = store.Take(now, 1)!;
        Assert.IsTrue(store.Complete(job, new RetryLater(TimeSpan.FromMinutes(2), "Offline"), now, client));
        index.Sql("""
            UPDATE metadata_jobs SET lookup_version = 5;
            INSERT INTO metadata_jobs(title_id,provider,priority,status,reason,match_issue,lookup_version)
            SELECT title_id,'poiskkino',0,'NoMatch','Ambiguous','MultipleCandidates',5 FROM metadata_inputs;
            """);
        if (cancelled)
            index.Sql("UPDATE metadata_jobs SET next_attempt_utc = NULL WHERE provider='tmdb'");
        index.Restart();
        store = new(index.Store, Tm);
        if (!cancelled)
            Assert.IsNull(store.Take(now, 1));
        var retry = store.Take(cancelled ? now : now.AddMinutes(2), 1)!;
        Assert.AreEqual(job.Title, retry.Title);
        Assert.AreEqual(1, retry.Failures);
        Assert.AreEqual("Pending", index.Sql("SELECT status FROM metadata_jobs WHERE provider='poiskkino'"));
    }

    [TestMethod]
    public void NamesakeUpgradeRetriesOnlyOldDatedMissAndWaitsForNewEvidence()
    {
        using var index = new Index();
        index.Add(1, "The.Crossing.2026.mkv");
        index.Add(1, "Orbit.S01E01.mkv");
        var scan = index.Scan(1);
        var file = index.Library.PendingVideos(1, scan, default).Files.Single(f => f.Name.StartsWith("The."));
        var id = index.Movie.Title.Id;
        var store = new MetadataStore(index.Store, Tm);
        var now = DateTime.UtcNow;
        store.Reconcile(default);
        index.Sql("""
            UPDATE metadata_jobs SET status='NoMatch', reason='Ambiguous', match_issue='MultipleCandidates',
                next_attempt_utc=NULL, lookup_version=5
            """);
        index.Restart();
        store = new(index.Store, Tm);
        var job = store.Take(now, 1)!;
        Assert.AreEqual(id, job.Title);
        var miss = new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
        var client = new TestProvider(Tm);
        Assert.IsTrue(store.Complete(job, miss, now, client));
        index.Restart();
        store = new(index.Store, Tm);
        Assert.IsNull(store.Take(now, 1));
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, new(FfprobeTests.Parse()) { Metadata = null }, default));
        store.Reconcile(default);
        var retry = store.Take(now, 1)!;
        Assert.AreEqual(6_300_125L, retry.Request.Title.DurationMs);
        Assert.IsTrue(store.Complete(retry, miss, now, client));
        index.Scan(1);
        store.Reconcile(default);
        Assert.IsNull(store.Take(now.AddDays(1), 1));
    }
}
