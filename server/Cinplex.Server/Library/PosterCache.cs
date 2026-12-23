using System.Security.Cryptography;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Library;

// В каталоге хранится только ключ готового JPEG. До фиксации транзакции
// результат недоступен по HTTP, даже если отмена пришла после записи файла.
internal sealed class PosterCache(string data)
{
    private readonly string directory = Path.Combine(data, "cache", "posters");

    private static bool ValidKey(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigitUpper);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> damaged = new();

    internal bool Exists(string key) => ValidKey(key) && !damaged.ContainsKey(key) &&
        File.Exists(Path.Combine(directory, key + ".jpg"));

    internal EmbeddedInfo Save(EmbeddedInfo info, byte[] thumbnail, CancellationToken token)
    {
        var key = Convert.ToHexString(SHA256.HashData(thumbnail));
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(directory);
            if (!MediaFolder.CanUse(directory))
                return info with { Cover = "CacheError" };
            try
            {
                File.WriteAllBytes(temp, thumbnail);
                token.ThrowIfCancellationRequested();
                File.Move(temp, Path.Combine(directory, key + ".jpg"), overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
            damaged.TryRemove(key, out _);
            return info with { Poster = key };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return info with { Cover = "CacheError" };
        }
    }

    internal byte[]? Read(string key)
    {
        if (!ValidKey(key) || !MediaFolder.CanUse(directory))
            return null;
        try
        {
            var path = Path.Combine(directory, key + ".jpg");
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is > 0 and <= PosterExtractor.MaxThumbnail)
            {
                var bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                if (Convert.ToHexString(SHA256.HashData(bytes)) == key)
                    return bytes;
            }
            damaged.TryAdd(key, 0);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // До запуска очереди. Для пропавших мест остаются теги для восстановления.
    internal void Prune(FolderStore folders)
    {
        if (!MediaFolder.CanUse(directory))
            return;
        try
        {
            var keep = new HashSet<string>();
            using (var db = folders.Open())
            using (var command = db.CreateCommand())
            {
                command.CommandText = """
                    SELECT json_extract(a.embedded, '$.Poster') FROM video_analysis a
                    JOIN media_entries e ON e.id = a.entry_id AND e.present AND e.data_revision = a.data_revision
                    WHERE json_extract(a.embedded, '$.Poster') IS NOT NULL
                    """;
                using var results = command.ExecuteReader();
                while (results.Read())
                    keep.Add(results.GetString(0));
            }
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                var key = Path.GetFileNameWithoutExtension(path);
                if (Path.GetExtension(path) == ".jpg" && ValidKey(key) && !keep.Contains(key) ||
                    Path.GetExtension(path) == ".tmp" && Guid.TryParseExact(key, "N", out _))
                    File.Delete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Следующий запуск повторит очистку.
        }
    }
}
