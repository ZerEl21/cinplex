using System.Text;
using Cinplex.Server.Metadata;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

internal sealed record TitleHit(CatalogTitle Title, bool Series, string? MatchedName);
internal sealed record EpisodeHit(CatalogTitle Show, int Season, int Number, long EpisodeId,
    string? Name, long? Variant, int? SeasonYear);
internal sealed record FileHit(long Source, long? Directory, long Entry, long? Variant, string Name, string Location, EntryKind Kind)
{
    internal bool Disc => Kind == EntryKind.BluRay;
}
internal sealed record LibraryMatches(List<TitleHit> Titles, List<EpisodeHit> Episodes, List<FileHit> Files)
{
    internal int Count => Titles.Count + Episodes.Count + Files.Count;
}

public sealed partial class LibraryStore
{
    // Только для поиска. Ключи распознавания, исходные имена и сортировку не меняем.
    private static string SearchKey(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.Normalize().ToUpperInvariant().Replace('Ё', 'Е').EnumerateRunes())
        {
            if (rune.IsBmp && Rune.IsLetterOrDigit(rune))
                result.Append((char)rune.Value);
            else if (Rune.IsLetterOrDigit(rune))
                result.Append(rune.ToString());
            else if (result.Length > 0 && result[^1] != ' ')
                result.Append(' ');
        }
        return result.ToString().TrimEnd();
    }

    internal LibraryMatches Search(string query)
    {
        var key = SearchKey(query);
        if (key.Length == 0)
            return new([], [], []);

        var words = key.Split(' ').Distinct().ToArray();
        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var now = DateTime.UtcNow.Ticks;
        var titles = new List<TitleHit>();
        var shows = new Dictionary<long, (CatalogTitle Title, string[] Remaining)>();
        foreach (var series in new[] { false, true })
        {
            var names = new Dictionary<long, string[]>();
            foreach (var title in ReadTitles(command, series, null, now, names))
            {
                var keys = names[title.Id].Select(SearchKey).ToArray();
                var remaining = words.Where(w => title.Year?.ToString() != w && !keys.Any(k => k.Contains(w))).ToArray();
                if (remaining.Length == 0)
                {
                    var visible = SearchKey($"{title.Name} {title.Alternate} {title.Year}");
                    var other = Array.FindIndex(keys, k => words.Any(w => !visible.Contains(w) && k.Contains(w)));
                    titles.Add(new(title, series, other < 0 ? null : names[title.Id][other]));
                }
                // Совпадение только по сериалу не добавляет все его эпизоды.
                // Запрос может независимо совпасть с собственным именем серии.
                if (series)
                    shows.Add(title.Id, (title, remaining.Length == 0 ? words : remaining));
            }
        }

        var episodes = shows.Count == 0 ? [] : SearchEpisodes(command, shows, now);
        var files = SearchFiles(command, words);
        transaction.Commit();
        return new(titles.OrderByDescending(t => SearchKey(t.Title.Name) == key)
                .ThenBy(t => t.Title.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(t => t.Title.Year).ThenBy(t => t.Title.Id).ToList(),
            episodes.OrderBy(e => e.Show.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.Show.Id).ThenBy(e => e.Season).ThenBy(e => e.Number).ToList(),
            files.OrderByDescending(f => SearchKey(f.Name) == key)
                .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(f => f.Location, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Entry).ToList());
    }

    private static List<EpisodeHit> SearchEpisodes(SqliteCommand command,
        Dictionary<long, (CatalogTitle Title, string[] Remaining)> shows, long now)
    {
        var years = new Dictionary<(long, int), int?>();
        var matched = ReadBoundEpisodes(command, null, now, (id, season) => years[(id, season.Number)] = season.StartYear);
        command.CommandText = """
            SELECT t.id, ep.season_no, ep.episode_no, ep.name, e.id, ep.id, c.variant_id, c.ordinal

            """ + VisibleLinks + "WHERE c.role = 'Episode' ORDER BY c.ordinal";
        using var rows = command.ExecuteReader();
        var local = new List<(long Show, int Season, int Number, string? Name, EpisodeKey Key)>();
        while (rows.Read())
            if (shows.ContainsKey(rows.GetInt64(0)))
                local.Add((rows.GetInt64(0), rows.GetInt32(1), rows.GetInt32(2), rows.IsDBNull(3) ? null : rows.GetString(3),
                    new(rows.GetInt64(4), rows.GetInt64(5), rows.GetInt64(6), rows.GetInt32(7))));

        var results = new List<EpisodeHit>();
        var blocks = new HashSet<(long Show, int Season, int First)>();
        foreach (var group in local.GroupBy(e => e.Key.Episode))
        {
            var first = group.First();
            var (show, words) = shows[first.Show];
            var hit = CommonEpisode(group.Select(e => e.Key), matched);
            var year = years.GetValueOrDefault((show.Id, first.Season));
            var number = $"S{first.Season:D2}E{first.Number:D2}";
            var key = SearchKey($"{first.Name} {hit?.Name} {hit?.Alias} {year} {number}");
            if (!words.All(w => key.Contains(w)))
                continue;
            // По общему названию показываем блок один раз. По S/E можно
            // по-прежнему выбрать любой из его локальных номеров.
            if (hit?.Block is [var start, ..] && !blocks.Add((show.Id, first.Season, start)))
                continue;
            var variants = group.Select(e => e.Key.Variant).Distinct().Take(2).ToArray();
            results.Add(new(show, first.Season, first.Number, group.Key,
                EpisodeTitle(first.Name, hit),
                variants.Length == 1 ? variants[0] : null, year));
        }
        return results;
    }

    private static List<FileHit> SearchFiles(SqliteCommand command, string[] words)
    {
        // Не требуем результата распознавания или ffprobe. У полного клипа
        // конечный вариант тот же, что в Browse и у основного плейлиста.
        command.CommandText = """
            SELECT f.id, f.path, p.id, e.id, e.relative_path, e.kind, COALESCE(v.redirect_id, l.variant_id)
            FROM media_entries e JOIN media_folders f ON e.source_id = f.id AND f.enabled
            LEFT JOIN media_entries p ON p.source_id = f.id AND p.path_key = e.parent_key
            LEFT JOIN asset_locations l ON l.entry_id = e.id
            LEFT JOIN video_variants v ON v.id = l.variant_id
            WHERE e.present AND e.kind IN ('Video', 'Clip', 'BluRay')
            """;
        using var rows = command.ExecuteReader();
        var results = new List<FileHit>();
        while (rows.Read())
        {
            var relative = rows.GetString(4);
            var name = Path.GetFileName(relative.Length == 0 ? rows.GetString(1) : relative);
            var key = SearchKey(name);
            if (!words.All(w => key.Contains(w)))
                continue;
            var kind = Enum.Parse<EntryKind>(rows.GetString(5));
            var id = rows.GetInt64(3);
            var path = Path.Combine(Path.GetFileName(rows.GetString(1)), relative);
            results.Add(new(rows.GetInt64(0), kind == EntryKind.BluRay ? id : rows.IsDBNull(2) ? null : rows.GetInt64(2),
                id, rows.IsDBNull(6) ? null : rows.GetInt64(6), name, Path.GetDirectoryName(path) ?? "", kind));
        }
        return results;
    }
}
