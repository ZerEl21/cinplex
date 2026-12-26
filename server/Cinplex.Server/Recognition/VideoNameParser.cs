using System.Text.RegularExpressions;
using Cinplex.Server.Library;

namespace Cinplex.Server.Recognition;

internal static partial class VideoNameParser
{
    private static readonly HashSet<string> ServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Видео", "Фильмы", "Сериалы", "Загрузки", "Архив", "Downloads", "Video", "Videos",
        "Movies", "Films", "TV", "TV Shows", "Series", "BDMV", "STREAM", "CERTIFICATE", "PLAYLIST", "BACKUP"
    };

    private static readonly Regex Sample = ReleaseName.Rule(ReleaseName.Left + "(?:sample|сэмпл|семпл)" + ReleaseName.Right);
    private static readonly Regex ExtraFolder = ReleaseName.Rule(
        @"^(?:extras?|featurettes?|trailers?|bonuses|bonus|behind the scenes|deleted scenes|interviews?|special features|" +
        @"дополнения|доп(?:олнительные)? материалы|бонусы?|трейлеры|о съ[её]мках|удал[её]нные сцены|интервью)$");
    private static readonly Regex Specials = ReleaseName.Rule(@"^(?:specials|спецвыпуски)$");

    // rootName — только имя самого выбранного корня. У корневого диска
    // RelativePath пуст. Признак выбора передаёт вызывающий код по DiscDetails.Main.
    internal static VideoName Parse(string relativePath, EntryKind kind = EntryKind.Video,
        string? rootName = null, bool hasMainPlaylist = false, string[]? discNames = null)
    {
        if (relativePath.Length > 32767 || rootName is { Length: > 255 } || kind == EntryKind.Folder ||
            relativePath.Length == 0 && kind != EntryKind.BluRay)
            return new(NameDecision.InvalidPath);

        var segments = relativePath.Length == 0 ? [] : relativePath.Split(['/', '\\']);
        if (rootName != null)
            segments = [rootName, .. segments];
        if (segments.Length == 0 || segments.Any(s => s.Length > 255 || string.IsNullOrWhiteSpace(s) ||
            s is "." or ".." || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return new(NameDecision.InvalidPath);

        try
        {
            var name = ReadPath(segments, kind, hasMainPlaylist);
            if (name.Decision == NameDecision.MainPlaylist && discNames is { Length: > 0 })
                return ExpandDiscTitle(name, discNames);
            return name;
        }
        catch (RegexMatchTimeoutException)
        {
            return new(NameDecision.RuleTimeout);
        }
        catch (ArgumentException) // Некорректная последовательность UTF-16 при нормализации.
        {
            return new(NameDecision.InvalidPath);
        }
    }

    // XML может подтвердить сокращение первого слова. Сохраняем год, пометки
    // и исходное написание в журнале. Два разных раскрытия не дают ответа.
    private static VideoName ExpandDiscTitle(VideoName name, string[] labels)
    {
        if (name.Titles is not [var title] || title.Key.Length < 5 || title.Key[1] != ' ' ||
            !char.IsLetter(title.Key[0]) || title.Key[2..].Count(char.IsLetter) < 3)
            return name;
        NameTitle? expanded = null;
        foreach (var label in labels)
        {
            if (label.Length > 255 || label.IndexOfAny(['/', '\\', ':', '<', '>', '|']) >= 0)
                continue;
            var candidate = new NameTitle(ReleaseName.Clean(label), NameSource.DiscXml);
            if (candidate.Key == title.Key)
                return name;
            var end = candidate.Key.IndexOf(' ');
            if (end < 2 || candidate.Key[0] != title.Key[0] || !candidate.Key[..end].All(char.IsLetter) ||
                candidate.Key[end..] != title.Key[1..])
                continue;
            if (expanded != null && expanded.Key != candidate.Key)
                return name;
            // У разных языков диска одна подпись может быть продублирована прописными.
            if (expanded == null || !expanded.Text.Any(char.IsLower) && candidate.Text.Any(char.IsLower))
                expanded = candidate;
        }
        if (expanded == null)
            return name;
        var disc = name.Evidence[0];
        disc.AbbreviatedTitle = title.Text;
        disc.Titles = [expanded];
        return new(name.Decision, disc);
    }

    private static VideoName ReadPath(string[] segments, EntryKind kind, bool hasMainPlaylist)
    {
        int index = segments.Length - 1;
        var bdmv = Array.FindIndex(segments, s => s.Equals("BDMV", StringComparison.OrdinalIgnoreCase));
        if (kind == EntryKind.Clip || bdmv >= 0 && bdmv < index)
        {
            if (bdmv <= 0 || ServiceNames.Contains(segments[bdmv - 1]))
                return new(NameDecision.DiscClip);
            return new(NameDecision.DiscClip, ReleaseName.Parse(segments[bdmv - 1].Normalize(), NameSource.Disc));
        }
        if (segments.Any(s => s.Equals("CERTIFICATE", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("sample", StringComparison.OrdinalIgnoreCase)))
            return new(NameDecision.ServiceName);

        if (kind == EntryKind.BluRay)
        {
            if (bdmv == index)
                index--;
            if (index < 0 || ServiceNames.Contains(segments[index]))
                return new(NameDecision.MissingTitle);
            var disc = ReleaseName.Parse(segments[index].Normalize(), NameSource.Disc);
            if (!hasMainPlaylist)
                return new(NameDecision.NoMainPlaylist, disc);
            if (disc.HasNumbers)
                return new(NameDecision.SeriesDisc, disc);
            return Decide([disc]);
        }

        if (!MediaScanner.IsVideo(segments[index]))
            return new(NameDecision.InvalidPath);
        var stem = Path.GetFileNameWithoutExtension(segments[index--]).Normalize();
        if (Sample.IsMatch(stem))
            return new(NameDecision.ServiceName);

        var parents = new List<NamePart>();
        bool inSeason = false;
        // Максимум папка дополнений, сезон и название над ним.
        while (index >= 0 && parents.Count < 3)
        {
            var name = segments[index--].Normalize();
            var clean = ReleaseName.Clean(name);
            if (ServiceNames.Contains(clean))
                break;
            if (ExtraFolder.IsMatch(clean))
            {
                parents.Add(new(NameSource.Folder) { Extra = clean });
                continue;
            }

            var folder = Specials.IsMatch(clean) ? new NamePart(NameSource.SeasonFolder) { Season = 0 }
                : ReleaseName.Parse(name, NameSource.Folder);
            parents.Add(folder);
            if (!folder.Season.HasValue)
                break;
            inSeason = true;
            if (folder.Titles.Length > 0)
                break;
        }

        var file = ReleaseName.Parse(stem, NameSource.File, inSeason);
        // Внутри Extras бывают дополнительные уровни, например папки интервью.
        if (!parents.Any(p => p.Extra != null))
        {
            for (; index >= 0; index--)
            {
                var name = ReleaseName.Clean(segments[index].Normalize());
                if (!ExtraFolder.IsMatch(name))
                    continue;
                // Внутренние папки описывают бонус, а не его владельца.
                parents.Clear();
                parents.Add(new(NameSource.Folder) { Extra = name });
                if (index > 0 && !ServiceNames.Contains(ReleaseName.Clean(segments[index - 1])))
                    parents.Add(ReleaseName.Parse(segments[index - 1].Normalize(), NameSource.Folder));
                break;
            }
        }
        // Произвольная папка может содержать много разных фильмов и сериалов.
        // Учитываем её как имя только при наличии связи или явных указаний.
        if (parents is [var parent] && !parent.HasNumbers &&
            parent.Year == null && parent.Ids.Count == 0 && parent.Extra == null && parent.Problem == null &&
            file.Titles.Length > 0 && !file.Titles.Any(f => parent.Titles.Any(p => p.Key == f.Key)))
            parents.Clear();
        return Decide([file, .. parents]);
    }

    private static VideoName Decide(NamePart[] parts)
    {
        var result = new VideoName(NameDecision.TitleAndYear, parts);
        parts = result.Used.ToArray();
        var item = parts[0];
        var titles = result.Titles;
        var problem = parts.Select(p => p.Problem).FirstOrDefault(p => p != null);
        var decision = problem ?? CheckContext();
        return result with { Decision = decision };

        NameDecision CheckContext()
        {
            if (result.Extra != null && !(item.Extra == null && item.Season == 0 && item.Episodes.Length > 0))
                return NameDecision.ExtraNeedsOwner;
            if (parts.SelectMany(p => p.Ids).GroupBy(id => id.Provider).Any(g => g.Distinct().Count() > 1))
                return NameDecision.ConflictingId;
            if (parts.Any(p => p.Season.HasValue && p.Season != result.Season))
                return NameDecision.ConflictingSeason;
            if (parts.Any(p => p.Episodes.Length > 0 && !p.Episodes.SequenceEqual(result.Episodes)))
                return NameDecision.ConflictingEpisodes;
            if (parts.Any(p => p.Year.HasValue && p.Year != result.Year))
                return NameDecision.ConflictingYear;
            if (parts.Any(p => p.Edition != null && !ReleaseName.SameEdition(p.Edition, result.Edition!)))
                return NameDecision.ConflictingEdition;

            if (titles.Length == 0)
                return NameDecision.MissingTitle;
            if (titles.Any(t => ServiceNames.Contains(t.Text) || Sample.IsMatch(t.Text)))
                return NameDecision.ServiceName;
            if (titles.Any(t => !t.Text.Any(char.IsLetter) &&
                (!t.Text.All(char.IsAsciiDigit) || t.Text.Length > 4 || t.Text.StartsWith('0'))))
                return NameDecision.AmbiguousTitle;
            if (titles.Length > 2 || titles.Length == 2 && !ReleaseName.AreAlternates(titles[0], titles[1]))
                return NameDecision.ConflictingTitle;
            if (titles.Length == 2 && ReleaseName.PartNumber(titles[0].Key) != ReleaseName.PartNumber(titles[1].Key))
                return NameDecision.ConflictingTitle;
            // Две разные письменности сами по себе не доказывают перевод.
            if (titles.Length == 2 && !parts.Any(p => p.Titles.Length == 2) &&
                !parts.Any(p => p.Source == NameSource.Container && p.Titles.Length > 0 && p.Year.HasValue &&
                    item.Titles.Length > 0) &&
                !parts.Skip(1).Any(p => p.Year.HasValue && p.Year == item.Year ||
                    p.Season.HasValue && p.Season == item.Season || p.Ids.Intersect(item.Ids).Any()))
                return NameDecision.AmbiguousTitle;

            if (parts.Any(p => p.HasNumbers))
            {
                if (result.Season == null)
                    return NameDecision.MissingSeason;
                if (item.Episodes.Length == 0 && !parts.Any(p => p.Source == NameSource.Container && p.Episodes.Length > 0))
                    return NameDecision.MissingEpisode;
                return NameDecision.NumberedEpisode;
            }
            if (item.Titles.Length == 0 && !parts.Any(p => p.Source == NameSource.Container && p.Titles.Length > 0))
                return NameDecision.MissingTitle;
            if (result.Year == null)
                return NameDecision.MissingYear;
            return item.Source == NameSource.Disc ? NameDecision.MainPlaylist : NameDecision.TitleAndYear;
        }
    }
}
