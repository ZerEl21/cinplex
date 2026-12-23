using System.Text.RegularExpressions;
using static Cinplex.Server.Recognition.ReleaseName;

namespace Cinplex.Server.Recognition;

internal static class EpisodeNumbers
{
    private const int MaxEpisodes = 100;
    private const string Gap = @"[ ._-]*";
    private const string Season = @"(?<season>[0-9]+)";
    private const string Episode = @"(?<episode>[0-9]+)";
    private static readonly Regex Marker = Rule(Left + "(?:" +
        "s" + Season + Gap + "e" + Gap + Episode + "|" +
        Season + "[xх]" + Episode + "|" +
        "(?:s|season|сезон)" + Gap + Season + "|" + Season + Gap + "(?:сезон|season)|" +
        "(?:e|ep|episodes?|сери[яи]|эпизоды?)" + Gap + Episode + "|" + Episode + Gap + "(?:серия|эпизод)" +
        @")(?=[exх][0-9]|[^\p{L}\d]|$)");
    private static readonly Regex PostfixList = Rule(Left +
        @"([0-9]+(?:[ ._]*[-–—,+&][ ._]*[0-9]+)+)[ ._]*(?:серии|серий|эпизоды|эпизодов)" + Right);
    private static readonly Regex BrokenMarker = Rule(Left + @"(?:s[0-9]+[ ._-]*e|e[0-9]|[0-9]+[xх][0-9]|s[0-9])");
    private static readonly Regex Implicit = Rule(@"^\s*" + Episode + Right);

    // E01E03 и E01-E03 различаются именно разделителем. Не поглощаем
    // год после номера или дефис перед названием серии.
    private static readonly Regex Next = Rule(
        @"\G(?:[ ._]*(?:(?<range>[-–—])|[,+&])[ ._]*(?:s" + Season + @"[ ._]*e|" + Season + @"[xх]|e|x|х)?|" +
        @"[ ._]*(?:s" + Season + @"[ ._]*e|e|x|х))" + Episode);
    private static readonly Regex Dangling = Rule(
        @"^(?:[ ._]*(?:[-–—,+&][ ._]*)?(?:e|s[0-9]+e)(?:[0-9]|$)|[ ._]*[,+&]|[ ._]*[-–—][ ._]*[-–—][ ._]*[0-9])");

    internal static bool HasMarker(string text) => Marker.IsMatch(text) || BrokenMarker.IsMatch(text);

    internal static (string Title, string? EpisodeTitle) Split(string text, NamePart part, bool inSeason)
    {
        text = PostfixList.Replace(text, "серии $1");
        var marker = Marker.Match(text);
        if (!marker.Success && inSeason)
            marker = Implicit.Match(text);

        if (!marker.Success)
        {
            if (BrokenMarker.IsMatch(text))
                part.Problem ??= NameDecision.InvalidNumbering;
            return (text, null);
        }

        var before = text[..marker.Index];
        var end = marker.Index + marker.Length;
        if (marker.Groups["season"].Success)
        {
            if (!ReadNumber(marker, "season", 2, out int season))
                return Invalid();
            part.Season = season;
            if (!marker.Groups["episode"].Success)
            {
                marker = Marker.Match(text, end);
                if (!marker.Success)
                {
                    if (BrokenMarker.IsMatch(text[end..]))
                        return Invalid();
                    return (before, text[end..]);
                }
                if (marker.Groups["season"].Success || Clean(text[end..marker.Index]).Length != 0)
                    return Invalid();
                end = marker.Index + marker.Length;
            }
        }

        if (!ReadNumber(marker, "episode", 3, out int first) || first == 0)
            return Invalid();

        var episodes = new List<int> { first };
        bool previousRange = false;
        while (Next.Match(text, end) is { Success: true } next)
        {
            if (next.Groups["season"].Success &&
                (!ReadNumber(next, "season", 2, out int season) || season != part.Season))
                return Invalid();
            var range = next.Groups["range"].Success;
            if (!ReadNumber(next, "episode", 3, out int last) || last == 0)
            {
                if (range && next.Value.Contains(' ') && !next.Value.Any(char.IsLetter) && IsYear(next.Groups["episode"].Value))
                    break;
                return Invalid();
            }
            if (range && (previousRange || last <= episodes[^1]))
                return Invalid();
            int start = range ? episodes[^1] + 1 : last;
            if (episodes.Count + last - start + 1 > MaxEpisodes)
                return Invalid();
            for (int number = start; number <= last; number++)
            {
                if (episodes.Contains(number))
                    return Invalid();
                episodes.Add(number);
            }
            previousRange = range;
            end = next.Index + next.Length;
        }

        var tail = text[end..];
        if (tail.Length > 0 && char.IsLetterOrDigit(tail[0]) ||
            HasMarker(tail) || Dangling.IsMatch(tail) ||
            tail.Trim() is "-" or "–" or "—")
            return Invalid();
        part.Episodes = episodes.ToArray();
        return (before, tail);

        (string, string?) Invalid()
        {
            part.Problem ??= NameDecision.InvalidNumbering;
            return (before, null);
        }
    }

    private static bool ReadNumber(Match marker, string name, int digits, out int number)
    {
        var value = marker.Groups[name].Value;
        return int.TryParse(value, out number) && value.Length <= digits;
    }
}
