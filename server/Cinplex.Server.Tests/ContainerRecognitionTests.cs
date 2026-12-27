using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Cinplex.Server.Recognition;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class ContainerRecognitionTests
{
    private static ProbeResult Result(string? title, bool poster = false) => new(FfprobeTests.Parse())
    {
        Metadata = new(title, [], poster ? "Ready" : "None", Poster: poster ? new string('A', 64) : null)
    };

    private static LibraryEntry Pending(Index index, int root = 1) =>
        index.Library.PendingVideos(root, index.Scan(root), default).Files.Single();

    [TestMethod]
    [DataRow("Орбита.S01E01.mkv", "Орбита (2020)")]
    [DataRow("Орбита.S00E02.mkv", null)]
    [DataRow("Орбита.E02.mkv", "Орбита")]
    [DataRow("Орбита.S02.mkv", null)]
    [DataRow("Орбита.S02E.mkv", null)]
    [DataRow("Орбита.S02E01.mkv", "Орбита.S01E01")]
    [DataRow("Орбита.mkv", "Орбита.S01E02")]
    [DataRow("Орбита.2020.mkv", "Орбита.S01E02")]
    [DataRow("Орбита.mkv", "Орбита-trailer")]
    [DataRow(@"Орбита\Extras\Сюжет.mkv", "Орбита (1999)")]
    [DataRow(@"Орбита\Дополнительные материалы\Рассказы\Автор.mkv", null)]
    [DataRow(@"Орбита\Deleted Scenes\Море.mkv", "Море (2020)")]
    [DataRow(@"Орбита\Доп. материалы\Море.mkv", null)]
    [DataRow(@"Орбита\Сезон 1\03.mkv", "Орбита (2020)")]
    [DataRow(@"Орбита\BDMV\STREAM\00001.m2ts", "Орбита (2020)")]
    [DataRow("sample.mkv", "Орбита (2020)")]
    [DataRow("Орбита-трейлер.mkv", "Орбита (2020)")]
    public void PosterNeverPromotesEpisodeClipSampleOrExtra(string path, string? title)
    {
        var name = VideoNameParser.WithContainer(VideoNameParser.Parse(path), path, new(title, [], "Ready"));
        Assert.AreNotEqual(NameKind.Movie, name.Kind);
        Assert.IsFalse(name.CanShowLocal);
    }

    [TestMethod]
    [DataRow("Море.2019.mkv", "Море (2022)", "ConflictingYear")]
    [DataRow("Море.2019.mkv", "Sea Part Two (2019)", "ConflictingTitle")]
    [DataRow("Море.2019.[kp-44].mkv", "Море (2019) [kp-45]", "ConflictingId")]
    [DataRow("Море.S01E01.mkv", "Море.S02E01", "ConflictingSeason")]
    [DataRow("Море.S01E01.mkv", "Море.S01E02", "ConflictingEpisodes")]
    public void ConflictsBlockMergesAndRetainBothSources(string path, string title, string decision)
    {
        using var index = new Index();
        index.Add(1, path);
        var pending = Pending(index);
        Assert.IsTrue(index.Library.TrySaveVideo(1, pending, Result(title), default));
        Assert.IsEmpty(index.Movies);
        Assert.IsEmpty(index.Series);
        Assert.AreEqual(decision, index.Sql("SELECT decision FROM recognition_results WHERE kind = 'Video'"));
        Assert.AreEqual(title, index.Sql("SELECT json_extract(evidence,'$[#-1].ContainerTitle') FROM recognition_results WHERE kind = 'Video'"));
        Assert.IsNotNull(index.Sql("SELECT video FROM video_analysis"));
    }

    [TestMethod]
    [DataRow("Море.2019.mkv", "Волна (2019)", "Волна", "Море")]
    [DataRow("Море.2019.mkv", "Волна", "Волна", "Море")]
    [DataRow("Sea.Wave.2019.mkv", "Sea: Wave 2019 BDRemux 2160p", "Sea: Wave", "Sea Wave")]
    [DataRow("Море.2019.mkv", "Sea (2019)", "Sea", "Море")]
    [DataRow(@"Море (2022)\Sea.2022.mkv", "Wave (2022)", "Wave", "Sea", "Море")]
    public void MovieTriesContainerThenFileThenRelevantFolder(string path, string title,
        string preferred, string file, string? folder = null)
    {
        using var index = new Index();
        index.Add(1, path);
        var pending = Pending(index);
        var id = index.Movie.Title.Id;
        var client = new TestProvider();
        var store = new MetadataStore(index.Store, client.Name);
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        Assert.IsTrue(store.Complete(store.Take(now, 1)!, new NoMatch(), now, client));
        Assert.IsTrue(index.Library.TrySaveVideo(1, pending, Result(title, true), default));
        store.Reconcile(default);
        Assert.AreEqual(id, index.Movie.Title.Id);
        var attempt = store.Take(now, 1)!;
        Assert.AreEqual(preferred, attempt.Request.Title.Name);
        Assert.IsNull(attempt.Request.Title.Alternate);
        CollectionAssert.AreEqual(folder == null ? new[] { file } : new[] { file, folder },
            attempt.Request.Title.FallbackNames!.Select(n => n.Name).ToArray());
        Assert.IsTrue(store.Complete(attempt, new NoMatch(), now, client));
        index.Scan(1);
        store.Reconcile(default);
        Assert.IsNull(store.Take(now, 1));
    }

    [TestMethod]
    public void PairedContainerTitleStaysOneAttemptAndLocalNamesRemainSeparate()
    {
        using var index = new Index();
        index.Add(1, "Утёс.2019.mkv");
        var pending = Pending(index);
        Assert.IsTrue(index.Library.TrySaveVideo(1, pending, Result("Маяк (Beacon) (2019)"), default));
        var store = new MetadataStore(index.Store, "test");
        store.Reconcile(default);
        var title = store.Take(DateTime.UtcNow, 1)!.Request.Title;
        Assert.AreEqual("Маяк", title.Name);
        Assert.AreEqual("Beacon", title.Alternate);
        Assert.AreEqual(new MovieName("Утёс"), title.FallbackNames!.Single());
        Assert.AreEqual("Утёс", index.Movie.Title.Name);
    }

    [TestMethod]
    public void SearchSpellingDoesNotMergeFilesAndUnusableTagsStayLocal()
    {
        using var index = new Index();
        index.Add(1, "Море.2019.mkv");
        var file = Pending(index);
        index.Add(2, "Волна.2019.mkv");
        index.Scan(2);
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, Result("Волна (2019)"), default));
        Assert.HasCount(2, index.Movies);
        Assert.IsTrue(index.Movies.All(t => t.Variants == 1));
        foreach (var tag in new[] { "https://example.org/release", @"D:\Видео\Волна", "Downloads", "BDRemux 2160p" })
        {
            const string path = "Море.2019.mkv";
            var name = VideoNameParser.WithContainer(VideoNameParser.Parse(path), path, new(tag, [], "None"));
            Assert.AreEqual(NameKind.Movie, name.Kind);
            Assert.AreEqual("Море", name.Titles.Single().Text);
            Assert.IsFalse(name.Used.Any(p => p.Source == NameSource.Container && p.Titles.Length != 0));
        }
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public void LateAliasReconcilesAllRootsAndSplitsAgainOnRevisionChange(bool reverse, bool targeted)
    {
        using var index = new Index();
        var first = index.Add(1, "Маяк.2019.mkv");
        index.Add(2, "The.Lighthouse.2019.MVO.mkv");
        index.Add(2, "The.Lighthouse.2023.mkv");
        index.Add(2, "Маяк.mkv");
        index.Scan(reverse ? 2 : 1);
        index.Scan(reverse ? 1 : 2);
        Assert.HasCount(3, index.Movies);
        var file = Pending(index);
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, Result("The Lighthouse (2019)"), default));
        Assert.HasCount(2, index.Movies);
        var merged = index.Movies.Single(t => t.Year == 2019);
        Assert.AreEqual("Маяк", merged.Name);
        Assert.AreEqual("The Lighthouse", merged.Alternate);
        Assert.AreEqual(2, merged.Variants);
        var card = index.Library.Card(false, merged.Id)!;
        Assert.AreEqual(2, card.Sources.Select(s => s.Variant).Distinct().Count());
        foreach (var source in card.Sources)
            Assert.AreEqual(merged.Id, index.Library.Browse(source.SourceId)!.Cards[source.Variant].TitleId);
        Assert.IsEmpty(index.Library.PendingVideos(1, index.Scan(1), default).Files);
        index.Store.SetEnabled(1, false);
        Assert.IsTrue(index.Movies.All(t => t.Alternate == null));
        index.Store.SetEnabled(1, true);
        Assert.AreEqual(2, index.Movies.Single(t => t.Year == 2019).Variants);
        File.AppendAllText(first, "changed");
        var scan = index.Scan(1, targeted ? [Path.GetFileName(first)] : []);
        Assert.HasCount(3, index.Movies);
        Assert.IsFalse(index.Library.TrySaveVideo(1, file, Result("The Lighthouse (2019)"), default));
        var current = index.Library.PendingVideos(1, scan, default).Files.Single();
        Assert.AreEqual(file.VariantId, current.VariantId);
        Assert.IsTrue(index.Library.TrySaveVideo(1, current, Result("The Lighthouse (2018)", true), default));
        Assert.AreEqual(3, index.Movies.Count);
        Assert.IsTrue(index.Movies.All(t => t.Variants == 1));
        Assert.AreEqual(1, index.Movies.Count(t => !t.Year.HasValue));
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public async Task ExpandedVariantFollowsMovieWhenLateTranslationMergesCards()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Add(2, "The.Lighthouse.2019.mkv");
        var first = Pending(index);
        var second = Pending(index, 2);
        var old = index.Movies.Select(m => index.Library.Card(false, m.Id)!).ToArray();
        Assert.HasCount(2, old);
        Assert.IsTrue(index.Library.TrySaveVideo(1, first, Result("The Lighthouse (2019)"), default));
        Assert.IsTrue(index.Library.TrySaveVideo(2, second, Result(null), default));
        var merged = index.Movie;
        var stale = old.Single(m => m.Title.Id != merged.Title.Id);
        var variant = stale.Sources.Single().Variant;
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null),
            new Ffprobe(null, TimeSpan.FromSeconds(1)));
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var response = await client.GetAsync($"/movies/{stale.Title.Id}?variant={variant}");
            response.EnsureSuccessStatusCode();
            Assert.AreEqual($"/movies/{merged.Title.Id}", response.RequestMessage?.RequestUri?.AbsolutePath);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains($"id=\"variant-{variant}-0\"", html);
            Assert.Contains("aria-expanded=\"true\"", html);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [TestMethod]
    public void ReleaseCreditsAfterTechnicalTagsDoNotHideBothNamesAndYear()
    {
        const string tags = " UHD BDRemux UK 2160p HDR Dolby Vision Extended Edition ";
        const string path = "2. Тайна озера (2002)" + tags + "от ExampleGroup - author1201.mkv";
        const string title = "The Valley: Lake Mystery 2002" + tags + "ExampleGroup / author1201";
        var first = VideoNameParser.Parse(path);
        Assert.AreEqual(NameDecision.TitleAndYear, first.Decision);
        var result = VideoNameParser.WithContainer(first, path, new(title, [], "Ready"));
        Assert.AreEqual(NameKind.Movie, result.Kind);
        Assert.AreEqual(2002, result.Year);
        Assert.AreEqual("Extended Edition", result.Edition);
        CollectionAssert.AreEqual(new[] { "Тайна озера", "The Valley: Lake Mystery" },
            result.Titles.Select(t => t.Text).ToArray());
        Assert.AreEqual("ExampleGroup - author1201", result.Evidence[0].ReleaseGroup);
        Assert.AreEqual("ExampleGroup / author1201", result.Evidence[1].ReleaseGroup);
        Assert.AreEqual(NameDecision.AmbiguousYear, VideoNameParser.Parse("Залив.2017.UHD.Лето - Зима.mkv").Decision);
    }

    [TestMethod]
    public void HybridUpgradeRechecksStoredNameAndContainerWithoutReadingTheFile()
    {
        using var index = new Index();
        index.Add(1, "The.Crossing.2026.Hybrid.2160p.DV.HDR10P.mkv");
        var file = Pending(index);
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, Result("The Crossing (2026)"), default));
        // В версии 6 разбор останавливался до создания карточки.
        index.Sql("""
            DELETE FROM catalog_links;
            DELETE FROM recognition_keys;
            UPDATE recognition_results SET rules_version=6, evidence='[]', last_title_id=NULL,
                recognized=0, decision='AmbiguousYear', reason='AmbiguousYear';
            DELETE FROM titles;
            """);
        index.Add(1, "Orbit.S01E02.mkv");
        var root = index.Root(1);
        Directory.Move(root, root + "-offline");
        index.Restart();
        Assert.AreEqual(1, index.Library.BackfillCatalog(default).Sum());
        var movie = index.Movie;
        Assert.AreEqual("The Crossing", movie.Title.Name);
        Assert.AreEqual(2026, movie.Title.Year);
        Assert.AreEqual(file.VariantId, movie.Sources.Single().Variant);
        Assert.AreEqual("The Crossing (2026)", index.Sql("SELECT json_extract(evidence,'$[#-1].ContainerTitle') FROM recognition_results"));
        Assert.IsEmpty(index.Library.BackfillCatalog(default));
        Directory.Move(root + "-offline", root);
        index.Scan(1);
        index.Scan(1);
        Assert.AreEqual(movie.Title.Id, index.Movie.Title.Id);
        Assert.AreEqual(file.VariantId, index.Movie.Sources.Single().Variant);
        Assert.AreEqual("Orbit", index.Show.Title.Name);
    }

    [TestMethod]
    public void YearAndTranslationPreserveCardAndOrderedEpisodeIds()
    {
        using var index = new Index();
        index.Add(1, "Орбита.S03E03E01.mkv");
        var file = Pending(index);
        var before = index.Show;
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, Result("Orbit (2020) S03E03E01"), default));
        var after = index.Show;
        Assert.AreEqual(before.Title.Id, after.Title.Id);
        Assert.AreEqual("Orbit", after.Title.Alternate);
        Assert.AreEqual(2020, after.Title.Year);
        CollectionAssert.AreEqual(before.Sources.Select(s => (s.EpisodeId, s.Variant, s.Ordinal)).ToArray(),
            after.Sources.Select(s => (s.EpisodeId, s.Variant, s.Ordinal)).ToArray());
        index.Sql("UPDATE recognition_results SET rules_version=0");
        Assert.AreEqual(1, index.Library.BackfillCatalog(default).Sum());
        Assert.AreEqual(after.Title, index.Show.Title);
        Assert.IsEmpty(index.Library.PendingVideos(1, index.Scan(1), default).Files);
    }

    [TestMethod]
    public void UnknownNameCanGainRealTitleWithoutPoster()
    {
        using var index = new Index();
        index.Add(1, "00017.mkv");
        var file = Pending(index);
        Assert.IsEmpty(index.Movies);
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, Result("Море (Sea) (2022)"), default));
        Assert.AreEqual("Море", index.Movie.Title.Name);
        Assert.AreEqual("Sea", index.Movie.Title.Alternate);
        Assert.AreEqual(2022, index.Movie.Title.Year);
        Assert.AreEqual(file.VariantId, index.Movie.Sources.Single().Variant);
    }

    [TestMethod]
    public void LateResultMustMatchPlaceCaseAssetVariantAndEnabledSource()
    {
        using var index = new Index();
        var path = index.Add(1, "Маяк.mkv");
        var file = Pending(index);
        var answer = Result("Маяк (2019)", true);
        bool Save(LibraryEntry entry) => index.Library.TrySaveVideo(1, entry, answer, default);
        Assert.IsFalse(Save(file with { AssetId = 99 }));
        Assert.IsFalse(Save(file with { VariantId = 99 }));
        File.Move(path, Path.Combine(index.Root(1), "МАЯК.mkv"));
        index.Scan(1);
        Assert.IsFalse(Save(file));
        var current = Pending(index);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => index.Library.TrySaveVideo(1, current, answer, stop.Token));
        index.Store.SetEnabled(1, false);
        Assert.IsFalse(Save(current));
        index.Store.SetEnabled(1, true);
        Assert.IsFalse(Save(current));
        Assert.IsEmpty(index.Movies);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM video_analysis"));
    }

    [TestMethod]
    public void EpisodeTitleAloneCannotBridgeTwoShowsAndMatchedTagCanSupplyTheName()
    {
        using var index = new Index();
        index.Add(1, "Орбита.S01E01.mkv");
        index.Add(2, "S01E02.mkv");
        var first = Pending(index);
        var other = Pending(index, 2);
        Assert.IsTrue(index.Library.TrySaveVideo(1, first, Result("Отражение"), default));
        Assert.AreEqual("PossibleEpisodeTitle", index.Sql($"""
            SELECT json_extract(evidence,'$[#-1].Ignored') FROM recognition_results WHERE entry_id = {first.Id}
            """));
        Assert.IsTrue(index.Library.TrySaveVideo(2, other, Result("Орбита"), default));
        Assert.AreEqual(2, index.Show.Title.Episodes);
        Assert.AreEqual("Орбита", index.Show.Title.Name);
        Assert.IsNull(index.Show.Title.Alternate);
        Assert.IsEmpty(index.Movies);
    }

    [TestMethod]
    public void ImageAloneIsNotVideoEvenWithDefaultDisposition()
    {
        var data = """
            {"format":{"tags":{"title":"Фильм (2001)"}},"streams":[
                {"codec_type":"video","codec_name":"png","disposition":{"attached_pic":1,"default":1}},
                {"codec_type":"attachment","tags":{"filename":"Cover.jpg","mimetype":"image/jpeg"}},
                {"codec_type":"audio"}]}
            """u8.ToArray();
        Assert.IsNull(FfprobeReader.Read(data, ".mkv", 1));
    }
}
