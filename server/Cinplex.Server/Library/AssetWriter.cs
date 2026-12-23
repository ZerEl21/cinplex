using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

// Живёт одну транзакцию. Внутри только SQLite, никаких обращений к исходникам.
internal sealed partial class AssetWriter(SqliteTransaction transaction)
{
    private readonly Dictionary<(FileStamp, long?, long?), long> links = [];

    private SqliteCommand Query(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    internal long Bind(long place, LibraryEntry entry, AssetMatch match)
    {
        var stamp = entry.Stamp;
        var asset = match.AssetId;
        if (stamp is { Links: > 1, FileId: not null } shared &&
            links.TryGetValue((shared, entry.Size, entry.ModifiedUtc), out var sibling))
            asset ??= sibling;

        if (asset is null)
        {
            using var create = Query("""
                INSERT INTO assets(is_disc, volume, file_id, created_utc, size, modified_utc)
                VALUES ($disc, $volume, $file, $created, $size, $modified) RETURNING id
                """, ("$disc", entry.IsDirectory), ("$volume", stamp?.Volume), ("$file", stamp?.FileId),
                ("$created", stamp?.CreatedUtc), ("$size", entry.Size), ("$modified", entry.ModifiedUtc));
            asset = (long)create.ExecuteScalar()!;
        }
        else
        {
            using var update = Query("""
                UPDATE assets SET volume = COALESCE($volume, volume), file_id = COALESCE($file, file_id),
                    created_utc = $created, size = $size, modified_utc = $modified
                WHERE id = $asset AND (created_utc IS NULL OR size IS NOT $size OR modified_utc IS NOT $modified
                    OR (file_id IS NULL AND $file IS NOT NULL) OR (volume IS NULL AND $volume IS NOT NULL))
                """, ("$asset", asset), ("$volume", stamp?.Volume), ("$file", stamp?.FileId),
                ("$created", stamp?.CreatedUtc), ("$size", entry.Size), ("$modified", entry.ModifiedUtc));
            update.ExecuteNonQuery();
        }

        if (stamp is { Links: > 1, FileId: not null } linked)
            links[(linked, entry.Size, entry.ModifiedUtc)] = asset.Value;

        if (!match.SamePlace)
        {
            long? variant = entry.IsDirectory ? null : Variant(asset.Value, "", "");
            using var bind = Query("""
                INSERT INTO asset_locations(entry_id, asset_id, variant_id) VALUES ($place, $asset, $variant)
                ON CONFLICT(entry_id) DO UPDATE SET asset_id = excluded.asset_id, variant_id = excluded.variant_id
                """, ("$place", place), ("$asset", asset), ("$variant", variant));
            bind.ExecuteNonQuery();
        }

        if (entry.Kind == EntryKind.Video && match.CopyFrom is long old)
            CopyAnalysis(old, place, asset.Value);
        return asset.Value;
    }

    private long Variant(long asset, string timeline, string clips)
    {
        using var lookup = Query("""
            SELECT variant_id FROM variant_sources
            WHERE asset_id = $asset AND timeline_key = $key AND clip_ids = $clips
            """, ("$asset", asset), ("$key", timeline), ("$clips", clips));
        if (lookup.ExecuteScalar() is long known)
            return known;

        using var create = Query("INSERT INTO video_variants DEFAULT VALUES RETURNING id");
        var id = (long)create.ExecuteScalar()!;
        using var link = Query("""
            INSERT INTO variant_sources(asset_id, timeline_key, clip_ids, variant_id)
            VALUES ($asset, $key, $clips, $id)
            """, ("$asset", asset), ("$key", timeline), ("$clips", clips), ("$id", id));
        link.ExecuteNonQuery();
        return id;
    }

    private void CopyAnalysis(long old, long place, long asset)
    {
        // При возврате в то же место NOT present уже увеличил ревизию
        // в этой транзакции. Старое задание больше не может записать ответ.
        using var copy = Query("""
            INSERT INTO video_analysis(entry_id, data_revision, size, modified_utc, video, tracks, issue, embedded)
            SELECT e.id, e.data_revision, a.size, a.modified_utc, a.video, a.tracks, a.issue, a.embedded
            FROM media_entries e JOIN media_entries prev ON prev.id = $old
            JOIN asset_locations l ON l.entry_id = prev.id AND l.asset_id = $asset
            JOIN video_analysis a ON a.entry_id = prev.id AND a.data_revision = prev.data_revision - ($old = $place)
            WHERE e.id = $place AND prev.kind = 'Video'
              AND e.size = a.size AND e.modified_utc = a.modified_utc AND (a.issue IS NULL OR a.issue = 'Invalid')
            ON CONFLICT(entry_id) DO UPDATE SET data_revision = excluded.data_revision,
                size = excluded.size, modified_utc = excluded.modified_utc,
                video = excluded.video, tracks = excluded.tracks, issue = excluded.issue, embedded = excluded.embedded,
                preview = NULL
            """, ("$old", old), ("$place", place), ("$asset", asset));
        copy.ExecuteNonQuery();
    }
}
