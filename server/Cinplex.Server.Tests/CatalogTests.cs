using System.Net;
using System.Runtime.InteropServices;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Recognition;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class CatalogTests
{
    internal sealed class Index : IDisposable
    {
        internal readonly TestFolders Temp = new();
        internal FolderStore Store { get; private set; }
        internal LibraryStore Library { get; private set; }
        internal List<CatalogTitle> Movies => Library.Titles(false);
        internal List<CatalogTitle> Series => Library.Titles(true);
        internal CatalogCard Movie => Library.Card(false, Movies.Single().Id)!;
        internal CatalogCard Show => Library.Card(true, Series.Single().Id)!;

        internal Index()
        {
            Store = new(Temp.Data);
            Assert.IsNull(Store.Add(Temp.Create("Видео")));
            Assert.IsNull(Store.Add(Temp.Create("Загрузки")));
            Library = new(Store);
        }

        internal void Restart()
        {
            Store = new(Temp.Data);
            Library = new(Store);
        }

        internal string Root(int id) => Store.List()[id - 1].Path;

        internal string Add(int id, string path)
        {
            var full = Path.Combine(Root(id), path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "synthetic");
            return full;
        }

        internal long Scan(int id, params string[] paths) =>
            new MediaScanner(Library).Scan(Store.List()[id - 1], _ => { }, default,
                paths.Length == 0 ? null : new(paths, [])).Scan;

        internal object? Sql(string sql)
        {
            using var db = Store.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        public void Dispose() => Temp.Dispose();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void SameCatalogForBothRootOrdersAndTargetedOrFullScans(bool reverse, bool targeted)
    {
        using var index = new Index();
        index.Scan(1);
        index.Scan(2);
        (int Root, string Path)[] paths =
        [
            (1, @"Орбита\Extras\Интервью.mkv"),
            (1, "Орбита.S01E01E03.mkv"),
            (1, "Маяк.2019.Directors.Cut.mkv"),
            (1, "Дюна.1984.mkv"),
            (1, "Дюна.mkv"),
            (1, "The.Lighthouse.2019.MVO.mkv"),
            (1, "Архив\\00017.mp4"),
            (2, @"Орбита\Сезон 2\03. Возвращение.mkv"),
            (2, "Орбита.S01E01-E03.DUB.mkv"),
            (2, "Орбита.S00E02.mkv"),
            (2, "Дюна.2021.mkv"),
            (2, "Дюна.2.2021.mkv"),
            (2, @"Маяк (2019)\The.Lighthouse.2019.{edition-Extended}.mkv"),
            (2, "Маяк.2019-трейлер.mkv")
        ];
        foreach (var group in (reverse ? paths.Reverse() : paths).GroupBy(p => p.Root))
        {
            foreach (var (root, path) in group)
            {
                index.Add(root, path);
                if (targeted)
                    index.Scan(root, path);
            }
            if (!targeted)
                index.Scan(group.Key);
        }

        Assert.HasCount(4, index.Movies);
        CollectionAssert.AreEquivalent(new[] { 1984, 2021 }, index.Movies.Where(m => m.Name == "Дюна")
            .Select(m => m.Year!.Value).ToArray());
        var movie = index.Movies.Single(t => t.Name == "Маяк");
        Assert.AreEqual("The Lighthouse", movie.Alternate);
        Assert.AreEqual(3, movie.Variants);
        var film = index.Library.Card(false, movie.Id)!;
        Assert.AreEqual(4, film.Sources.Select(s => s.Variant).Distinct().Count());
        Assert.AreEqual("Маяк.2019-трейлер.mkv", film.Sources.Single(s => s.Extra).Entry.Name);
        CollectionAssert.AreEquivalent(new[] { "Directors Cut", "Extended" },
            film.Sources.Select(s => s.Edition).OfType<string>().ToArray());
        var show = index.Show;
        Assert.AreEqual("Орбита", show.Title.Name);
        Assert.AreEqual(2, show.Title.Seasons);
        Assert.AreEqual(5, show.Title.Episodes);
        Assert.AreEqual("Интервью.mkv", show.Sources.Single(s => s.Extra).Entry.Name);
        Assert.AreEqual("Возвращение", show.Sources.Single(s => s.Season == 2).EpisodeName);
        var first = show.Sources.Where(s => s.Season == 1 && s.Episode == 1).ToArray();
        Assert.HasCount(2, first);
        Assert.AreEqual(first[0].EpisodeId, first[1].EpisodeId);
        Assert.AreNotEqual(first[0].Variant, first[1].Variant);
        Assert.AreEqual(1, show.Sources.Count(s => s.Season == 0));
        Assert.AreEqual(3, show.Sources.Count(s => s.Entry.Name.Contains("DUB")));
        Assert.AreEqual(2, show.Sources.Count(s => s.Entry.Name.Contains("E01E03")));
        foreach (var source in show.Sources.Concat(film.Sources))
        {
            var tree = index.Library.Browse(source.SourceId, source.Directory)!;
            Assert.AreEqual(source.Variant, tree.Children.Single(e => e.Id == source.Entry.Id).VariantId);
            Assert.AreEqual(show.Sources.Contains(source) ? show.Title.Id : movie.Id, tree.Cards[source.Variant].TitleId);
        }
        Assert.AreEqual((long)paths.Length, index.Sql("SELECT count(*) FROM recognition_results"));
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM recognition_results WHERE NOT recognized"));
        index.Restart();
        index.Scan(2);
        index.Scan(1);
        Assert.AreEqual(show.Title, index.Show.Title);
        CollectionAssert.AreEqual(show.Sources.ToArray(), index.Show.Sources.ToArray());
        Assert.AreEqual(1L, index.Sql("SELECT max(revision) FROM recognition_results"));
        Assert.IsEmpty(index.Library.BackfillCatalog(default));
    }

    [TestMethod]
    public void LateYearCanRefineThenDisambiguateWithoutTouchingOtherRootsOrEpisodeIds()
    {
        using var index = new Index();
        index.Add(1, "Орбита.S01E03E01.mkv");
        index.Scan(1);
        var show = index.Show;
        var variant = show.Sources[0].Variant;
        Assert.AreEqual(3, show.Sources.Single(s => s.Ordinal == 0).Episode);
        Assert.AreEqual(1, show.Sources.Single(s => s.Ordinal == 1).Episode);
        index.Add(2, "Орбита.2001.S02E02.mkv");
        index.Scan(2);
        Assert.AreEqual(show.Title.Id, index.Show.Title.Id);
        Assert.AreEqual(2001, index.Show.Title.Year);
        CollectionAssert.AreEqual(show.Sources.ToArray(), index.Show.Sources.Take(2).ToArray());
        var other = index.Add(2, "Орбита.2022.S01E01.mkv");
        index.Scan(2, Path.GetFileName(other));
        Assert.HasCount(2, index.Series);
        Assert.AreEqual(2, index.Series.Sum(t => t.Episodes));
        Assert.IsEmpty(index.Library.Browse(1)!.Cards);
        Assert.AreEqual("AmbiguousMatch", index.Sql($"SELECT reason FROM recognition_results WHERE variant_id = {variant}"));
        File.Delete(other);
        index.Scan(2, Path.GetFileName(other));
        Assert.AreEqual(3, index.Show.Title.Episodes);
        Assert.AreEqual(show.Title.Id, index.Library.Browse(1)!.Cards[variant].TitleId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ConflictingIdsTranslationsAndCountriesCannotBeBridged(bool reverse)
    {
        using var index = new Index();
        index.Add(1, "Волна (Wave) (2019).mkv");
        index.Add(1, "Волна.2019.mkv");
        index.Add(2, "Волна (Surge) (2019).mkv");
        index.Add(2, "Surge.2019.mkv");
        index.Add(1, "День.2010.[kp-10].mkv");
        index.Add(2, "День.2010.[kp-11].mkv");
        index.Add(2, "День.2010.mkv");
        index.Add(2, "The.Office.US.S01E03.mkv");
        index.Add(1, "The.Office.UK.S01E04.mkv");
        index.Add(1, "The.Office.UK.2001.mkv");
        index.Add(1, "Dune.Part.Two.2024.CD1.mkv");
        index.Add(2, "Dune.Part.Two.2024.CD2.mkv");
        index.Add(2, "Dune.2024.mkv");
        index.Scan(reverse ? 2 : 1);
        index.Scan(reverse ? 1 : 2);
        Assert.HasCount(2, index.Series);
        Assert.HasCount(7, index.Movies);
        Assert.AreEqual(2, index.Movies.Single(m => m.Alternate == "Surge").Variants);
        Assert.AreEqual(1, index.Movies.Single(m => m.Alternate == "Wave").Variants);
        Assert.AreEqual(2, index.Movies.Count(m => m.Name == "День" && m.Variants == 1));
        var parts = index.Movies.Single(m => m.Name == "Dune Part Two");
        Assert.AreEqual(2, parts.Variants);
        Assert.IsTrue(index.Library.Card(false, parts.Id)!.Sources.All(s => s.Edition == null && s.DiscNumber != null));
        Assert.AreEqual(2L, index.Sql("SELECT COUNT(*) FROM recognition_results WHERE reason = 'AmbiguousMatch'"));
    }

    [TestMethod]
    public void BonusFollowsOnlyUnambiguousOwnerAndCannotKeepCardAlive()
    {
        using var index = new Index();
        index.Add(1, @"Маяк (2019)\О съёмках\Команда\Интервью.2020.mp4");
        index.Add(1, "Маяк-trailer.mkv");
        index.Add(1, @"Extras\Маяк.2019.mkv");
        index.Add(1, @"Маяк (2019)\sample.mkv");
        index.Scan(1);
        Assert.IsEmpty(index.Movies);
        var owner = index.Add(2, "Маяк.2019.mkv");
        index.Scan(2);
        var movie = index.Movie;
        Assert.AreEqual(2, movie.Sources.Count(s => s.Extra));
        var remake = index.Add(2, "Маяк.2025.mkv");
        index.Scan(2, Path.GetFileName(remake));
        Assert.AreEqual("Интервью.2020.mp4", index.Library.Card(false, movie.Title.Id)!.Sources.Single(s => s.Extra).Entry.Name);
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM recognition_results WHERE reason = 'AmbiguousOwner'"));
        File.Delete(owner);
        File.Delete(remake);
        index.Scan(2);
        Assert.IsEmpty(index.Movies);
        Assert.IsEmpty(index.Library.Browse(1)!.Cards);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM catalog_links"));
    }

    [TestMethod]
    public void RecognitionCanChangeWhileFileAndCachedAnalysisRemainTheSame()
    {
        using var index = new Index();
        var unknown = index.Add(1, "00017.mkv");
        var scan = index.Scan(1);
        var file = index.Library.PendingVideos(1, scan, default).Files.Single();
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, new ProbeResult(FfprobeTests.Parse()), default));
        var variant = index.Library.Browse(1)!.Children.Single().VariantId!.Value;
        var path = Path.Combine(index.Root(1), "Волна.2023.mkv");
        File.Move(unknown, path);
        index.Restart();
        scan = index.Scan(1, Path.GetFileName(unknown), Path.GetFileName(path));
        Assert.IsEmpty(index.Library.PendingVideos(1, scan, default).Files);
        var movie = index.Movie;
        var source = index.Library.Card(false, movie.Title.Id, variant)!.Sources.Single();
        Assert.AreEqual(variant, source.Variant);
        Assert.AreEqual(3, source.Entry.Tracks!.Audio.Length);
        Assert.IsNotNull(source.Entry.Video);
        index.Sql("UPDATE recognition_results SET rules_version = 0, evidence = '[]' WHERE present");
        Assert.AreEqual(1, index.Library.BackfillCatalog(default).Sum());
        Assert.AreEqual(movie.Title, index.Movie.Title);
        Assert.AreEqual(variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual(VideoName.RulesVersion, Convert.ToInt32(index.Sql("SELECT rules_version FROM recognition_results WHERE present")));
        Assert.IsEmpty(index.Library.PendingVideos(1, index.Scan(1), default).Files);
        var parked = Path.Combine(index.Temp.Create("Вне"), "old");
        File.Move(path, parked);
        index.Add(1, Path.GetFileName(path));
        index.Scan(1);
        Assert.AreNotEqual(variant, index.Movie.Sources.Single().Variant);
        Assert.IsNull(index.Movie.Sources.Single().Entry.Video);
        File.Move(parked, path, true);
        index.Scan(1);
        Assert.AreEqual(variant, index.Movie.Sources.Single().Variant);
        File.Move(path, unknown);
        index.Scan(1);
        Assert.IsEmpty(index.Movies);
        Assert.AreEqual(variant, index.Library.Browse(1)!.Children.Single().VariantId);
    }

    [TestMethod]
    public void IncompleteBranchCancellationAndOfflineRootsPreserveLinksUntilAbsenceIsConfirmed()
    {
        using var index = new Index();
        index.Add(1, @"Орбита\Сезон 1\03.mkv");
        index.Add(2, "Орбита.S02E01.mkv");
        index.Scan(1);
        index.Scan(2);
        var show = index.Show;
        var root = index.Root(1);
        var folder = Path.Combine(root, "Орбита");
        var hidden = root + "-hidden";
        var scanner = new MediaScanner(index.Library);
        var source = index.Store.List()[0];
        using var stop = new CancellationTokenSource();
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            scanner.Scan(source, _ => stop.Cancel(), stop.Token));
        scanner.Scan(source, status =>
        {
            if (status.Folders == 1 && Directory.Exists(folder))
                Directory.Move(folder, hidden);
        }, default);
        Assert.AreEqual(ScanState.Partial, index.Library.Results()[1].State);
        Assert.AreEqual(show.Title, index.Show.Title);
        Directory.Move(hidden, folder);
        foreach (var id in new[] { 1, 2 })
        {
            var path = index.Root(id);
            Directory.Move(path, path + "-offline");
            index.Scan(id);
        }
        Assert.AreEqual(show.Title, index.Show.Title);
        Directory.Move(root + "-offline", root);
        index.Scan(1);
        Assert.AreEqual(show.Title, index.Show.Title);
        index.Store.SetEnabled(2, false);
        Assert.AreEqual(1, index.Show.Title.Episodes);
        index.Store.SetEnabled(2, true);
        Assert.AreEqual(show.Title, index.Show.Title);
        index.Store.Remove(2);
        Assert.AreEqual(1, index.Show.Title.Episodes);
        Directory.Move(folder, hidden);
        index.Scan(1);
        Assert.IsEmpty(index.Series);
        Directory.Move(hidden, folder);
        index.Scan(1);
        Assert.AreEqual(show.Title.Id, index.Show.Title.Id);
        Assert.AreEqual(show.Sources[0].EpisodeId, index.Show.Sources.Single().EpisodeId);
        Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
    }

    [TestMethod]
    public void YearlessSelectedDiscsAreVisibleWithoutMergingOrPromotingClips()
    {
        using var index = new Index();
        foreach (var root in new[] { "Видео", "Загрузки" })
        {
            var disc = new TestDisc(index.Temp.Create(Path.Combine(root, "Маяк")));
            disc.Stream("00001");
            disc.ClipInfo("00001", 0, 120_000_000);
            disc.Write("00000", ("00001", 0, 120_000_000));
        }
        index.Add(1, "Маяк.2007.mkv");
        index.Add(1, "Маяк.mkv");
        index.Scan(1);
        index.Scan(2);
        Assert.HasCount(3, index.Movies);
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM recognition_results WHERE reason='LocalDisc' AND NOT recognized"));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM recognition_results WHERE kind='Clip' AND recognized"));
        Assert.IsTrue(index.Movies.All(t => t.Variants == 1 && t.Name == "Маяк"));
        var discs = index.Movies.Where(t => t.Year == null).Select(t => index.Library.Card(false, t.Id)!).ToArray();
        Assert.HasCount(2, discs);
        var source = discs.Single(d => d.Sources.Single().SourceId == 1).Sources.Single();
        Assert.AreEqual("00000", source.Playlist);
        Assert.AreEqual(source.Variant, index.Library.Browse(1, source.Entry.Id)!.Trail.Last().VariantId);
        var old = index.Movies;
        index.Restart();
        index.Scan(2);
        index.Scan(1);
        CollectionAssert.AreEqual(old, index.Movies);
        var folder = index.Temp.Create(@"Видео\Маяк");
        Directory.Move(folder, Path.Combine(index.Root(1), "Маяк (2013)"));
        index.Scan(1);
        var refined = index.Movies.Single(t => t.Year == 2013);
        Assert.AreEqual(discs.Single(d => d.Sources.Single().SourceId == 1).Title.Id, refined.Id);
        Assert.AreEqual(source.Variant, index.Library.Card(false, refined.Id)!.Sources.Single().Variant);
    }

    [TestMethod]
    public async Task CardHasBackLinkWithYearBelowTitleAndStandaloneEditionOnVariant()
    {
        using var index = new Index();
        index.Add(1, "Залив.Unrated.2017.UHD.mkv");
        index.Scan(1);
        var before = index.Movie;
        index.Sql("UPDATE title_names SET name_key='ЗАЛИВ UNRATED', name='Залив Unrated'; " +
            "UPDATE titles SET signature='old'; UPDATE recognition_results SET rules_version=3");
        Assert.AreEqual(1, index.Library.BackfillCatalog(default).Sum());
        var movie = index.Movie;
        Assert.AreEqual(before.Title.Id, movie.Title.Id);
        Assert.AreEqual(before.Sources.Single().Variant, movie.Sources.Single().Variant);
        Assert.AreEqual("Залив", movie.Title.Name);
        Assert.AreEqual("Unrated", movie.Sources.Single().Edition);
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null),
            new Ffprobe(null, TimeSpan.FromSeconds(1)));
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var html = WebUtility.HtmlDecode(await client.GetStringAsync($"/movies/{movie.Title.Id}"));
            var start = html.IndexOf("<nav class=\"crumbs\"", StringComparison.Ordinal);
            var crumbs = html[start..html.IndexOf("</nav>", start, StringComparison.Ordinal)];
            Assert.Contains($"/movies#title-{movie.Title.Id}", crumbs);
            Assert.DoesNotContain("2017", crumbs);
            Assert.Contains("<h1>Залив</h1>", html);
            Assert.Contains("<span>2017</span>", html);
            Assert.Contains("<strong>Unrated</strong>", html);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [TestMethod]
    public void DiscFollowsChoiceResetDisappearanceAndReversibleWholeClipRedirect()
    {
        using var index = new Index();
        const uint end = 120_000_000;
        var disc = new TestDisc(index.Temp.Create(@"Видео\Волна (2019)"));
        disc.Stream("00001");
        disc.Stream("00002");
        disc.Write("00020", ("00001", 0, end));
        var other = disc.Write("00021", ("00002", 0, end), ("00001", 0, end / 2));
        index.Scan(1);
        Assert.IsEmpty(index.Movies);
        var id = index.Library.Browse(1)!.Children.Single().Id;
        void Select(string? number)
        {
            var playlist = index.Library.Browse(1, id)!.Disc!.Analysis.Playlists.SingleOrDefault(p => p.Number == number);
            Assert.IsTrue(index.Library.SetPlaylist(1, id, number, playlist?.TimelineKey()));
        }
        CatalogSource Main()
        {
            var tree = index.Library.Browse(1, id)!;
            var source = index.Movie.Sources.Single();
            Assert.AreEqual(tree.Trail.Last().VariantId, source.Variant);
            Assert.AreEqual(index.Movie.Title.Id, tree.Cards[source.Variant].TitleId);
            Assert.AreEqual(tree.Disc!.Main!.Number, source.Playlist);
            Assert.AreEqual(tree.Disc.Main.Duration, source.Duration);
            return source;
        }
        Select("00021");
        var first = Main();
        var title = index.Movie.Title.Id;
        Select("00020");
        var unknown = Main();
        Assert.AreNotEqual(first.Variant, unknown.Variant);
        Select(null);
        Assert.IsEmpty(index.Movies);
        Select("00021");
        Assert.AreEqual(first, Main());
        File.Delete(other);
        index.Scan(1, Path.GetRelativePath(index.Root(1), other));
        Assert.IsEmpty(index.Movies);
        Assert.AreEqual("00021", index.Library.Browse(1, id)!.Disc!.ManualNumber);
        Select(null);
        Assert.AreEqual(unknown, Main());
        var bdmv = index.Library.Browse(1, id)!.Children.Single();
        var streams = index.Library.Browse(1, bdmv.Id)!.Children.Single(e => e.Name == "STREAM");
        DirectoryView Clips() => index.Library.Browse(1, streams.Id)!;
        var clip = Clips().Children.Single(e => e.Name.StartsWith("00001", StringComparison.Ordinal));
        Assert.IsEmpty(Clips().Cards);
        disc.ClipInfo("00001", 0, end);
        index.Scan(1, @"Волна (2019)\bdmv\CLIPINF\00001.clpi");
        Assert.AreEqual(clip.VariantId, Main().Variant);
        Assert.AreEqual(clip.VariantId, index.Library.ResolveVariant(unknown.Variant));
        Assert.AreEqual(title, Clips().Cards[Main().Variant].TitleId);
        disc.ClipInfo("00001", 0, end + 1);
        index.Scan(1);
        Assert.AreEqual(unknown, Main());
        Assert.IsEmpty(Clips().Cards);
        Assert.AreEqual(title, index.Movie.Title.Id);
        Directory.Move(disc.Bdmv, Path.Combine(index.Temp.Create("Вне"), "bdmv"));
        index.Scan(1, @"Волна (2019)\bdmv");
        Assert.IsEmpty(index.Movies);
        Assert.IsEmpty(index.Library.Browse(1)!.Cards);
    }

    [TestMethod]
    public void Upgrade43ResumesOfflineAndKeepsSettingsVariantsCacheAndPinnedDisc()
    {
        using var index = new Index();
        var disc = new TestDisc(index.Temp.Create(@"Видео\Путь (2010)"));
        disc.Stream("00001");
        disc.ClipInfo("00001", 0, 120_000_000);
        disc.Write("00010", ("00001", 0, 120_000_000));
        index.Add(1, "Орбита.S01E02.mkv");
        index.Add(1, "bad.mkv");
        index.Store.ScanIntervalHours = 23;
        var scan = index.Scan(1);
        foreach (var video in index.Library.PendingVideos(1, scan, default).Files)
            Assert.IsTrue(index.Library.TrySaveVideo(1, video, video.Name == "bad.mkv"
                ? ProbeResult.Failure(ProbeIssue.Invalid) : new ProbeResult(FfprobeTests.Parse()), default));
        var tree = index.Library.Browse(1)!;
        var folder = tree.Children.Single(e => e.IsDirectory);
        var episode = tree.Children.Single(e => e.Video != null);
        var main = index.Library.Browse(1, folder.Id)!.Disc!.Main!;
        Assert.IsTrue(index.Library.SetPlaylist(1, folder.Id, main.Number, main.TimelineKey()));
        index.Add(2, "Скрытый.2020.mp4");
        index.Scan(2);
        index.Store.SetEnabled(2, false);
        index.Sql(VariantMigrationTests.Stage43 + """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 260)
            INSERT INTO media_entries(source_id, path_key, parent_key, relative_path, kind, size,
                                      modified_utc, seen, present)
            SELECT 2, i || '.MKV', '', i || '.mkv', 'Video', 42, 100, 1, i % 2 FROM n;
            """);
        Assert.AreEqual(260, index.Library.Backfill(default).Sum());
        var root = index.Root(1);
        Directory.Move(root, root + "-offline");
        index.Restart();
        using var stop = new CancellationTokenSource();
        using (var import = index.Library.BackfillCatalog(stop.Token).GetEnumerator())
        {
            Assert.IsTrue(import.MoveNext());
            Assert.AreEqual(256, import.Current);
            stop.Cancel();
            Assert.ThrowsExactly<OperationCanceledException>(() => import.MoveNext());
        }
        Assert.AreEqual(256L, index.Sql("SELECT count(*) FROM recognition_results"));
        var title = index.Movie.Title;
        var show = index.Show.Title;
        for (int i = 0; i < 2; i++)
        {
            index.Restart();
            Assert.IsEmpty(index.Library.Backfill(default));
            Assert.AreEqual(i == 0 ? 9 : 0, index.Library.BackfillCatalog(default).Sum());
            Assert.AreEqual(title, index.Movie.Title);
            Assert.AreEqual(show, index.Show.Title);
            Assert.AreEqual(23, index.Store.ScanIntervalHours);
            Assert.IsFalse(index.Store.List()[1].Enabled);
            Assert.AreEqual("00010", index.Library.Browse(1, folder.Id)!.Disc!.ManualNumber);
            var film = index.Movie.Sources.Single().Entry;
            Assert.AreEqual(folder, film with { Video = null, Tracks = null });
            Assert.AreEqual("4K", film.Video?.Quality);
            Assert.AreEqual(3, film.Tracks?.Audio.Length);
            Assert.AreEqual(episode, index.Show.Sources.Single().Entry);
            Assert.AreEqual(3, index.Library.Card(true, show.Id, episode.VariantId)!.Sources.Single().Entry.Tracks!.Audio.Length);
            Assert.AreEqual(ProbeIssue.Invalid, index.Library.Browse(1)!.Children.Single(e => e.Name == "bad.mkv").Issue);
            Assert.AreEqual(265L, index.Sql("SELECT count(*) FROM video_variants"));
            Assert.AreEqual(265L, index.Sql("SELECT count(*) FROM recognition_results"));
            Assert.IsNull(index.Sql("PRAGMA foreign_key_check"));
            Assert.AreEqual("ok", index.Sql("PRAGMA integrity_check"));
            Assert.IsFalse(((string)index.Sql("SELECT group_concat(evidence) FROM recognition_results")!).Contains(root));
        }
        Directory.Move(root + "-offline", root);
        Assert.IsEmpty(index.Library.PendingVideos(1, index.Scan(1), default).Files);
        index.Store.SetEnabled(2, true);
        Assert.HasCount(2, index.Movies);
    }

    [TestMethod]
    public void FailureDuring44DdlRollsBackAndCanBeRetried()
    {
        using var index = new Index();
        index.Sql(VariantMigrationTests.Stage43 + "CREATE TABLE catalog_links(broken INTEGER);");
        Assert.ThrowsExactly<SqliteException>(index.Restart);
        Assert.IsNull(index.Sql("SELECT name FROM sqlite_schema WHERE name = 'titles'"));
        index.Sql("DROP TABLE catalog_links");
        index.Restart();
        Assert.IsEmpty(index.Movies);
        Assert.HasCount(2, index.Store.List());
    }

    [TestMethod]
    public void ReenabledRootCannotReuseTitleWhoseOnlyBridgeDisappeared()
    {
        using var index = new Index();
        index.Add(1, "Orbit.S01E01.mkv");
        var bridge = index.Add(1, "Орбита (Orbit).S01E02.mkv");
        index.Add(2, "Орбита.S01E03.mkv");
        index.Scan(1);
        index.Scan(2);
        Assert.AreEqual(3, index.Show.Title.Episodes);
        index.Store.SetEnabled(2, false);
        File.Delete(bridge);
        index.Scan(1);
        var remaining = index.Show.Title;
        index.Store.SetEnabled(2, true);
        Assert.HasCount(2, index.Series);
        Assert.AreEqual(remaining, index.Series.Single(t => t.Name == "Orbit"));
        Assert.AreEqual(1, index.Series.Single(t => t.Name == "Орбита").Episodes);
    }

    [TestMethod]
    public void ATranslatedNameCannotErasePartNumbers()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2021.mkv");
        index.Add(1, "Маяк (Lighthouse Part Two) (2021).mkv");
        index.Add(2, @"Маяк 2 (2021)\Lighthouse.3.2021.mkv");
        index.Add(2, "Маяк 2 (Lighthouse Part Two) (2021).mkv");
        index.Scan(1);
        index.Scan(2);
        Assert.HasCount(2, index.Movies);
        Assert.IsTrue(index.Movies.All(t => t.Variants == 1));
        Assert.AreEqual("Lighthouse Part Two", index.Movies.Single(t => t.Name == "Маяк 2").Alternate);
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM recognition_results WHERE reason = 'ConflictingTitle'"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void MovingSeasonBetweenRootsWhileStoppedPreservesEpisodesAndReevaluatesParents(bool destinationFirst)
    {
        using var index = new Index();
        index.Add(1, @"Север\Сезон 2\03. Возвращение.mkv");
        index.Add(1, @"Север\Сезон 2\04.mkv");
        index.Add(2, "Север.S01E01.mkv");
        index.Scan(1);
        index.Scan(2);
        var original = index.Show;
        var season = original.Sources.Where(s => s.Season == 2).ToArray();
        var destination = Path.Combine(index.Temp.Create(@"Загрузки\Север"), "Season 2");
        Directory.Move(Path.Combine(index.Root(1), @"Север\Сезон 2"), destination);
        index.Restart();
        index.Scan(destinationFirst ? 2 : 1);
        index.Scan(destinationFirst ? 1 : 2);
        Assert.AreEqual(original.Title, index.Show.Title);
        var moved = index.Show.Sources.Where(s => s.Season == 2).ToArray();
        Assert.IsTrue(moved.All(s => s.SourceId == 2));
        CollectionAssert.AreEqual(season.Select(s => (s.Variant, s.EpisodeId)).ToArray(),
            moved.Select(s => (s.Variant, s.EpisodeId)).ToArray());
        Directory.Move(destination, Path.Combine(index.Temp.Create(@"Загрузки\Юг"), "Season 3"));
        index.Scan(2, @"Север\Season 2", @"Юг\Season 3");
        var renamed = index.Library.Card(true, index.Series.Single(t => t.Name == "Юг").Id)!;
        Assert.IsTrue(renamed.Sources.All(s => s.Season == 3));
        CollectionAssert.AreEqual(moved.Select(s => s.Variant).ToArray(), renamed.Sources.Select(s => s.Variant).ToArray());
        Assert.AreEqual(1, index.Series.Single(t => t.Id == original.Title.Id).Episodes);
    }

    [TestMethod]
    public async Task PanelLinksBeforeProbeUseSameVariantAndExposeOnlyCurrentSources()
    {
        using var index = new Index();
        index.Add(1, "Юг.S01E03E01.mkv");
        index.Add(2, "Юг.S00E02.mkv");
        index.Add(1, "Маяк.2019.2160p.DV.mkv");
        index.Add(1, "Другой.mkv");
        index.Scan(1);
        index.Scan(2);
        await using var server = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null),
            new Ffprobe(null, TimeSpan.FromSeconds(1)));
        await server.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
            async Task<string> Get(string path) => WebUtility.HtmlDecode(await client.GetStringAsync(path));
            var movie = index.Movie;
            var series = index.Show;
            var item = series.Sources.Single(s => s.Season == 1 && s.Ordinal == 0);
            var tree = await Get("/videos?source=1");
            Assert.Contains("Другой.mkv", tree);
            Assert.Contains($"/series/{series.Title.Id}?season=1&variant={item.Variant}&episode={item.EpisodeId}", tree);
            Assert.Contains($"data-variant-id=\"{item.Variant}\"", tree);
            var card = await Get($"/series/{series.Title.Id}?variant={item.Variant}");
            Assert.Contains("Общий файл · серии 3, 1", card);
            Assert.Contains("Спецвыпуски", card);
            Assert.DoesNotContain("Юг.S00E02", card);
            Assert.DoesNotContain("class=\"tree-link", card);
            Assert.Contains("Другой сезон", card);
            Assert.Contains($"<div class=\"variant\" id=\"variant-{item.Variant}-{item.EpisodeId}\">", card);
            Assert.Contains($"<div class=\"series-row\" id=\"title-{series.Title.Id}\">", await Get("/series"));
            Assert.Contains($"<div class=\"movie\" id=\"title-{movie.Title.Id}\">", await Get("/movies"));
            Assert.Contains("Юг.S00E02", await Get($"/series/{series.Title.Id}?season=0"));
            var film = await Get($"/movies/{movie.Title.Id}?variant={movie.Sources.Single().Variant}");
            Assert.Contains("Маяк.2019.2160p.DV.mkv", film);
            Assert.DoesNotContain("Dolby Vision", film);
            Assert.DoesNotContain("class=\"badge\">2160p", film);
            Assert.DoesNotContain(index.Root(1), film);
            Assert.DoesNotContain("ExactMovieYear", film);
            index.Store.SetEnabled(1, false);
            Assert.DoesNotContain("Маяк", await Get("/movies"));
            Assert.DoesNotContain("Юг.S01", await Get($"/series/{series.Title.Id}"));
            foreach (var url in new[] { $"/movies/{movie.Title.Id}", $"/movies/{series.Title.Id}",
                         $"/series/{movie.Title.Id}", "/recognition_results", "/movies/invalid" })
            {
                using var result = await client.GetAsync(url);
                Assert.AreEqual(HttpStatusCode.NotFound, result.StatusCode, url);
            }
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    public async Task QueuePopulatesOldIndexWithoutReadingUnavailableOrDisabledFiles()
    {
        using var index = new Index();
        index.Add(1, "Юг.S01E01.mkv");
        index.Add(2, "Юг.S02E02.mkv");
        index.Scan(1);
        index.Scan(2);
        var ids = index.Show.Sources.Select(s => s.Variant).ToArray();
        index.Store.SetEnabled(2, false);
        index.Sql(VariantMigrationTests.Stage43);
        Directory.Move(index.Root(1), index.Root(1) + "-offline");
        index.Restart();
        using var queue = new ScanQueue(index.Store, index.Library, new Ffprobe(null, TimeSpan.FromSeconds(1)));
        await queue.StartAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((long)index.Sql("SELECT count(*) FROM recognition_results")! != 2)
                await Task.Delay(25, timeout.Token);
            Assert.AreEqual(ScanState.Unavailable, index.Library.Results()[1].State);
            Assert.AreEqual(ids[0], index.Show.Sources.Single().Variant);
            index.Store.SetEnabled(2, true);
            CollectionAssert.AreEqual(ids, index.Show.Sources.Select(s => s.Variant).ToArray());
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM video_analysis"));
        }
        finally
        {
            await queue.StopAsync(default);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string link, string path, IntPtr security);

    [TestMethod]
    public void TwoNamesCannotBindOnePhysicalFileToContradictoryMovies()
    {
        using var index = new Index();
        var path = index.Add(1, "Свет.2020.mkv");
        Assert.IsTrue(CreateHardLink(Path.Combine(index.Root(2), "Тьма.2020.mkv"), path, IntPtr.Zero));
        index.Scan(1);
        index.Scan(2);
        Assert.IsEmpty(index.Movies);
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM recognition_results WHERE reason = 'ConflictingVariant'"));
        index.Store.SetEnabled(2, false);
        Assert.AreEqual("Свет", index.Movie.Title.Name);
        index.Store.SetEnabled(2, true);
        Assert.IsEmpty(index.Movies);
        index.Store.Remove(1);
        Assert.AreEqual("Тьма", index.Movie.Title.Name);
    }
}
