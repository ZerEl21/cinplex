using Cinplex.Server.Library;
using Cinplex.Server.Recognition;
using static Cinplex.Server.Recognition.VideoNameParser;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class VideoNameParserTests
{
    [TestMethod]
    public void OnlyTheFirstInitialOfADatedDiscWithOneConfirmedExpansionCanChange()
    {
        const string path = "T_SILVER_SKY_2020_UHD_HDR_EUR";
        const string full = "The Silver Sky";
        VideoName Disc(params string[] labels) => Parse(path, EntryKind.BluRay, hasMainPlaylist: true, discNames: labels);
        var result = Disc("Ciel argenté", full, "THE SILVER SKY");
        Assert.AreEqual(full, result.Titles.Single().Text);
        Assert.AreEqual(full, Disc("THE SILVER SKY", full).Titles.Single().Text);
        Assert.AreEqual(NameSource.DiscXml, result.Titles.Single().Source);
        Assert.AreEqual("T SILVER SKY", result.Evidence.Single().AbbreviatedTitle);
        Assert.AreEqual(2020, result.Year);
        foreach (var other in new[] { "Tiny Silver Sky", "T Silver Sky" })
            Assert.AreEqual("T SILVER SKY", Disc(full, other).Titles.Single().Text);
        foreach (var other in new[] { "The Silver Sky 2", "A Silver Sky", "The Sky", "The/Silver Sky" })
            Assert.AreEqual("T SILVER SKY", Disc(other).Titles.Single().Text);
        Assert.AreEqual("T SILVER SKY", Parse("T_SILVER_SKY", EntryKind.BluRay,
            hasMainPlaylist: true, discNames: [full]).Titles.Single().Text);
        Assert.AreEqual(NameDecision.NoMainPlaylist, Parse(path, EntryKind.BluRay, discNames: [full]).Decision);
        Assert.AreEqual("T SILVER SKY", Parse(path + ".mkv", discNames: [full]).Titles.Single().Text);
    }

    [TestMethod]
    [DataRow("Маяк (2019)/The.Lighthouse.2019.1080p.BluRay.x264-GRP.mkv")]
    [DataRow(@"The Lighthouse (2019)\Маяк.2019.1080p.BluRay.x264-GRP.MKV")]
    [DataRow("Маяк (The Lighthouse) (2019) 1080p BluRay x264-GRP.mkv")]
    [DataRow("The Lighthouse - Маяк [2019] 1080p BluRay x264-GRP.mkv")]
    [DataRow("[GRP] Маяк [The Lighthouse] (2019) 1080p BluRay x264.mkv")]
    public void ReadsBothNamesWithoutGuessingOriginal(string path)
    {
        var movie = Parse(path);
        Assert.AreEqual(NameDecision.TitleAndYear, movie.Decision);
        Assert.AreEqual(2019, movie.Year);
        Assert.HasCount(2, movie.Titles);
        Assert.AreEqual("Маяк", movie.Titles.Single(t => t.Script == TitleScript.Cyrillic).Text);
        Assert.AreEqual("The Lighthouse", movie.Titles.Single(t => t.Script == TitleScript.Latin).Text);
        Assert.AreEqual("GRP", movie.Evidence[0].ReleaseGroup);
        CollectionAssert.AreEqual(new[] { "1080p", "BluRay", "x264" }, movie.Evidence[0].Tags);
    }

    [TestMethod]
    [DataRow("Blade.Runner.2049.2017.UHD.BDRemux.DV.HDR10+.mkv", "Blade Runner 2049", 2017)]
    [DataRow("1917.2019.mkv", "1917", 2019)]
    [DataRow("Дюна.1984.mkv", "Дюна", 1984)]
    [DataRow("Дюна.2021.mkv", "Дюна", 2021)]
    [DataRow("Видео/Маяк (2019).mkv", "Маяк", 2019)]
    [DataRow("Загрузки/Дюна (2021)/Дюна.mkv", "Дюна", 2021)]
    [DataRow("Маяк (2019)/Маяк.1080p.x265.mkv", "Маяк", 2019)]
    [DataRow("Смешанное/Маяк.2019.mkv", "Маяк", 2019)]
    [DataRow("Агент.007.2020.mkv", "Агент 007", 2020)]
    [DataRow("12 разгневанных мужчин (1957).mkv", "12 разгневанных мужчин", 1957)]
    [DataRow("28.Days.Later.2002.mkv", "28 Days Later", 2002)]
    [DataRow("2001 A Space Odyssey (1968).mkv", "2001 A Space Odyssey", 1968)]
    [DataRow("8.Mile.2002.mkv", "8 Mile", 2002)]
    [DataRow("Планета 2 (2020).mkv", "Планета 2", 2020)]
    [DataRow("Северо-запад (UK) (2020).mkv", "Северо-запад (UK)", 2020)]
    [DataRow("Маяк (Последний свет) [2019].mov", "Маяк (Последний свет)", 2019)]
    [DataRow("Spider-Man - Part Two.2019.mkv", "Spider-Man - Part Two", 2019)]
    [DataRow("Dune.Part.Two.2024.CD1.mkv", "Dune Part Two", 2024)]
    [DataRow("А-Лига.2019.1920x1080.mkv", "А-Лига", 2019)]
    [DataRow("The.Web.2017.mkv", "The Web", 2017)]
    [DataRow("The.Hybrid.2026.2160p.HDR10P.mkv", "The Hybrid", 2026)]
    [DataRow("Hybrid.2026.1080p.mkv", "Hybrid", 2026)]
    [DataRow("Orion (2026) hYbRiD 2160p.mkv", "Orion", 2026)]
    [DataRow("Digital.Fortress.2017.mkv", "Digital Fortress", 2017)]
    [DataRow("Маяк (2019) [1080p] [LightTeam].mkv", "Маяк", 2019)]
    [DataRow("Маяк (2019) [1080p]-Light.mkv", "Маяк", 2019)]
    [DataRow("Маяк.2019.1080p.[Light].mkv", "Маяк", 2019)]
    [DataRow("2. 1917 (2019).mkv", "1917", 2019)]
    [DataRow("Маяк (2019) [TMDB-4321].mkv", "Маяк", 2019)]
    public void KeepsSignificantNumbersPunctuationAndSubtitles(string path, string expected, int year)
    {
        var movie = Parse(path);
        Assert.AreEqual(NameKind.Movie, movie.Kind, movie.Decision.ToString());
        Assert.AreEqual(expected, movie.Titles.Single().Text);
        Assert.AreEqual(year, movie.Year);
        Assert.IsNull(movie.Season);
        Assert.IsEmpty(movie.Episodes);
        Assert.IsNull(movie.Edition);
    }

    [TestMethod]
    public void ComparesNormalizedUnicodeButDisplaysFileSpelling()
    {
        var movie = Parse("БЕЛЫЙ__МАЯК (2019)/Белыи\u0306..Маяк.mkv");
        Assert.AreEqual(NameKind.Movie, movie.Kind);
        var title = movie.Titles.Single();
        Assert.AreEqual("Белый Маяк", title.Text);
        Assert.AreEqual("БЕЛЫЙ МАЯК", title.Key);
        Assert.AreEqual(NameSource.File, title.Source);
        Assert.AreEqual(2019, movie.Evidence.Single(p => p.Source == NameSource.Folder).Year);

        var series = Parse("Mr_Robot (2015)/Season 1/Mr. Robot.S01E01.mkv");
        Assert.AreEqual(NameDecision.NumberedEpisode, series.Decision);
        Assert.AreEqual("Mr. Robot", series.Titles.Single().Text);
        Assert.AreEqual("MR ROBOT", series.Titles.Single().Key);
    }

    [TestMethod]
    public void ChecksBoundsBeforeExpandingNumbers()
    {
        var episode = Parse("Орбита.S99E900-999.mkv");
        Assert.AreEqual(NameKind.Episode, episode.Kind);
        CollectionAssert.AreEqual(Enumerable.Range(900, 100).ToArray(), episode.Episodes);
        Assert.AreEqual(NameDecision.InvalidNumbering, Parse("Орбита.S99E899-999.mkv").Decision);
        Assert.AreEqual(NameDecision.InvalidNumbering, Parse("Орбита.S99E900-999E001.mkv").Decision);
        Assert.AreEqual(NameKind.Movie, Parse("Маяк (1888).mkv").Kind);
        Assert.AreEqual(NameKind.Movie, Parse("Маяк (2028).mkv").Kind);
        Assert.AreEqual(NameKind.Unknown, Parse("Маяк (2029).mkv").Kind);
    }

    [TestMethod]
    [DataRow("Маяк.2019.Directors.Cut.mkv", "Directors Cut")]
    [DataRow("Маяк (2019) {edition-Extended}.mkv", "Extended")]
    [DataRow("Маяк.2019.Режиссёрская.версия.mkv", "Режиссёрская версия")]
    [DataRow("Маяк (2019) [Режиссерская версия]/Маяк.mkv", "Режиссерская версия")]
    [DataRow("Маяк (Director's Cut) (2019).mkv", "Director's Cut")]
    [DataRow("Маяк {edition-Фестивальный монтаж} 2019.mkv", "Фестивальный монтаж")]
    public void SeparatesEditionFromMovieTitle(string path, string expected)
    {
        var movie = Parse(path);
        Assert.AreEqual(NameDecision.TitleAndYear, movie.Decision);
        Assert.AreEqual("Маяк", movie.Titles.Single().Text);
        Assert.AreEqual(2019, movie.Year);
        Assert.AreEqual(expected, movie.Edition);
    }

    [TestMethod]
    public void HybridOnlyMarksAReleaseBetweenTheYearAndTechnicalTags()
    {
        const string path = "The.Crossing.2026.Hybrid.2160p.UHD.Blu-ray.Remux.DV.HDR10P.HEVC.DTS-HD.MA.5.1-GRP.mkv";
        var movie = Parse(path);
        Assert.AreEqual(NameDecision.TitleAndYear, movie.Decision);
        Assert.AreEqual("The Crossing", movie.Titles.Single().Text);
        Assert.AreEqual(2026, movie.Year);
        Assert.AreEqual("GRP", movie.Evidence[0].ReleaseGroup);
        CollectionAssert.AreEqual(new[] { "Hybrid", "2160p", "UHD", "Blu-ray", "Remux", "DV", "HDR10P",
            "HEVC", "DTS-HD.MA", "5.1" }, movie.Evidence[0].Tags);
        var merged = WithContainer(movie, path, new("The Crossing (2026)", []));
        Assert.AreEqual(NameDecision.TitleAndYear, merged.Decision);
        Assert.AreEqual("The Crossing", merged.Titles.Single().Text);
        Assert.AreEqual(NameDecision.AmbiguousYear, Parse("Orion.2026.Hybrid.mkv").Decision);
        Assert.AreEqual(NameDecision.AmbiguousYear, Parse("Orion.2026.Unknown.2160p.HDR10P.mkv").Decision);
        Assert.AreEqual("Hybrid", Parse("Orion.2026.S01E02.Hybrid.2160p.mkv").EpisodeTitle);
    }

    [TestMethod]
    [DataRow("Залив.Unrated.2017.UHD.BluRay.Remux.2160p.mkv")]
    [DataRow("Залив.2017.Unrated.1080p.mkv")]
    [DataRow("Залив Unrated (2017).mkv")]
    public void StandaloneUnratedIsAnEditionNearTheReleaseYear(string path)
    {
        var movie = Parse(path);
        Assert.AreEqual(NameDecision.TitleAndYear, movie.Decision);
        Assert.AreEqual("Залив", movie.Titles.Single().Text);
        Assert.AreEqual(2017, movie.Year);
        Assert.AreEqual("Unrated", movie.Edition);
    }

    [TestMethod]
    [DataRow("Unrated.2017.mkv", "Unrated")]
    [DataRow("An.Unrated.Story.2017.mkv", "An Unrated Story")]
    public void PreservesUnratedInTheTitle(string path, string title)
    {
        var movie = Parse(path);
        Assert.AreEqual(title, movie.Titles.Single().Text);
        Assert.IsNull(movie.Edition);
    }

    [TestMethod]
    public void ReadsOrdinalEditionAndGroupAroundTechnicalBlocks()
    {
        var movie = Parse("2. Тайна озера (2002) UHD BDRemux UK 2160p HDR Extended Edition от Группы.mkv");
        Assert.AreEqual(NameDecision.TitleAndYear, movie.Decision);
        Assert.AreEqual("Тайна озера", movie.Titles.Single().Text);
        Assert.AreEqual(2002, movie.Year);
        Assert.AreEqual("Extended Edition", movie.Edition);
        Assert.AreEqual("Группы", movie.Evidence[0].ReleaseGroup);
        Assert.Contains("UK", movie.Evidence[0].Tags);

        movie = Parse("Залив.Unrated Cut.2015.UHD.Blu-Ray.Remux.mkv");
        Assert.AreEqual(NameDecision.TitleAndYear, movie.Decision);
        Assert.AreEqual("Залив", movie.Titles.Single().Text);
        Assert.AreEqual(2015, movie.Year);
        Assert.AreEqual("Unrated Cut", movie.Edition);
        Assert.IsNull(movie.Evidence[0].ReleaseGroup);
    }

    [TestMethod]
    public void KeepsTechnicalClaimsAndUnverifiedIdsSeparateFromTitleAndEdition()
    {
        var movie = Parse("Маяк.2019.{imdb-tt1234567}.[tmdbid=456].{kp-987}.CD2." +
            "WEB-DL.3840x1608.x265.DV.HDR10+.DTS-HD MA.5.1.DUB.MVO.RUS+ENG-TEAM.mkv");
        Assert.AreEqual(NameDecision.TitleAndYear, movie.Decision);
        Assert.AreEqual("Маяк", movie.Titles.Single().Text);
        Assert.IsNull(movie.Edition);
        var file = movie.Evidence.Single();
        Assert.AreEqual(2, file.DiscNumber);
        Assert.AreEqual("TEAM", file.ReleaseGroup);
        CollectionAssert.AreEqual(new[] { "WEB-DL", "3840x1608", "x265", "DV", "HDR10+", "DTS-HD MA",
            "5.1", "DUB", "MVO", "RUS+ENG" }, file.Tags);
        CollectionAssert.AreEqual(new[] { new IdHint("imdb", "tt1234567"), new IdHint("tmdb", "456"),
            new IdHint("kinopoisk", "987") }, file.Ids);
    }

    [TestMethod]
    [DataRow("1923.S01E01.mkv", "1923", 1, 1)]
    [DataRow("Catch-22.S01E01.mkv", "Catch-22", 1, 1)]
    [DataRow("Орбита.2x03.mkv", "Орбита", 2, 3)]
    [DataRow("Орбита.2 сезон.3 серия.mkv", "Орбита", 2, 3)]
    [DataRow("Орбита/Сезон 2/03.mkv", "Орбита", 2, 3)]
    [DataRow("Орбита/Сезон 2/Орбита.E03.mkv", "Орбита", 2, 3)]
    [DataRow("Орбита.Сезон 2.Серия 3.mkv", "Орбита", 2, 3)]
    [DataRow("Орбита.S01E01.mkv", "Орбита", 1, 1)]
    [DataRow("Орбита/Сезон 1/Орбита.S01E02.mkv", "Орбита", 1, 2)]
    [DataRow("Орбита.S00E02.mkv", "Орбита", 0, 2)]
    [DataRow("Орбита/Спецвыпуски/02.mkv", "Орбита", 0, 2)]
    [DataRow("Орбита/Specials/02.mkv", "Орбита", 0, 2)]
    [DataRow("Орбита/Extras/S00E02.mkv", "Орбита", 0, 2)]
    [DataRow("Орбита.s06e01.mkv", "Орбита", 6, 1)]
    [DataRow("Орбита (Сезон 2, 1–10 из 10)/S02E03.mkv", "Орбита", 2, 3)]
    [DataRow("Orbit.Season.2.Episode.3.web-dl.mkv", "Orbit", 2, 3)]
    [DataRow("Orbit.2х03.1920x1080.mkv", "Orbit", 2, 3)]
    [DataRow("Orbit.S01E03-WEB-DL.mkv", "Orbit", 1, 3)]
    [DataRow("Orbit.1080p.S01E03.mkv", "Orbit", 1, 3)]
    [DataRow("Orbit [S01E03] [1080p].mkv", "Orbit", 1, 3)]
    [DataRow("The.Office.US.S01E03.mkv", "The Office US", 1, 3)]
    [DataRow("Орбита/Сезон 2 (1–10 из 10)/Серия 3.mkv", "Орбита", 2, 3)]
    public void ReadsNumberedEpisodes(string path, string title, int season, int episode)
    {
        var series = Parse(path);
        Assert.AreEqual(NameDecision.NumberedEpisode, series.Decision);
        Assert.AreEqual(NameKind.Episode, series.Kind);
        Assert.AreEqual(title, series.Titles.Single().Text);
        Assert.AreEqual(season, series.Season);
        CollectionAssert.AreEqual(new[] { episode }, series.Episodes);
        Assert.IsNull(series.EpisodeTitle);
        Assert.IsNull(series.Year);
    }

    [TestMethod]
    public void CombinesRootSeasonAndFileWithoutBorrowingSeasonOrEpisodeYear()
    {
        var episode = Parse(@"Сезон 2 (2021)\03. Возвращение.mkv", rootName: "Орбита");
        Assert.AreEqual(NameDecision.NumberedEpisode, episode.Decision);
        Assert.AreEqual("Орбита", episode.Titles.Single().Text);
        Assert.AreEqual(2, episode.Season);
        Assert.AreEqual(3, episode.Episodes.Single());
        Assert.AreEqual("Возвращение", episode.EpisodeTitle);
        Assert.IsNull(episode.Year);
        Assert.AreEqual(2021, episode.Evidence.Single(p => p.Source == NameSource.SeasonFolder).EpisodeYear);

        episode = Parse("Орбита/Сезон 2/03. Возвращение.mkv");
        Assert.AreEqual("Орбита", episode.Titles.Single().Text);
        Assert.AreEqual("Возвращение", episode.EpisodeTitle);
        Assert.AreEqual(NameDecision.NumberedEpisode, episode.Decision);

        episode = Parse("Орбита.S01.E03.2021.WEB-DL.1080p.Group.mkv");
        Assert.AreEqual(NameDecision.NumberedEpisode, episode.Decision);
        Assert.AreEqual("Орбита", episode.Titles.Single().Text);
        Assert.AreEqual(1, episode.Season);
        Assert.AreEqual(3, episode.Episodes.Single());
        Assert.IsNull(episode.Year);
        Assert.AreEqual(2021, episode.Evidence[0].EpisodeYear);
        Assert.AreEqual("Group", episode.Evidence[0].ReleaseGroup);
        Assert.IsNull(episode.EpisodeTitle);
    }

    [TestMethod]
    [DataRow("1080p.rus.LostFilm.TV", "LostFilm.TV", null)]
    [DataRow("Пан.или.пропал.1080p.LostFilm", "LostFilm", "Пан или пропал")]
    [DataRow("WEB-DL.1080p.RUS.lostfilm_tv", "LostFilm.TV", null)]
    [DataRow("1080p.[NewStudio]", "NewStudio", null)]
    [DataRow("Встреча [1080p] New.Studio", "NewStudio", "Встреча")]
    [DataRow("1080p (TV Shows)", "TVShows", null)]
    [DataRow("Возвращение.720p-JASKIER", "Jaskier", "Возвращение")]
    [DataRow("1080p от AlexFilm", "AlexFilm", null)]
    [DataRow("WEB-DL.1080p.HDRezka.Studio", "HDRezka Studio", null)]
    [DataRow("1080p.HDRezka", "HDRezka", null)]
    [DataRow("rus.BaibaKo", "BaibaKo", null)]
    [DataRow("Пан.или.пропал [LostFilm.TV]", "LostFilm.TV", "Пан или пропал")]
    [DataRow("LostFilm.TV", "LostFilm.TV", null)]
    public void SeparatesStudioFromEpisodeName(string suffix, string group, string? title)
    {
        var episode = Parse($"MobLand.S01E01.{suffix}.mkv");
        Assert.AreEqual(NameDecision.NumberedEpisode, episode.Decision);
        Assert.AreEqual("MobLand", episode.Titles.Single().Text);
        Assert.AreEqual(group, episode.Evidence[0].ReleaseGroup);
        Assert.AreEqual(title, episode.EpisodeTitle);
    }

    [TestMethod]
    [DataRow("The.Return.1080p", "The Return")]
    [DataRow("1080p.Unknown.TV", "Unknown TV")]
    [DataRow("1080p.NotLostFilm.TV", "NotLostFilm TV")]
    [DataRow("1080p.LostFilm.TV.Special", "LostFilm TV Special")]
    [DataRow("Jaskier.1080p", "Jaskier")]
    [DataRow("The.Lost.Film", "The Lost Film")]
    [DataRow("Jaskier", "Jaskier")]
    [DataRow("1080p.The.New.Studio", "The New Studio")]
    [DataRow("Проект.(Jaskier).Возвращение", "Проект (Jaskier) Возвращение")]
    public void DoesNotGuessStudioFromAnEpisodeTitle(string suffix, string title)
    {
        var episode = Parse($"Orbit.S01E01.{suffix}.mkv");
        Assert.AreEqual(NameDecision.NumberedEpisode, episode.Decision);
        Assert.AreEqual(title, episode.EpisodeTitle);
        Assert.IsNull(episode.Evidence[0].ReleaseGroup);
    }

    [TestMethod]
    public void StudioSuffixCannotHideBrokenNumberingOrChangeTheSeriesTitle()
    {
        Assert.AreEqual(NameDecision.InvalidNumbering, Parse("Orbit.S01E.1080p.rus.LostFilm.TV.mkv").Decision);
        var series = Parse("Jaskier.S01E02.1080p.LostFilm.TV.mkv");
        Assert.AreEqual("Jaskier", series.Titles.Single().Text);
        Assert.AreEqual("LostFilm.TV", series.Evidence[0].ReleaseGroup);
        var movie = Parse("Маяк.2019.1080p.rus.LostFilm.TV.mkv");
        Assert.AreEqual(NameDecision.TitleAndYear, movie.Decision);
        Assert.AreEqual("Маяк", movie.Titles.Single().Text);
        Assert.AreEqual("LostFilm.TV", movie.Evidence[0].ReleaseGroup);
    }

    [TestMethod]
    public void StudioCreditPreservesTagsAndEpisodeHintsInFileAndContainer()
    {
        var name = Parse("Orbit.S01E02.2021.[tmdbep-123].1080p.rus.LostFilm.TV.mkv");
        var file = name.Evidence[0];
        Assert.AreEqual(2021, file.EpisodeYear);
        Assert.AreEqual("[tmdbep-123]", file.EpisodeTitle);
        CollectionAssert.AreEqual(new[] { "1080p", "rus" }, file.Tags);
        var tag = ReleaseName.Parse("Orbit S01E02 1080p by LostFilm TV", NameSource.Container);
        Assert.AreEqual(file.ReleaseGroup, tag.ReleaseGroup);
        Assert.IsNull(tag.EpisodeTitle);
    }

    [TestMethod]
    public void KeepsPremiereYearAndEpisodeDateSeparate()
    {
        var episode = Parse("Orbit (2018)/Season 2/Orbit.S02E03.2021-11-23.The.Return.1080p.mkv");
        Assert.AreEqual(NameDecision.NumberedEpisode, episode.Decision);
        Assert.AreEqual(2018, episode.Year);
        Assert.AreEqual(new DateOnly(2021, 11, 23), episode.Evidence[0].Date);
        Assert.AreEqual("The Return", episode.EpisodeTitle);
    }

    [TestMethod]
    [DataRow("Орбита.S01E01E03.mkv", "1,3")]
    [DataRow("Орбита.S01E01-E03.mkv", "1,2,3")]
    [DataRow("Орбита.S01E03-E04.mkv", "3,4")]
    [DataRow("Орбита.S01E03E01.mkv", "3,1")]
    [DataRow("Орбита.S01E01-03.mkv", "1,2,3")]
    [DataRow("Орбита.S01E01–E03+E05.mkv", "1,2,3,5")]
    [DataRow("Орбита.S01E01-S01E03.mkv", "1,2,3")]
    [DataRow("Орбита.1x01x03.mkv", "1,3")]
    [DataRow("Орбита.1x01-1x03.mkv", "1,2,3")]
    [DataRow("Орбита.1 сезон.1-3 серии.mkv", "1,2,3")]
    [DataRow("Орбита/Сезон 1/Серии 1, 3, 5.mkv", "1,3,5")]
    [DataRow("Орбита/Сезон 1 (1–10 из 10)/01-03.mkv", "1,2,3")]
    [DataRow("Орбита/Сезон 1 (1–10 из 10)/Орбита.S01E01E03.mkv", "1,3")]
    public void PreservesEpisodeOrderAndExpandsOnlyRanges(string path, string numbers)
    {
        var episode = Parse(path);
        Assert.AreEqual(NameDecision.NumberedEpisode, episode.Decision);
        Assert.AreEqual("Орбита", episode.Titles.Single().Text);
        Assert.AreEqual(1, episode.Season);
        Assert.AreEqual(numbers, string.Join(',', episode.Episodes));
    }
}
