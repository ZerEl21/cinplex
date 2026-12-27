using System.Text.RegularExpressions;
using Cinplex.Server.Probe;

namespace Cinplex.Server.Recognition;

internal static partial class VideoNameParser
{
    internal static VideoName WithContainer(VideoName path, string relative, EmbeddedInfo info)
    {
        var tag = new NamePart(NameSource.Container);
        try
        {
            if (info.Title is { Length: > 0 and <= 512 } value)
                tag = ReleaseName.Parse(value.Normalize(), NameSource.Container);
            tag.ContainerTitle = info.Title;
            tag.Cover = info.Cover;
            tag.CoverIndex = info.Selected;
            if (path.Decision is NameDecision.DiscClip or NameDecision.ServiceName or NameDecision.InvalidPath
                or NameDecision.ExtraNeedsOwner or NameDecision.RuleTimeout)
                return Ignore("PathExcludesMovie");
            if (info.Title == null)
                return Ignore("NoTitle");

            if (tag.Extra != null || tag.Titles.Any(t => Sample.IsMatch(t.Text)))
                return new(NameDecision.ConflictingType, [.. path.Evidence, tag]);
            if (tag.Problem != null || tag.Titles.Any(t => ServiceNames.Contains(t.Text) ||
                path.Kind != NameKind.Episode && !ReleaseName.SafeForLookup(t.Text)))
                return Ignore("UnusableTitle");
            if (tag.HasNumbers && path.Kind == NameKind.Movie)
                return new(NameDecision.ConflictingType, [.. path.Evidence, tag]);

            var parts = path.Evidence.ToArray();
            if (parts.Length == 0)
                return Ignore("InvalidPath");
            var file = parts[0];
            // Номер в начале короткого имени снимаем только после обнаружения года.
            if (tag.Year.HasValue && !file.HasNumbers && file.Year == null)
                parts[0] = file = ReleaseName.Parse(Path.GetFileNameWithoutExtension(relative).Normalize(),
                    NameSource.File, knownYear: true);

            if (file.Titles is [var single] && single.Text.All(char.IsAsciiDigit) &&
                (single.Text.StartsWith('0') || single.Text.Length > 4) &&
                !file.HasNumbers && file.Year == null && file.Ids.Count == 0 && tag.Titles.Length > 0)
                file.Ignored = "NumericFileName";

            bool shared = tag.Titles.Any(t => path.Titles.Any(p => t.Key == p.Key));
            if (!tag.HasNumbers && !shared && path.Titles.Length != 0 && tag.Titles.Length != 0)
            {
                // У эпизодов в title часто стоит только собственное имя серии.
                if (path.Kind == NameKind.Episode)
                    return Ignore("PossibleEpisodeTitle");
                // Разные переводы и пунктуация допустимы даже на одном языке.
                // Для объединения по двум именам по-прежнему нужны признаки
                // перевода. Год, номер части и ID проверяем независимо от имени.
                var unconfirmed = tag.Year == null && tag.Titles.Length == 1 && file.Ignored == null &&
                    !tag.Ids.Intersect(file.Ids).Any();
                if (path.Decision is NameDecision.TitleAndYear or NameDecision.MissingYear &&
                    file.Ignored == null && tag.Titles.All(t => t.Text.Any(char.IsLetter)) &&
                    path.Titles.Concat(tag.Titles).Select(t => ReleaseName.PartNumber(t.Key)).Distinct().Count() == 1)
                {
                    tag.SearchOnly = unconfirmed || path.Titles.Length > 1 || tag.Titles.Length > 1 ||
                        !ReleaseName.AreAlternates(path.Titles[0], tag.Titles[0]);
                }
                else if (unconfirmed)
                    return Ignore("UnconfirmedAlias");
            }
            return Decide([.. parts, tag]);
        }
        catch (Exception error) when (error is RegexMatchTimeoutException or ArgumentException)
        {
            return Ignore("InvalidTitle");
        }

        VideoName Ignore(string reason)
        {
            tag.Ignored = reason;
            tag.Cover = info.Cover;
            tag.CoverIndex = info.Selected;
            return new(path.Decision, [.. path.Evidence, tag]);
        }
    }
}
