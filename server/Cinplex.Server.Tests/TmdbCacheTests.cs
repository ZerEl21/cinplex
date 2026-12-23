using System.Net;
using System.Net.Http.Headers;
using Cinplex.Server.Metadata;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    private sealed class CacheClock : TimeProvider
    {
        internal DateTimeOffset Time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Time;
        internal DateTime Now => Time.UtcDateTime;
    }

    [TestMethod]
    [DataRow("max-age=86400", -1)]
    [DataRow("max-age=0", -1)]
    [DataRow(null, -1)]
    [DataRow("no-store", 0)]
    [DataRow("no-cache", 0)]
    [DataRow("must-revalidate", 0)]
    [DataRow("must-revalidate, max-age=60", 0)]
    [DataRow("must-revalidate, max-age=3600", 3540)]
    public void KinopoiskRetentionOnlyUsesHttpLifetimeWhenRequired(string? policy, int seconds)
    {
        var now = DateTime.UtcNow;
        using var response = new HttpResponseMessage();
        if (policy != null)
            response.Headers.CacheControl = CacheControlHeaderValue.Parse(policy);
        response.Headers.Age = TimeSpan.FromMinutes(1);
        var expected = seconds < 0 ? DateTime.MaxValue : now.AddSeconds(seconds);
        Assert.AreEqual(expected, MovieProvider.RetainUntil(response, now, false));
        response.Content.Headers.Expires = now.AddHours(1);
        Assert.AreEqual(policy == "must-revalidate" ? now.AddHours(1) : expected,
            MovieProvider.RetainUntil(response, now, false));
    }

    [TestMethod]
    [DataRow(4558, true)]
    [DataRow(21863, false)]
    public async Task TmdbCardSurvivesShortMaxAgeAndValidatesOnlyDetailsAfter150Days(int seconds, bool tag)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var clock = new CacheClock();
        var modified = new DateTimeOffset(2020, 1, 1, 1, 1, 1, TimeSpan.Zero);
        var refreshing = false;
        var api = new Fixture
        {
            Inspect = request =>
            {
                if (refreshing && tag)
                    Assert.AreEqual("\"v1\"", request.Headers.IfNoneMatch.Single().Tag);
                else
                    Assert.IsEmpty(request.Headers.IfNoneMatch);
                Assert.AreEqual(refreshing && !tag ? modified : null, request.Headers.IfModifiedSince);
            },
            Respond = (_, path) =>
            {
                if (path.Contains("/search/"))
                    return Json(Search(80));
                var response = refreshing ? new HttpResponseMessage(HttpStatusCode.NotModified) : Json(Details());
                response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromSeconds(seconds) };
                if (tag)
                    response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                response.Content.Headers.LastModified = modified;
                return response;
            }
        };
        using var services = api.Build(index.Store, clock);
        var tm = services.Tmdb;
        Assert.IsNull(await tm.CheckAsync(Key, default));
        api.Requests.Clear();
        var store = new MetadataStore(index.Store, Tm, services);
        store.Reconcile(default);
        var job = store.Take(clock.Now, tm.Revision!.Value)!;
        Assert.IsTrue(store.Complete(job, await tm.FetchAsync(job.Request, default), clock.Now, tm));
        var before = store.Snapshot(job.Title, clock.Now)!.Fields;
        Assert.AreEqual(clock.Now.AddMonths(6), before.ExpiresUtc);
        Assert.AreEqual(clock.Now.AddDays(150), before.RefreshUtc);
        Assert.HasCount(2, api.Requests);
        index.Restart();
        index.Scan(1);
        store = new MetadataStore(index.Store, Tm, services);
        store.Reconcile(default);
        clock.Time = clock.Time.AddDays(149);
        Assert.IsFalse(store.Expire(clock.Now));
        Assert.IsNull(store.Take(clock.Now, tm.Revision.Value));
        Assert.AreEqual(before, store.Snapshot(job.Title, clock.Now)!.Fields);
        Assert.HasCount(2, api.Requests);
        clock.Time = clock.Time.AddDays(1);
        refreshing = true;
        var next = store.Take(clock.Now, tm.Revision.Value)!;
        Assert.AreEqual(before.Id, next.Request.KnownId);
        Assert.IsTrue(store.Complete(next, await tm.FetchAsync(next.Request, default), clock.Now, tm));
        Assert.HasCount(3, api.Requests);
        Assert.Contains("/3/movie/80?", api.Requests.Last().Path);
        var after = store.Snapshot(job.Title, clock.Now)!.Fields;
        Assert.AreEqual(job.Title, index.Library.Search("свет вдали").Titles.Single().Title.Id);
        Assert.AreEqual(before with { RefreshUtc = clock.Now.AddDays(150), ExpiresUtc = clock.Now.AddMonths(6) }, after);
        Assert.IsTrue(store.Expire(clock.Now.AddMonths(6)));
        Assert.IsNull(store.Snapshot(job.Title, clock.Now.AddMonths(6)));
        Assert.IsNull(index.Movie.Title.Credits);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_links"));
    }

    [TestMethod]
    [DataRow("no-store")]
    [DataRow("no-cache")]
    [DataRow("must-revalidate, max-age=3600")]
    public async Task TmdbCacheHonorsExplicitRestrictions(string directive)
    {
        using var index = new Index();
        var clock = new CacheClock();
        var api = new Fixture
        {
            Respond = (_, path) =>
            {
                if (path.Contains("/search/"))
                    return Json(Search(80));
                var response = Json(Details());
                response.Headers.CacheControl = CacheControlHeaderValue.Parse(directive);
                response.Headers.Age = TimeSpan.FromSeconds(60);
                return response;
            }
        };
        using var services = api.Build(index.Store, clock);
        var tm = services.Tmdb;
        Assert.IsNull(await tm.CheckAsync(Key, default));
        var result = await tm.FetchAsync(Query() with { Configuration = tm.Revision!.Value }, default);
        if (directive.StartsWith("must"))
            Assert.AreEqual(clock.Now.AddMinutes(59), ((MatchedTitle)result).ExpiresUtc);
        else
            Assert.AreEqual("Cache", ((RetryLater)result).Reason);
    }
}
