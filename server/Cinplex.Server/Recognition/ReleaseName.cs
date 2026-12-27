using System.Globalization;
using System.Text.RegularExpressions;

namespace Cinplex.Server.Recognition;

// Разбор одного имени. До выделения номеров и года сохраняем разделители,
// а распознанные блоки заменяем пробелами, чтобы не склеить соседние слова.
internal static class ReleaseName
{
    internal const string Left = @"(?<![\p{L}\d])";
    internal const string Right = @"(?![\p{L}\d])";
    internal static Regex Rule(string pattern) => new(pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex Spaces = Rule(@"[._\s]+");
    private static readonly Regex DisplaySpaces = Rule(@"(?:\.(?!\s)|[_\s])+");
    private static readonly Regex EmptyBlock = Rule(@"\(\s*\)|\[\s*\]|\{\s*\}");
    private static readonly Regex Id = Rule(Left +
        @"(?<provider>imdb|tmdb|tvdb|kinopoisk|кинопоиск|kp)(?:id)?[ =._:#-]+(?<value>(?:tt)?[0-9]+)" + Right);
    private static readonly Regex Edition = Rule(
        @"\{edition-(?<label>[^{}]+)\}|" + Left +
        @"(?:director['’]?s[ ._-]+cut|(?:extended|unrated|theatrical|final|ultimate|special|collector['’]?s)[ ._-]+(?:cut|edition|version)|" +
        @"(?:режисс[её]рская|расширенная|театральная|прокатная)[ ._-]+версия)" + Right);
    private static readonly Regex DiscNumber = Rule(Left + @"(?:cd|disc|disk)[ ._-]*([1-9][0-9]?)" + Right);
    private static readonly Regex Date = Rule(Left +
        @"(?:[12][0-9]{3}[-._][0-9]{2}[-._][0-9]{2}|[0-9]{2}[-._][0-9]{2}[-._][12][0-9]{3})" + Right);
    private static readonly Regex Pack = Rule(Left + @"[0-9]+[ ._]*[-–—][ ._]*[0-9]+[ ._]+(?:из|of)[ ._]+[0-9]+" + Right);
    private static readonly Regex Tag = Rule(Left + "(?:" +
        @"[0-9]{3,5}\s*[xх×]\s*[0-9]{3,5}|(?:4320|2160|1440|1080|720|576|480)[pi]|[248]k|uhd|full[ ._-]?hd|" +
        @"web[ ._-]?(?:dl(?:rip)?|rip)|blu[ ._-]?ray|(?:bd|dvd|hd)(?:remux|rip)|remux|hdtv|" +
        @"[xh][ ._-]?26[45]|hevc|avc|av1|xvid|10[ ._-]?bit|hdr(?:10[+p]?)?|sdr|dv|dovi|dolby[ ._-]?vision|" +
        @"dts(?:[ ._-]?hd(?:[ ._-]?ma)?|[ ._-]?x)?|(?:dolby[ ._-]?)?(?:truehd|atmos)|dolby[ ._-]?digital(?:[ ._-]?plus)?|" +
        @"(?:dd[+p]?|e?[ ._-]?ac[ ._-]?3|aac|flac)(?:[257][.][01])?|[257][.][01](?:[.][24])?(?:ch)?|" +
        @"dub|mvo|dvo|avo|rus(?:\+eng)?|eng(?:\+rus)?|repack|proper)" + Right);
    private static readonly Regex HybridBeforeTags = Rule(Left + @"(?<year>[0-9]{4})[)\]\s._-]+(?<tag>hybrid)[\s._-]*$");
    private static readonly Regex TailCountry = Rule(Left + @"(?:uk|us|usa|ru|eur|jpn)" + Right);
    private static readonly Regex GroupTail = Rule(
        @"^[\s._\])}]*?(?<marker>-|[._]|\[|от\s+|by\s+)\s*(?<name>[\p{L}][\p{L}\d-]{1,39})\]?\s*$");
    private static readonly Regex ReleaseCredit = Rule(
        @"^[\s._]*(?<prefix>(?:от|by)\s+)?(?<credit>[\p{L}][\p{L}\d_-]{1,39}\s+(?<separator>[-–—/])\s+[\p{L}\d_][\p{L}\d_-]{1,39})\s*$");
    private static readonly Regex Unrated = Rule(Left + @"unrated" + Right);
    private const string GroupPattern = @"(?:grp|group|[\p{L}\d-]+(?:team|group|grp))";
    private static readonly Regex GroupName = Rule("^" + GroupPattern + "$");
    private static readonly Regex GroupBlock = Rule(@"\[(" + GroupPattern + @")\]");
    private static readonly Regex StudioCredit = Rule(
        @"(?:\[(?<name>[^\[\]]+)\]|\((?<name>[^()]+)\)|" + Left + @"(?:от|by)[ ._-]+(?<name>[\p{L}\d ._-]+))\s*$");
    private static readonly Dictionary<string, string> Studios = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LostFilm"] = "LostFilm",
        ["LostFilm TV"] = "LostFilm.TV",
        ["LostFilmTV"] = "LostFilm.TV",
        ["NewStudio"] = "NewStudio",
        ["New Studio"] = "NewStudio",
        ["TVShows"] = "TVShows",
        ["TV Shows"] = "TVShows",
        ["Jaskier"] = "Jaskier",
        ["AlexFilm"] = "AlexFilm",
        ["Alex Film"] = "AlexFilm",
        ["HDRezka"] = "HDRezka",
        ["HDRezka Studio"] = "HDRezka Studio",
        ["BaibaKo"] = "BaibaKo"
    };
    private static readonly Regex ExtraSuffix = Rule(
        @"(?:^|[-._ ]+)(?<extra>trailers?|teaser|featurettes?|extras?|bonus|behind[ ._-]+the[ ._-]+scenes|" +
        @"deleted[ ._-]+scenes|special[ ._-]+features|удал[её]нные[ ._-]+сцены|доп(?:олнительные)?[ ._-]+материалы|" +
        @"трейлер|тизер|бонусы?|о[ ._-]+съ[её]мках|дополнения)[ ._]*$");
    private static readonly Regex Year = Rule(Left + @"(?:18|19|20)[0-9]{2}" + Right);
    private static readonly Regex Ordinal = Rule(@"^\s*[0-9]{1,2}\.\s+(?=\p{L}|[0-9]{1,4}[ ._]+\(?[12][0-9]{3})");
    private static readonly Regex Pair = Rule(@"^(.+?)(?:\s+[-–—=]\s+(.+)|\s*[\[(]([^()\[\]]+)[\])])$");
    private static readonly Regex Country = Rule(@"^(?:us|usa|uk|ru|ca|au|de|fr|jp|сша|рф|россия|япония|англия)$");
    private static readonly Regex Part = Rule(
        @"(?:^|\s)(?:(?:part|chapter|часть|глава)\s+)?(?<number>[1-9][0-9]?|II|III|IV|V|VI|VII|VIII|IX|X)$|" +
        @"(?:^|\s)(?:part|chapter|часть|глава)\s+(?<number>one|two|three|four|five|первая|вторая|третья|четвёртая|пятая)$");

    internal static string Clean(string text, bool display = false)
    {
        var separators = display ? DisplaySpaces : Spaces;
        text = separators.Replace(text, " ");
        text = EmptyBlock.Replace(text, " ");
        return separators.Replace(text, " ").Trim(' ', '.', '-', '–', '—', ',');
    }

    internal static bool SafeForLookup(string name) => name.Length is > 0 and <= 512 &&
        !name.Any(char.IsControl) && !name.Contains('\\') && !name.Contains("://") &&
        !name.StartsWith('/') && !name.Contains(":/");

    internal static bool IsYear(string value) =>
        value.Length == 4 && int.TryParse(value, out var year) && year is >= 1888 and <= 2028;

    internal static NamePart Parse(string text, NameSource source, bool inSeason = false, bool knownYear = false)
    {
        var part = new NamePart(source);
        if (!Balanced(text))
            part.Problem = NameDecision.AmbiguousTitle;

        text = Id.Replace(text, m =>
        {
            var provider = m.Groups["provider"].Value.ToLowerInvariant();
            if (provider is "kp" or "кинопоиск")
                provider = "kinopoisk";
            var value = m.Groups["value"].Value.ToLowerInvariant();
            if (value.StartsWith("tt", StringComparison.Ordinal))
            {
                if (provider != "imdb")
                    part.Problem ??= NameDecision.AmbiguousRelease;
                value = value[2..];
            }
            if (value.Length > 12 || value.TrimStart('0').Length == 0)
                part.Problem ??= NameDecision.AmbiguousRelease;
            part.Ids.Add(new(provider, provider == "imdb" ? "tt" + value : value));
            return " ";
        });
        text = Edition.Replace(text, m =>
        {
            var label = Clean(m.Groups["label"].Success ? m.Groups["label"].Value : m.Value);
            if (label.Length == 0 || part.Edition != null && !SameEdition(part.Edition, label))
                part.Problem ??= NameDecision.ConflictingEdition;
            part.Edition = label;
            return " ";
        });
        text = DiscNumber.Replace(text, m =>
        {
            if (part.DiscNumber != null)
                part.Problem ??= NameDecision.AmbiguousRelease;
            part.DiscNumber = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return " ";
        });
        if (source == NameSource.Folder)
            text = Pack.Replace(text, " ");
        else if (Pack.IsMatch(text))
            part.Problem ??= NameDecision.InvalidNumbering;
        text = Date.Replace(text, m =>
        {
            var date = m.Value.Replace('_', '-').Replace('.', '-');
            if (part.Date != null || !DateOnly.TryParseExact(date, ["yyyy-MM-dd", "dd-MM-yyyy"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                part.Problem ??= NameDecision.InvalidDate;
            else
                part.Date = parsed;
            return " ";
        });
        text = RemoveTags(text, part);
        // Самостоятельная пометка издания возможна с обеих сторон года.
        // Оставляем в покое фильм «Unrated» и слова внутри названия.
        text = Unrated.Replace(text, m =>
        {
            var before = Clean(text[..m.Index]);
            var after = Clean(text[(m.Index + m.Length)..]).Trim('(', ')', '[', ']');
            if (!before.Any(char.IsLetterOrDigit) || !(IsYear(after) ||
                after.Length == 0 && Year.Matches(before).Any(y => IsYear(y.Value) && y.Index > 0)))
                return m.Value;
            if (part.Edition != null && !SameEdition(part.Edition, m.Value))
                part.Problem ??= NameDecision.ConflictingEdition;
            part.Edition = m.Value;
            return " ";
        });
        text = RemoveExtra(text, part);
        var (title, tail) = EpisodeNumbers.Split(text, part, inSeason);
        if (source == NameSource.Folder && part.Season.HasValue)
            part.Source = NameSource.SeasonFolder;

        if (tail != null)
        {
            var label = Clean(RemoveYear(tail, part, afterNumber: true), display: true);
            // В «Орбита (Сезон 2, 1–10 из 10)» и «Орбита [S02E03] Возвращение»
            // разрез попал внутрь скобок. Скобки самого названия не трогаем.
            title = title.TrimEnd();
            if (title.EndsWith('(') && label.StartsWith(')') || title.EndsWith('[') && label.StartsWith(']'))
            {
                title = title[..^1];
                label = Clean(label[1..], display: true);
            }
            // Домен может быть единственной подписью после номера даже без тегов.
            if (part.Episodes.Length > 0 && KnownStudio(label) is { } domain && domain.EndsWith(".TV", StringComparison.Ordinal))
                part.ReleaseGroup = domain;
            else if (label.Length > 0)
                part.EpisodeTitle = label;
        }

        if (!part.HasNumbers && (knownYear || Year.Matches(title).Any(m => IsYear(m.Value))))
            title = Ordinal.Replace(title, "");
        title = RemoveYear(title, part, afterNumber: false);
        title = Clean(title, display: true);
        if (part.Year.HasValue)
            title = RemoveExtra(title, part).Trim();
        part.Titles = ReadTitles(title, part.Source);
        return part;
    }

    private static string RemoveExtra(string text, NamePart part) => ExtraSuffix.Replace(text, m =>
    {
        part.Extra = Clean(m.Groups["extra"].Value);
        return " ";
    });

    private static bool Balanced(string text)
    {
        var expected = new Stack<char>();
        foreach (var c in text)
        {
            if (c is '(' or '[' or '{')
                expected.Push(c switch { '(' => ')', '[' => ']', _ => '}' });
            else if (c is ')' or ']' or '}' && (!expected.TryPop(out char close) || c != close))
                return false;
        }
        return expected.Count == 0;
    }

    internal static bool SameEdition(string a, string b) =>
        a.Replace("'", "").Replace("’", "").Equals(b.Replace("'", "").Replace("’", ""), StringComparison.OrdinalIgnoreCase);

    private static string? KnownStudio(string value) => Studios.GetValueOrDefault(Clean(value.Replace('-', ' ')));

    private static string RemoveTags(string text, NamePart part)
    {
        // Без технических пометок требуем явную подпись в конце имени.
        // Само слово, например Jaskier, может быть названием серии.
        text = StudioCredit.Replace(text, m =>
        {
            if (KnownStudio(m.Groups["name"].Value) is not { } studio)
                return m.Value;
            part.ReleaseGroup = studio;
            return " ";
        });
        text = GroupBlock.Replace(text, m =>
        {
            part.ReleaseGroup = m.Groups[1].Value;
            return " ";
        });
        var tags = Tag.Matches(text);
        if (tags.Count == 0)
            return text;

        var last = tags[^1];
        int end = last.Index + last.Length;
        var tail = text[end..];
        var credit = ReleaseCredit.Match(tail);
        var group = GroupTail.Match(tail);
        var name = group.Groups["name"].Value;
        var marker = group.Groups["marker"];
        // После одной точки не отбрасываем произвольное слово. Служебные
        // признаки (включая оборванный S01E) должны дойти до своих правил.
        var suffix = tail.TrimStart(']', ')', '}');
        if (KnownStudio(suffix) is { } studio)
        {
            part.ReleaseGroup = studio;
            text = text[..^suffix.Length];
        }
        else if (credit.Success && (credit.Groups["prefix"].Success ||
            part.Source == NameSource.Container && credit.Groups["separator"].Value == "/") &&
            !EpisodeNumbers.HasMarker(tail) && !ExtraSuffix.IsMatch(tail) && !Year.IsMatch(tail))
        {
            part.ReleaseGroup = credit.Groups["credit"].Value;
            text = text[..end];
        }
        else if (group.Success && !TailCountry.IsMatch(name) && !ExtraSuffix.IsMatch(name) && !EpisodeNumbers.HasMarker(name) &&
            (marker.Value is not ("." or "_") || GroupName.IsMatch(name)))
        {
            part.ReleaseGroup = name;
            text = text[..(end + marker.Index)];
        }

        var chars = text.ToCharArray();
        // Hybrid может быть названием фильма или серии. Пометка релиза стоит
        // между годом и началом технического блока.
        var hybrid = HybridBeforeTags.Match(text[..tags[0].Index]);
        if (hybrid.Success && IsYear(hybrid.Groups["year"].Value) && text[..hybrid.Index].Any(char.IsLetterOrDigit))
        {
            var tag = hybrid.Groups["tag"];
            part.Tags.Add(tag.Value);
            chars.AsSpan(tag.Index, tag.Length).Fill(' ');
        }
        // Страна в самом названии (например, The Office UK) значима.
        foreach (var tag in tags.Concat(TailCountry.Matches(text, tags[0].Index)).OrderBy(t => t.Index))
        {
            part.Tags.Add(tag.Value);
            chars.AsSpan(tag.Index, tag.Length).Fill(' ');
            if (tag.Index > 0 && chars[tag.Index - 1] == '-')
                chars[tag.Index - 1] = ' ';
        }
        return new string(chars);
    }

    private static string RemoveYear(string text, NamePart part, bool afterNumber)
    {
        var years = Year.Matches(text).Where(m => IsYear(m.Value) &&
            (afterNumber || Clean(text[..m.Index]).Any(char.IsLetterOrDigit))).ToArray();
        if (years.Length == 0)
            return text;
        var last = years[^1];
        var suffix = text[(last.Index + last.Length)..];
        if (years.Length > 1 || !afterNumber && Clean(suffix).Trim(')', ']', '}').Length > 0)
        {
            part.Problem ??= NameDecision.AmbiguousYear;
            return text;
        }
        var year = int.Parse(last.Value, CultureInfo.InvariantCulture);
        if (afterNumber)
            part.EpisodeYear = year;
        else
            part.Year = year;
        return text[..last.Index] + " " + suffix;
    }

    private static NameTitle[] ReadTitles(string title, NameSource source)
    {
        if (!title.Any(char.IsLetterOrDigit))
            return [];
        var match = Pair.Match(title);
        if (match.Success)
        {
            var left = new NameTitle(Clean(match.Groups[1].Value, display: true), source);
            var right = new NameTitle(Clean(match.Groups[2].Value + match.Groups[3].Value, display: true), source);
            if (AreAlternates(left, right))
                return [left, right];
        }
        return [new(title, source)];
    }

    internal static bool AreAlternates(NameTitle a, NameTitle b) =>
        a.Script != TitleScript.Other && b.Script != TitleScript.Other && a.Script != b.Script &&
        !Country.IsMatch(a.Text) && !Country.IsMatch(b.Text);

    // Пара названий не должна превращать продолжение в ещё один вариант
    // первого фильма даже при совпадающем годе в папке и файле.
    internal static string PartNumber(string title) =>
        Part.Match(title).Groups["number"].Value.ToLowerInvariant() switch
        {
            "one" or "первая" => "1",
            "ii" or "two" or "вторая" => "2",
            "iii" or "three" or "третья" => "3",
            "iv" or "four" or "четвёртая" => "4",
            "v" or "five" or "пятая" => "5",
            "vi" => "6",
            "vii" => "7",
            "viii" => "8",
            "ix" => "9",
            "x" => "10",
            var value => value
        };
}
