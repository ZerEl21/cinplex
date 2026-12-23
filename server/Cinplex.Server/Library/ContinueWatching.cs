namespace Cinplex.Server.Library;

internal sealed record ResumeItem(string Kind, string Name, long? TitleId, int? Season, string? Poster,
    long? VariantId, WatchProgress? Progress, DateTime LastPlayedUtc);

internal sealed record EpisodePoint(long Id, int Number, WatchProgress? Progress);
internal sealed record SeasonProgress(long FocusEpisodeId, DateTime? LastPlayedUtc, bool InProgress)
{
    internal static SeasonProgress From(IEnumerable<EpisodePoint> points)
    {
        // У копий независимые позиции. Вторая нетронутая копия просмотренной
        // серии не делает её новой. У общего файла точка относится ко всем номерам.
        var episodes = points.GroupBy(p => p.Id)
            .Select(g => g.MaxBy(p => p.Progress?.LastPlayedUtc ?? DateTime.MinValue)!)
            .OrderBy(p => p.Number).ToArray();
        var last = episodes.MaxBy(p => p.Progress?.LastPlayedUtc ?? DateTime.MinValue)!;
        var started = episodes.Where(p => p.Progress is { Watched: false })
            .MaxBy(p => p.Progress!.LastPlayedUtc);
        var next = started ?? episodes.FirstOrDefault(p => p.Number > last.Number && p.Progress == null)
            ?? episodes.FirstOrDefault(p => p.Progress == null);
        var played = last.Progress?.LastPlayedUtc;
        return new(played.HasValue && next != null ? next.Id : episodes[0].Id, played, played.HasValue && next != null);
    }
}

public sealed partial class LibraryStore
{
    // Перестраиваем из текущих связей и общего прогресса. После распознавания
    // файла или появления новой серии отдельный список обновлять не требуется.
    internal List<ResumeItem> ContinueWatching()
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var now = DateTime.UtcNow.Ticks;
        command.Parameters.AddWithValue("$now", now);
        command.CommandText = """
            WITH played AS (
                SELECT DISTINCT COALESCE(v.redirect_id, v.id) AS id
                FROM watch_progress w JOIN video_variants v ON v.id = w.variant_id
                WHERE w.last_played_utc IS NOT NULL
            ), links AS (
                SELECT c.variant_id, t.id AS title, ep.season_no, ep.id AS episode, ep.episode_no

            """ + VisibleLinks + """
                WHERE c.role IN ('Movie', 'Episode')
            )
            SELECT e.id, e.relative_path, e.kind, e.size, e.modified_utc, e.unreadable,
                   l.asset_id, COALESCE(v.redirect_id, v.id), c.title, c.season_no, c.episode, c.episode_no
            FROM media_entries e JOIN media_folders f ON e.source_id = f.id AND f.enabled
            JOIN asset_locations l ON l.entry_id = e.id JOIN video_variants v ON v.id = l.variant_id
            LEFT JOIN links c ON c.variant_id = COALESCE(v.redirect_id, v.id)
            WHERE e.present AND (COALESCE(v.redirect_id, v.id) IN (SELECT id FROM played)
                OR (c.season_no IS NOT NULL AND (c.title, c.season_no) IN
                    (SELECT title, season_no FROM links JOIN played ON played.id = links.variant_id)))
            ORDER BY e.id
            """;
        var files = new Dictionary<long, (LibraryEntry Entry, long? Movie)>();
        var episodes = new List<(long Show, int Season, long Id, int Number, LibraryEntry Entry)>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var entry = ReadEntry(rows, false);
                if (rows.IsDBNull(9))
                    files.TryAdd(entry.VariantId!.Value, (entry, rows.IsDBNull(8) ? null : rows.GetInt64(8)));
                else
                    episodes.Add((rows.GetInt64(8), rows.GetInt32(9), rows.GetInt64(10), rows.GetInt32(11), entry));
            }
        }
        ReadProgress(command, files.Values.Select(f => f.Entry).Concat(episodes.Select(e => e.Entry)));
        var result = new List<ResumeItem>();
        var unfinished = files.Values.Where(f => f.Entry.Progress is { Watched: false })
            .OrderByDescending(f => f.Entry.Progress!.LastPlayedUtc).ToArray();
        var movies = unfinished.Any(f => f.Movie.HasValue)
            ? ReadTitles(command, false, null, now).ToDictionary(t => t.Id) : [];
        var shown = new HashSet<long>();
        foreach (var (entry, movie) in unfinished)
        {
            if (movie is long id && !shown.Add(id))
                continue;
            var title = movie is long key ? movies.GetValueOrDefault(key) : null;
            result.Add(new(title == null ? "video" : "movie", title?.Name ?? entry.Name, title?.Id, null,
                title?.PosterUrl, entry.VariantId, entry.Progress, entry.Progress!.LastPlayedUtc));
        }

        if (episodes.Count > 0)
        {
            var shows = ReadTitles(command, true, null, now).ToDictionary(t => t.Id);
            var art = ReadArtwork(command, null, seasons: true);
            foreach (var group in episodes.GroupBy(e => (e.Show, e.Season)))
            {
                var progress = SeasonProgress.From(group.Select(e => new EpisodePoint(e.Id, e.Number, e.Entry.Progress)));
                if (!progress.InProgress)
                    continue;
                var (show, season) = group.Key;
                var title = shows[show];
                var poster = art.GetValueOrDefault((show, season, "Season", 0))?.Url ?? title.PosterUrl;
                result.Add(new("season", title.Name, show, season, poster, null, null, progress.LastPlayedUtc!.Value));
            }
        }
        return result.OrderByDescending(r => r.LastPlayedUtc).ThenBy(r => r.TitleId)
            .ThenBy(r => r.Season).ThenBy(r => r.VariantId).ToList();
    }
}
