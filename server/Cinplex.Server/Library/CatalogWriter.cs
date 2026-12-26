using System.Text.Json;
using System.Text.Json.Serialization;
using Cinplex.Server.Probe;
using Cinplex.Server.Recognition;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

// Одна транзакция с публикацией порции дерева или выбором MPLS.
// Никакого чтения медиа. Для сопоставления берём только связанные ключи.
internal sealed partial class CatalogWriter(SqliteTransaction transaction, CancellationToken token = default)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HashSet<string> affected = [];

    private SqliteCommand Query(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Query(sql, parameters);
        command.ExecuteNonQuery();
    }

    internal void IncludeSource(long source)
    {
        using var command = Query("""
            SELECT k.match_key FROM media_entries e JOIN recognition_keys k ON k.entry_id = e.id
            WHERE e.source_id = $source AND e.present
            """, ("$source", source));
        using var rows = command.ExecuteReader();
        while (rows.Read())
            affected.Add(rows.GetString(0));
    }

    private sealed record Input(long Entry, string Root, string Path, EntryKind Kind, bool Present,
        long Asset, long? Variant, string? Playlist, long? EmbeddedRevision, string? Embedded, string? DiscNames);

    internal void Refresh(IEnumerable<long> entries, bool force = false)
    {
        var ids = JsonSerializer.Serialize(entries);
        // Для диска доступный вариант уже подтверждён DiscDetails и составом клипов.
        // Важен и номер плейлиста при совпадении шкал двух номеров.
        using var read = Query("""
            WITH inputs AS (
                SELECT e.id, f.path, e.relative_path, e.kind, e.present, l.asset_id,
                       COALESCE(v.redirect_id, l.variant_id) AS variant,
                       CASE WHEN e.kind = 'BluRay' AND l.variant_id IS NOT NULL
                            THEN COALESCE(d.manual_number, json_extract(d.analysis, '$.Automatic')) END AS playlist,
                       a.data_revision AS embedded_revision, a.embedded,
                       CASE WHEN e.kind = 'BluRay' THEN json_extract(d.analysis, '$.DiscNames') END
                FROM media_entries e JOIN media_folders f ON f.id = e.source_id
                JOIN asset_locations l ON l.entry_id = e.id
                LEFT JOIN video_variants v ON v.id = l.variant_id
                LEFT JOIN bluray_discs d ON d.entry_id = e.id
                LEFT JOIN video_analysis a ON e.kind = 'Video' AND a.entry_id = e.id AND a.embedded IS NOT NULL
                    AND e.data_revision = a.data_revision AND e.size = a.size AND e.modified_utc = a.modified_utc
                    AND (json_extract(a.embedded, '$.Title') IS NOT NULL OR json_extract(a.embedded, '$.Cover') <> 'None')
                WHERE e.id IN (SELECT value FROM json_each($ids))
            )
            SELECT i.* FROM inputs i LEFT JOIN recognition_results r ON r.entry_id = i.id
            WHERE r.rules_version IS NOT $version OR r.asset_id <> i.asset_id OR r.variant_id IS NOT i.variant
               OR r.relative_path <> i.relative_path OR r.kind <> i.kind OR r.present <> i.present
               OR r.playlist IS NOT i.playlist OR r.embedded_revision IS NOT i.embedded_revision OR $force
               OR substr(i.path, -length(r.root_name) - 1) <> '\' || r.root_name
            """, ("$ids", ids), ("$version", VideoName.RulesVersion), ("$force", force));
        var changes = new List<Input>();
        using (var rows = read.ExecuteReader())
        {
            while (rows.Read())
                changes.Add(new(rows.GetInt64(0), Path.GetFileName(rows.GetString(1)), rows.GetString(2),
                    Enum.Parse<EntryKind>(rows.GetString(3)), rows.GetBoolean(4), rows.GetInt64(5),
                    rows.IsDBNull(6) ? null : rows.GetInt64(6), rows.IsDBNull(7) ? null : rows.GetString(7),
                    rows.IsDBNull(8) ? null : rows.GetInt64(8), rows.IsDBNull(9) ? null : rows.GetString(9),
                    rows.IsDBNull(10) ? null : rows.GetString(10)));
        }
        if (changes.Count == 0)
            return;

        // До замены не теряем ключи прежнего имени или варианта. Например,
        // исчезновение перевода может разделить ранее общую карточку.
        var changed = JsonSerializer.Serialize(changes.Select(c => c.Entry));
        Unlink(changed);
        foreach (var input in changes)
        {
            token.ThrowIfCancellationRequested();
            if (input.Kind == EntryKind.Folder)
                Execute("DELETE FROM recognition_results WHERE entry_id = $id", ("$id", input.Entry));
            else
                Parse(input);
        }
        Reconcile();
    }

    internal void Hide(List<long> entries)
    {
        // Подтверждённое исчезновение ветки может затронуть тысячи файлов.
        // Не запускаем парсер заново для имён, которых больше нет на диске.
        var ids = JsonSerializer.Serialize(entries);
        Unlink(ids);
        Execute("""
            UPDATE recognition_results SET present = 0, recognized = 0, reason = 'Missing', revision = revision + 1
            WHERE entry_id IN (SELECT value FROM json_each($ids))
            """, ("$ids", ids));
        Reconcile();
    }

    private void Unlink(string ids)
    {
        Execute("DELETE FROM catalog_links WHERE entry_id IN (SELECT value FROM json_each($ids))", ("$ids", ids));
        using var keys = Query("""
            DELETE FROM recognition_keys WHERE entry_id IN (SELECT value FROM json_each($ids)) RETURNING match_key
            """, ("$ids", ids));
        using var rows = keys.ExecuteReader();
        while (rows.Read())
            affected.Add(rows.GetString(0));
    }

    private void Parse(Input input)
    {
        var name = VideoNameParser.Parse(input.Path, input.Kind, input.Root, input.Playlist != null,
            input.DiscNames == null ? null : JsonSerializer.Deserialize<string[]>(input.DiscNames));
        if (input.Embedded != null)
            name = VideoNameParser.WithContainer(name, input.Path, JsonSerializer.Deserialize<EmbeddedInfo>(input.Embedded)!);
        var decision = name.Decision.ToString();
        Execute("""
            INSERT INTO recognition_results(entry_id, asset_id, variant_id, root_name, relative_path, kind,
                present, playlist, rules_version, revision, evidence, decision, reason, embedded_revision)
            VALUES ($id, $asset, $variant, $root, $path, $kind, $present, $playlist, $version, 1, $data, $rule, $reason, $embedded)
            ON CONFLICT(entry_id) DO UPDATE SET asset_id = excluded.asset_id, variant_id = excluded.variant_id,
                relative_path = excluded.relative_path, root_name = excluded.root_name, kind = excluded.kind,
                present = excluded.present, playlist = excluded.playlist, rules_version = excluded.rules_version,
                revision = revision + 1, evidence = excluded.evidence, decision = excluded.decision,
                recognized = 0, reason = excluded.reason, embedded_revision = excluded.embedded_revision,
                last_title_id = CASE WHEN variant_id = excluded.variant_id THEN last_title_id END
            """, ("$id", input.Entry), ("$asset", input.Asset), ("$variant", input.Variant),
            ("$root", input.Root), ("$path", input.Path), ("$kind", input.Kind.ToString()),
            ("$present", input.Present), ("$playlist", input.Playlist), ("$version", VideoName.RulesVersion),
            ("$data", JsonSerializer.Serialize(name.Evidence, Json)), ("$rule", decision),
            ("$embedded", input.EmbeddedRevision),
            ("$reason", input.Present ? decision : "Missing"));
        if (!input.Present || input.Variant == null ||
            name.Kind == NameKind.Unknown && name.Decision != NameDecision.ExtraNeedsOwner &&
                !name.CanShowLocal && !name.YearlessFile)
            return;
        var names = name.Kind == NameKind.Unknown && (name.CanShowLocal || name.YearlessFile) ? [] : name.Titles;
        foreach (var key in names.Select(t => "name:" + t.Key).Append("variant:" + input.Variant))
        {
            Execute("INSERT INTO recognition_keys(entry_id, match_key) VALUES ($id, $key)",
                ("$id", input.Entry), ("$key", key));
            affected.Add(key);
        }
    }

    internal void Reconcile()
    {
        if (affected.Count == 0)
            return;

        // UNION останавливает обход и при циклах. Второе имя, общий вариант
        // и дополнения могут вести к другим ключам в любом из корней.
        using var read = Query("""
            WITH RECURSIVE related(match_key) AS (
                SELECT value FROM json_each($keys)
                UNION
                SELECT b.match_key FROM related r JOIN recognition_keys a ON a.match_key = r.match_key
                JOIN recognition_keys b ON b.entry_id = a.entry_id
            )
            SELECT r.entry_id, r.variant_id, r.decision, r.evidence,
                COALESCE(l.title_id, ep.series_id, r.last_title_id,
                    (SELECT prev.last_title_id FROM recognition_results prev
                     WHERE prev.variant_id = r.variant_id AND prev.last_title_id IS NOT NULL
                     ORDER BY prev.present DESC, prev.entry_id DESC LIMIT 1))
            FROM recognition_results r
            JOIN media_entries e ON e.id = r.entry_id JOIN media_folders f ON f.id = e.source_id
            LEFT JOIN catalog_links l ON l.entry_id = e.id AND l.ordinal = 0
            LEFT JOIN episodes ep ON ep.id = l.episode_id
            WHERE f.enabled AND e.present AND r.rules_version = $version
              AND r.entry_id IN (SELECT entry_id FROM recognition_keys WHERE match_key IN (SELECT match_key FROM related))
            """, ("$keys", JsonSerializer.Serialize(affected)), ("$version", VideoName.RulesVersion));
        var items = new List<CatalogItem>();
        using (var rows = read.ExecuteReader())
        {
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var name = ReadName(rows.GetString(2), rows.GetString(3));
                items.Add(new(rows.GetInt64(0), rows.GetInt64(1), name, rows.IsDBNull(4) ? null : rows.GetInt64(4)));
            }
        }
        if (items.Count == 0)
            return;

        var matcher = new CatalogMatcher();
        var groups = matcher.Match(items, token);
        Execute("DELETE FROM catalog_links WHERE entry_id IN (SELECT value FROM json_each($ids))",
            ("$ids", JsonSerializer.Serialize(items.Select(i => i.Entry))));
        foreach (var (entry, reason) in matcher.Rejected)
            Result(entry, false, reason);
        Save(groups);
    }

    internal static VideoName ReadName(string decision, string evidence) =>
        new(Enum.Parse<NameDecision>(decision), JsonSerializer.Deserialize<NamePart[]>(evidence, Json)!);

    private void Result(long entry, bool recognized, string reason) =>
        Execute("""
            UPDATE recognition_results SET recognized = $ok, reason = $reason
            WHERE entry_id = $entry AND (recognized <> $ok OR reason <> $reason)
            """, ("$entry", entry), ("$ok", recognized), ("$reason", reason));
}
