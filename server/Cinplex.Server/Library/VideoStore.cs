using System.Text.Json;
using Cinplex.Server.Probe;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

public sealed partial class LibraryStore
{
    internal PosterCache Posters => folders.Posters;

    // У выбранного MPLS уже есть список физических исходников, в том числе
    // для плейлиста с перенаправлением на один полный клип.
    private const string SelectedClips = """
        WITH clips AS (
            SELECT DISTINCT e.id FROM media_entries d
            JOIN media_folders f ON f.id = d.source_id
            JOIN asset_locations l ON l.entry_id = d.id
            JOIN variant_sources s ON s.variant_id = l.variant_id
            JOIN json_each(s.clip_ids) item
            JOIN asset_locations c ON c.asset_id = item.value
            JOIN media_entries e ON e.id = c.entry_id AND e.source_id = d.source_id
            WHERE d.source_id = $source AND d.kind = 'BluRay' AND d.present AND NOT d.unreadable
              AND e.kind = 'Clip' AND e.present AND NOT e.unreadable AND e.path_key LIKE '%.M2TS'
              AND e.parent_key = d.path_key || CASE WHEN d.path_key = '' AND upper(substr(f.path, -5)) = '\BDMV'
                  THEN 'STREAM\' ELSE 'BDMV\STREAM\' END
        )

        """;

    internal (List<LibraryEntry> Files, int Errors, int Clips) PendingVideos(long source, long scan, CancellationToken token,
        IEnumerable<long>? pending = null)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        // Ошибки соседних веток не должны исчезать при точечном обновлении.
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$scan", scan);
        command.Parameters.AddWithValue("$pending", JsonSerializer.Serialize(pending ?? []));
        command.CommandText = SelectedClips + """
            SELECT COUNT(*), (SELECT COUNT(*) FROM clips) FROM video_analysis a JOIN media_entries e ON e.id = a.entry_id
            WHERE a.issue IS NOT NULL AND a.issue <> 'Waiting'
              AND (a.issue = 'Invalid' OR (e.seen <> $scan AND e.id NOT IN (SELECT value FROM json_each($pending))))
              AND e.source_id = $source AND (e.kind = 'Video' OR e.id IN clips) AND e.present
              AND e.data_revision = a.data_revision AND e.size = a.size AND e.modified_utc = a.modified_utc
            """;
        int errors, clips;
        using (var counts = command.ExecuteReader())
        {
            counts.Read();
            errors = counts.GetInt32(0);
            clips = counts.GetInt32(1);
        }
        // seen выбирает новые задания только в момент передачи из сканера.
        // Сверяем также остаток предыдущих обходов, включая выполняемое задание.
        command.CommandText = SelectedClips + """
            SELECT e.id, e.relative_path, e.size, e.modified_utc, e.data_revision,
                   s.created_utc, s.volume, s.file_id, l.asset_id, l.variant_id, a.video IS NOT NULL,
                   a.embedded, json_extract(a.video, '$.Container'), json_extract(a.embedded, '$.Poster'), f.analysis_generation,
                   json_extract(a.video, '$.DvProfile') IS 7 AND json_type(a.video, '$.DvLayer') IS NULL AS needs_layer,
                   e.kind, e.kind = 'Clip' AND a.video IS NOT NULL AND
                       (json_type(a.tracks, '$.Audio[0]') IS NOT NULL OR json_type(a.tracks, '$.Subtitles[0]') IS NOT NULL)
                       AND json_type(a.tracks, '$.Audio[0].Pid') IS NULL
                       AND json_type(a.tracks, '$.Subtitles[0].Pid') IS NULL AS needs_pids
            FROM media_entries e LEFT JOIN video_analysis a ON e.id = a.entry_id
              AND e.data_revision = a.data_revision AND e.size = a.size AND e.modified_utc = a.modified_utc
            JOIN asset_locations l ON l.entry_id = e.id JOIN assets s ON s.id = l.asset_id
            JOIN media_folders f ON e.source_id = f.id AND f.enabled
            WHERE e.source_id = $source AND (e.kind = 'Video' OR e.id IN clips) AND e.present
              AND (e.seen = $scan OR e.id IN (SELECT value FROM json_each($pending)))
              AND (a.entry_id IS NULL OR a.issue <> 'Invalid' OR needs_layer OR needs_pids OR (e.kind = 'Video' AND a.video IS NOT NULL AND
                  (a.embedded IS NULL OR json_extract(a.embedded, '$.Poster') IS NOT NULL OR
                   json_extract(a.embedded, '$.Cover') IN ('CacheError', 'ReadError'))))
            ORDER BY e.id
            """;
        using var rows = command.ExecuteReader();
        var files = new List<LibraryEntry>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var refreshLayer = rows.GetBoolean(15);
            if (!refreshLayer && !rows.IsDBNull(13) && Posters.Exists(rows.GetString(13)))
                continue;
            files.Add(new LibraryEntry(rows.GetString(1), Enum.Parse<EntryKind>(rows.GetString(16)), rows.GetInt64(2),
                rows.GetInt64(3), rows.GetInt64(0))
            {
                DataRevision = rows.GetInt64(4),
                AssetId = rows.GetInt64(8),
                VariantId = rows.GetInt64(9),
                HasAnalysis = rows.GetBoolean(10),
                RefreshDvLayer = refreshLayer,
                RefreshClipTracks = rows.GetBoolean(17),
                CachedEmbedded = rows.IsDBNull(11) ? null : rows.GetString(11),
                CachedFormat = rows.IsDBNull(12) ? null : rows.GetString(12),
                SourceGeneration = rows.GetInt64(14),
                Stamp = rows.IsDBNull(7) ? null : new FileStamp(rows.GetInt64(5), rows.GetInt64(6), rows.GetString(7))
            });
        }
        return (files, errors, clips);
    }

    internal bool TrySaveVideo(long source, LibraryEntry file, ProbeResult result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        // Другой обход может уже проверить этот же файл. Важна ревизия данных,
        // а пропуск одной устаревшей записи не должен прерывать анализ соседей.
        command.CommandText = """
            INSERT INTO video_analysis(entry_id, data_revision, size, modified_utc, video, tracks, issue, embedded, preview)
            SELECT e.id, e.data_revision, e.size, e.modified_utc,
                   CASE WHEN $layer AND $video IS NOT NULL THEN json_set(a.video, '$.DvLayer', json_extract($video, '$.DvLayer'))
                        WHEN $cached THEN a.video ELSE $video END,
                   CASE WHEN $pids AND $tracks IS NOT NULL THEN $tracks
                        WHEN $cached THEN a.tracks ELSE $tracks END,
                   CASE WHEN NOT $cached THEN $issue END,
                   CASE WHEN $cached AND $embedded IS NULL THEN a.embedded ELSE $embedded END, $preview
            FROM media_entries e JOIN media_folders f ON e.source_id = f.id
            JOIN asset_locations l ON l.entry_id = e.id
            LEFT JOIN video_analysis a ON a.entry_id = e.id AND a.data_revision = e.data_revision
            WHERE e.id = $id AND e.source_id = $source AND f.enabled AND e.kind = $kind AND e.kind IN ('Video','Clip')
              AND e.relative_path = $path AND l.asset_id = $asset AND l.variant_id = $variant
              AND f.analysis_generation = $generation
              AND (a.video IS NOT NULL) = $cached AND a.embedded IS $previous
              AND (NOT $layer OR json_type(a.video, '$.DvLayer') IS NULL)
              AND (NOT $pids OR (json_type(a.tracks, '$.Audio[0].Pid') IS NULL
                            AND json_type(a.tracks, '$.Subtitles[0].Pid') IS NULL))
              AND e.present AND e.data_revision = $revision AND e.size = $size AND e.modified_utc = $modified
            ON CONFLICT(entry_id) DO UPDATE SET data_revision = excluded.data_revision,
                size = excluded.size, modified_utc = excluded.modified_utc,
                video = excluded.video, tracks = excluded.tracks, issue = excluded.issue, embedded = excluded.embedded,
                preview = excluded.preview
            """;
        command.Parameters.AddWithValue("$id", file.Id);
        command.Parameters.AddWithValue("$kind", file.Kind.ToString());
        command.Parameters.AddWithValue("$path", file.RelativePath);
        command.Parameters.AddWithValue("$asset", file.AssetId!.Value);
        command.Parameters.AddWithValue("$variant", file.VariantId!.Value);
        command.Parameters.AddWithValue("$cached", file.HasAnalysis);
        command.Parameters.AddWithValue("$layer", file.RefreshDvLayer);
        command.Parameters.AddWithValue("$pids", file.RefreshClipTracks);
        command.Parameters.AddWithValue("$previous", (object?)file.CachedEmbedded ?? DBNull.Value);
        var metadata = file.Kind == EntryKind.Clip ? null : result.Metadata ?? (file.HeadersOnly && result.Issue == ProbeIssue.Invalid
            ? new EmbeddedInfo(null, [], "InvalidHeaders") : null);
        command.Parameters.AddWithValue("$embedded", metadata == null ? DBNull.Value : JsonSerializer.Serialize(metadata));
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$generation", file.SourceGeneration);
        command.Parameters.AddWithValue("$revision", file.DataRevision);
        command.Parameters.AddWithValue("$size", file.Size!.Value);
        command.Parameters.AddWithValue("$modified", file.ModifiedUtc!.Value);
        command.Parameters.AddWithValue("$video", result.Analysis is null ? DBNull.Value : JsonSerializer.Serialize(result.Analysis.Video));
        command.Parameters.AddWithValue("$tracks", result.Analysis is null ? DBNull.Value : JsonSerializer.Serialize(result.Analysis.Tracks));
        command.Parameters.AddWithValue("$issue", (object?)result.Issue?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$preview", result.Preview == null ? DBNull.Value : JsonSerializer.Serialize(result.Preview));
        token.ThrowIfCancellationRequested();
        if (command.ExecuteNonQuery() != 1)
            return false;
        if (metadata != null)
            new CatalogWriter(transaction, token).Refresh([file.Id], force: file.CachedEmbedded != null);
        // Даже без тегов ffprobe может впервые дать длительность для поиска.
        var duration = (result.Analysis ?? result.Preview)?.Video.DurationMs;
        if (!file.HasAnalysis && file.Kind == EntryKind.Video)
        {
            command.CommandText = """
                UPDATE metadata_inputs SET dirty = 1, generation = generation + 1
                WHERE dirty = 0 AND title_id IN (
                    SELECT c.title_id FROM catalog_links c JOIN recognition_results r ON r.entry_id = c.entry_id
                    WHERE c.entry_id = $id AND c.role = 'Movie' AND (
                        (r.decision = 'MissingYear' AND $video IS NOT NULL AND $duration > 0)
                        OR (namesake_ms IS NOT NULL AND namesake_ms IS NOT $duration)
                        OR ($duration > 0 AND EXISTS (SELECT 1 FROM metadata_jobs j
                            WHERE j.title_id = c.title_id AND j.status = 'NoMatch'
                              AND (j.llm_outcome = 'Waiting'
                                OR (j.match_issue = 'MultipleCandidates' AND j.duration_ms IS NOT $duration))))))
                """;
            command.Parameters.AddWithValue("$duration", (object?)duration ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        if (metadata != null)
            folders.NotifyCatalog();
        return true;
    }
}
