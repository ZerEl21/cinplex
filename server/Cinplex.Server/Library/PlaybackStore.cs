using System.Security.Cryptography;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

// При дозагрузке ревизия анализа меняется. Адрес плеера сохраняем только
// для того же места, исходника, полной длины и уже записанного начала MKV.
internal sealed record Download(long Length, string Header);
internal readonly record struct VideoVersion(long Source, long Generation, long Entry, long Asset, long Revision,
    Download? Download = null, string? Montage = null);

internal sealed record OpenedVideo(FileStream Stream, VideoVersion Version, string Extension,
    CancellationToken SourceStopped, string? ClipInfoPath) : IDisposable
{
    public void Dispose() => Stream.Dispose();
}

public sealed partial class LibraryStore
{
    private sealed record VideoLocation(VideoVersion Version, string Root, string RelativePath,
        long Size, long Modified, FileStamp Stamp)
    {
        internal bool Matches(VideoVersion expected)
        {
            if (expected.Download is not { } download)
                return Version == expected;
            // В индексе ещё может быть размер при создании файла, вплоть до нуля.
            // Точную длину при каждом чтении сверяем по дескриптору.
            return Size <= download.Length && Version.Source == expected.Source &&
                Version.Generation == expected.Generation && Version.Entry == expected.Entry && Version.Asset == expected.Asset;
        }
    }

    internal OpenedVideo? OpenVideo(long variantId, VideoVersion? expected = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var db = folders.Open();
        // У одного исходника могут быть несколько имён (жёсткие ссылки).
        foreach (var location in VideoLocations(db, variantId))
        {
            if (expected.HasValue && !location.Matches(expected.Value))
                continue;

            token.ThrowIfCancellationRequested();
            FileStream? stream = null;
            try
            {
                var path = VideoPath(location);
                if (path == null)
                    continue;
                // Только первый HEAD может выбрать режим дозагрузки.
                var detect = expected == null && path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);
                stream = FileIdentity.OpenOriginal(path, location.Stamp, location.Size, location.Modified,
                    out var matchesIndex, detect || expected?.Download != null);
                if (stream == null)
                    continue;
                var version = expected ?? location.Version;
                if (expected is null)
                {
                    var start = VideoAnalyzer.ReadStart(stream, location.RelativePath);
                    if (start == VideoAnalyzer.FileStart.Empty)
                        continue;
                    var writing = detect && VideoAnalyzer.HasWriter(path);
                    if (start == VideoAnalyzer.FileStart.Matroska && (writing || HasGap(stream)))
                    {
                        if (ReadDownload(stream) is not { } download)
                            continue;
                        version = version with { Download = download };
                    }
                    else if (writing || !matchesIndex)
                        continue;
                }
                else if (version.Download != null && version.Download != ReadDownload(stream))
                    continue;

                token.ThrowIfCancellationRequested();
                // Берём токен до последней сверки. Более раннее отключение
                // увидим в индексе, более позднее отменит передачу по токену.
                var stopped = folders.TransferToken(location.Version.Source);
                if (!VideoLocations(db, variantId).Any(current => current.Matches(version) &&
                    current.Stamp == location.Stamp && current.RelativePath == location.RelativePath && current.Root == location.Root))
                    continue;

                var result = new OpenedVideo(stream, version, Path.GetExtension(location.RelativePath), stopped,
                    ClipInfoPath(location.RelativePath, path));
                stream = null;
                return result;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                // Ошибка пути или чтения одной привязки не закрывает другие.
                continue;
            }
            finally
            {
                stream?.Dispose();
            }
        }
        return null;
    }

    private static string? ClipInfoPath(string relative, string path)
    {
        if (!relative.EndsWith(".m2ts", StringComparison.OrdinalIgnoreCase))
            return null;
        // STREAM должен входить в источник. Если добавлена сама папка STREAM,
        // её соседей за границами выбранного корня открывать нельзя.
        var clip = Path.GetFileNameWithoutExtension(relative);
        var bdmv = Path.GetDirectoryName(Path.GetDirectoryName(path));
        if (clip.Length != 5 || !clip.All(char.IsAsciiDigit) ||
            !string.Equals(Path.GetFileName(Path.GetDirectoryName(relative)), "STREAM", StringComparison.OrdinalIgnoreCase) ||
            bdmv == null || !Path.GetFileName(bdmv).Equals("BDMV", StringComparison.OrdinalIgnoreCase))
            return null;
        return Path.Combine(bdmv, "CLIPINF", clip + ".clpi");
    }

    private static Download? ReadDownload(FileStream stream)
    {
        Span<byte> header = stackalloc byte[4096];
        var count = RandomAccess.Read(stream.SafeFileHandle, header, 0);
        if (header[..count] is not [0x1A, 0x45, 0xDF, 0xA3, ..])
            return null;
        return new Download(stream.Length, Convert.ToHexString(SHA256.HashData(header[..count])));
    }

    // На паузе писатель может закрыть файл. Несколько выборок только на
    // первом HEAD, без прохода по фильму и без оценки процента загрузки.
    private static bool HasGap(FileStream stream)
    {
        Span<byte> sample = stackalloc byte[16384];
        var length = stream.Length;
        foreach (var divisor in (ReadOnlySpan<int>)[2, 8, 64])
        {
            var offset = length - length / divisor;
            if (length - offset < sample.Length)
                break;
            if (RandomAccess.Read(stream.SafeFileHandle, sample, offset) == sample.Length &&
                !sample.ContainsAnyExcept((byte)0))
                return true;
        }
        return false;
    }

    private static string? VideoPath(VideoLocation location)
    {
        var relative = location.RelativePath;
        if (!MediaScanner.IsVideo(relative) || Path.IsPathRooted(relative) ||
            MediaFolder.Normalize(location.Root) != location.Root)
            return null;

        var path = Path.GetFullPath(relative, location.Root);
        if (path != Path.Combine(location.Root, relative) ||
            Path.GetFileName(path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !MediaFolder.CanUse(Path.GetDirectoryName(path)!))
            return null;

        return path;
    }

    private static List<VideoLocation> VideoLocations(SqliteConnection db, long variantId, SqliteTransaction? transaction = null)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        // Исторического variant_id недостаточно. Требуется действующая привязка
        // к видео или M2TS и непрерывная цепочка видимых папок до корня.
        command.CommandText = """
            SELECT f.id, f.analysis_generation, e.id, a.id, e.data_revision, f.path, e.relative_path,
                   e.size, e.modified_utc, a.created_utc, a.volume, a.file_id
            FROM variant_sources s JOIN assets a ON a.id = s.asset_id
            JOIN asset_locations l ON l.asset_id = a.id AND l.variant_id = s.variant_id
            JOIN media_entries e ON e.id = l.entry_id
            JOIN media_folders f ON f.id = e.source_id
            WHERE s.variant_id = $variant AND NOT a.is_disc AND f.enabled
              AND (e.kind = 'Video' OR (e.kind = 'Clip' AND e.path_key LIKE '%.M2TS'))
              AND e.present AND NOT e.unreadable AND e.size >= 0
              AND e.size = a.size AND e.modified_utc = a.modified_utc
              AND a.file_id IS NOT NULL AND a.created_utc IS NOT NULL
              AND EXISTS (
                  WITH RECURSIVE parents(path_key, parent_key) AS (
                      SELECT path_key, parent_key FROM media_entries
                      WHERE source_id = e.source_id AND path_key = e.parent_key AND present AND NOT unreadable
                      UNION ALL
                      SELECT p.path_key, p.parent_key FROM media_entries p
                      JOIN parents ON p.path_key = parents.parent_key
                      WHERE p.source_id = e.source_id AND p.present AND NOT p.unreadable
                  ) SELECT 1 FROM parents WHERE path_key = ''
              )
            ORDER BY e.id
            """;
        command.Parameters.AddWithValue("$variant", variantId);
        using var rows = command.ExecuteReader();
        var result = new List<VideoLocation>();
        while (rows.Read())
        {
            var version = new VideoVersion(rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2),
                rows.GetInt64(3), rows.GetInt64(4));
            result.Add(new VideoLocation(version, rows.GetString(5), rows.GetString(6),
                rows.GetInt64(7), rows.GetInt64(8), new FileStamp(rows.GetInt64(9), rows.GetInt64(10), rows.GetString(11))));
        }
        return result;
    }
}
