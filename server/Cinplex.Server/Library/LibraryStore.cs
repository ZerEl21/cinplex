using System.Text.Json;
using System.Text.Json.Serialization;
using Cinplex.Server.BluRay;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

public sealed partial class LibraryStore(FolderStore folders)
{
    private static readonly JsonSerializerOptions DiscJson = new() { Converters = { new JsonStringEnumConverter() } };

    internal Dictionary<long, ScanStatus> Results()
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT source_id, state, folders, videos, discs, errors, checked_utc FROM scan_results";
        using var rows = command.ExecuteReader();
        var results = new Dictionary<long, ScanStatus>();
        while (rows.Read())
            results.Add(rows.GetInt64(0), new ScanStatus(Enum.Parse<ScanState>(rows.GetString(1)),
                rows.GetInt32(2), rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5),
                new DateTime(rows.GetInt64(6), DateTimeKind.Utc)));
        return results;
    }

    public DirectoryView? Browse(long source, long? directory = null, long? video = null, long? episode = null)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var trail = ReadTrail(command, source, directory);
        if (trail.Count == 0)
            return null;

        var disc = trail[^1].Kind == EntryKind.BluRay ? ReadDisc(command, trail[^1].Id) : null;
        if (disc != null)
            trail[^1] = WithDiscAnalysis(command, trail[^1], disc);
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$parent", trail[^1].Key);
        command.Parameters.AddWithValue("$video", (object?)video ?? DBNull.Value);
        command.CommandText = """
            SELECT e.id, e.relative_path, e.kind, e.size, e.modified_utc, e.unreadable,
                   l.asset_id, COALESCE(v.redirect_id, l.variant_id),
                   COALESCE(a.video, json_extract(a.preview, '$.Video')), a.issue,
                   CASE WHEN e.id = $video THEN COALESCE(a.tracks, json_extract(a.preview, '$.Tracks')) END
            FROM media_entries e LEFT JOIN video_analysis a ON e.kind IN ('Video','Clip') AND e.id = a.entry_id
              AND e.data_revision = a.data_revision AND e.size = a.size AND e.modified_utc = a.modified_utc
            LEFT JOIN asset_locations l ON l.entry_id = e.id AND e.kind <> 'Folder'
            LEFT JOIN video_variants v ON v.id = l.variant_id
            WHERE e.source_id = $source AND e.parent_key = $parent AND e.present = 1
            """;
        var children = ReadEntries(command, includeAnalysis: true);
        if (video != null && children.FindIndex(e => e.Id == video && e.Kind == EntryKind.Clip) is >= 0 and var index)
            children[index] = WithClipLanguages(command, children[index], trail);
        ReadProgress(command, children.Append(trail[^1]));
        var cards = ReadTargets(command, children.Append(trail[^1]), video, episode);
        transaction.Commit();
        SortChildren(children);
        return new DirectoryView(trail, children) { Disc = disc, Cards = cards };
    }

    private static void SortChildren(List<LibraryEntry> children) =>
        children.Sort((a, b) => a.IsDirectory == b.IsDirectory
            ? StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name)
            : b.IsDirectory.CompareTo(a.IsDirectory));

    private static List<LibraryEntry> ReadTrail(SqliteCommand command, long source, long? directory)
    {
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$id", (object?)directory ?? DBNull.Value);
        // Проверяем всю цепочку до корня, в том числе при переходе по старой ссылке.
        command.CommandText = """
            WITH RECURSIVE trail AS (
                SELECT e.* FROM media_entries e JOIN media_folders f ON e.source_id = f.id
                WHERE f.id = $source AND f.enabled AND e.present AND e.kind IN ('Folder', 'BluRay')
                  AND e.id = COALESCE($id, (SELECT id FROM media_entries WHERE source_id = $source AND path_key = ''))
                UNION ALL
                SELECT p.* FROM media_entries p JOIN trail t ON p.path_key = t.parent_key
                WHERE p.source_id = $source AND p.present
            )
            SELECT t.id, relative_path, kind, size, modified_utc, unreadable,
                   l.asset_id, COALESCE(v.redirect_id, l.variant_id)
            FROM trail t LEFT JOIN asset_locations l ON l.entry_id = t.id AND t.kind = 'BluRay'
            LEFT JOIN video_variants v ON v.id = l.variant_id ORDER BY length(path_key)
            """;
        var trail = ReadEntries(command);
        return trail.Count > 0 && trail[0].RelativePath == "" ? trail : [];
    }

    internal static DiscDetails? ReadDisc(SqliteCommand command, long id)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", id);
        command.CommandText = "SELECT analysis, manual_number, manual_key FROM bluray_discs WHERE entry_id = $id";
        using var row = command.ExecuteReader();
        if (!row.Read())
            return null;
        return new DiscDetails(JsonSerializer.Deserialize<DiscAnalysis>(row.GetString(0), DiscJson)!,
            row.IsDBNull(1) ? null : row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2));
    }

    internal bool SetPlaylist(long source, long directory, string? number, string? key, Action<string>? selected = null)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var trail = ReadTrail(command, source, directory);
        if (trail.Count == 0 || trail[^1].Kind != EntryKind.BluRay ||
            ReadDisc(command, directory) is not { } disc)
            return false;

        // С момента показа формы сканер мог заменить снимок диска.
        if (number is null ? key is not null : !disc.Analysis.Playlists.Any(p =>
            p.Number == number && p.Issue is null && p.TimelineKey() == key))
            return false;
        if (trail[^1].AssetId is not long asset)
            return false;
        command.CommandText = """
            UPDATE bluray_discs SET manual_number = $number, manual_key = $key
            WHERE entry_id IN (SELECT entry_id FROM asset_locations WHERE asset_id = $asset)
            """;
        command.Parameters.AddWithValue("$asset", asset);
        command.Parameters.AddWithValue("$number", (object?)number ?? DBNull.Value);
        command.Parameters.AddWithValue("$key", (object?)key ?? DBNull.Value);
        command.ExecuteNonQuery();
        new AssetWriter(transaction).SelectVariant(directory, asset,
            disc with { ManualNumber = number, ManualKey = key });
        new CatalogWriter(transaction).Refresh([directory]);
        transaction.Commit();
        folders.NotifyCatalog();
        selected?.Invoke(trail[^1].RelativePath);
        return true;
    }

    private static List<LibraryEntry> ReadEntries(SqliteCommand command, bool includeAnalysis = false)
    {
        using var rows = command.ExecuteReader();
        var entries = new List<LibraryEntry>();
        while (rows.Read())
            entries.Add(ReadEntry(rows, includeAnalysis));
        return entries;
    }

    private static LibraryEntry ReadEntry(SqliteDataReader rows, bool includeAnalysis) =>
        new LibraryEntry(rows.GetString(1), Enum.Parse<EntryKind>(rows.GetString(2)),
            rows.IsDBNull(3) ? null : rows.GetInt64(3), rows.IsDBNull(4) ? null : rows.GetInt64(4),
            rows.GetInt64(0), rows.GetBoolean(5))
        {
            AssetId = rows.IsDBNull(6) ? null : rows.GetInt64(6),
            VariantId = rows.IsDBNull(7) ? null : rows.GetInt64(7),
            Video = includeAnalysis && !rows.IsDBNull(8) ? JsonSerializer.Deserialize<VideoInfo>(rows.GetString(8)) : null,
            Issue = includeAnalysis && !rows.IsDBNull(9) ? Enum.Parse<ProbeIssue>(rows.GetString(9)) : null,
            Tracks = includeAnalysis && !rows.IsDBNull(10) ? JsonSerializer.Deserialize<Tracks>(rows.GetString(10)) : null
        };

    internal void Write(long source, long scan, IReadOnlyList<LibraryEntry> entries,
        Func<FileSystemInfo, FileStamp> identify, ScanChanges? changes, HashSet<string> unreadablePaths,
        CancellationToken token)
    {
        // Разбор файлов и сериализация идут вне транзакции. Читатель видит целый снимок диска.
        using var db = folders.Open();
        var matcher = new AssetMatcher(db, source, changes, identify, unreadablePaths);
        var batch = entries.Select(entry =>
        {
            token.ThrowIfCancellationRequested();
            return (Entry: entry, Match: matcher.Match(entry),
                Json: entry.Analysis is null ? null : JsonSerializer.Serialize(entry.Analysis, DiscJson));
        }).ToArray();
        using var transaction = db.BeginTransaction();
        var assets = new AssetWriter(transaction);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        CheckSource(command, source, token);
        command.CommandText = """
            INSERT INTO media_entries (source_id, path_key, parent_key, relative_path, kind, size, modified_utc, seen, unreadable)
            VALUES ($source, $key, $parent, $path, $kind, $size, $modified, $scan, $unreadable)
            ON CONFLICT(source_id, path_key) DO UPDATE SET
                relative_path = excluded.relative_path, unreadable = excluded.unreadable,
                kind = CASE WHEN excluded.unreadable OR $pendingDisc THEN media_entries.kind ELSE excluded.kind END,
                data_revision = data_revision + ($written OR $replaced OR NOT present OR kind <> excluded.kind
                    OR size IS NOT excluded.size OR modified_utc IS NOT excluded.modified_utc),
                size = excluded.size, modified_utc = excluded.modified_utc, seen = excluded.seen, present = 1
            RETURNING id
            """;
        command.Parameters.AddWithValue("$scan", scan);
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var parent = command.Parameters.Add("$parent", SqliteType.Text);
        var path = command.Parameters.Add("$path", SqliteType.Text);
        var kind = command.Parameters.Add("$kind", SqliteType.Text);
        var size = command.Parameters.Add("$size", SqliteType.Integer);
        var modified = command.Parameters.Add("$modified", SqliteType.Integer);
        var unreadable = command.Parameters.Add("$unreadable", SqliteType.Integer);
        var pendingDisc = command.Parameters.Add("$pendingDisc", SqliteType.Integer);
        var written = command.Parameters.Add("$written", SqliteType.Integer);
        var replaced = command.Parameters.Add("$replaced", SqliteType.Integer);
        var places = new HashSet<long>();
        foreach (var (entry, match, json) in batch)
        {
            token.ThrowIfCancellationRequested();
            key.Value = entry.Key;
            parent.Value = (object?)entry.ParentKey ?? DBNull.Value;
            path.Value = entry.RelativePath;
            kind.Value = entry.Kind.ToString();
            size.Value = (object?)entry.Size ?? DBNull.Value;
            modified.Value = (object?)entry.ModifiedUtc ?? DBNull.Value;
            unreadable.Value = entry.Unreadable;
            pendingDisc.Value = entry.PendingDisc;
            written.Value = entry.Written;
            replaced.Value = match.Replaced;
            var place = (long)command.ExecuteScalar()!;
            places.Add(place);
            if (entry.Kind == EntryKind.Folder)
                continue;
            var asset = assets.Bind(place, entry, match);
            if (entry.Analysis is { } analysis)
            {
                if (analysis.Reason == SelectionReason.Unavailable && !match.Replaced)
                {
                    // При первом обходе старой базы в bluray_discs уже может
                    // быть снимок, хотя привязки ещё не созданы.
                    using var read = db.CreateCommand();
                    read.Transaction = transaction;
                    if (ReadDisc(read, place) is { } previous)
                    {
                        if (!match.SamePlace)
                            assets.SelectVariant(place, asset, previous);
                        continue;
                    }
                }
                assets.SaveDisc(place, asset, match, analysis, json!, scan);
            }
        }
        new CatalogWriter(transaction, token).Refresh(places);
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        folders.NotifyCatalog();
    }

    internal HashSet<string> KnownFiles(long source, string[] paths)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT path_key FROM media_entries WHERE source_id = $source AND present
              AND path_key IN (SELECT value FROM json_each($keys))
            """;
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(paths.Select(p => p.ToUpperInvariant())));
        using var rows = command.ExecuteReader();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (rows.Read())
            known.Add(rows.GetString(0));
        return known;
    }

    // Уведомление о файле иногда приходит раньше уведомления о новой папке.
    // Начинаем с первого неизвестного компонента, чтобы не создавать сирот в дереве.
    internal HashSet<string> ScanTargets(MediaFolder source, IEnumerable<string> changes, CancellationToken token)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM media_entries WHERE source_id = $source AND path_key = $key AND present AND NOT unreadable
            """;
        command.Parameters.AddWithValue("$source", source.Id);
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in changes.OrderBy(p => p.Length))
        {
            token.ThrowIfCancellationRequested();
            var relative = "";
            foreach (var part in path.Split('\\'))
            {
                relative = Path.Combine(relative, part);
                if (targets.Contains(relative))
                    break;
                if (relative == path || part.Equals("BDMV", StringComparison.OrdinalIgnoreCase))
                {
                    targets.Add(relative);
                    break;
                }
                if (!known.Add(relative))
                    continue;
                key.Value = LibraryEntry.DirectoryKey(relative);
                if (command.ExecuteScalar() is null || !MediaFolder.CanUse(Path.Combine(source.Path, relative)))
                {
                    targets.Add(relative);
                    break;
                }
            }
        }
        return targets;
    }

    internal ScanStatus Finish(long source, long scan, ScanStatus status, CancellationToken token,
        HashSet<string>? targets = null)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        CheckSource(command, source, token);

        if (status.State is ScanState.Ready or ScanState.Partial)
        {
            // Отсутствие подтверждено только в прочитанных каталогах. У недоступной
            // ветки оставляем её прежние записи, не возвращая ранее скрытые файлы.
            command.Parameters.AddWithValue("$scan", scan);
            if (targets is not null)
            {
                // У файла и папки с одним именем разные ключи. Идём по индексу родителей
                // только внутри проверенных веток, останавливаясь на непрочитанных.
                command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(
                    targets.SelectMany(path => new[] { path.ToUpperInvariant(), LibraryEntry.DirectoryKey(path) })));
                command.CommandText = """
                    WITH RECURSIVE branch(id, path_key, seen, unreadable) AS (
                        SELECT id, path_key, seen, unreadable FROM media_entries
                        WHERE source_id = $source AND present AND path_key IN (SELECT value FROM json_each($keys))
                        UNION ALL
                        SELECT e.id, e.path_key, e.seen, e.unreadable FROM media_entries e
                        JOIN branch b ON e.parent_key = b.path_key
                        WHERE e.source_id = $source AND e.present AND (b.seen <> $scan OR NOT b.unreadable)
                    )
                    UPDATE media_entries SET present = 0 WHERE id IN (SELECT id FROM branch WHERE seen <> $scan)
                    """;
                HideMissing();

                command.CommandText = """
                    SELECT COUNT(*) FILTER (WHERE kind IN ('Folder', 'BluRay') AND NOT unreadable),
                           COUNT(*) FILTER (WHERE kind = 'Video'), COUNT(*) FILTER (WHERE kind = 'BluRay'),
                           COUNT(*) FILTER (WHERE unreadable)
                    FROM media_entries WHERE source_id = $source AND present
                    """;
                using (var row = command.ExecuteReader())
                {
                    row.Read();
                    status = status with
                    {
                        Folders = row.GetInt32(0),
                        Videos = row.GetInt32(1),
                        Discs = row.GetInt32(2),
                        Errors = row.GetInt32(3),
                        State = row.GetInt32(3) > 0 ? ScanState.Partial : ScanState.Ready
                    };
                }
            }
            else
            {
                command.CommandText = """
                WITH RECURSIVE preserved(id, path_key) AS (
                    SELECT id, path_key FROM media_entries
                    WHERE source_id = $source AND seen = $scan AND unreadable = 1
                    UNION ALL
                    SELECT e.id, e.path_key FROM media_entries e JOIN preserved p ON e.parent_key = p.path_key
                    WHERE e.source_id = $source AND e.present = 1
                )
                UPDATE media_entries SET present = 0
                WHERE source_id = $source AND present = 1 AND seen <> $scan AND id NOT IN (SELECT id FROM preserved)
                """;
                HideMissing();
            }
        }

        command.CommandText = """
            INSERT INTO scan_results (source_id, state, checked_utc, folders, videos, discs, errors)
            VALUES ($source, $state, $time, $folders, $videos, $discs, $errors)
            ON CONFLICT(source_id) DO UPDATE SET state = excluded.state, checked_utc = excluded.checked_utc,
                folders = excluded.folders, videos = excluded.videos, discs = excluded.discs, errors = excluded.errors
            """;
        command.Parameters.AddWithValue("$state", status.State.ToString());
        command.Parameters.AddWithValue("$time", (status.CheckedUtc ?? DateTime.UtcNow).Ticks);
        command.Parameters.AddWithValue("$folders", status.Folders);
        command.Parameters.AddWithValue("$videos", status.Videos);
        command.Parameters.AddWithValue("$discs", status.Discs);
        command.Parameters.AddWithValue("$errors", status.Errors);
        command.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        folders.NotifyCatalog();
        return status;

        void HideMissing()
        {
            command.CommandText += " RETURNING id";
            var missing = new List<long>();
            using (var rows = command.ExecuteReader())
                while (rows.Read())
                    missing.Add(rows.GetInt64(0));
            if (missing.Count > 0)
                new CatalogWriter(transaction, token).Hide(missing);
        }
    }

    private static void CheckSource(SqliteCommand command, long source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        command.CommandText = "SELECT 1 FROM media_folders WHERE id = $source AND enabled";
        command.Parameters.AddWithValue("$source", source);
        if (command.ExecuteScalar() is null)
            throw new OperationCanceledException("Источник отключён или удалён.");
    }
}
