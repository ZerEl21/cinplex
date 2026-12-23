using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

internal readonly record struct AssetMatch(long? AssetId = null, bool SamePlace = false,
    bool Replaced = false, long? CopyFrom = null);

// Сканер — единственный писатель привязок. Читаем предыдущие места и проверяем
// старые пути до начала транзакции публикации. Подсказка Renamed сама по себе
// не доказывает тождество, в том числе при замене потомка переименованной папки.
internal sealed class AssetMatcher(SqliteConnection db, long source, ScanChanges? changes,
    Func<FileSystemInfo, FileStamp> identify, HashSet<string> unreadable)
{
    private sealed record Place(long Id, long Source, string Root, string Path, bool Present, bool Blocked);

    internal AssetMatch Match(LibraryEntry entry)
    {
        if (entry.Stamp is not { } stamp)
            return default;

        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT a.id, e.present, a.created_utc, a.volume, a.file_id, a.size, a.modified_utc
            FROM media_entries e JOIN asset_locations l ON l.entry_id = e.id
            JOIN assets a ON a.id = l.asset_id
            WHERE e.source_id = $source AND e.path_key = $key
            """;
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$key", entry.Key);
        long? previous = null;
        using (var row = command.ExecuteReader())
        {
            if (row.Read())
            {
                previous = row.GetInt64(0);
                if (row.GetBoolean(1) && Continues(row, entry, stamp))
                    return new(previous, SamePlace: true);
            }
        }

        var separate = new AssetMatch(Replaced: previous.HasValue);
        if (stamp.FileId is null || stamp.Volume is null)
            return separate;

        // Одно уведомление об имени папки охватывает всех её потомков.
        var oldName = RenamedFrom(entry);
        // Удалённое имя может встретиться снова. Даже при совпадении File ID
        // проверяем рождение, размер, время записи и единственность кандидата.
        command.CommandText = """
            SELECT id, size IS $size AND modified_utc IS $modified FROM assets
            WHERE volume = $volume AND file_id = $file AND created_utc = $created
              AND is_disc = $disc AND ((size IS $size AND modified_utc IS $modified)
                OR ($renamed AND size <= $size AND modified_utc <= $modified))
            LIMIT 2
            """;
        command.Parameters.AddWithValue("$renamed", oldName is not null);
        command.Parameters.AddWithValue("$volume", stamp.Volume);
        command.Parameters.AddWithValue("$file", stamp.FileId);
        command.Parameters.AddWithValue("$created", stamp.CreatedUtc);
        command.Parameters.AddWithValue("$disc", entry.IsDirectory);
        command.Parameters.AddWithValue("$size", (object?)entry.Size ?? DBNull.Value);
        command.Parameters.AddWithValue("$modified", (object?)entry.ModifiedUtc ?? DBNull.Value);
        long asset;
        bool unchanged;
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read())
                return separate;
            asset = rows.GetInt64(0);
            unchanged = rows.GetBoolean(1);
            if (rows.Read())
                return separate;
        }

        command.CommandText = """
            SELECT e.id, e.source_id, f.path, e.relative_path, e.present,
                   NOT f.enabled OR EXISTS (
                       WITH RECURSIVE parents(parent_key, unreadable) AS (
                           SELECT e.parent_key, e.unreadable
                           UNION ALL
                           SELECT p.parent_key, p.unreadable FROM parents
                           JOIN media_entries p ON p.source_id = e.source_id AND p.path_key = parents.parent_key
                       ) SELECT 1 FROM parents WHERE unreadable
                   )
            FROM asset_locations l JOIN media_entries e ON e.id = l.entry_id
            JOIN media_folders f ON e.source_id = f.id
            WHERE l.asset_id = $asset ORDER BY e.present DESC, e.id DESC
            """;
        command.Parameters.AddWithValue("$asset", asset);
        var places = new List<Place>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
                places.Add(new(rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2),
                    rows.GetString(3), rows.GetBoolean(4), rows.GetBoolean(5)));
        }

        // Рост при переименовании допускаем только для наблюдаемой пары
        // путей и совпадающих физических признаков. Кеш в этом случае устарел.
        if (!unchanged && !places.Any(p => p.Source == source && p.Present &&
            p.Path.Equals(oldName, StringComparison.OrdinalIgnoreCase)))
            return separate;

        // Закрываем и читающий запрос до обращения к диску. Непрочитанная
        // ветка может ещё лежать в текущей порции и не быть видна в SQLite.
        foreach (var place in places.Where(p => p.Present))
        {
            if (place.Blocked || place.Source == source && unreadable.Any(p =>
                place.Path.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                place.Path.StartsWith(p + '\\', StringComparison.OrdinalIgnoreCase)) ||
                !CanRelocate(place.Root, place.Path, entry, stamp))
                return separate;
        }
        var written = !unchanged || entry.Written ||
            places.Any(p => p.Source == source && changes?.Writes.ContainsKey(p.Path) == true);
        var copy = written ? null : places.FirstOrDefault(p =>
            Path.GetExtension(p.Path).Equals(Path.GetExtension(entry.RelativePath), StringComparison.OrdinalIgnoreCase))?.Id;
        return new(asset, SamePlace: previous == asset, Replaced: previous.HasValue && previous != asset, CopyFrom: copy);
    }

    private string? RenamedFrom(LibraryEntry entry)
    {
        if (changes is not { Renames.Count: > 0 })
            return null;
        var key = entry.RelativePath.ToUpperInvariant();
        for (var path = key; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
            if (changes.Renames.TryGetValue(path, out var previous))
                return previous + key[path.Length..];
        return null;
    }

    private static bool Continues(SqliteDataReader row, LibraryEntry entry, FileStamp stamp)
    {
        // До первого наблюдения старый индекс не знает ни времени создания, ни ID.
        if (row.IsDBNull(2))
            return entry.IsDirectory || row.GetInt64(5) == entry.Size && row.GetInt64(6) == entry.ModifiedUtc;

        if (row.GetInt64(2) != stamp.CreatedUtc ||
            !row.IsDBNull(3) && row.GetInt64(3) != stamp.Volume ||
            !row.IsDBNull(4) && row.GetString(4) != stamp.FileId)
            return false;

        // Рост и запись внутри заранее выделенного файла допустимы. Уменьшение
        // файла считаем заменой даже на том же File ID.
        return entry.IsDirectory || entry.Size >= row.GetInt64(5);
    }

    private bool CanRelocate(string root, string oldPath, LibraryEntry entry, FileStamp stamp)
    {
        if (!MediaFolder.CanUse(root))
            return false;

        // У диска идентифицируем сам BDMV, даже если пользователь выбрал его корнем.
        if (entry.IsDirectory && (oldPath.Length > 0 ||
            !Path.GetFileName(root).Equals("BDMV", StringComparison.OrdinalIgnoreCase)))
            oldPath = Path.Combine(oldPath, "BDMV");

        var path = root;
        try
        {
            if (identify(new DirectoryInfo(root)).Volume != stamp.Volume)
                return false;
            foreach (var part in oldPath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return false;
                path = Path.Combine(path, part);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    return false;
            }
            // Два доступных имени допустимы только для подтверждённых жёстких ссылок.
            if (entry.IsDirectory || stamp.Links < 2)
                return false;
            var old = new FileInfo(path);
            var other = identify(old);
            return other == stamp && old.Length == entry.Size && old.LastWriteTimeUtc.Ticks == entry.ModifiedUtc;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return MediaFolder.CanUse(root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
