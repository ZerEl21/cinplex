using System.Text.Json.Serialization;

namespace Cinplex.Server.Recognition;

internal enum NameKind { Unknown, Movie, Episode }

internal enum NameDecision
{
    TitleAndYear, NumberedEpisode, MainPlaylist,
    InvalidPath, RuleTimeout, ServiceName, MissingTitle, MissingYear, MissingSeason, MissingEpisode,
    InvalidNumbering, AmbiguousYear, InvalidDate, AmbiguousRelease, AmbiguousTitle,
    ConflictingTitle, ConflictingYear, ConflictingSeason, ConflictingEpisodes, ConflictingEdition, ConflictingId,
    ExtraNeedsOwner, DiscClip, NoMainPlaylist, SeriesDisc, ConflictingType
}

internal enum NameSource { File, Folder, SeasonFolder, Disc, Container, DiscXml }
internal enum TitleScript { Cyrillic, Latin, Other }

internal sealed record NameTitle(string Text, NameSource Source)
{
    internal string Key { get; } = ReleaseName.Clean(Text).ToUpperInvariant().Normalize();
    internal TitleScript Script
    {
        get
        {
            var cyrillic = Text.Any(c => c is >= '\u0400' and <= '\u052f');
            var latin = Text.Any(c => char.IsAsciiLetter(c) || c is >= 'À' and <= 'ž');
            return (cyrillic, latin) switch
            {
                (true, false) => TitleScript.Cyrillic,
                (false, true) => TitleScript.Latin,
                _ => TitleScript.Other
            };
        }
    }
}

internal sealed record IdHint(string Provider, string Value);

// Признаки одной части пути остаются доступны и при отказе. Пометки релиза
// описывают только строку, их нельзя переносить в VideoInfo.
internal sealed class NamePart(NameSource source)
{
    // Снимок для журнала и повторного сопоставления без повторного разбора строки.
    public NameSource Source { get; set; } = source;
    public NameTitle[] Titles { get; set; } = [];
    public int? Year { get; set; }
    public int? Season { get; set; }
    public int[] Episodes { get; set; } = [];
    public string? EpisodeTitle { get; set; }
    public int? EpisodeYear { get; set; }
    public DateOnly? Date { get; set; }
    public string? Edition { get; set; }
    public int? DiscNumber { get; set; }
    public string? Extra { get; set; }
    public string? ReleaseGroup { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<IdHint> Ids { get; set; } = [];
    public NameDecision? Problem { get; set; }
    public string? ContainerTitle { get; set; }
    // Участвует в поиске, но не связывает локальные копии по спорному имени.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SearchOnly { get; set; }
    public string? AbbreviatedTitle { get; set; }
    public string? Cover { get; set; }
    public int? CoverIndex { get; set; }
    public string? Ignored { get; set; }
    internal bool HasNumbers => Season.HasValue || Episodes.Length > 0;
}

internal sealed record VideoName(NameDecision Decision, params NamePart[] Evidence)
{
    internal const int RulesVersion = 9;

    internal NameKind Kind => Decision switch
    {
        NameDecision.TitleAndYear or NameDecision.MainPlaylist => NameKind.Movie,
        NameDecision.NumberedEpisode => NameKind.Episode,
        _ => NameKind.Unknown
    };

    // Сначала файл, затем только относящиеся к нему папки.
    internal IEnumerable<NamePart> Used => Evidence.Where(p => p.Ignored == null);
    internal NameTitle[] Titles { get; } = Evidence.Where(p => p.Ignored == null && !p.SearchOnly)
        .SelectMany(p => p.Titles).DistinctBy(t => t.Key).ToArray();
    internal int? Year => Used.Select(p => p.Year).FirstOrDefault(y => y.HasValue);
    internal int? Season => Used.Select(p => p.Season).FirstOrDefault(s => s.HasValue);
    internal int[] Episodes => Used.FirstOrDefault(p => p.Episodes.Length > 0)?.Episodes ?? [];
    internal string? EpisodeTitle => Used.Select(p => p.EpisodeTitle).FirstOrDefault(t => t != null);
    internal string? Edition => Used.Select(p => p.Edition).FirstOrDefault(e => e != null);
    internal string? Extra => Used.Select(p => p.Extra).FirstOrDefault(e => e != null);

    // У диска разбор доходит до MissingYear только с выбранным основным MPLS.
    // Без года не используем имя для объединения, даже если есть одноимённый MKV.
    internal bool LocalDisc => Decision == NameDecision.MissingYear && Evidence is [{ Source: NameSource.Disc }]
        && Titles.Any(t => t.Text.Any(char.IsLetter));

    // У такого файла будет отдельный внутренний ID для очереди. Без
    // подтверждённого совпадения он по-прежнему виден только в дереве.
    internal bool YearlessFile => Decision == NameDecision.MissingYear &&
        Evidence is [{ Source: NameSource.File }, ..] && Titles.Any(t => t.Text.Any(char.IsLetter)) &&
        Used.All(p => p.Date == null && p.DiscNumber == null);

    internal bool CanShowLocal => LocalDisc || Evidence.Any(p => p.Cover == "Ready") && Titles.Length > 0 &&
        !Evidence.Any(p => p.HasNumbers || p.Extra != null || p.Problem == NameDecision.InvalidNumbering) &&
        Decision is NameDecision.MissingYear or NameDecision.AmbiguousTitle or NameDecision.ConflictingTitle
            or NameDecision.ConflictingYear or NameDecision.ConflictingId or NameDecision.ConflictingEdition
            or NameDecision.AmbiguousYear or NameDecision.TitleAndYear;
}
