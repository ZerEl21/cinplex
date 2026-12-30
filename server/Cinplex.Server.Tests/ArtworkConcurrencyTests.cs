using System.Collections.Concurrent;
using System.Net;
using Cinplex.Server.Metadata;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class ArtworkTests
{
    private sealed class ImageHandler(Func<string, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request.RequestUri!.AbsoluteUri, token);
    }

    [TestMethod]
    public async Task EightDownloadsShareOneLimitAndRespectHostPauseAndBudget()
    {
        using var index = new Index();
        var entered = new ConcurrentQueue<string>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poster = Picture(600, 900);
        using var clients = new MovieConnections(index.Store, _ => new ImageHandler(async (url, token) =>
        {
            entered.Enqueue(url);
            if (url == Cdn + "0.jpg")
            {
                await first.Task.WaitAsync(token);
                return new(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new(TimeSpan.FromMinutes(3)) }
                };
            }
            await rest.Task.WaitAsync(token);
            return ImageResponse(poster);
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var retries = 0;
        Task<ArtworkDownload?> Download(string url) => clients.Images.DownloadAsync(url, new(ArtworkRole.Poster, url),
            0, timeout.Token, () => Interlocked.Increment(ref retries));

        var downloads = Enumerable.Range(0, 9).Select(i => Download(Cdn + i + ".jpg")).ToArray();
        try
        {
            Assert.HasCount(8, entered);
            Assert.AreEqual(8L, index.Sql("SELECT sum(requests) FROM artwork_budget"));
            first.SetResult();
            Assert.IsNull(await downloads[0]);
            // Девятый запрос увидел паузу после освобождения места, ещё до HTTP.
            Assert.IsNull(await downloads[8]);
            Assert.AreEqual(2, retries);
            Assert.HasCount(8, entered);
        }
        finally { rest.TrySetResult(); }
        await Task.WhenAll(downloads);
        Assert.IsNull(await Download(Cdn + "after.jpg"));
        Assert.IsNotNull(await Download(Ott + "orig"));
        Assert.HasCount(9, entered);
        index.Sql("UPDATE artwork_budget SET requests = 999 WHERE host = 'avatars.mds.yandex.net'");
        Assert.IsNotNull(await Download(Ott + "600x900"));
        Assert.IsNull(await Download(Ott + "x1000"));
        Assert.AreEqual(1000L, index.Sql("SELECT requests FROM artwork_budget WHERE host = 'avatars.mds.yandex.net'"));
        Assert.HasCount(10, entered);
    }

    [TestMethod]
    public async Task StandardArtworkContinuesWithAnotherTitleAndRoleWhileOnePosterWaits()
    {
        using var index = new Index();
        index.Add(1, "Озеро.2019.mkv");
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new ConcurrentQueue<string>();
        var poster = Picture(600, 900);
        var logo = Picture(800, 75, true);
        var fixture = new Fixture
        {
            Images = new ImageHandler(async (url, token) =>
            {
                started.Enqueue(url);
                if (url == Cdn + "slow.jpg")
                    await slow.Task.WaitAsync(token);
                return url.EndsWith(".png", StringComparison.Ordinal) ? ImageResponse(logo, "image/png") : ImageResponse(poster);
            })
        };
        using var clients = fixture.Build(index);
        var store = await fixture.Prepare(index, clients, Tm);
        var now = DateTime.UtcNow;
        var second = store.Take(now, clients.Tmdb.Revision!.Value)!;
        var match = new MatchedTitle(new(Tm, "81"), "Озеро", "Lake", 2019, ExpiresUtc: now.AddMonths(6));
        Assert.IsTrue(store.Complete(second, match, now, clients.Tmdb));
        index.Sql("UPDATE artwork_jobs SET next_utc = 0");
        var first = store.TakeArtwork(now)!;
        var other = store.TakeArtwork(now, busy: [first.Title])!;
        Assert.AreNotEqual(first.Title, other.Title);
        foreach (var job in new[] { first, other })
        {
            var name = job == first ? "slow" : "fast";
            Assert.IsTrue(store.CacheGallery(job, new(Tm, job.Links[0].Fields.Id.Value, now.AddMonths(6),
                [new(ArtworkRole.Logo, Cdn + name + ".png") { Primary = false },
                 new(ArtworkRole.Poster, Cdn + name + ".jpg") { Primary = true }]), now));
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var updates = 0;
        var worker = new ArtworkWorker(index.Store, clients, () => Interlocked.Increment(ref updates));
        try
        {
            worker.Tick(DateTime.UtcNow, first.Title, timeout.Token);
            while (Volatile.Read(ref updates) < 3 || index.Sql("SELECT count(*) FROM artwork_jobs WHERE next_utc = 0") is not 1L)
                await Task.Delay(20, timeout.Token);
            worker.Tick(DateTime.UtcNow, first.Title, timeout.Token);
            Assert.AreEqual(3L, index.Sql("SELECT count(*) FROM artwork_files"));
            Assert.IsFalse(slow.Task.IsCompleted);
            index.Store.Artwork.Prune(index.Store);
            slow.SetResult();
            while (index.Sql("SELECT count(*) FROM artwork_jobs WHERE next_utc = 0") is not 0L)
                await Task.Delay(20, timeout.Token);
            Assert.HasCount(4, started);
            Assert.AreEqual(4, started.Distinct().Count());
            var order = started.ToList();
            Assert.IsTrue(order.IndexOf(Cdn + "slow.jpg") < order.IndexOf(Cdn + "slow.png"));
            Assert.IsTrue(order.IndexOf(Cdn + "fast.jpg") < order.IndexOf(Cdn + "fast.png"));
            Assert.AreEqual(4L, index.Sql("SELECT count(*) FROM artwork_files"));
            Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
        }
        finally { await worker.StopAsync(); }
    }

    [TestMethod]
    public async Task CandidateDownloadsRefillBeforeSlowImagesFinishAndPreservePriority()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var entered = new ConcurrentQueue<string>();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normal = Picture(1920, 1080);
        var alternative = Picture(2048, 1152);
        var designer = new Designer();
        var fixture = new Fixture
        {
            Model = designer,
            Images = new ImageHandler(async (url, token) =>
            {
                if (url == Cdn + "0.jpg")
                    return ImageResponse(normal);
                entered.Enqueue(url);
                await (url == Cdn + "2.jpg" ? second : rest).Task.WaitAsync(token);
                return ImageResponse(alternative);
            })
        };
        using var clients = fixture.Build(index);
        EnableArtwork(clients);
        var store = await fixture.Prepare(index, clients, Tm);
        var job = store.TakeArtwork(DateTime.UtcNow.AddSeconds(5))!;
        var candidates = Enumerable.Range(0, 12).Select(i => new ArtworkCandidate(ArtworkRole.Backdrop, Cdn + i + ".jpg",
            Width: 1920, Height: 1080) { Primary = i == 0 }).ToArray();
        Assert.IsTrue(store.CacheGallery(job, new(Tm, "80", DateTime.UtcNow.AddMonths(6), candidates), DateTime.UtcNow));
        await Run(index, clients);
        var random = new Random((int)job.Title);
        designer.PreferredBackdrop = random.Next() < random.Next() ? 1 : 0;
        var worker = new ArtworkSelectionWorker(index.Store, clients, new(index.Store, clients, () => { }), () => { }, () => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            worker.Tick(DateTime.UtcNow, 0, timeout.Token);
            while (entered.Count < 8)
                await Task.Delay(20, timeout.Token);
            Assert.HasCount(8, entered);
            second.SetResult();
            while (entered.Count < 9)
                await Task.Delay(20, timeout.Token);
            Assert.IsEmpty(designer.Requests);
            Assert.IsFalse(rest.Task.IsCompleted);
            rest.SetResult();
            while (index.Sql("SELECT improve_stage FROM artwork_jobs") as string != "Done")
            {
                worker.Tick(DateTime.UtcNow, 0, timeout.Token);
                await Task.Delay(20, timeout.Token);
            }
            Assert.HasCount(11, entered);
            Assert.HasCount(1, designer.Requests);
            Assert.AreEqual(5, designer.Requests.Single().GetProperty("input")[0].GetProperty("content").GetArrayLength());
            // Первый по приоритету дубль ответил позже второго, но его ссылка осталась основной.
            Assert.AreEqual(ArtworkChoice.HashUrl(Cdn + "1.jpg"), index.Sql("SELECT url_hash FROM artwork_picks WHERE role='Backdrop'"));
        }
        finally { await worker.StopAsync(); }
    }
}
