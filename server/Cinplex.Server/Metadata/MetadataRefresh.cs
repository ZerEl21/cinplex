using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Cinplex.Server.Metadata;

internal sealed record RefreshProgress(int Total, int Pending, int Updated, int Ambiguous, int Skipped,
    int ArtworkPending, DateTime? ArtworkRetryUtc, bool Connected, bool Limited, bool Retry,
    int Improvements, int ImprovementErrors)
{
    // Остаток считаем по уникальным карточкам. Модель может выбирать фон сериала,
    // пока обычная очередь ещё загружает изображения отдельных сезонов.
    internal int Remaining { get; init; }
    internal int ImagesLeft { get; init; }
    internal int WaitingForImages { get; init; }
    internal int Backdrops { get; init; }
    internal int Logos { get; init; }
    internal int ArtworkSent { get; init; }
    internal int ImprovementsDone { get; init; }
    internal int Recognizing { get; init; }
    internal int RecognitionDeferred { get; init; }
    internal int? RecognitionCalls { get; init; }
    internal int? ArtworkCalls { get; init; }
    internal int ModelLeft => WaitingForImages + Backdrops + Logos;
    internal bool Busy => Connected && (Pending > RecognitionDeferred || ArtworkPending > 0 || Improvements > 0);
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
            ), model AS (
                SELECT llm_recognition, llm_artwork, llm_art_problem, problem, resume_utc,
                    (requests < allowance OR reset_utc <= $now) AS budget
                FROM metadata_connections WHERE provider = 'llm' AND enabled
            ), assistance AS (
                SELECT j.title_id {{AssistanceDue}}
                  AND EXISTS (SELECT 1 FROM providers WHERE provider = 'tmdb' AND (problem IS NULL OR resume_utc <= $now))
                  AND EXISTS (SELECT 1 FROM model WHERE llm_recognition)
            ), work AS (
                SELECT r.state, r.title_id, r.recognition_calls, r.artwork_calls,
                    r.state <> 'Queued' AND i.active IS NOT 1 AS skipped,
                    (r.state = 'Searching' AND r.title_id IN (SELECT title_id FROM assistance)) AS needs_model,
                    EXISTS (SELECT 1 FROM metadata_jobs j WHERE j.title_id = r.title_id AND j.manual
                        AND j.status = 'Running' AND j.llm_outcome = 'Sent') AS recognizing,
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
            ), progress AS (
                SELECT w.*, a.first_pass, a.retry_utc,
                    CASE WHEN NOT w.skipped AND w.state = 'Matched' AND j.improve_manual
                        AND j.improve_stage IN ('Backdrop','Logo') AND j.improve_retry_utc > $now
                        THEN j.improve_retry_utc END AS selection_retry,
                    CASE WHEN NOT w.skipped AND w.state = 'Matched' AND (j.improve_manual OR w.artwork_calls IS NULL)
                        THEN CASE WHEN j.improve_stage IN ('Backdrop','Logo') AND j.improve_retry_utc > $now
                            THEN 'Waiting' ELSE j.improve_stage END END AS stage
                FROM work w LEFT JOIN artwork a USING(title_id)
                    LEFT JOIN artwork_jobs j ON j.title_id = w.title_id AND j.season = -1
            )
            SELECT COUNT(*), COUNT(*) FILTER (WHERE pending OR needs_model),
                COUNT(*) FILTER (WHERE NOT pending AND NOT needs_model AND NOT skipped AND state = 'Matched'),
                COUNT(*) FILTER (WHERE NOT pending AND NOT needs_model AND NOT skipped AND state <> 'Matched' AND EXISTS (
                    SELECT 1 FROM metadata_jobs j WHERE j.title_id = progress.title_id AND j.kind = 'Title'
                        AND j.reason IN ('Ambiguous','Conflict'))),
                COUNT(*) FILTER (WHERE skipped),
                COUNT(*) FILTER (WHERE first_pass), MIN(COALESCE(MIN(retry_utc, selection_retry), retry_utc, selection_retry)),
                EXISTS (SELECT 1 FROM providers),
                EXISTS (SELECT 1 FROM providers WHERE (provider <> 'tmdb' AND remaining * 10 <= allowance AND reset_utc > $now)
                    OR (problem IN ('Daily','Limit','Rate','Total') AND (resume_utc IS NULL OR resume_utc > $now))),
                EXISTS (SELECT 1 FROM metadata_jobs WHERE manual AND status = 'Retry') OR
                EXISTS (SELECT 1 FROM providers WHERE problem IS NOT NULL AND (resume_utc IS NULL OR resume_utc > $now)),
                COUNT(*) FILTER (WHERE stage IN ('BackdropSent','LogoSent') OR
                    (stage IN ('Backdrop','Logo') AND EXISTS (
                        SELECT 1 FROM model WHERE llm_artwork AND budget AND llm_art_problem IS NULL
                          AND (problem IS NULL OR problem IN ('InvalidRequest','InvalidResponse') OR resume_utc <= $now)))),
                COUNT(*) FILTER (WHERE stage = 'Error'),
                COUNT(*) FILTER (WHERE NOT skipped AND (pending OR needs_model OR first_pass OR retry_utc IS NOT NULL
                    OR stage IN ('Waiting','Backdrop','BackdropSent','Logo','LogoSent'))) AS remaining_titles,
                COUNT(*) FILTER (WHERE first_pass OR retry_utc IS NOT NULL OR selection_retry IS NOT NULL) AS images_left,
                COUNT(*) FILTER (WHERE stage = 'Waiting') AS waiting_for_images,
                COUNT(*) FILTER (WHERE stage IN ('Backdrop','BackdropSent')) AS backdrops,
                COUNT(*) FILTER (WHERE stage IN ('Logo','LogoSent')) AS logos,
                COUNT(*) FILTER (WHERE stage IN ('BackdropSent','LogoSent')) AS sent,
                COUNT(*) FILTER (WHERE stage = 'Done') AS improved,
                COUNT(*) FILTER (WHERE recognizing) AS recognizing,
                COUNT(*) FILTER (WHERE needs_model AND NOT EXISTS (
                    SELECT 1 FROM model WHERE budget AND (problem IS NULL OR resume_utc <= $now))) AS deferred,
                SUM(recognition_calls) AS recognition_calls, SUM(artwork_calls) AS artwork_calls
            FROM progress
            """, ("$now", DateTime.UtcNow.Ticks), ("$provider", TmdbLookup.Source), ("$rules", RulesVersion));
        using var row = command.ExecuteReader();
        row.Read();
        return new(row.GetInt32(0), row.GetInt32(1), row.GetInt32(2), row.GetInt32(3), row.GetInt32(4),
            row.GetInt32(5), row.IsDBNull(6) ? null : new DateTime(row.GetInt64(6), DateTimeKind.Utc),
            row.GetBoolean(7), row.GetBoolean(8), row.GetBoolean(9), row.GetInt32(10), row.GetInt32(11))
        {
            Remaining = row.GetInt32(row.GetOrdinal("remaining_titles")),
            ImagesLeft = row.GetInt32(row.GetOrdinal("images_left")),
            WaitingForImages = row.GetInt32(row.GetOrdinal("waiting_for_images")),
            Backdrops = row.GetInt32(row.GetOrdinal("backdrops")),
            Logos = row.GetInt32(row.GetOrdinal("logos")),
            ArtworkSent = row.GetInt32(row.GetOrdinal("sent")),
            ImprovementsDone = row.GetInt32(row.GetOrdinal("improved")),
            Recognizing = row.GetInt32(row.GetOrdinal("recognizing")),
            RecognitionDeferred = row.GetInt32(row.GetOrdinal("deferred")),
            RecognitionCalls = row["recognition_calls"] is long recognition ? (int)recognition : null,
            ArtworkCalls = row["artwork_calls"] is long artwork ? (int)artwork : null
        };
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
            INSERT INTO metadata_refresh(title_id, recognition_calls, artwork_calls)
            SELECT candidate.id, 0, 0 FROM titles candidate WHERE EXISTS (SELECT 1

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
            UPDATE artwork_jobs SET improve_manual = 1, improve_retry_utc = NULL, improve_failures = 0,
                improve_stage = CASE WHEN EXISTS (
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
