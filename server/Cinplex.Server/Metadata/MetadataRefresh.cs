using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Cinplex.Server.Metadata;

internal sealed record RefreshProgress(int Total, int Pending, int Updated, int Ambiguous, int Skipped,
    int ArtworkPending, DateTime? ArtworkRetryUtc, bool Connected, bool Limited, bool Retry,
    int Improvements, int ImprovementErrors)
{
    internal bool Busy => Connected && (Pending > 0 || ArtworkPending > 0 || Improvements > 0);
    internal int Missed => Total - Pending - Updated - Ambiguous - Skipped;
}

internal sealed partial class MetadataStore
{
    internal RefreshProgress Progress()
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        return Progress(command);
    }

    private static RefreshProgress Progress(SqliteCommand command)
    {
        Prepare(command, $$"""
            WITH providers AS (
                SELECT provider, remaining, allowance, reset_utc, problem, resume_utc FROM metadata_connections
                WHERE enabled AND provider IN ('tmdb','poiskkino','unofficial')
            ), assistance AS (
                SELECT j.title_id {{AssistanceDue}}
                  AND EXISTS (SELECT 1 FROM providers WHERE provider = 'tmdb' AND (problem IS NULL OR resume_utc <= $now))
                  AND EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND llm_recognition
                    AND (problem IS NULL OR resume_utc <= $now) AND (requests < allowance OR reset_utc <= $now))
            ), work AS (
                SELECT r.state, r.title_id, r.state <> 'Queued' AND i.active IS NOT 1 AS skipped,
                    (r.state = 'Searching' AND r.title_id IN (SELECT title_id FROM assistance)) OR
                    r.state = 'Queued' OR (i.active IS 1 AND EXISTS (
                        SELECT 1 FROM metadata_jobs j WHERE j.title_id = r.title_id AND j.manual
                        AND (j.provider IN (SELECT provider FROM providers) OR (j.provider = 'wikidata'
                            AND NOT EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'wikidata' AND NOT enabled)))
                    )) AS pending
                FROM metadata_refresh r LEFT JOIN metadata_inputs i USING(title_id)
            ), artwork AS (
                -- Первый проход входит в команду. Повторы идут в фоне по тем же заданиям.
                SELECT a.title_id, MAX(a.failures = 0) AS first_pass,
                    MIN(a.next_utc) FILTER (WHERE a.failures > 0) AS retry_utc
                FROM artwork_jobs a JOIN work w USING(title_id)
                WHERE w.state = 'Matched' AND NOT w.skipped AND a.manual_utc IS NOT NULL
                GROUP BY a.title_id
            )
            SELECT COUNT(*), COUNT(*) FILTER (WHERE pending),
                COUNT(*) FILTER (WHERE NOT pending AND NOT skipped AND state = 'Matched'),
                COUNT(*) FILTER (WHERE NOT pending AND NOT skipped AND state <> 'Matched' AND EXISTS (
                    SELECT 1 FROM metadata_jobs j WHERE j.title_id = work.title_id AND j.kind = 'Title'
                        AND j.reason IN ('Ambiguous','Conflict'))),
                COUNT(*) FILTER (WHERE skipped),
                (SELECT COUNT(*) FROM artwork WHERE first_pass), (SELECT MIN(retry_utc) FROM artwork),
                EXISTS (SELECT 1 FROM providers),
                EXISTS (SELECT 1 FROM providers WHERE (provider <> 'tmdb' AND remaining * 10 <= allowance AND reset_utc > $now)
                    OR (problem IN ('Daily','Limit','Rate','Total') AND (resume_utc IS NULL OR resume_utc > $now))),
                EXISTS (SELECT 1 FROM metadata_jobs WHERE manual AND status = 'Retry') OR
                EXISTS (SELECT 1 FROM providers WHERE problem IS NOT NULL AND (resume_utc IS NULL OR resume_utc > $now)),
                (SELECT COUNT(*) FROM artwork_jobs a JOIN work w USING(title_id)
                    WHERE w.state = 'Matched' AND NOT w.skipped AND a.season = -1 AND
                    (a.improve_stage IN ('BackdropSent','LogoSent') OR
                     (a.improve_stage IN ('Backdrop','Logo') AND EXISTS (
                        SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND llm_artwork
                          AND llm_art_problem IS NULL AND (problem IS NULL OR problem IN ('InvalidRequest','InvalidResponse')
                            OR resume_utc <= $now) AND (requests < allowance OR reset_utc <= $now))))),
                (SELECT COUNT(*) FROM artwork_jobs a JOIN work w USING(title_id)
                    WHERE w.state = 'Matched' AND NOT w.skipped AND a.improve_stage = 'Error')
            FROM work
            """, ("$now", DateTime.UtcNow.Ticks), ("$provider", TmdbLookup.Source), ("$rules", RulesVersion));
        using var row = command.ExecuteReader();
        row.Read();
        return new(row.GetInt32(0), row.GetInt32(1), row.GetInt32(2), row.GetInt32(3), row.GetInt32(4),
            row.GetInt32(5), row.IsDBNull(6) ? null : new DateTime(row.GetInt64(6), DateTimeKind.Utc),
            row.GetBoolean(7), row.GetBoolean(8), row.GetBoolean(9), row.GetInt32(10), row.GetInt32(11));
    }

    internal bool RequestRefresh()
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (Progress(command) is not { Connected: true, Busy: false })
            return false;

        // Один снимок состава по индексу. Подготовка запросов по 64 карточки
        // остаётся в Reconcile, без dirty и временного скрытия готовых данных.
        Prepare(command, """
            DELETE FROM metadata_refresh;
            INSERT INTO metadata_refresh(title_id)
            SELECT candidate.id FROM titles candidate WHERE EXISTS (SELECT 1

            """ + Eligible + ")");
        command.ExecuteNonQuery();
        Prepare(command, "SELECT COUNT(*) FROM metadata_refresh");
        if (command.ExecuteScalar() is 0L)
            return false;
        Execute(command, """
            UPDATE metadata_inputs SET generation = generation + 1
            WHERE title_id IN (SELECT title_id FROM metadata_refresh);
            """);
        transaction.Commit();
        folders.NotifyCatalog();
        return true;
    }

    // До входа в транзакцию публикации прежняя карточка доступна целиком.
    // Смена объекта снимает и его зависимые сезоны, кадры и другие связи.
    private void PrepareReplacement(SqliteCommand command, long title, MatchedTitle match)
    {
        Prepare(command, """
            SELECT 1 FROM metadata_links WHERE title_id = $id AND provider = $provider
                AND id_namespace = $space AND external_id = $external
            """, ("$id", title), ("$provider", provider), ("$space", match.Id.Namespace), ("$external", match.Id.Value));
        if (command.ExecuteScalar() == null)
            Execute(command, """
                DELETE FROM metadata_links WHERE title_id = $id;
                DELETE FROM metadata_jobs WHERE title_id = $id AND kind <> 'Title';
                """, ("$id", title));
        Execute(command, """
            UPDATE metadata_refresh SET state = 'Matched' WHERE title_id = $id;
            -- Остальные источники теперь только дополняют проверенный объект.
            UPDATE metadata_jobs SET manual = 0 WHERE title_id = $id AND kind = 'Title';
            DELETE FROM artwork_galleries WHERE title_id = $id AND season = -1;
            """, ("$id", title));
    }

    private void ScheduleRefreshDetails(SqliteCommand command, long title, MatchedSeries? series, DateTime now)
    {
        MarkArtwork(command, title, -1, now);
        Execute(command, """
            DELETE FROM artwork_picks WHERE title_id = $id AND role = 'Draft';
            UPDATE artwork_jobs SET improve_stage = CASE WHEN EXISTS (
                SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND llm_artwork)
                THEN 'Waiting' END WHERE title_id = $id AND season = -1
            """, ("$id", title));
        if (series == null)
            return;
        // Часть сезонов уже пришла в ходе проверки сериала. Повторный
        // запрос нужен только для остальных, даже если обычный срок далёк.
        var received = series.Seasons.Select(s => s.Number).ToArray();
        Execute(command, """
            UPDATE metadata_jobs SET manual = 1, status = 'Pending', priority = 0, failures = 0,
                next_attempt_utc = 0, reason = NULL, run_id = NULL
            WHERE title_id = $id AND provider = $provider AND kind = 'Season'
              AND season NOT IN (SELECT value FROM json_each($received));
            """, ("$id", title), ("$provider", provider), ("$received", JsonSerializer.Serialize(received)));
        foreach (var number in received)
        {
            if (series.Confirmation?.Seasons.Any(s => s.Number == number) == true)
                MarkArtwork(command, title, number, now);
            else
                RefreshSeasonDetails(command, title, number, now);
        }
    }

    private void RefreshSeasonDetails(SqliteCommand command, long title, int season, DateTime now)
    {
        MarkArtwork(command, title, season, now);
        Execute(command, """
            UPDATE metadata_jobs SET manual = 1, status = 'Pending', priority = 0, failures = 0,
                next_attempt_utc = 0, reason = NULL, run_id = NULL
            WHERE title_id = $id AND provider = $provider AND kind = 'SeasonNames' AND season = $season
              AND EXISTS (SELECT 1 FROM metadata_connections WHERE enabled AND provider IN ('poiskkino','unofficial')
                  AND provider <> $provider)
            """, ("$id", title), ("$provider", provider), ("$season", season));
    }

    private static void MarkArtwork(SqliteCommand command, long title, int season, DateTime now) =>
        Execute(command, """
            UPDATE artwork_jobs SET manual_utc = $now, revision = revision + 1, failures = 0, next_utc = 0
            WHERE title_id = $id AND season = $season
            """, ("$id", title), ("$season", season), ("$now", now.Ticks));
}
