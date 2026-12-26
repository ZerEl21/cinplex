using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cinplex.Server.Library;
using Cinplex.Server.Recognition;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Metadata;

internal sealed partial class MetadataStore(FolderStore folders, string provider, MovieConnections? movies = null)
{
    internal const int RulesVersion = 1;
    internal const int BatchSize = 64;

    private sealed record Input(TitleQuery Query, string Fingerprint);

    // Нужна хотя бы одна действующая связь. Проверяем её по тем же правилам,
    // что и панель. Для поиска без года допускаем только чистый MissingYear.
    private static readonly string Eligible = LibraryStore.ActiveLinks + $"""
        WHERE c.rowid IN (
            SELECT rowid FROM catalog_links WHERE title_id = candidate.id
            UNION ALL
            SELECT x.rowid FROM episodes s JOIN catalog_links x ON x.episode_id = s.id WHERE s.series_id = candidate.id
        ) AND c.ordinal = 0 AND c.role <> 'Extra' AND r.present AND r.asset_id = l.asset_id
          AND (r.recognized OR (c.role = 'Movie' AND r.decision = 'MissingYear'
              AND (r.reason = 'LocalDisc' OR (r.reason IN ('MissingYear', 'LocalPoster') AND EXISTS (
                  SELECT 1 FROM video_analysis a WHERE a.entry_id = e.id AND a.data_revision = e.data_revision
                    AND a.size = e.size AND a.modified_utc = e.modified_utc
                    AND json_extract(a.video, '$.DurationMs') >= {YearlessLookup.MinimumMs})))))
        """;

    private static Input? ReadInput(SqliteCommand command, long title)
    {
        Prepare(command, """
            SELECT candidate.kind, display.name, alt.name, candidate.year, candidate.signature
            FROM titles candidate JOIN title_names display ON display.title_id = candidate.id AND display.role = 'Display'
            LEFT JOIN title_names alt ON alt.title_id = candidate.id AND alt.role = 'Alternate'
            WHERE candidate.id = $id AND EXISTS (SELECT 1

            """ + Eligible + ")", ("$id", title));
        using var rows = command.ExecuteReader();
        if (!rows.Read())
            return null;
        var kind = rows.GetString(0);
        var name = rows.GetString(1);
        var alternate = rows.IsDBNull(2) ? null : rows.GetString(2);
        int? year = rows.IsDBNull(3) ? null : rows.GetInt32(3);
        var signature = rows.GetString(4);
        rows.Close();
        if (kind == "Movie" && year == null)
            return ReadYearless(command, title, signature);
        var hints = CatalogMatcher.Hints(signature);
        if (hints.GroupBy(h => h.Provider).Any(g => g.Count() > 1))
            return null;

        var duration = kind == "Movie" ? MovieDuration(command, title) : null;
        return new(new(kind, name, alternate, year, hints, duration),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature))));
    }

    // У нескольких копий нет «главной». Применяем хронометраж только
    // при согласии всех действующих вариантов, без дополнений и старых ревизий.
    private static long? MovieDuration(SqliteCommand command, long title)
    {
        Prepare(command, """
            SELECT r.entry_id, r.playlist, CASE WHEN a.video IS NOT NULL THEN json_extract(a.video, '$.DurationMs')
                WHEN a.issue = 'Waiting' THEN json_extract(a.preview, '$.Video.DurationMs') END

            """ + LibraryStore.ActiveLinks + """
            LEFT JOIN video_analysis a ON e.kind = 'Video' AND a.entry_id = e.id AND a.data_revision = e.data_revision
                AND a.size = e.size AND a.modified_utc = e.modified_utc
            WHERE c.title_id = $id AND c.role = 'Movie' AND r.present AND r.recognized AND r.asset_id = l.asset_id
            """, ("$id", title));
        long? duration = null;
        var discs = new List<(long Entry, string Playlist)>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                if (!rows.IsDBNull(1))
                    discs.Add((rows.GetInt64(0), rows.GetString(1)));
                else if (rows.IsDBNull(2) || !Agree(rows.GetInt64(2)))
                    return null;
            }
        }
        foreach (var (entry, number) in discs)
            if (LibraryStore.ReadDisc(command, entry)?.Main is not { } main ||
                main.Number != number || !Agree((main.Duration + 22) / 45))
                return null;
        return duration;

        bool Agree(long value)
        {
            duration ??= value;
            return value > 0 && duration == value;
        }
    }

    private static Input? ReadYearless(SqliteCommand command, long title, string signature)
    {
        // Локальная сигнатура local:<variant> не содержит имени и не является
        // JSON. Сравниваем именно действующие свидетельства этого варианта.
        Prepare(command, """
            SELECT r.entry_id, r.decision, r.evidence, r.playlist, json_extract(a.video, '$.DurationMs')

            """ + LibraryStore.ActiveLinks + """
            LEFT JOIN video_analysis a ON e.kind = 'Video' AND a.entry_id = e.id AND a.data_revision = e.data_revision
                AND a.size = e.size AND a.modified_utc = e.modified_utc
            WHERE c.title_id = $id AND c.role = 'Movie' AND r.present AND r.asset_id = l.asset_id
            """, ("$id", title));
        using var rows = command.ExecuteReader();
        if (!rows.Read())
            return null;
        var entry = rows.GetInt64(0);
        var parsed = CatalogWriter.ReadName(rows.GetString(1), rows.GetString(2));
        var playlist = rows.IsDBNull(3) ? null : rows.GetString(3);
        long? duration = rows.IsDBNull(4) ? null : rows.GetInt64(4);
        // Разные пути одного входа могут содержать взаимоисключающие имена.
        if (rows.Read() || !(parsed.LocalDisc || parsed.YearlessFile))
            return null;
        rows.Close();
        string? timeline = null;
        string[]? discNames = null;
        if (parsed.LocalDisc)
        {
            var disc = LibraryStore.ReadDisc(command, entry);
            if (disc?.Main is not { } main || main.Number != playlist)
                return null;
            discNames = disc.Analysis.DiscNames;
            duration = (main.Duration + 22) / 45;
            timeline = main.TimelineKey();
        }
        if (duration is not >= YearlessLookup.MinimumMs)
            return null;
        var hints = parsed.Used.SelectMany(p => p.Ids).Distinct().OrderBy(h => h.Provider).ToArray();
        var names = parsed.Titles;
        var query = new TitleQuery("Movie", names[0].Text, names.ElementAtOrDefault(1)?.Text, null, hints, duration, discNames);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            signature,
            names = names.Select(n => n.Key),
            hints,
            duration,
            timeline,
            parsed.Edition,
            discNames
        });
        return new(query, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    // Курсор нужен только на время запуска. После прерывания сама запись
    // задания служит отметкой готовности. Изменения за курсором идут через dirty.
    internal int Backfill(ref long after, CancellationToken token) =>
        PrepareBatch(ref after, false, token);

    internal int Reconcile(CancellationToken token)
    {
        long after = 0;
        return PrepareBatch(ref after, true, token);
    }

    private int PrepareBatch(ref long after, bool dirty, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = folders.Open();
        using var command = db.CreateCommand();
        Prepare(command, dirty ? """
            SELECT title_id FROM metadata_inputs WHERE dirty = 1
            UNION SELECT title_id FROM metadata_refresh WHERE state = 'Queued'
            ORDER BY title_id LIMIT $limit
            """ : """
            SELECT candidate.id FROM titles candidate LEFT JOIN metadata_inputs i ON i.title_id = candidate.id
            WHERE candidate.id > $after AND (NOT $translation OR candidate.kind = 'Movie')
              AND (i.rules_version IS NOT $rules OR NOT EXISTS (
                SELECT 1 FROM metadata_jobs j WHERE j.title_id = candidate.id AND j.provider = $provider
                    AND j.kind = 'Title' AND j.season = -1))
              AND EXISTS (SELECT 1

            """ + Eligible + """
            )
            ORDER BY candidate.id LIMIT $limit
            """, ("$after", after), ("$limit", BatchSize), ("$rules", RulesVersion), ("$provider", provider),
            ("$translation", provider == TranslationLookup.Source));
        var ids = new List<long>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                ids.Add(rows.GetInt64(0));
        if (ids.Count == 0)
            return 0;

        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            Prepare(command, """
                UPDATE metadata_refresh SET state = 'Searching' WHERE title_id = $id AND state = 'Queued'
                """, ("$id", id));
            var manual = command.ExecuteNonQuery() != 0;
            if (manual)
                Execute(command, "DELETE FROM metadata_jobs WHERE title_id = $id AND kind = 'Title'", ("$id", id));
            var input = ReadInput(command, id);
            Prepare(command, """
                SELECT fingerprint IS NOT $hash OR rules_version IS NOT $rules
                    OR (namesake_ms IS NOT NULL AND namesake_ms IS NOT $duration)
                FROM metadata_inputs WHERE title_id = $id
                """, ("$hash", input?.Fingerprint), ("$rules", RulesVersion), ("$id", id),
                ("$duration", input?.Query.DurationMs));
            if (input != null && command.ExecuteScalar() is 1L)
            {
                // Новое основание отменяет в том числе отрицательные результаты
                // остальных поставщиков. Их снимки могут использовать другие ID.
                Execute(command, """
                    DELETE FROM metadata_links WHERE title_id = $id;
                    DELETE FROM metadata_jobs WHERE title_id = $id;
                    UPDATE metadata_inputs SET namesake_ms = NULL WHERE title_id = $id;
                    """, ("$id", id));
            }
            Execute(command, """
                INSERT INTO metadata_inputs(title_id, dirty, active, fingerprint, rules_version)
                VALUES ($id, 0, $active, $hash, $rules)
                ON CONFLICT(title_id) DO UPDATE SET dirty = 0, active = $active,
                    fingerprint = COALESCE($hash, fingerprint),
                    rules_version = CASE WHEN $active THEN $rules ELSE rules_version END
                """, ("$id", id), ("$active", input != null), ("$hash", input?.Fingerprint), ("$rules", RulesVersion));
            if (input == null)
                continue;
            if (input.Query is { Kind: "Movie", Year: not null, DurationMs: > 0 })
            {
                Execute(command, """
                    UPDATE metadata_jobs SET status = 'Pending', reason = NULL, match_issue = NULL,
                        candidates = NULL, next_attempt_utc = 0
                    WHERE title_id = $id AND kind = 'Title' AND status = 'NoMatch'
                      AND match_issue = 'MultipleCandidates' AND duration_ms IS NOT $duration
                      AND NOT EXISTS (SELECT 1 FROM metadata_links WHERE title_id = $id)
                    """, ("$id", id), ("$duration", input.Query.DurationMs));
            }
            if (movies != null && input.Query.Kind == "Series")
            {
                var files = ReadFiles(command, id);
                // Новые свидетельства могут снять отказ. При этом не сбрасываем
                // уже проверенный ID и не повторяем поиск после обычного обхода.
                var episodeHash = Convert.ToHexString(SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(files.Select(f => f.File))));
                Execute(command, """
                    UPDATE metadata_jobs SET status = 'Pending', reason = NULL, match_issue = NULL, next_attempt_utc = 0
                    WHERE title_id = $id AND status = 'NoMatch' AND match_issue IN ('Confirmation','Season','Order')
                      AND EXISTS (SELECT 1 FROM metadata_inputs WHERE title_id = $id AND episode_fingerprint IS NOT $episodes);
                    UPDATE metadata_inputs SET episode_fingerprint = $episodes WHERE title_id = $id;
                    """, ("$id", id), ("$episodes", episodeHash));
                Rebind(command, id, files, dirty && !manual, DateTime.UtcNow);
                if (input.Query is { Year: null, Alternate: null, Hints.Length: 0 } &&
                    !files.GroupBy(f => f.File.Season).Any(g => EpisodeMatcher.HasNames(g.Select(f => f.File))))
                {
                    var tmdb = movies.Tmdb.Revision.HasValue;
                    Execute(command, """
                        DELETE FROM metadata_jobs WHERE title_id = $id AND kind = 'Title' AND status = 'Pending'
                          AND (NOT $enabled OR provider <> $tmdb)
                          AND NOT EXISTS (SELECT 1 FROM metadata_links WHERE title_id = $id)
                        """, ("$id", id), ("$enabled", tmdb), ("$tmdb", TmdbLookup.Source));
                    if (tmdb)
                        Schedule(TmdbLookup.Source);
                    continue;
                }
            }
            // dirty общий для карточки. Все записи готовим до снятия общей
            // транзакции. При выдаче проверяем, нужен ли второй запрос вообще.
            if (movies == null)
                Schedule(provider);
            else
            {
                foreach (var client in movies.Providers)
                    if (client.Revision.HasValue)
                        Schedule(client.Name);
                if (movies.Translations.Revision.HasValue && TranslationLookup.Eligible(input.Query))
                    Schedule(TranslationLookup.Source);
            }

            void Schedule(string name) =>
                Execute(command, """
                    INSERT INTO metadata_jobs(title_id, provider, priority, status, next_attempt_utc, manual)
                    VALUES ($id, $provider, $priority, 'Pending', 0, $manual)
                    ON CONFLICT DO NOTHING
                    """, ("$id", id), ("$provider", name), ("$priority", dirty && !manual),
                    ("$manual", manual && name != TranslationLookup.Source));
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        after = ids[^1];
        return ids.Count;
    }
}
