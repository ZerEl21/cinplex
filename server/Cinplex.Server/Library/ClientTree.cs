using Cinplex.Server.Sources;

namespace Cinplex.Server.Library;

public sealed partial class LibraryStore
{
    internal sealed record ClientSource(long Id, string Name, long RootId, long? VariantId);

    internal List<ClientSource> ClientSources()
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT f.id, f.path, e.id, COALESCE(v.redirect_id, l.variant_id) FROM media_folders f
            JOIN media_entries e ON e.source_id = f.id AND e.path_key = ''
            LEFT JOIN asset_locations l ON e.kind = 'BluRay' AND l.entry_id = e.id
            LEFT JOIN video_variants v ON v.id = l.variant_id
            WHERE f.enabled AND e.present AND NOT e.unreadable AND e.kind IN ('Folder', 'BluRay')
            ORDER BY f.id
            """;
        var roots = new List<(long Id, string Path, long RootId, long? Variant)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                roots.Add((rows.GetInt64(0), rows.GetString(1), rows.GetInt64(2),
                    rows.IsDBNull(3) ? null : rows.GetInt64(3)));

        // Не держим снимок SQLite во время проверки носителей.
        return roots.Where(root => MediaFolder.CanUse(root.Path))
            .Select(root => new ClientSource(root.Id, Path.GetFileName(root.Path), root.RootId, root.Variant)).ToList();
    }

    // Панель показывает и последнее сохранённое дерево недоступных папок.
    // Клиенту отдаём только доступные ветки, без чтения карточек и MPLS.
    internal List<LibraryEntry>? ClientDirectory(long source, long directory)
    {
        if (folders.List().SingleOrDefault(folder => folder.Id == source)?.Available != true)
            return null;

        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var trail = ReadTrail(command, source, directory);
        if (trail.Count == 0 || trail.Any(entry => entry.Unreadable))
            return null;

        command.Parameters.Clear();
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$parent", trail[^1].Key);
        command.CommandText = """
            SELECT e.id, e.relative_path, e.kind, e.size, e.modified_utc, e.unreadable, l.asset_id,
                   COALESCE(v.redirect_id, l.variant_id)
            FROM media_entries e LEFT JOIN asset_locations l ON l.entry_id = e.id AND
                (e.kind IN ('Video', 'BluRay') OR (e.kind = 'Clip' AND e.path_key LIKE '%.M2TS'))
            LEFT JOIN video_variants v ON v.id = l.variant_id
            WHERE e.source_id = $source AND e.parent_key = $parent AND e.present AND NOT e.unreadable
            """;
        var children = ReadEntries(command);
        transaction.Commit();
        SortChildren(children);
        return children;
    }

    internal LibraryEntry? ClientVideo(long source, long entry)
    {
        if (folders.List().SingleOrDefault(folder => folder.Id == source)?.Available != true)
            return null;

        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$entry", entry);
        command.CommandText = """
            SELECT e.id, e.relative_path, e.kind, e.size, e.modified_utc, e.unreadable, l.asset_id, l.variant_id,
                   COALESCE(a.video, json_extract(a.preview, '$.Video')), a.issue,
                   COALESCE(a.tracks, json_extract(a.preview, '$.Tracks')), p.id
            FROM media_entries e JOIN asset_locations l ON l.entry_id = e.id
            JOIN media_entries p ON p.source_id = e.source_id AND p.path_key = e.parent_key
            LEFT JOIN video_analysis a ON a.entry_id = e.id AND a.data_revision = e.data_revision
              AND a.size = e.size AND a.modified_utc = e.modified_utc
            WHERE e.source_id = $source AND e.id = $entry AND e.present AND NOT e.unreadable
              AND (e.kind = 'Video' OR (e.kind = 'Clip' AND e.path_key LIKE '%.M2TS'))
              AND l.variant_id IS NOT NULL
            """;
        LibraryEntry video;
        long parent;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read())
                return null;
            video = ReadEntry(row, includeAnalysis: true);
            parent = row.GetInt64(11);
        }
        command.Parameters.Clear();
        var trail = ReadTrail(command, source, parent);
        if (trail.Count == 0 || trail.Any(item => item.Unreadable))
            return null;
        ReadProgress(command, [video]);
        return WithClipLanguages(command, video, trail);
    }

    internal sealed record VariantDetails(long SourceId, long? DirectoryId, string Name, LibraryEntry Entry,
        CardTarget? Target, string? Playlist, long? DurationMs);

    // В отличие от адреса места в дереве, ID варианта переживает переезд
    // и смену карточки. Здесь достаточно индекса. Файл проверяет HEAD.
    internal VariantDetails? ClientVariant(long variant)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$variant", variant);
        command.CommandText = """
            SELECT e.id, e.relative_path, e.kind, e.size, e.modified_utc, e.unreadable, l.asset_id, l.variant_id,
                   COALESCE(a.video, json_extract(a.preview, '$.Video')), a.issue,
                   COALESCE(a.tracks, json_extract(a.preview, '$.Tracks')), f.id, p.id, f.path
            FROM variant_sources s JOIN video_variants v ON v.id = s.variant_id
            JOIN asset_locations l ON l.asset_id = s.asset_id AND l.variant_id = s.variant_id
            JOIN media_entries e ON e.id = l.entry_id AND e.present
            JOIN media_folders f ON f.id = e.source_id AND f.enabled
            LEFT JOIN media_entries p ON p.source_id = f.id AND p.path_key = e.parent_key
            LEFT JOIN video_analysis a ON e.kind IN ('Video','Clip') AND a.entry_id = e.id AND a.data_revision = e.data_revision
              AND a.size = e.size AND a.modified_utc = e.modified_utc
            WHERE s.variant_id = $variant AND v.redirect_id IS NULL
            ORDER BY e.unreadable, e.id LIMIT 1
            """;
        LibraryEntry entry;
        long source;
        long? parent;
        string name;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read())
                return null;
            entry = ReadEntry(row, includeAnalysis: true);
            source = row.GetInt64(11);
            parent = row.IsDBNull(12) ? null : row.GetInt64(12);
            name = entry.RelativePath.Length == 0 ? Path.GetFileName(row.GetString(13)) : entry.Name;
        }
        ReadProgress(command, [entry]);
        var target = ReadTargets(command, [entry], null, null).GetValueOrDefault(variant);
        var disc = entry.Kind == EntryKind.BluRay ? ReadDisc(command, entry.Id) : null;
        var main = disc?.Main;
        if (disc != null)
            entry = WithDiscAnalysis(command, entry, disc);
        else if (entry.Kind == EntryKind.Clip && entry.Tracks != null && parent != null)
        {
            command.Parameters.Clear();
            entry = WithClipLanguages(command, entry, ReadTrail(command, source, parent));
        }
        return new(source, parent, name, entry, target, main?.Number, (main?.Duration + 22) / 45 ?? entry.Video?.DurationMs);
    }
}
