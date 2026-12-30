using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Cinplex.Server.Metadata;

internal sealed partial class MetadataStore
{
    // Та же транзакция, что и у удаления токена. Устаревший ответ не должен
    // вернуть данные даже при удалении уже отключённого подключения.
    internal static void PurgeTmdb(SqliteCommand command)
    {
        MarkLegacyTmdbImages(command);
        Execute(command, """
            UPDATE metadata_inputs SET generation = generation + 1, dirty = 1
            WHERE title_id IN (SELECT title_id FROM metadata_links WHERE provider = 'tmdb');

            -- Возвращаем в очередь только зависевшие от TMDB карточки.
            -- Пересчёт dirty добавит и недостающие задания для новых сервисов.
            UPDATE metadata_jobs SET status = 'Pending', reason = NULL, match_issue = NULL,
                candidates = NULL, failures = 0, run_id = NULL, next_attempt_utc = 0
            WHERE provider IN ('poiskkino', 'unofficial') AND kind = 'Title'
              AND title_id IN (SELECT title_id FROM metadata_links WHERE provider = 'tmdb')
              AND NOT EXISTS (SELECT 1 FROM metadata_links l
                  WHERE l.title_id = metadata_jobs.title_id AND l.provider = metadata_jobs.provider
                    AND (l.object_type <> 'Series' OR EXISTS (
                        SELECT 1 FROM metadata_series s WHERE s.title_id = l.title_id AND s.provider = l.provider)));

            -- При удалении основной связи каскад снимает и зависимые сезоны,
            -- переводы и соответствия серий. Подтверждение без своего порядка
            -- серий само по себе не может быть источником каталога.
            DELETE FROM metadata_links WHERE object_type = 'Series' AND provider IN ('poiskkino', 'unofficial')
              AND title_id IN (SELECT title_id FROM metadata_series WHERE provider = 'tmdb')
              AND NOT EXISTS (SELECT 1 FROM metadata_series s WHERE s.title_id = metadata_links.title_id
                  AND s.provider = metadata_links.provider);
            DELETE FROM metadata_links WHERE provider = 'tmdb';
            DELETE FROM metadata_snapshots WHERE provider = 'tmdb';
            DELETE FROM metadata_jobs WHERE provider = 'tmdb';

            -- Галерея TMDB возможна и на карточке другого поставщика.
            -- При отключённом API в составе активных подключений изменений
            -- может не быть, поэтому отдельно отзываем задания графики.
            UPDATE artwork_jobs SET revision = revision + 1, next_utc = CASE
                WHEN (title_id, season) IN (
                    SELECT title_id, season FROM artwork_files WHERE provider = 'tmdb' OR tmdb_image = 1
                    UNION SELECT title_id, season FROM artwork_galleries WHERE provider = 'tmdb'
                ) THEN 0 ELSE next_utc END;
            DELETE FROM artwork_galleries WHERE provider = 'tmdb';
            DELETE FROM artwork_files WHERE provider = 'tmdb' OR tmdb_image = 1;
            DELETE FROM artwork_picks WHERE provider = 'tmdb' OR tmdb_image = 1;
            -- Макет может содержать фон TMDB при логотипе другого поставщика.
            DELETE FROM artwork_selection_log;
            """);
    }

    // До 8.4 сохранялись только поставщик галереи и хеш конкретного URL.
    // Хост определяем по доступным вариантам ссылки, а не по сроку кеша.
    private static void MarkLegacyTmdbImages(SqliteCommand command)
    {
        Prepare(command, """
            SELECT 1 FROM artwork_files WHERE tmdb_image IS NULL AND provider <> 'tmdb' LIMIT 1
            """);
        if (command.ExecuteScalar() == null)
            return;

        Prepare(command, """
            SELECT json_extract(item.value, '$.Url') FROM artwork_galleries g, json_each(g.candidates) item
            WHERE g.provider <> 'tmdb' AND instr(g.candidates, $cdn) > 0
            UNION SELECT backdrop FROM metadata_snapshots WHERE instr(backdrop, $cdn) = 1
            """, ("$cdn", TmdbRoutes.Images));
        var hashes = new HashSet<string>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                if (rows[0] is string url && url.StartsWith(TmdbRoutes.Images, StringComparison.Ordinal))
                    foreach (var version in ArtworkLinks.Versions(url))
                        hashes.Add(ArtworkChoice.HashUrl(version));
        Execute(command, """
            UPDATE artwork_files SET tmdb_image = 1
            WHERE tmdb_image IS NULL AND url_hash IN (SELECT value FROM json_each($hashes))
            """, ("$hashes", JsonSerializer.Serialize(hashes)));
    }
}
