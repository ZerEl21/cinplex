using System.Net;
using System.Text.RegularExpressions;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class LibrarySearchTests
{
    [TestMethod]
    public void SearchFoldsCaseAndYoOnlyForMatchingAndKeepsSeparateIds()
    {
        using var index = new Index();
        index.Add(1, "Ёлки.2019.mkv");
        index.Add(1, "Елки.2021.mkv");
        index.Add(1, @"Маяк (2019)\The.Lighthouse.2019.{edition-Extended}.mkv");
        index.Add(1, "Маяк.2019.1080p.mkv");
        index.Scan(1);
        var before = index.Movies;
        Assert.HasCount(3, before);
        var library = index.Library;
        foreach (var query in new[] { "елКИ", " ЁЛКИ ", "е\u0308лки" })
        {
            var results = library.Search(query);
            Assert.HasCount(2, results.Titles);
            Assert.HasCount(2, results.Files);
            Assert.AreNotEqual(results.Titles[0].Title.Id, results.Titles[1].Title.Id);
        }
        Assert.AreEqual("Ёлки", library.Search("елки 2019").Titles.Single().Title.Name);
        Assert.AreEqual("Елки", library.Search("2021 ёлки").Titles.Single().Title.Name);
        var title = library.Search("маяк").Titles.Single().Title;
        Assert.AreEqual(2, title.Variants);
        Assert.AreEqual(title.Id, library.Search("LIGHTHOUSE (2019)").Titles.Single().Title.Id);
        Assert.HasCount(2, library.Search("2019").Titles);
        Assert.AreEqual(0, library.Search("  %_ ").Count);
        CollectionAssert.AreEqual(before, index.Movies);
    }

    [TestMethod]
    public void SearchOnlyReturnsVisibleFilesEvenBeforeAnalysis()
    {
        using var index = new Index();
        var unknown = index.Add(1, @"Архив\Съёмка на даче.mp4");
        index.Add(2, @"Альбом\Съемка на даче.mp4");
        index.Scan(1);
        index.Scan(2);
        var library = index.Library;
        var found = library.Search("съемка НА даче.MP4");
        Assert.IsEmpty(found.Titles);
        Assert.HasCount(2, found.Files);
        foreach (var item in found.Files)
        {
            var tree = library.Browse(item.Source, item.Directory)!;
            Assert.IsNotNull(item.Variant);
            Assert.AreEqual(item.Variant, tree.Children.Single(e => e.Id == item.Entry).VariantId);
            Assert.IsEmpty(tree.Cards);
        }
        index.Store.SetEnabled(2, false);
        var first = found.Files.Single(f => f.Source == 1);
        Assert.AreEqual(first, library.Search("съемка").Files.Single());
        File.Delete(unknown);
        index.Scan(1);
        Assert.AreEqual(0, library.Search("СЪЁМКА").Count);
        index.Store.SetEnabled(2, true);
        Assert.AreEqual(2L, library.Search("даче").Files.Single().Source);
    }

    [TestMethod]
    public void SearchResolvesDiscAndFullClipToOneVariant()
    {
        using var index = new Index();
        var disc = new TestDisc(index.Temp.Create(@"Видео\Лёд (2019)"));
        disc.Stream("00001");
        disc.Write("00020", ("00001", 0, 120_000_000));
        disc.ClipInfo("00001", 0, 120_000_000);
        index.Scan(1);
        var movie = index.Movie;
        var result = index.Library.Search("лед");
        Assert.AreEqual(movie.Title.Id, result.Titles.Single().Title.Id);
        var folder = result.Files.Single();
        Assert.IsTrue(folder.Disc);
        Assert.AreEqual(folder.Entry, folder.Directory);
        var file = index.Library.Search("00001.m2ts").Files.Single();
        Assert.AreEqual(movie.Sources.Single().Variant, folder.Variant);
        Assert.AreEqual(folder.Variant, file.Variant);
        Assert.AreEqual(file.Entry, index.Library.Browse(file.Source, file.Directory)!.Children.Single().Id);
    }

    [TestMethod]
    public void SearchKeepsLocalEpisodeNamesNumbersAndCopies()
    {
        using var index = new Index();
        index.Add(1, @"Орбита\Сезон 2\03. Возвращение.mkv");
        index.Add(2, @"Орбита\Сезон 2\03. Возвращение.mkv");
        index.Add(1, "Орбита.S00E02.mkv");
        index.Scan(1);
        index.Scan(2);
        var show = index.Show;
        var hit = index.Library.Search("орбита возвращ").Episodes.Single();
        Assert.AreEqual(show.Title.Id, hit.Show.Id);
        Assert.AreEqual("Возвращение", hit.Name);
        Assert.AreEqual(2, hit.Season);
        Assert.AreEqual(3, hit.Number);
        Assert.IsNull(hit.Variant);
        Assert.IsEmpty(index.Library.Search("орбита").Episodes);
        Assert.AreEqual(0, index.Library.Search("S00E02").Episodes.Single().Season);
        index.Store.SetEnabled(1, false);
        var one = index.Library.Search("s02e03").Episodes.Single();
        Assert.AreEqual(hit.EpisodeId, one.EpisodeId);
        Assert.AreEqual(show.Sources.Single(s => s.SourceId == 2).Variant, one.Variant);
    }

    [TestMethod]
    public void Upgrade54AddsNoRequestsAndKeepsSnapshotAndVariants()
    {
        using var index = new Index();
        index.Add(1, "Берег.2019.mkv");
        index.Scan(1);
        var provider = new TestProvider(MovieLookup.PK);
        var store = new MetadataStore(index.Store, provider.Name);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var match = TestProvider.Match with { Id = new(MovieLookup.KpId, "80"), ExpiresUtc = now.AddDays(1) };
        Assert.IsTrue(store.Complete(store.Take(now, 1)!, match, now, provider));
        var movie = index.Movie;
        index.Sql("ALTER TABLE metadata_snapshots DROP COLUMN aliases");
        index.Restart();
        store = new(index.Store, provider.Name);
        store.Reconcile(default);
        Assert.IsNull(store.Take(now, 1));
        foreach (var word in new[] { "Берег", "Проверено", "Original" })
            Assert.AreEqual(movie.Title.Id, index.Library.Search(word).Titles.Single().Title.Id);
        Assert.AreEqual(movie.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public async Task SearchPageAndRoundTripPreserveVariantAndSecondEpisode()
    {
        using var index = new Index();
        index.Add(1, "Юг.S01E03E01.mkv");
        index.Add(2, @"Архив\00017.mp4");
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        index.Scan(2);
        var show = index.Show;
        var second = show.Sources.Single(s => s.Ordinal == 1);
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null),
            new Ffprobe(null, TimeSpan.FromSeconds(1)));
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            async Task<string> Get(string path) => WebUtility.HtmlDecode(await client.GetStringAsync(path));
            static string Link(string html, string selector) =>
                Regex.Match(html, $"""<a [^>]*{selector}[^>]*href="([^"]+)""").Groups[1].Value;

            foreach (var section in new[] { "/movies", "/series", "/videos" })
                Assert.DoesNotContain("action=\"/search\"", await Get(section));
            var movie = index.Movie;
            Assert.Contains($"/movies/{movie.Title.Id}?q=2019", await Get("/search?q=2019"));
            var result = await Get("/search?q=s01e01");
            var url = Link(result, $"id=\"episode-{second.EpisodeId}\"");
            Assert.Contains($"variant={second.Variant}", url);
            Assert.EndsWith($"#episode-{second.EpisodeId}", url);
            var card = await Get(url);
            Assert.Contains("aria-expanded=\"true\"", card);
            Assert.Contains($"/search?q=s01e01#episode-{second.EpisodeId}", card);
            Assert.DoesNotContain("tree-link", card);
            var tree = await Get($"/videos?source={second.SourceId}&video={second.Entry.Id}&q=s01e01&episode={second.EpisodeId}");
            var back = Link(tree, $"id=\"card-{second.Entry.Id}\"");
            Assert.Contains($"variant={second.Variant}&episode={second.EpisodeId}", back);
            Assert.Contains("q=s01e01", back);
            Assert.Contains("aria-expanded=\"true\"", await Get(back));
            var file = index.Library.Search("00017").Files.Single();
            var folder = await Get(Link(await Get("/search?q=00017"), $"id=\"file-{file.Entry}\""));
            Assert.Contains($"id=\"video-{file.Entry}\"", folder);
            Assert.Contains($"data-variant-id=\"{file.Variant}\"", folder);
            Assert.DoesNotContain(index.Root(2), folder);
            Assert.DoesNotContain("<script>bad", await client.GetStringAsync("/search?q=%3Cscript%3Ebad"));
        }
        finally { await app.StopAsync(); }
    }
}

public sealed partial class TmdbTests
{
    [TestMethod]
    public async Task SearchUsesCurrentVerifiedAliasesAndDoesNotWakeMetadataQueue()
    {
        using var index = new Index();
        index.Add(1, "Свет вдали.2019.mkv");
        index.Scan(1);
        var provider = new TestProvider(Tm);
        var store = new MetadataStore(index.Store, Tm);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var job = store.Take(now, 1)!;
        var answer = await TmdbLookup.FindAsync(job.Request, p => Reply(p.Contains("search/") ? Search(80) : Details()));
        Assert.IsTrue(store.Complete(job, answer, now, provider));
        index.Restart();
        index.Store.CatalogChanged += _ => Assert.Fail("Поиск не должен ставить карточку в очередь");
        foreach (var query in new[] { "свет вдали", "LIGHTHOUSE", "маяк", "у моря 2019" })
        {
            var title = index.Library.Search(query).Titles.Single().Title;
            Assert.AreEqual(job.Title, title.Id);
            Assert.AreEqual("Маяк", title.Name);
        }
        Assert.AreEqual("Маяк у моря", index.Library.Search("моря").Titles.Single().MatchedName);
        index.Sql("UPDATE metadata_inputs SET dirty = 1");
        Assert.IsEmpty(index.Library.Search("моря").Titles);
        index.Sql("UPDATE metadata_inputs SET dirty = 0; UPDATE metadata_snapshots SET expires_utc = 1");
        Assert.IsEmpty(index.Library.Search("моря").Titles);
        Assert.AreEqual(job.Title, index.Library.Search("вдали").Titles.Single().Title.Id);
    }

    [TestMethod]
    public async Task SearchUsesOnlyBoundEpisodesWithoutReachingProvider()
    {
        using var index = new Index();
        index.Add(1, "Orbit.2018.S01E02.mkv");
        index.Scan(1);
        var api = new Fixture { Respond = (source, path) => SeriesAnswer(source, path) };
        using var clients = api.Build(index.Store);
        Assert.IsNull(await clients.Tmdb.CheckAsync(Key, default));
        await RunSeries(index, clients);
        var source = index.Show.Sources.Single();
        api.Requests.Clear();
        var hit = index.Library.Search("орбита встреча 2021").Episodes.Single();
        Assert.AreEqual(source.EpisodeId, hit.EpisodeId);
        Assert.AreEqual(source.Variant, hit.Variant);
        Assert.AreEqual("Встреча", hit.Name);
        Assert.IsEmpty(index.Library.Search("Рассвет").Episodes);
        index.Sql("UPDATE metadata_seasons SET expires_utc = 1");
        Assert.IsEmpty(index.Library.Search("Встреча").Episodes);
        Assert.IsEmpty(api.Requests);
    }
}
