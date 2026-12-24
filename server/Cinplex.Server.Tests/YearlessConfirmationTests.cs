using System.Net;
using Cinplex.Server.Metadata;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    // У диска есть только перевод. У одного тёзки в PK нет ни хронометража, ни IMDb.
    // KU не возвращает его по фильтру FILM, но знает тип по тому же КП ID.
    private static HttpResponseMessage WideSearch(string mode, string source, string path)
    {
        if (source == Tm)
            return path.Contains("/search/") ? Json(Search(80)) : Json(YearlessDetails());
        if (source == Pk)
        {
            if (mode == "unique" && path.EndsWith("/42"))
                return YearlessKp(Pk, path);
            var film = new
            {
                id = 42,
                type = "movie",
                name = "Маяк",
                alternativeName = "The Lighthouse",
                year = 2019,
                externalId = new { imdb = "tt0000123", tmdb = mode == "wrongTmdb" ? 81 : 80 }
            };
            var other = new { id = 43, type = "movie", name = "Маяк", alternativeName = "The Lighthouse", year = 1984, movieLength = 0 };
            if (mode == "singlePage")
                return Json(new
                {
                    total = 4,
                    pages = 1,
                    docs = new object[] { other, film, new { id = 44, type = "movie" }, new { id = 45, type = "movie" } }
                });
            if (path.Contains("page=2"))
            {
                if (mode == "outage")
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return Json(new
                {
                    page = 2,
                    pages = 2,
                    total = mode == "changed" ? 6 : 5,
                    docs = new object[] { mode == "unique" ? new { id = 43, type = "movie", name = "Other" } :
                        mode == "duplicate" ? film : other }
                });
            }
            return Json(new
            {
                page = 1,
                pages = mode == "tooManyPages" ? 3 : 2,
                total = mode == "tooManyPages" ? 600 : 5,
                docs = new object[]
                {
                    film, new { id = 44, type = "movie", alternativeName = "The Lighthouse 2" },
                    new { id = 45, type = "movie", alternativeName = "My Lighthouse" },
                    new { id = 46, type = "movie", alternativeName = "The Other Lighthouse" }
                }
            });
        }
        if (path.Contains('?') && mode == "partialKu")
            return Json(new { total = 21, totalPages = 2, items = new[] { new { kinopoiskId = 42, type = "FILM" } } });
        if (path.Contains('?') && mode == "staleKu")
            return Json(new { total = 1, items = new[] { new { kinopoiskId = 42, type = "FILM", imdbId = "tt0000043" } } });
        if (path.Contains('?') && mode == "missingTotal")
            return Json(new { items = new[] { new { kinopoiskId = 42, type = "FILM" } } });
        if (path.EndsWith("/43"))
        {
            if (mode == "missing")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return Json(new
            {
                kinopoiskId = mode == "wrongId" ? 41 : 43,
                nameOriginal = mode == "wrongOriginal" ? "Another Movie" : "The Lighthouse",
                type = mode switch { "remake" or "unmeasured" => "FILM", "unknown" => "UNKNOWN", _ => "VIDEO" },
                year = mode == "wrongYear" ? 2002 : 1984,
                imdbId = mode switch { "noImdb" => null, "sameImdb" => "tt0000123", _ => "tt0000043" },
                filmLength = mode == "remake" ? 180 : 0
            });
        }
        return YearlessKp(Ku, path, mode == "wrongWinner" ? "tt0999999" : "tt0000123");
    }

    private static void ScanYearlessDisc(Index index)
    {
        var disc = new TestDisc(index.Temp.Create(@"Видео\Маяк"));
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 6617861 * 45));
        index.Scan(1);
    }

    [TestMethod]
    [DataRow("unique", true)]
    [DataRow("video", false)]
    [DataRow("changed", false)]
    [DataRow("duplicate", false)]
    [DataRow("tooManyPages", false)]
    [DataRow("outage", false)]
    public async Task WideConfirmationWithoutUnofficialRequiresOneExactFilm(string mode, bool accepted)
    {
        using var index = new Index();
        ScanYearlessDisc(index);
        var api = new Fixture { Respond = (name, path) => WideSearch(mode, name, path) };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        Assert.IsNull(await clients.Primary.CheckAsync(Key, default));
        api.Requests.Clear();
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var job = store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
        var found = (NeedsConfirmation)await clients.Tmdb.FetchAsync(job.Request, default);
        var result = await clients.ConfirmAsync(job.Request, found.Movie, default);
        Assert.AreEqual(accepted, result is ConfirmedMovie);
        Assert.AreEqual(mode == "outage", result is RetryLater);
        Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, clients.Tmdb));
        Assert.AreEqual(accepted, index.Movie.Title.Year.HasValue);
        Assert.IsFalse(api.Requests.Any(r => r.Source == Ku));
        Assert.Contains("limit=250", api.Requests.First(r => r.Source == Pk).Path);
        Assert.AreEqual(mode != "tooManyPages", api.Requests.Any(r => r.Path.Contains("page=2")));
    }

    [TestMethod]
    public async Task YearlessQueueVerifiesAllNamesakesAndKeepsTmdbSnapshot()
    {
        using var index = new Index();
        ScanYearlessDisc(index);
        var before = index.Movie;
        var api = new Fixture { Respond = (name, path) => WideSearch("video", name, path) };
        using var clients = api.Build(index.Store);
        foreach (var client in clients.Providers)
            Assert.IsNull(await client.CheckAsync(Key, default));
        api.Requests.Clear();
        var remaining = clients.Backup.Info.Remaining;
        using var queue = new MetadataQueue(index.Store, () => { }, null, clients);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT status FROM metadata_jobs WHERE provider='tmdb'") is "Ready" or "NoMatch" or "Retry");
        }
        finally { await queue.StopAsync(default); }

        var requests = api.Requests.ToArray();
        CollectionAssert.AreEqual(new[] { Tm, Tm, Pk, Pk, Ku, Ku, Ku }, requests.Select(r => r.Source).ToArray());
        Assert.IsTrue(requests.All(r => !r.Path.Contains("year", StringComparison.OrdinalIgnoreCase) &&
            !r.Path.Contains("imdb", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("limit=250", requests[2].Path);
        Assert.EndsWith("&page=2", requests[3].Path);
        Assert.EndsWith($"films?keyword={Uri.EscapeDataString("Маяк")}&type=FILM", requests[4].Path);
        Assert.EndsWith("films/42", requests[5].Path);
        Assert.EndsWith("films/43", requests[6].Path);
        Assert.AreEqual(198, clients.Primary.Info.Remaining);
        Assert.AreEqual(remaining - 3, clients.Backup.Info.Remaining);
        Assert.AreEqual(before.Title.Id, index.Movie.Title.Id);
        Assert.AreEqual(before.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual("00020", index.Movie.Sources.Single().Playlist);
        Assert.AreEqual(2019, index.Movie.Title.Year);
        Assert.AreEqual("Маяк", index.Movie.Title.Name);
        Assert.AreEqual(Tm, index.Movie.Title.Credits?.Name);
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        index.Restart();
        index.Scan(1);
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var now = DateTime.UtcNow.AddDays(149);
        Assert.IsNull(store.Take(now, clients.Tmdb.Revision!.Value));
        Assert.AreEqual("80", store.Snapshot(before.Title.Id, now)!.Fields.Id.Value);
    }

    [TestMethod]
    [DataRow("remake")]
    [DataRow("unmeasured")]
    [DataRow("unknown")]
    [DataRow("missing")]
    [DataRow("noImdb")]
    [DataRow("sameImdb")]
    [DataRow("wrongId")]
    [DataRow("wrongOriginal")]
    [DataRow("wrongYear")]
    [DataRow("wrongTmdb")]
    [DataRow("wrongWinner")]
    [DataRow("partialKu")]
    [DataRow("staleKu")]
    [DataRow("missingTotal")]
    [DataRow("changed")]
    [DataRow("duplicate")]
    [DataRow("tooManyPages")]
    [DataRow("outage")]
    [DataRow("disabled")]
    [DataRow("changedPk")]
    [DataRow("changedKu")]
    public async Task YearlessUnresolvedCompetitionCannotPublish(string mode)
    {
        using var index = new Index();
        ScanYearlessDisc(index);
        var api = new Fixture { Respond = (name, path) => WideSearch(mode, name, path) };
        using var clients = api.Build(index.Store);
        foreach (var client in clients.Providers)
            if (client.Name != Ku || mode != "disabled")
                Assert.IsNull(await client.CheckAsync(Key, default));
        api.Requests.Clear();
        var tm = clients.Tmdb;
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var job = store.Take(DateTime.UtcNow, tm.Revision!.Value)!;
        var pending = (NeedsConfirmation)await tm.FetchAsync(job.Request, default);
        var result = await clients.ConfirmAsync(job.Request, pending.Movie, default);
        if (mode is "changedPk" or "changedKu")
        {
            Assert.IsInstanceOfType<ConfirmedMovie>(result);
            Assert.IsTrue((mode == "changedPk" ? clients.Primary : clients.Backup).Toggle(false));
            Assert.IsFalse(store.Complete(job, result, DateTime.UtcNow, tm));
        }
        else
        {
            if (mode == "outage")
                Assert.IsInstanceOfType<RetryLater>(result);
            else
                Assert.IsInstanceOfType<NoMatch>(result);
            Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, tm));
            if (mode is "changed" or "duplicate" or "tooManyPages" or "disabled" or "outage")
                Assert.IsFalse(api.Requests.Any(r => r.Source == Ku));
        }
        Assert.IsNull(index.Movie.Title.Year);
        Assert.IsNull(index.Movie.Title.Credits);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_links"));
        if (mode == "disabled")
        {
            Assert.IsNull(store.Take(DateTime.UtcNow.AddDays(1), tm.Revision.Value));
            Assert.IsNull(await clients.Backup.CheckAsync(Key, default));
            Assert.IsNotNull(store.Take(DateTime.UtcNow, tm.Revision.Value));
        }
    }

    [TestMethod]
    public async Task YearlessBroadSinglePageChecksTypesOnlyWhenKuBudgetAllows()
    {
        using var index = new Index();
        var api = new Fixture { Respond = (name, path) => WideSearch("singlePage", name, path) };
        using (var setup = api.Build(index.Store))
            foreach (var client in setup.Providers)
                Assert.IsNull(await client.CheckAsync(Key, default));
        index.Sql("UPDATE metadata_connections SET remaining=50 WHERE provider='unofficial'");
        using var clients = api.Build(index.Store);
        api.Requests.Clear();
        var query = Undated(6617861, "Маяк") with { Configuration = clients.Tmdb.Revision!.Value };
        var pending = (NeedsConfirmation)await clients.Tmdb.FetchAsync(query, default);
        var later = await clients.ConfirmAsync(query, pending.Movie, default);
        Assert.IsInstanceOfType<RetryLater>(later);
        Assert.IsFalse(api.Requests.Any(r => r.Source == Ku));
        api.Requests.Clear();
        var result = await clients.ConfirmAsync(query with { Priority = true }, pending.Movie, default);
        Assert.IsInstanceOfType<ConfirmedMovie>(result);
        CollectionAssert.AreEqual(new[] { Pk, Ku, Ku, Ku }, api.Requests.Select(r => r.Source).ToArray());
        Assert.AreEqual(47, clients.Backup.Info.Remaining);
    }
}
