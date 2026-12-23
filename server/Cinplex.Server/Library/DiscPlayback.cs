using System.Security.Cryptography;
using System.Text.Json;
using Cinplex.Server.BluRay;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

public sealed partial class LibraryStore
{
    internal sealed record DiscPart(long ClipId, VideoVersion Version, long Start45, long Duration45);
    internal sealed record DiscPlayback(VideoVersion Version, DiscPart[] Parts);

    internal DiscPlayback? PrepareDisc(long variant, CancellationToken token)
    {
        DiscPlayback? plan;
        using (var db = folders.Open())
        using (var transaction = db.BeginTransaction(deferred: true))
            plan = ReadPlayback(db, transaction, variant);
        if (plan == null)
            return null;

        // Проверяем файлы вне транзакции. При перемотке каждый GET сверит
        // ту же версию ещё раз, даже если на её месте появился другой M2TS.
        foreach (var part in plan.Parts.DistinctBy(p => p.Version))
        {
            using var video = OpenVideo(part.ClipId, part.Version, token);
            if (video == null || video.Stream.Length == 0)
                return null;
        }
        return plan;
    }

    private static DiscPlayback? ReadPlayback(SqliteConnection db, SqliteTransaction transaction, long variant)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$variant", variant);
        command.CommandText = """
            SELECT d.id, f.id, f.analysis_generation, l.asset_id, s.timeline_key, s.clip_ids
            FROM media_entries d JOIN media_folders f ON f.id = d.source_id
            JOIN asset_locations l ON l.entry_id = d.id
            JOIN variant_sources s ON s.asset_id = l.asset_id AND s.variant_id = l.variant_id
            JOIN video_variants v ON v.id = l.variant_id
            WHERE l.variant_id = $variant AND v.redirect_id IS NULL AND f.enabled
              AND d.kind = 'BluRay' AND d.present AND NOT d.unreadable
            ORDER BY d.id LIMIT 1
            """;
        long place, source, generation, asset;
        string key, ids;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read())
                return null;
            (place, source, generation, asset) = (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
            (key, ids) = (row.GetString(4), row.GetString(5));
        }
        var main = ReadDisc(command, place)?.Main;
        if (main == null || main.MultiAngle || main.TimelineKey() != key)
            return null;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$place", place);
        command.CommandText = """
            SELECT e.path_key, l.variant_id, e.id, l.asset_id, e.data_revision, p.id
            FROM media_entries d JOIN media_folders f ON f.id = d.source_id
            JOIN media_entries e ON e.source_id = d.source_id AND e.parent_key = d.path_key ||
                CASE WHEN d.path_key = '' AND upper(substr(f.path, -5)) = '\BDMV'
                    THEN 'STREAM\' ELSE 'BDMV\STREAM\' END
            JOIN media_entries p ON p.source_id = d.source_id AND p.path_key = e.parent_key
            JOIN asset_locations l ON l.entry_id = e.id JOIN assets a ON a.id = l.asset_id
            WHERE d.id = $place AND e.kind = 'Clip' AND e.present AND NOT e.unreadable
              AND e.size > 0 AND e.size = a.size AND e.modified_utc = a.modified_utc AND e.path_key LIKE '%.M2TS'
            """;
        var clips = new Dictionary<string, (long Id, VideoVersion Version)>();
        long? parent = null;
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var name = Path.GetFileNameWithoutExtension(rows.GetString(0));
                clips[name] = (rows.GetInt64(1), new VideoVersion(source, generation, rows.GetInt64(2),
                    rows.GetInt64(3), rows.GetInt64(4)));
                parent = rows.GetInt64(5);
            }
        }
        command.Parameters.Clear();
        if (parent == null || ReadTrail(command, source, parent) is not { Count: > 0 } trail ||
            trail.Any(e => e.Unreadable))
            return null;

        var parts = new List<DiscPart>();
        var assets = new List<long>();
        var seen = new HashSet<string>();
        foreach (var item in main.Items)
        {
            var start = item.Extent == ClipExtent.Whole ? item.In : item.ClipStart;
            if (start == null || item.In < start || !clips.TryGetValue(item.Clip, out var clip))
                return null;
            if (seen.Add(item.Clip))
                assets.Add(clip.Version.Asset);
            parts.Add(new DiscPart(clip.Id, clip.Version, item.In - start.Value, item.Duration));
        }
        if (JsonSerializer.Serialize(assets) != ids)
            return null;
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));
        return new DiscPlayback(new VideoVersion(source, generation, place, asset, 0, Montage: digest), [.. parts]);
    }
}
