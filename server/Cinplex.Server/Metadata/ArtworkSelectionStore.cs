using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Cinplex.Server.Metadata;

internal sealed record SelectionInput(string Code, string Provider, int Width, int Height, string Original, string Preview,
    bool Standard = false);

internal sealed partial class MetadataStore
{
    internal bool RenewPick(ArtworkJob job, DuePick pick, ArtworkOption file) =>
        ArtworkCurrent(job, DateTime.UtcNow, command =>
        {
            if (file.Image.Key == pick.Key)
                Execute(command, """
                    UPDATE artwork_picks SET refresh_utc = $refresh, expires_utc = $expires, url_hash = $hash
                    WHERE title_id = $id AND role = $role AND file_key = $key
                    """, ("$refresh", file.Refresh.Ticks), ("$expires", file.Until.Ticks), ("$hash", file.Hash),
                    ("$id", job.Title), ("$role", pick.Role), ("$key", pick.Key));
            else
                Execute(command, """
                    UPDATE artwork_jobs SET improve_stage = 'Waiting', improve_manual = 0,
                        improve_retry_utc = NULL, improve_failures = 0 WHERE title_id = $id AND season = -1
                        AND improve_stage = 'Done' AND EXISTS (
                            SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND llm_artwork)
                    """, ("$id", job.Title));
        });

    internal void RecoverSelection(long? title = null)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        Execute(command, """
            UPDATE artwork_jobs SET improve_stage = 'Error'
            WHERE ($id IS NULL OR title_id = $id) AND improve_stage IN ('LogoSent','BackdropSent');
            DELETE FROM artwork_picks WHERE role = 'Draft' AND ($id IS NULL OR title_id = $id)
              AND NOT EXISTS (SELECT 1 FROM artwork_jobs j WHERE j.title_id = artwork_picks.title_id
                AND j.season = -1 AND j.improve_stage = 'Logo')
            """, ("$id", title));
    }

    // Повторяем только подготовку до отправки. Для логотипов сохраняем
    // уже выбранный фон, чтобы повтор загрузки не дублировал платный вызов.
    internal bool DeferSelection(ArtworkJob job)
    {
        if (job.ImproveFailures >= 2)
            return SaveSelection(job, [], false, true);
        var now = DateTime.UtcNow;
        var retry = now.AddMinutes(job.ImproveFailures == 0 ? 2 : 10);
        return ArtworkCurrent(job, now, command => Execute(command, """
            UPDATE artwork_jobs SET improve_retry_utc = $retry, improve_failures = improve_failures + 1
            WHERE title_id = $id AND season = -1 AND improve_stage = $stage AND improve_failures = $failures
            """, ("$id", job.Title), ("$stage", job.ImproveStage), ("$retry", retry.Ticks), ("$failures", job.ImproveFailures)));
    }

    // В той же транзакции, что списывает запрос. После прерывания Sent
    // не становится готовым заданием до следующего обновления метаданных.
    internal bool MarkSelectionSent(SqliteCommand command, ArtworkJob job, SelectionRequest request,
        SelectionInput[] inputs, DateTime until)
    {
        var now = DateTime.UtcNow;
        if (!CheckArtwork(command, job, now, true))
            return false;
        Prepare(command, """
            UPDATE artwork_jobs SET improve_stage = $stage || 'Sent', improve_retry_utc = NULL, improve_failures = 0
            WHERE title_id = $id AND season = -1 AND improve_stage = $stage
                AND EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'llm'
                    AND enabled AND llm_artwork AND llm_art_revision = $llm)
                AND ($stage = 'Backdrop' OR EXISTS (SELECT 1 FROM artwork_picks WHERE title_id = $id
                    AND role = 'Draft' AND file_key = $draft AND expires_utc > $now))
            """, ("$stage", job.ImproveStage), ("$id", job.Title), ("$llm", job.LlmRevision),
            ("$draft", job.Draft), ("$now", now.Ticks));
        if (command.ExecuteNonQuery() != 1)
            return false;
        // Запись до HTTP не подтверждает доставку. Только проверенный ответ
        // с оценкой каждого кода подтверждает завершение запроса.
        var expires = new[] { now.AddDays(7), until, job.Until }.Min();
        Execute(command, """
            INSERT INTO artwork_selection_log(title_id, role, started_utc, expires_utc, prompt, model, protocol, effort,
                request_hash, inputs, outcome)
            VALUES ($id, $role, $now, MIN($until, COALESCE((
                SELECT expires_utc FROM artwork_picks WHERE title_id = $id AND role = 'Draft'
            ), $until)), $prompt, $model, $protocol, $effort, $hash, $inputs, 'Pending');
            DELETE FROM artwork_selection_log WHERE id IN (
                SELECT id FROM artwork_selection_log WHERE title_id = $id AND role = $role
                ORDER BY id DESC LIMIT -1 OFFSET 3
            )
            """, ("$id", job.Title), ("$role", job.ImproveStage), ("$now", now.Ticks), ("$until", expires.Ticks),
            ("$prompt", job.ImproveStage == "Logo" ? LlmArtworkProtocol.Logo : LlmArtworkProtocol.Designer),
            ("$model", request.Model), ("$protocol", request.Protocol), ("$effort", request.Effort),
            ("$hash", request.BodyHash), ("$inputs", JsonSerializer.Serialize(inputs)));
        Execute(command, """
            UPDATE metadata_refresh SET artwork_calls = artwork_calls + 1
            WHERE title_id = $id AND state = 'Matched' AND EXISTS (
                SELECT 1 FROM artwork_jobs WHERE title_id = $id AND season = -1 AND improve_manual)
            """, ("$id", job.Title));
        return true;
    }

    internal bool SaveSelection(ArtworkJob job, ArtworkOption[] ranked, bool sent, bool failed, string? evaluation = null)
    {
        var logo = job.ImproveStage == "Logo";
        var winner = ranked.FirstOrDefault();
        var now = DateTime.UtcNow;
        var saved = false;
        lock (folders.Artwork.Publication)
        {
            if (winner != null && (winner.Until <= now || !folders.Artwork.Write(winner.Image, winner.Bytes)))
                failed = true;
            ArtworkCurrent(job, now, command =>
            {
                Prepare(command, """
                    SELECT 1 FROM artwork_jobs
                    WHERE title_id = $id AND season = -1 AND improve_stage = $expected
                      AND EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'llm'
                        AND enabled AND llm_artwork AND llm_art_revision = $llm)
                    """, ("$id", job.Title), ("$expected", job.ImproveStage + (sent ? "Sent" : "")),
                    ("$llm", job.LlmRevision));
                if (command.ExecuteScalar() == null)
                    return;
                if (sent)
                    Execute(command, """
                        UPDATE artwork_selection_log SET outcome = $outcome, evaluation = $evaluation
                        WHERE id = (SELECT MAX(id) FROM artwork_selection_log WHERE title_id = $id AND role = $role)
                          AND outcome = 'Pending'
                        """, ("$id", job.Title), ("$role", job.ImproveStage), ("$outcome", evaluation == null ? "Error" : "Accepted"),
                        ("$evaluation", evaluation));
                if (logo && !failed)
                {
                    Prepare(command, """
                        SELECT 1 FROM artwork_picks WHERE title_id = $id AND role = 'Draft'
                            AND file_key = $key AND expires_utc > $now
                        """, ("$id", job.Title), ("$key", job.Draft), ("$now", now.Ticks));
                    failed = command.ExecuteScalar() == null;
                }
                if (!failed && (logo || winner == null))
                {
                    // Пустой рейтинг оставляет штатный выбор соответствующей роли.
                    Execute(command, """
                        DELETE FROM artwork_picks WHERE title_id = $id AND role IN ('Backdrop','Logo');
                        UPDATE artwork_picks SET role = 'Backdrop' WHERE title_id = $id AND role = 'Draft' AND $logo
                        """, ("$id", job.Title), ("$logo", logo));
                }
                if (failed || !logo)
                    Execute(command, "DELETE FROM artwork_picks WHERE title_id = $id AND role = 'Draft'", ("$id", job.Title));
                if (!failed && winner != null)
                {
                    Execute(command, """
                        INSERT INTO artwork_picks(title_id, role, provider, external_id, tmdb_image, file_key, url_hash,
                            mime, width, height, expires_utc, refresh_utc, prompt, ranking)
                        VALUES ($id, $role, $source, $external, $tmdb, $key, $hash, $mime, $width, $height,
                            $expires, $refresh, $prompt, $ranking)
                        """, ("$id", job.Title), ("$role", logo ? "Logo" : "Draft"),
                        ("$source", winner.Gallery.Provider), ("$external", winner.Gallery.Id),
                        ("$tmdb", winner.TmdbImage), ("$key", winner.Image.Key), ("$hash", winner.Hash),
                        ("$mime", winner.Image.Mime), ("$width", winner.Image.Width), ("$height", winner.Image.Height),
                        ("$expires", winner.Until.Ticks), ("$refresh", winner.Refresh.Ticks),
                        ("$prompt", logo ? LlmArtworkProtocol.Logo : LlmArtworkProtocol.Designer),
                        ("$ranking", JsonSerializer.Serialize(ranked.Select(r => r.Image.Key))));
                }
                var stage = failed ? "Error" : !logo && winner != null ? "Logo" : "Done";
                Execute(command, """
                    UPDATE artwork_jobs SET improve_stage = $stage, next_utc = MIN(next_utc, $refresh),
                        improve_retry_utc = NULL, improve_failures = 0
                    WHERE title_id = $id AND season = -1
                    """, ("$id", job.Title), ("$stage", stage), ("$refresh", winner?.Refresh.Ticks ?? DateTime.MaxValue.Ticks));
                saved = true;
            });
        }
        return saved;
    }
}
