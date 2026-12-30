using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Cinplex.Server.Metadata;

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
                    UPDATE artwork_jobs SET improve_stage = 'Waiting', improve_manual = 0 WHERE title_id = $id AND season = -1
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

    // В той же транзакции, что списывает запрос. После прерывания Sent
    // не становится готовым заданием до следующего обновления метаданных.
    internal bool MarkSelectionSent(SqliteCommand command, ArtworkJob job)
    {
        var now = DateTime.UtcNow;
        if (!CheckArtwork(command, job, now, true))
            return false;
        Prepare(command, """
            UPDATE artwork_jobs SET improve_stage = $stage || 'Sent'
            WHERE title_id = $id AND season = -1 AND improve_stage = $stage
                AND EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'llm'
                    AND enabled AND llm_artwork AND llm_art_revision = $llm)
                AND ($stage = 'Backdrop' OR EXISTS (SELECT 1 FROM artwork_picks WHERE title_id = $id
                    AND role = 'Draft' AND file_key = $draft AND expires_utc > $now))
            """, ("$stage", job.ImproveStage), ("$id", job.Title), ("$llm", job.LlmRevision),
            ("$draft", job.Draft), ("$now", now.Ticks));
        if (command.ExecuteNonQuery() != 1)
            return false;
        Execute(command, """
            UPDATE metadata_refresh SET artwork_calls = artwork_calls + 1
            WHERE title_id = $id AND state = 'Matched' AND EXISTS (
                SELECT 1 FROM artwork_jobs WHERE title_id = $id AND season = -1 AND improve_manual)
            """, ("$id", job.Title));
        return true;
    }

    internal bool SaveSelection(ArtworkJob job, ArtworkOption[] ranked, bool sent, bool failed)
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
                    UPDATE artwork_jobs SET improve_stage = $stage, next_utc = MIN(next_utc, $refresh)
                    WHERE title_id = $id AND season = -1
                    """, ("$id", job.Title), ("$stage", stage), ("$refresh", winner?.Refresh.Ticks ?? DateTime.MaxValue.Ticks));
                saved = true;
            });
        }
        return saved;
    }
}
