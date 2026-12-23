using Cinplex.Server.Library;
using Cinplex.Server.Recognition;
using static Cinplex.Server.Recognition.VideoNameParser;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class ConservativeNameParserTests
{
    [TestMethod]
    [DataRow("Дюна.mkv")]
    [DataRow("Дюна [tmdb-123].mkv")]
    [DataRow("Архив/00017.mp4")]
    [DataRow("Видео/03.mkv")]
    [DataRow("sample.mkv")]
    [DataRow("Film.2019.Sample.1080p.mkv")]
    [DataRow("Маяк (2019)/sample.mkv")]
    [DataRow("Маяк (2019)/00017.m2ts")]
    [DataRow("Маяк (2019)/03.mkv")]
    [DataRow("Маяк (2019)/1080p.BDRemux.mkv")]
    [DataRow("Маяк (2019)/Выходные.mkv")]
    [DataRow("Маяк (2019)/Holiday.mkv")]
    [DataRow("Маяк (2019)/Фото 01.mkv")]
    [DataRow("Орбита/03.mkv")]
    [DataRow("Орбита.102.mkv")]
    [DataRow("Орбита.E03.mkv")]
    [DataRow("Орбита.2018.S01.mkv")]
    [DataRow("Орбита/Сезон 2/00017.mp4")]
    [DataRow("Орбита/Сезон 2/2021.mkv")]
    [DataRow("Орбита/Сезон 2/5.1.mkv")]
    [DataRow("Орбита/Сезон 2/1920x1080.mkv")]
    [DataRow("Downloads/S01E01.mkv")]
    [DataRow("Видео/Season 2/03. Возвращение.mkv")]
    [DataRow("Архив/Season 1/03.mkv")]
    [DataRow("S01E01.2020.1080p.mkv")]
    [DataRow("Орбита.1920x1080.5.1.AAC.mkv")]
    [DataRow("Орбита.2024-01-30.mkv")]
    [DataRow("Запись.31.12.2023.mkv")]
    [DataRow("Запись.2021-02-29.mkv")]
    [DataRow("00001.2023.mp4")]
    [DataRow("2019.mkv")]
    [DataRow("BDRemux.2019.mkv")]
    [DataRow("Downloads.2019.mkv")]
    [DataRow("Маяк (2019) (2021).mkv")]
    [DataRow("Дюна.1984.2021.mkv")]
    [DataRow("Дюна.2021.WEB-DL.Unknown.Text.mkv")]
    [DataRow("Дюна.2021.WEB-DL.Unknown.mkv")]
    [DataRow("Дюна.2021.WEB-DL.Интервью.mkv")]
    [DataRow("Дюна.2021.1080p.S01E.mkv")]
    [DataRow("Дюна.2021.[tmdb-0].mkv")]
    [DataRow("Дюна (2021].mkv")]
    [DataRow("Дюна (2021.mkv")]
    [DataRow("Sample/Дюна.2021.mkv")]
    [DataRow("Дюна (2021)/Extras/Интервью/Дюна.2021.mkv")]
    [DataRow("Орбита/Сезон 1 (1–10 из 10)/1–10 из 10.mkv")]
    [DataRow("Орбита.S01.1–10 из 10.mkv")]
    [DataRow("Дюна.2021.1080p.Совсем неизвестно.mkv")]
    [DataRow("Планета 2049.mkv")]
    [DataRow("Маяк (2019)/CERTIFICATE/Маяк.2019.mkv")]
    [DataRow("Маяк (2019)/BDMV/STREAM/Маяк.2019.m2ts")]
    public void DoesNotPromoteUncertainOrServiceNames(string path)
    {
        var name = Parse(path);
        Assert.AreEqual(NameKind.Unknown, name.Kind, name.Decision.ToString());
    }

    [TestMethod]
    public void PreservesCluesEvenWhenNoSafeDecisionIsPossible()
    {
        var movie = Parse("Дюна.mkv");
        Assert.AreEqual(NameDecision.MissingYear, movie.Decision);
        Assert.AreEqual("Дюна", movie.Titles.Single().Text);
        var episode = Parse("Орбита.E03.mkv");
        Assert.AreEqual(NameDecision.MissingSeason, episode.Decision);
        Assert.IsNull(episode.Season);
        Assert.AreEqual(3, episode.Episodes.Single());
        var unknown = Parse("Залив (Неизвестный текст).mkv");
        Assert.AreEqual("Залив (Неизвестный текст)", unknown.Titles.Single().Text);
    }

    [TestMethod]
    [DataRow("S01E03-E01")]
    [DataRow("S01E03-03")]
    [DataRow("S01E01-S02E03")]
    [DataRow("S01E01E01")]
    [DataRow("S01E01-E03E02")]
    [DataRow("S01E01-999")]
    [DataRow("S01E01E")]
    [DataRow("S01E01-E")]
    [DataRow("S01E01-")]
    [DataRow("S01E01--03")]
    [DataRow("S01E01-E02-E04")]
    [DataRow("S01E01-E02bad")]
    [DataRow("S01E01.S02E03")]
    [DataRow("S01E01 S02")]
    [DataRow("S01E00")]
    [DataRow("S123E01")]
    [DataRow("S01E1000")]
    [DataRow("S01E9999999999999999999999999999999999999")]
    [DataRow("S01E")]
    [DataRow("S1E1test")]
    [DataRow("S01E03+")]
    [DataRow("S01E03 - E2021")]
    [DataRow("S01E01-2x03")]
    [DataRow("2x01-3x04")]
    [DataRow("2x00")]
    [DataRow("2x1032")]
    public void RejectsBrokenNumbersWithoutReturningPartialList(string expression)
    {
        var episode = Parse($"Орбита.2019.{expression}.mkv");
        Assert.AreEqual(NameDecision.InvalidNumbering, episode.Decision);
        Assert.IsEmpty(episode.Episodes);
    }

    [TestMethod]
    public void ExplainsConflictsInFileAndParent()
    {
        var conflict = Parse("Дюна (1984)/Дюна.2021.mkv");
        Assert.AreEqual(NameDecision.ConflictingYear, conflict.Decision);
        Assert.AreEqual(2021, conflict.Evidence.Single(p => p.Source == NameSource.File).Year);
        Assert.AreEqual(1984, conflict.Evidence.Single(p => p.Source == NameSource.Folder).Year);
        Assert.AreEqual(NameDecision.ConflictingTitle, Parse("Орбита/Сезон 2/Залив.S02E03.mkv").Decision);
        Assert.AreEqual(NameDecision.ConflictingTitle, Parse("Дюна (2021)/Залив.2021.mkv").Decision);
        Assert.AreEqual(NameDecision.ConflictingSeason, Parse("Орбита/Сезон 2/Орбита.S01E03.mkv").Decision);
        Assert.AreEqual(NameDecision.ConflictingEpisodes, Parse("Орбита S01E01/Орбита.S01E02.mkv").Decision);
        Assert.AreEqual(NameDecision.ConflictingId, Parse("Маяк (2019) [tmdb-1]/Маяк.2019.{tmdb-2}.mkv").Decision);
        Assert.AreEqual(NameDecision.ConflictingId, Parse("Маяк.2019.[kp-1].{kinopoisk-2}.mkv").Decision);
        Assert.AreEqual(NameDecision.ConflictingEdition, Parse("Маяк.2019.Unrated.Cut.Directors.Cut.mkv").Decision);
        Assert.AreEqual(NameDecision.ConflictingEdition, Parse("Маяк (2019) {edition-Extended}/Маяк.Directors.Cut.mkv").Decision);
    }

    [TestMethod]
    [DataRow("Орбита/Extras/Интервью.mkv", "Extras")]
    [DataRow("Маяк (2019)/Featurettes/Работа оператора.2019.mkv", "Featurettes")]
    [DataRow("Маяк (2019)/Дополнения/Интервью.mkv", "Дополнения")]
    [DataRow("Маяк (2019)/О съёмках/День 1.mkv", "О съёмках")]
    [DataRow("Маяк.2019-trailer.mkv", "trailer")]
    [DataRow("Маяк.2019-bonus.mkv", "bonus")]
    [DataRow("Маяк (2019)/Бонус/Интервью.mkv", "Бонус")]
    [DataRow("Маяк.2019.Трейлер.1080p.mkv", "Трейлер")]
    [DataRow("Маяк.2019.О.съёмках.mkv", "О съёмках")]
    [DataRow("Маяк.2019.1080p-trailer.mkv", "trailer")]
    [DataRow("Маяк.2019.1080p.Трейлер.mkv", "Трейлер")]
    [DataRow("Маяк-трейлер (2019).mkv", "трейлер")]
    [DataRow("Extras/Ролик.2019.mkv", "Extras")]
    public void FlagsExtraWithoutAssumingItsOwner(string path, string marker)
    {
        var extra = Parse(path);
        Assert.AreEqual(NameKind.Unknown, extra.Kind);
        Assert.AreEqual(NameDecision.ExtraNeedsOwner, extra.Decision);
        Assert.AreEqual(marker, extra.Extra);
        if (path.StartsWith("Орбита/", StringComparison.Ordinal))
            Assert.AreEqual("Орбита", extra.Evidence.Single(p => p.Source == NameSource.Folder && p.Extra == null).Titles.Single().Text);
    }

    [TestMethod]
    public void DoesNotTurnClipIntoMovieOrChoosePlaylistByName()
    {
        const string folder = "Путешествие (2024)";
        var clip = Parse(folder + "/BDMV/STREAM/00001.m2ts", EntryKind.Clip, hasMainPlaylist: true);
        Assert.AreEqual(NameDecision.DiscClip, clip.Decision);
        Assert.AreEqual(NameKind.Unknown, clip.Kind);
        Assert.AreEqual("Путешествие", clip.Titles.Single().Text);
        Assert.AreEqual(NameSource.Disc, clip.Titles.Single().Source);
        Assert.AreEqual(2024, clip.Year);
        Assert.AreEqual(NameDecision.DiscClip, Parse("Маяк.2019.m2ts", EntryKind.Clip).Decision);
        Assert.AreEqual(NameDecision.NoMainPlaylist, Parse(folder, EntryKind.BluRay).Decision);
        var movie = Parse(folder, EntryKind.BluRay, hasMainPlaylist: true);
        Assert.AreEqual(NameDecision.MainPlaylist, movie.Decision);
        Assert.AreEqual(NameKind.Movie, movie.Kind);
        Assert.AreEqual("Путешествие", movie.Titles.Single().Text);
        Assert.AreEqual(2024, movie.Year);
        Assert.AreEqual(NameDecision.MainPlaylist, Parse("", EntryKind.BluRay, folder, true).Decision);
        Assert.AreEqual(NameDecision.MissingTitle, Parse("", EntryKind.BluRay, "BDMV", true).Decision);
        Assert.AreEqual(NameDecision.SeriesDisc, Parse("Орбита.S01.2020", EntryKind.BluRay, hasMainPlaylist: true).Decision);
        Assert.AreEqual(NameKind.Unknown, Parse("Путешествие", EntryKind.BluRay, hasMainPlaylist: true).Kind);
        Assert.AreEqual(NameKind.Movie, Parse(folder + "/Путешествие.2024.mkv").Kind);
    }

    [TestMethod]
    public void StaysWithinSelectedRootAndBoundsInput()
    {
        Assert.AreEqual(NameDecision.MissingTitle, Parse("03.mkv", rootName: "Сезон 2").Decision);
        Assert.AreEqual(NameDecision.InvalidPath, Parse("03.mkv", rootName: "Орбита/Сезон 2").Decision);
        Assert.AreEqual(NameDecision.InvalidPath, Parse("../Маяк.2019.mkv").Decision);
        Assert.AreEqual(NameDecision.InvalidPath, Parse(@"X:\Маяк.2019.mkv").Decision);
        Assert.AreEqual(NameDecision.InvalidPath, Parse("Видео//Маяк.2019.mkv").Decision);
        Assert.AreEqual(NameDecision.InvalidPath, Parse(new string('a', 256) + ".2019.mkv").Decision);
        Assert.AreEqual(NameDecision.InvalidPath, Parse("\ud800.2019.mkv").Decision);
        Assert.AreEqual(NameDecision.InvalidPath, Parse("Маяк.2019.mkv.part").Decision);
        Assert.AreEqual(NameDecision.InvalidPath, Parse("Маяк.2019", EntryKind.Folder).Decision);
    }
}
