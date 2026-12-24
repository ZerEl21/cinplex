using System.Text.Json;
using System.Text.RegularExpressions;
using Cinplex.Server.Library;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Metadata;

internal sealed record EpisodeBinding(long Entry, long Variant, long Episode, int Ordinal, string Reason,
    string? Order, string? ExternalId, int? Season, int? Number);

internal sealed partial class MetadataStore
{
    private sealed record LocalFile(long Entry, long Variant, long[] Episodes, EpisodeFile File);

    private static LocalFile[] ReadFiles(SqliteCommand command, long title)
    {
        Prepare(command, """
            SELECT c.entry_id, c.variant_id, e.source_id, e.parent_key, r.decision, r.evidence,
                   json_group_array(ep.id ORDER BY c.ordinal), json_group_array(ep.episode_no ORDER BY c.ordinal),
                   ep.season_no

            """ + LibraryStore.ActiveLinks + """
            WHERE ep.series_id = $id AND c.role = 'Episode' AND r.present AND r.recognized AND r.asset_id = l.asset_id
            GROUP BY c.entry_id ORDER BY c.entry_id
            """, ("$id", title));
        using var rows = command.ExecuteReader();
        var files = new List<LocalFile>();
        var groups = new Dictionary<(long, string, string?, bool), int>();
        while (rows.Read())
        {
            var name = CatalogWriter.ReadName(rows.GetString(4), rows.GetString(5));
            var dates = name.Used.Select(p => p.Date).OfType<DateOnly>().Distinct().ToArray();
            var years = name.Used.Select(p => p.EpisodeYear).OfType<int>().Distinct().ToArray();
            var labels = name.Used.Select(p => p.EpisodeTitle).OfType<string>().Distinct().ToArray();
            var label = labels.FirstOrDefault();
            var dvd = name.Used.SelectMany(p => p.Tags).Any(t => t.StartsWith("DVD", StringComparison.OrdinalIgnoreCase));
            string? episodeId = null;
            if (label != null)
            {
                var hint = Regex.Match(label, @"\[tmdbep-([1-9][0-9]{0,11})\]$", RegexOptions.IgnoreCase);
                if (hint.Success)
                {
                    episodeId = hint.Groups[1].Value;
                    label = label[..hint.Index].Trim();
                }
            }
            var key = (rows.GetInt64(2), rows.IsDBNull(3) ? "" : rows.GetString(3),
                name.Used.Select(p => p.ReleaseGroup).FirstOrDefault(g => g != null), dvd);
            groups.TryAdd(key, groups.Count);
            var file = new EpisodeFile(rows.GetInt32(8), JsonSerializer.Deserialize<int[]>(rows.GetString(7))!,
                groups[key], label, dates.Length == 0 ? null : dates[0], years.Length == 0 ? null : years[0],
                episodeId, dvd, dates.Length > 1 || years.Length > 1 || labels.Length > 1);
            files.Add(new(rows.GetInt64(0), rows.GetInt64(1), JsonSerializer.Deserialize<long[]>(rows.GetString(6))!, file));
        }
        return files.ToArray();
    }

    private static SeriesInfo? ReadSeries(SqliteCommand command, long title, string source)
    {
        Prepare(command, "SELECT info FROM metadata_series WHERE title_id = $id AND provider = $provider",
            ("$id", title), ("$provider", source));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SeriesInfo>(json) : null;
    }

    private static SeasonSnapshot? ReadSeason(SqliteCommand command, long title, string source, int season, DateTime now)
    {
        Prepare(command, """
            SELECT snapshot FROM metadata_seasons
            WHERE title_id = $id AND provider = $provider AND season = $season AND expires_utc > $now
            """, ("$id", title), ("$provider", source), ("$season", season), ("$now", now.Ticks));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<SeasonSnapshot>(json) : null;
    }

    private void SaveSeries(SqliteCommand command, MetadataJob job, MatchedSeries series, DateTime now)
    {
        var old = ReadSeries(command, job.Title, provider);
        if (old != null && !old.Groups.SequenceEqual(series.Info.Groups))
            Execute(command, "DELETE FROM metadata_seasons WHERE title_id = $id AND provider = $provider",
                ("$id", job.Title), ("$provider", provider));
        Execute(command, """
            INSERT INTO metadata_series(title_id, provider, info) VALUES ($id, $provider, $info)
            ON CONFLICT DO UPDATE SET info = excluded.info
            """, ("$id", job.Title), ("$provider", provider), ("$info", JsonSerializer.Serialize(series.Info)));
        // У PK может быть только сводка сезонов. Используем проверенный
        // КП ID, если позже понадобится найти название серии.
        if (series.Confirmation is { } confirmation)
        {
            if (confirmation.Seasons.Length == 0)
                Save(command, job.Title, "Series", confirmation.Title, now, series.Verifier);
            SaveTranslations(command, job.Title, new(series.Verifier!, series.Revision!.Value, confirmation.Title.Id,
                confirmation.Seasons, confirmation.Title.ExpiresUtc!.Value), now);
        }
        SaveSeasons(command, job.Title, series.Seasons, now);
        Rebind(command, job.Title, ReadFiles(command, job.Title), job.Request.Priority, now,
            received: series.Seasons.Select(s => s.Number).ToArray());
    }

    private void SaveTranslations(SqliteCommand command, long title, SeasonTranslation translation, DateTime now)
    {
        foreach (var season in translation.Seasons)
        {
            var expires = season.ExpiresUtc < translation.Until ? season.ExpiresUtc : translation.Until;
            if (expires <= now)
                continue;
            Execute(command, """
                INSERT INTO metadata_season_translations
                    (title_id, provider, season, source, external_id, expires_utc, snapshot)
                VALUES ($id, $provider, $season, $source, $external, $expires, $snapshot)
                ON CONFLICT DO UPDATE SET source = excluded.source, external_id = excluded.external_id,
                    expires_utc = excluded.expires_utc, snapshot = excluded.snapshot
                WHERE expires_utc <= $now OR source = excluded.source OR excluded.source = 'poiskkino'
                """, ("$id", title), ("$provider", provider), ("$season", season.Number),
                ("$source", translation.Source), ("$external", translation.Id.Value), ("$expires", expires.Ticks),
                ("$now", now.Ticks), ("$snapshot", JsonSerializer.Serialize(season)));
        }
    }

    private void SaveSeasons(SqliteCommand command, long title, SeasonSnapshot[] seasons, DateTime now)
    {
        foreach (var snapshot in seasons.Where(s => s.ExpiresUtc > now))
            Execute(command, """
                INSERT INTO metadata_seasons(title_id, provider, season, snapshot, fetched_utc, expires_utc)
                VALUES ($id, $provider, $season, $snapshot, $now, $expires)
                ON CONFLICT DO UPDATE SET snapshot = excluded.snapshot, fetched_utc = excluded.fetched_utc,
                    expires_utc = excluded.expires_utc
                """, ("$id", title), ("$provider", provider), ("$season", snapshot.Number),
                ("$snapshot", JsonSerializer.Serialize(snapshot)), ("$now", now.Ticks), ("$expires", snapshot.ExpiresUtc.Ticks));
    }

    // 7.4. Пересчитываем только очередь переводов из старых снимков. Не запускаем
    // повторное распознавание, не меняем привязки и сроки обновления сезонов.
    internal static void UpgradeEpisodeNames(SqliteCommand command)
    {
        Execute(command, """
            UPDATE metadata_snapshots SET description = NULL WHERE description IS NOT NULL;
            DELETE FROM metadata_jobs WHERE kind = 'SeasonText';
            """);
        var now = DateTime.UtcNow;
        foreach (var table in new[] { "metadata_seasons", "metadata_season_translations" })
        {
            Prepare(command, $"""
                SELECT title_id, provider, season FROM {table}
                WHERE instr(snapshot, '"Description":') > 0
                """);
            var keys = new List<(long Title, string Source, int Season)>();
            using (var rows = command.ExecuteReader())
                while (rows.Read())
                    keys.Add((rows.GetInt64(0), rows.GetString(1), rows.GetInt32(2)));
            foreach (var (title, source, season) in keys)
            {
                const string where = "WHERE title_id = $id AND provider = $provider AND season = $season";
                Prepare(command, $"SELECT snapshot FROM {table} " + where,
                    ("$id", title), ("$provider", source), ("$season", season));
                var snapshot = JsonSerializer.Deserialize<SeasonSnapshot>((string)command.ExecuteScalar()!)!;
                command.CommandText = $"UPDATE {table} SET snapshot = $snapshot " + where;
                command.Parameters.AddWithValue("$snapshot", JsonSerializer.Serialize(snapshot));
                command.ExecuteNonQuery();
                if (table != "metadata_seasons" || snapshot.ExpiresUtc <= now)
                    continue;
                Prepare(command, """
                    SELECT 1 FROM metadata_episode_links WHERE title_id = $id AND provider = $provider AND season = $season
                    """, ("$id", title), ("$provider", source), ("$season", season));
                if (command.ExecuteScalar() is not 1L)
                    continue;
                var files = ReadFiles(command, title).Select(f => f.File).Where(f => f.Season == season).ToArray();
                ScheduleEpisodeNames(command, title, source, snapshot, files, EpisodeMatcher.Bind(files, snapshot), false, now);
            }
        }
    }

    private static void ScheduleEpisodeNames(SqliteCommand command, long title, string source,
        SeasonSnapshot snapshot, EpisodeFile[] input, EpisodeDecision[] decisions, bool priority, DateTime now)
    {
        var season = snapshot.Number;
        var gap = source != MovieLookup.KU && season != 0 && !snapshot.IncompleteOrders &&
            snapshot.Orders is [{ Id: EpisodeMatcher.Standard }] &&
            decisions.Any(d => EpisodeMatcher.NeedsName(d, input));
        if (gap)
            Execute(command, """
                INSERT INTO metadata_jobs(title_id, provider, kind, season, priority, status, next_attempt_utc)
                SELECT $id, $provider, 'SeasonNames', $season, $priority,
                    CASE WHEN expires_utc IS NULL THEN 'Pending' ELSE 'Ready' END, COALESCE(expires_utc, 0)
                FROM (SELECT MAX(expires_utc) AS expires_utc FROM metadata_season_translations
                    WHERE title_id = $id AND provider = $provider AND season = $season AND expires_utc > $now)
                WHERE true ON CONFLICT DO NOTHING
                """, ("$id", title), ("$provider", source), ("$season", season), ("$priority", priority),
                ("$now", now.Ticks));
        else
            Execute(command, """
                DELETE FROM metadata_jobs WHERE title_id = $id AND provider = $provider
                  AND season = $season AND kind = 'SeasonNames'
                """, ("$id", title), ("$provider", source), ("$season", season));
    }

    // Один порядок и один поставщик на сезон. Данные разных каталогов не
    // склеиваем по S/E. Даже без ключа новые серии могут найтись в кеше.
    private static DateTime? Rebind(SqliteCommand command, long title, LocalFile[] files, bool priority,
        DateTime now, int? completed = null, int[]? received = null)
    {
        Prepare(command, """
            SELECT provider FROM metadata_series WHERE title_id = $id
            ORDER BY CASE provider WHEN 'tmdb' THEN 0 WHEN 'poiskkino' THEN 1 ELSE 2 END LIMIT 1
            """, ("$id", title));
        if (command.ExecuteScalar() is not string source)
            return null;
        var info = ReadSeries(command, title, source)!;
        var numbers = files.Select(f => f.File.Season).Distinct().ToArray();
        Execute(command, """
            DELETE FROM metadata_jobs WHERE title_id = $id AND kind IN ('Season', 'SeasonNames')
              AND (provider <> $provider OR season NOT IN (SELECT value FROM json_each($numbers)));
            DELETE FROM metadata_episode_links WHERE title_id = $id
              AND (provider <> $provider OR season NOT IN (SELECT value FROM json_each($numbers)));
            """, ("$id", title), ("$provider", source), ("$numbers", JsonSerializer.Serialize(numbers)));
        DateTime? due = null;
        var proved = false;
        foreach (var local in files.GroupBy(f => f.File.Season))
        {
            var season = local.Key;
            var entries = local.ToArray();
            var input = entries.Select(e => e.File).ToArray();
            var snapshot = ReadSeason(command, title, source, season, now);
            DateTime? next = null;
            var additional = false;
            if (snapshot != null)
            {
                var decisions = EpisodeMatcher.Bind(input, snapshot);
                var bindings = decisions.Select(d =>
                {
                    var file = entries[d.File];
                    return new EpisodeBinding(file.Entry, file.Variant, file.Episodes[d.Ordinal], d.Ordinal,
                        d.Reason, d.Order, d.Episode?.Id, d.Episode?.Season, d.Episode?.Number);
                }).ToArray();
                Execute(command, """
                    INSERT INTO metadata_episode_links(title_id, provider, season, bindings)
                    VALUES ($id, $provider, $season, $bindings)
                    ON CONFLICT DO UPDATE SET bindings = excluded.bindings
                    WHERE bindings <> excluded.bindings
                    """, ("$id", title), ("$provider", source), ("$season", season),
                    ("$bindings", JsonSerializer.Serialize(bindings)));
                Prepare(command, "SELECT changes()");
                var rebound = command.ExecuteScalar() is 1L;
                if (rebound || completed == season || received?.Contains(season) == true)
                    ScheduleSeasonArtwork(command, title, source, season, snapshot, bindings, rebound);
                ScheduleEpisodeNames(command, title, source, snapshot, input, decisions, priority, now);
                if (info.Basis == "Episodes")
                    proved |= EpisodeMatcher.ProvesSeries(input, snapshot);
                additional = snapshot.IncompleteOrders && info.Groups.Length is > 0 and <= 4;
                next = snapshot.RefreshUtc ?? snapshot.ExpiresUtc;
                if (snapshot.Orders.Length == 1 && !snapshot.IncompleteOrders && next > now.AddDays(1))
                {
                    var present = snapshot.Orders[0].Episodes.SelectMany(e => e.Block ?? [e.Position]).ToHashSet();
                    if (input.SelectMany(f => f.Numbers).Any(n => !present.Contains(n)))
                        next = now.AddDays(1);
                }
            }
            if (season == completed)
            {
                due = next;
                continue;
            }
            var pending = snapshot == null || additional;
            Execute(command, """
                INSERT INTO metadata_jobs(title_id, provider, kind, season, priority, status, next_attempt_utc, reason)
                VALUES ($id, $provider, 'Season', $season, $priority, $status, $next, $reason)
                ON CONFLICT DO UPDATE SET status = excluded.status, next_attempt_utc = excluded.next_attempt_utc,
                    priority = excluded.priority, reason = excluded.reason
                WHERE status <> 'Running' AND NOT manual AND (status = 'Ready' OR excluded.status = 'Ready')
                """, ("$id", title), ("$provider", source), ("$season", season), ("$priority", priority),
                ("$status", pending ? "Pending" : "Ready"), ("$next", pending ? 0L : next?.Ticks),
                ("$reason", pending ? null : "Season"));
        }
        if (info.Basis == "Episodes" && !proved)
        {
            Execute(command, """
                DELETE FROM metadata_links WHERE title_id = $id;
                DELETE FROM metadata_jobs WHERE title_id = $id AND kind IN ('Season', 'SeasonNames') AND status <> 'Running';
                UPDATE metadata_jobs SET status = 'Pending', reason = NULL, next_attempt_utc = 0
                WHERE title_id = $id AND kind = 'Title' AND status <> 'Running';
                """, ("$id", title));
        }
        return due;
    }

    private MetadataJob? TakeSeason(SqliteConnection db, SqliteCommand command, DateTime now,
        long configuration, long opened, int availability)
    {
        Prepare(command, """
            SELECT j.title_id, j.season, j.failures, j.priority, i.generation, j.kind, j.manual
            FROM metadata_jobs j JOIN metadata_inputs i ON i.title_id = j.title_id
            JOIN metadata_series s ON s.title_id = j.title_id AND s.provider = j.provider
            JOIN metadata_links l ON l.title_id = j.title_id AND l.provider = j.provider
            JOIN metadata_snapshots m ON m.provider = l.provider AND m.id_namespace = l.id_namespace
              AND m.object_type = 'Series' AND m.external_id = l.external_id AND m.role = 'Title' AND m.language = l.language
            WHERE j.provider = $provider AND j.next_attempt_utc <= $now
              AND NOT EXISTS (SELECT 1 FROM metadata_refresh r WHERE r.title_id = j.title_id AND r.state = 'Queued')
              AND (j.kind = 'Season' OR (j.kind = 'SeasonNames'
                AND EXISTS (SELECT 1 FROM metadata_connections WHERE enabled
                    AND provider IN ('poiskkino','unofficial') AND provider <> j.provider)
                AND EXISTS (SELECT 1 FROM metadata_seasons c WHERE c.title_id = j.title_id
                    AND c.provider = j.provider AND c.season = j.season AND c.expires_utc > $now)
                AND (j.manual OR NOT EXISTS (SELECT 1 FROM metadata_season_translations a WHERE a.title_id = j.title_id
                    AND a.provider = j.provider AND a.season = j.season AND a.expires_utc > $now))))
              AND NOT EXISTS (SELECT 1 FROM metadata_jobs p WHERE p.title_id = j.title_id
                  AND p.manual AND (p.kind = 'Title' OR (j.kind = 'SeasonNames' AND p.kind = 'Season' AND p.season = j.season)))
              AND i.active AND i.dirty = 0 AND i.rules_version = $rules AND m.expires_utc > $now
              AND ($available = 2 OR j.priority = 1 OR j.title_id = $opened)
            ORDER BY (j.title_id = $opened) DESC, j.priority DESC, j.next_attempt_utc, j.title_id, j.season LIMIT 1
            """, ("$provider", provider), ("$now", now.Ticks), ("$opened", opened),
            ("$rules", RulesVersion), ("$available", availability));
        using var row = command.ExecuteReader();
        if (!row.Read())
            return null;
        var title = row.GetInt64(0);
        var season = row.GetInt32(1);
        var failures = row.GetInt32(2);
        var priority = row.GetBoolean(3) || title == opened;
        var generation = row.GetInt64(4);
        var kind = row.GetString(5);
        var manual = row.GetBoolean(6);
        row.Close();
        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        var main = ReadLink(command, title, now).Snapshot?.Fields;
        var known = main?.Id;
        var input = ReadInput(command, title);
        var info = ReadSeries(command, title, provider);
        if (input == null || known == null || info == null)
            return null;
        var files = ReadFiles(command, title).Select(f => f.File).Where(f => f.Season == season).ToArray();
        var snapshot = ReadSeason(command, title, provider, season, now);
        var namesOnly = kind == "SeasonNames";
        if (namesOnly && snapshot == null)
            return null;
        var cached = namesOnly || !manual && snapshot is { IncompleteOrders: true } && snapshot.RefreshUtc > now ? snapshot : null;
        ExternalId? kp = null;
        if (namesOnly)
        {
            kp = provider == MovieLookup.PK ? known :
                ReadLink(command, title, now, MovieLookup.PK).Known ?? ReadLink(command, title, now, MovieLookup.KU).Known;
            if (kp == null)
            {
                Prepare(command, """
                    SELECT external_id FROM metadata_season_translations
                    WHERE title_id = $id AND provider = $provider AND expires_utc > $now LIMIT 1
                    """, ("$id", title), ("$provider", provider), ("$now", now.Ticks));
                if (command.ExecuteScalar() is string number)
                    kp = new(MovieLookup.KpId, number);
            }
        }
        var request = new MetadataRequest(input.Query, known, null, null, Priority: priority, Configuration: configuration,
            Previous: namesOnly ? main : null)
        {
            Series = new(files, info, season, cached, NamesOnly: namesOnly, KpId: kp)
        };
        var run = Guid.NewGuid().ToString("N");
        Prepare(command, """
            UPDATE metadata_jobs SET status = 'Running', run_id = $run, last_attempt_utc = $now,
                next_attempt_utc = NULL, priority = 0
            WHERE title_id = $id AND provider = $provider AND kind = $kind AND season = $season
              AND EXISTS (SELECT 1 FROM metadata_inputs WHERE title_id = $id AND active AND dirty = 0 AND generation = $generation)
            """, ("$id", title), ("$provider", provider), ("$season", season), ("$run", run), ("$kind", kind),
            ("$now", now.Ticks), ("$generation", generation));
        if (command.ExecuteNonQuery() != 1)
            return null;
        transaction.Commit();
        return new(title, generation, run, configuration, failures, request, manual);
    }
}
