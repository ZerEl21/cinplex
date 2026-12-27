using System.Security.Cryptography;
using System.Text;

namespace Cinplex.Server.BluRay;

internal enum ClipExtent { Unknown, Whole, Part, Missing, Outside }

internal sealed record PlayItem(string Clip, byte Stc, uint In, uint Out, byte Connection,
    ClipExtent Extent = ClipExtent.Unknown, uint? ClipStart = null)
{
    internal const int Frequency = 45_000;
    internal long Duration => (long)Out - In;
}

internal enum PlaylistIssue { Invalid, Unreadable, Unsupported, MissingClip, OutsideClip, NoVideo }

internal sealed record Playlist(string Number, PlayItem[] Items, long[] ChapterMarks,
    bool MultiAngle = false, PlaylistIssue? Issue = null)
{
    internal long Duration => Items.Sum(item => item.Duration);
    // Как в MKVToolNix, исключаем из счётчика конечную метку в последних пяти секундах.
    // Сами позиции сохраняем, единственную главу короткого ролика оставляем.
    internal int Chapters => ChapterMarks.Length > 1 && Duration - ChapterMarks[^1] <= 5 * PlayItem.Frequency
        ? ChapterMarks.Length - 1 : ChapterMarks.Length;

    // Номер MPLS, метки глав и наличие CLPI не меняют монтаж.
    internal string TimelineKey()
    {
        var key = new StringBuilder();
        foreach (var item in Items)
            key.Append(FormattableString.Invariant($"{item.Clip}/{item.Stc}/{item.In}/{item.Out}/{item.Connection};"));
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(key.ToString())));
    }

    internal bool HasOverlaps()
    {
        foreach (var group in Items.GroupBy(item => (item.Clip, item.Stc)))
        {
            uint end = 0;
            foreach (var item in group.OrderBy(item => item.In))
            {
                if (item.In < end)
                    return true;
                end = item.Out;
            }
        }
        return false;
    }
}

internal enum SelectionReason { Automatic, Empty, Unavailable, Incomplete, Short, Ambiguous, Repeated, MultiAngle, Limit }

internal sealed record ClipLanguage(bool Audio, string Code);

internal sealed record DiscAnalysis(Playlist[] Playlists, SelectionReason Reason, string? Automatic = null)
{
    public string[]? DiscNames { get; init; }
    public Dictionary<string, Dictionary<int, ClipLanguage>>? Languages { get; init; }

    internal static DiscAnalysis Choose(IEnumerable<Playlist> playlists, bool limited = false)
    {
        var all = playlists.OrderBy(p => p.Issue is not null).ThenByDescending(p => p.Duration)
            .ThenBy(p => p.Number, StringComparer.Ordinal).ToArray();
        if (limited)
            return new(all, SelectionReason.Limit);
        if (all.Length == 0)
            return new(all, SelectionReason.Empty);

        var first = all[0];
        if (first.Issue is not null || all.Any(p => p.Issue is PlaylistIssue.Invalid or PlaylistIssue.Unreadable))
            return new(all, SelectionReason.Incomplete);
        const long minimum = 30L * 60 * PlayItem.Frequency;
        if (first.Duration < minimum)
            return new(all, SelectionReason.Short);
        if (first.HasOverlaps())
            return new(all, SelectionReason.Repeated);
        if (first.MultiAngle)
            return new(all, SelectionReason.MultiAngle);

        // Учитываем и повреждённую длинную версию, чтобы не выбрать вместо неё дополнение.
        var key = first.TimelineKey();
        foreach (var other in all.Skip(1))
        {
            if (other.Duration < minimum && other.Duration * 10 < first.Duration * 7)
                continue;
            if (other.Issue is not null)
                return new(all, SelectionReason.Incomplete);
            if (other.MultiAngle || other.TimelineKey() != key)
                return new(all, SelectionReason.Ambiguous);
        }
        return new(all, SelectionReason.Automatic, first.Number);
    }
}

internal sealed record DiscDetails(DiscAnalysis Analysis, string? ManualNumber, string? ManualKey)
{
    internal Playlist? Main => Analysis.Playlists.FirstOrDefault(p =>
        p.Number == (ManualNumber ?? Analysis.Automatic) && p.Issue is null &&
        (ManualNumber is null || p.TimelineKey() == ManualKey));
}
