using System.Net;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class MetadataQueueTests
{
    private static async Task Until(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready())
            await Task.Delay(35, limit.Token);
    }

    [TestMethod]
    public async Task HangingRequestDoesNotBlockOpenWriterRealProbeRescanOrShutdown()
    {
        using var index = new Index();
        var tools = new EmbeddedTests.Tools();
        var root = index.Root(1);
        await tools.Make(Path.Combine(root, "Маяк.2019.mkv"), null);
        var release = new TaskCompletionSource<MetadataResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TestProvider { Reply = (_, _) => release.Task };
        var fast = new ScanTiming
        {
            Tick = TimeSpan.FromMilliseconds(30),
            Stable = TimeSpan.FromMilliseconds(120),
            Quiet = TimeSpan.FromMilliseconds(100),
            Retry = TimeSpan.FromMilliseconds(300)
        };
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null), tools, fast, provider);
        await app.StartAsync();
        var scans = app.Services.GetRequiredService<ScanQueue>();
        try
        {
            await Until(() => provider.Calls.Count > 0);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var before = await client.GetStringAsync("/library-version");
            var sample = Path.Combine(index.Temp.Create("Образцы"), "clip.mkv");
            await tools.Make(sample, null);
            long variant;
            using (var writer = File.Create(Path.Combine(root, "Озеро.2022.mkv")))
            {
                await Until(() => index.Movies.Count == 2 && index.Library.Results()[1].Videos == 2);
                var movie = index.Movies.Single(t => t.Year == 2022);
                var item = index.Library.Card(false, movie.Id)!.Sources.Single();
                Assert.AreEqual(0L, item.Entry.Size);
                variant = item.Variant;
                Assert.AreNotEqual(before, await client.GetStringAsync("/library-version"));
                var tree = WebUtility.HtmlDecode(await client.GetStringAsync("/videos?source=1"));
                Assert.Contains($"/movies/{movie.Id}?variant={variant}", tree);
                var card = WebUtility.HtmlDecode(await client.GetStringAsync($"/movies/{movie.Id}?variant={variant}"));
                Assert.Contains("Озеро.2022.mkv", card);
                Assert.DoesNotContain("metadata_jobs", card);
                Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/metadata_jobs")).StatusCode);
                await writer.WriteAsync(await File.ReadAllBytesAsync(sample));
            }
            await Until(() => index.Library.Browse(1)!.Children.Count(e => e.Video != null) == 2);
            var prior = index.Library.Results()[1].CheckedUtc;
            scans.Schedule(1);
            await Until(() => index.Library.Results()[1].CheckedUtc > prior &&
                scans.Sources().Single(s => s.Folder.Id == 1).Status is { State: ScanState.Ready, Busy: false });
            Assert.AreEqual(variant, index.Library.Browse(1)!.Children.Single(f => f.Name == "Озеро.2022.mkv").VariantId);
            Assert.AreEqual(2, tools.Calls);
            Assert.HasCount(1, provider.Calls);
            Assert.IsFalse(provider.Calls.Single().Token.IsCancellationRequested);
            Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_jobs WHERE status = 'Running'"));
            Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_jobs WHERE status = 'Pending'"));
        }
        finally
        {
            await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            release.TrySetResult(TestProvider.Match);
        }
        Assert.IsTrue(provider.Calls.Single().Token.IsCancellationRequested);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        index.Restart();
        var next = new TestProvider();
        using var queue = new MetadataQueue(index.Store, () => { }, next);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT count(*) FROM metadata_jobs WHERE status = 'Ready'") is 2L);
            Assert.HasCount(2, next.Calls);
            Assert.AreEqual(2, index.Movies.Count);
            Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM metadata_links"));
            Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        }
        finally
        {
            await queue.StopAsync(default);
        }
    }

    [TestMethod]
    public async Task ExistingOfflineLibraryWaitsForConnectionThenResumesWithoutScanning()
    {
        using var index = new Index();
        var client = new TestProvider { Revision = null };
        int changes = 0;
        using var queue = new MetadataQueue(index.Store, () => Interlocked.Increment(ref changes), client);
        await queue.StartAsync(default);
        try
        {
            Assert.IsEmpty(index.Movies);
            index.Add(1, "Маяк.2019.mkv");
            index.Scan(1);
            var title = index.Movie.Title;
            var before = index.Library.Results()[1];
            Directory.Move(index.Root(1), index.Root(1) + "-offline");
            await Task.Delay(200);
            Assert.IsEmpty(client.Calls);
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_jobs"));
            Assert.AreEqual(title, index.Movie.Title);
            client.Revision = 2;
            await Until(() => Volatile.Read(ref changes) == 1);
            Assert.AreEqual(TestProvider.Match,
                new MetadataStore(index.Store, client.Name).Snapshot(title.Id, DateTime.UtcNow)!.Fields);
            Assert.AreEqual(before, index.Library.Results()[1]);
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM video_analysis"));
            Assert.HasCount(1, client.Calls);
        }
        finally
        {
            await queue.StopAsync(default);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CancellationDiscardsLateAnswerAndAcceptsOnlyNewAttempt(bool disableSource)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var stale = new TaskCompletionSource<MetadataResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestProvider { Reply = (_, _) => stale.Task };
        int changes = 0;
        using var queue = new MetadataQueue(index.Store, () => Interlocked.Increment(ref changes), client);
        await queue.StartAsync(default);
        try
        {
            await Until(() => client.Calls.Count == 1);
            var token = client.Calls.Single().Token;
            if (disableSource)
                index.Store.SetEnabled(1, false);
            else
                client.Revision = null;
            await Until(() => token.IsCancellationRequested);
            Assert.AreEqual(0, changes);
            client.Reply = (_, _) => Task.FromResult<MetadataResult>(TestProvider.Match);
            if (disableSource)
                index.Store.SetEnabled(1, true);
            else
                client.Revision = 2;
            await Until(() => Volatile.Read(ref changes) == 1);
            stale.SetResult(TestProvider.Match with { Name = "Просрочено" });
            Assert.HasCount(2, client.Calls);
            Assert.AreEqual(TestProvider.Match.Name, index.Sql("SELECT name FROM metadata_snapshots"));
        }
        finally
        {
            stale.TrySetCanceled();
            await queue.StopAsync(default);
        }
    }

    [TestMethod]
    public async Task ProviderExceptionIsDeferredWithoutPublishingOrLoggingItsText()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var client = new TestProvider { Reply = (_, _) => throw new IOException("private") };
        int changes = 0;
        using var queue = new MetadataQueue(index.Store, () => Interlocked.Increment(ref changes), client);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT status FROM metadata_jobs") is "Retry");
            Assert.AreEqual("TemporaryFailure", index.Sql("SELECT reason FROM metadata_jobs"));
            Assert.IsTrue((long)index.Sql("SELECT next_attempt_utc FROM metadata_jobs")! > DateTime.UtcNow.Ticks);
            Assert.AreEqual(0, changes);
            Assert.HasCount(1, client.Calls);
        }
        finally
        {
            await queue.StopAsync(default);
        }
    }
}
