using Cinplex.Server.Probe;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Library;

// У одного источника одно задание на ID записи дерева, включая выполняемое.
// Канал содержит только ключи. Более свежие данные заменяют ожидающие на месте.
internal sealed class VideoAnalyzer(LibraryStore store, IVideoProbe probe, MediaFolder source,
    Action<VideoAnalyzer, long> enqueue, SourceWatch? watch = null)
{
    private sealed record Work(LibraryEntry File, DateTime StableAfter);

    private readonly Lock gate = new();
    private readonly HashSet<long> scheduled = [];
    private Dictionary<long, Work> pending = [];
    private CancellationTokenSource? active;
    private volatile AnalysisProgress progress = new(0);

    internal AnalysisProgress Progress => progress;

    internal void Update(long scan, int total, CancellationToken token, DateTime stableAfter = default,
        ScanChanges? changes = null)
    {
        // Снимок очереди и сохранение результата сериализованы только внутри
        // источника. Ни ожидание, ни чтение файла, ни ffprobe не держат gate.
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            // Полный обход передаёт все доступные видео. Сохранённое дерево
            // непрочитанной ветки при этом не повод снова открывать её файлы.
            var (files, errors, clips) = store.PendingVideos(source.Id, scan, token,
                changes is { Full: false } ? pending.Keys : null);
            total += clips;
            var next = new Dictionary<long, Work>();
            foreach (var file in files)
            {
                if (pending.TryGetValue(file.Id, out var previous) && previous.File == file)
                {
                    next.Add(file.Id, previous);
                    continue;
                }
                var deadline = changes?.Writes.GetValueOrDefault(file.RelativePath) ?? default;
                next.Add(file.Id, new Work(file, deadline > stableAfter ? deadline : stableAfter));
                if (scheduled.Add(file.Id))
                    enqueue(this, file.Id);
            }
            pending = next;
            progress = new AnalysisProgress(total, total - files.Count, errors);
        }
    }

    internal void Cancel()
    {
        lock (gate)
        {
            pending.Clear();
            active?.Cancel();
        }
    }

    internal async Task AnalyzeAsync(long id, CancellationToken stoppingToken)
    {
        Work work;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var token = linked.Token;
        lock (gate)
        {
            if (!pending.TryGetValue(id, out work!))
            {
                scheduled.Remove(id);
                return;
            }
            active = linked;
        }
        try
        {
            var delay = work.StableAfter - DateTime.UtcNow;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, token);
            lock (gate)
                if (!ReferenceEquals(work, pending.GetValueOrDefault(id)))
                    return;

            var file = work.File;
            token.ThrowIfCancellationRequested();
            var result = await AnalyzeFileAsync(source.Path, file, token);
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(work, pending.GetValueOrDefault(id)))
                    return;
                if (result.Issue == ProbeIssue.MissingTool)
                {
                    progress = progress with { MissingTool = true };
                    pending.Clear();
                    return;
                }
                if (watch is not null && result.Issue != ProbeIssue.Waiting &&
                    (result.Issue == ProbeIssue.Changed || watch.HasChanges(file.RelativePath)))
                {
                    result = ProbeResult.Failure(ProbeIssue.Waiting);
                }
                var saved = store.TrySaveVideo(source.Id, file, result, token);
                if (saved && result.Issue == ProbeIssue.Waiting)
                    watch?.Retry(file.RelativePath, DateTime.UtcNow, result.Preview != null);
                pending.Remove(id);
                progress = progress with
                {
                    Completed = progress.Completed + 1,
                    Errors = progress.Errors + (saved && result.Issue is not (null or ProbeIssue.Waiting) ? 1 : 0)
                };
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested && token.IsCancellationRequested)
        {
            // Отменён только этот источник.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception)
        {
            lock (gate)
            {
                if (ReferenceEquals(work, pending.GetValueOrDefault(id)))
                {
                    pending.Remove(id);
                    progress = progress with { Failed = true };
                }
            }
        }
        finally
        {
            lock (gate)
            {
                active = null;
                // За время анализа могла появиться новая ревизия того же файла.
                if (pending.TryGetValue(id, out var next) && !ReferenceEquals(work, next))
                    enqueue(this, id);
                else
                    scheduled.Remove(id);
            }
        }
    }

    private async Task<ProbeResult> AnalyzeFileAsync(string root, LibraryEntry file, CancellationToken token)
    {
        var path = Path.GetFullPath(file.RelativePath, root);
        if (!path.StartsWith(root + '\\', StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return ProbeResult.Failure(ProbeIssue.Unavailable);

        var identity = new FileIdentity();
        try
        {
            // Во время записи NTFS может возвращать старую дату в перечислении
            // каталога и новую у самого файла. Только для предварительного
            // чтения одного и того же File ID допускаем продолжающуюся запись.
            var preview = watch != null && !file.HasAnalysis && file.Stamp?.FileId != null &&
                path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);
            if (CheckFile(preview) is { } before)
                return ProbeResult.Failure(before);
            // Во время самого анализа не блокируем запись, переименование или удаление.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
            var start = ReadStart(stream, path);
            if (start == FileStart.Empty)
                return ProbeResult.Failure(ProbeIssue.Waiting);
            if (HasWriter(path) || watch?.HasChanges(file.RelativePath) == true)
            {
                var waiting = ProbeResult.Failure(ProbeIssue.Waiting);
                if (start != FileStart.Matroska || file.HasAnalysis)
                    return waiting;

                // Только предварительные характеристики. Никаких обложек,
                // привязок по тегам и расчёта битрейта из выделенной длины.
                var headers = await probe.ReadHeadersAsync(path, file.Size!.Value, token);
                if (headers.Analysis is not { Video.Width: > 0, Video.Height: > 0 } partial ||
                    CheckFile(preview) != null)
                    return waiting;
                return waiting with
                {
                    Preview = new VideoAnalysis(partial.Video with { TotalBitRate = null }, partial.Tracks)
                };
            }
            if (preview && CheckFile() is { } changed)
                return ProbeResult.Failure(changed);
            ProbeResult result;
            if (file.HeadersOnly)
            {
                // При утрате одного JPEG уже известны все теги и номера потоков.
                result = file.CachedEmbedded != null
                    ? new ProbeResult(null) { Metadata = System.Text.Json.JsonSerializer.Deserialize<EmbeddedInfo>(file.CachedEmbedded) }
                    : await probe.ReadHeadersAsync(path, file.Size!.Value, token);
            }
            else
            {
                result = await probe.AnalyzeAsync(path, file.Size!.Value, token);
                // Дополним только старый анализ DV7. Не переиздаём обложку и не запускаем сопоставление.
                if (file.RefreshDvLayer && file.CachedEmbedded != null)
                    result = result with { Metadata = null };
            }
            if (file.Kind == EntryKind.Video && result.Metadata is { } metadata)
            {
                var (info, thumbnail) = PosterExtractor.Extract(stream, file.CachedFormat ?? result.Analysis?.Video.Container,
                    metadata with { Poster = null, Selected = null }, token);
                result = result with { Metadata = thumbnail == null ? info : store.Posters.Save(info, thumbnail, token) };
            }
            token.ThrowIfCancellationRequested();
            if (CheckFile() is { } after)
                return ProbeResult.Failure(after);
            return HasWriter(path) ? ProbeResult.Failure(ProbeIssue.Waiting) : result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (watch != null && (error.HResult & 0xffff) is 32 or 33)
                return ProbeResult.Failure(ProbeIssue.Waiting);
            return ProbeResult.Failure(ProbeIssue.Unavailable);
        }

        ProbeIssue? CheckFile(bool allowGrowth = false)
        {
            if (!MediaFolder.CanUse(Path.GetDirectoryName(path)!))
                return ProbeIssue.Unavailable;
            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return ProbeIssue.Unavailable;
            if (file.Stamp is { } expected)
            {
                var now = identity.Read(info);
                if (now.FileId != expected.FileId || now.Volume != expected.Volume || now.CreatedUtc != expected.CreatedUtc)
                    return ProbeIssue.Changed;
            }
            if (allowGrowth && info.Length >= file.Size)
                return null;
            return info.Length != file.Size || info.LastWriteTimeUtc.Ticks != file.ModifiedUtc
                ? ProbeIssue.Changed : null;
        }
    }

    internal enum FileStart { Other, Empty, Matroska }

    internal static FileStart ReadStart(FileStream stream, string name)
    {
        if (stream.Length == 0)
            return FileStart.Empty;
        if (!name.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
            return FileStart.Other;

        // У заранее выделенного MKV могут быть скачаны только последние
        // блоки. Нулевое начало не является окончательным отказом ffprobe.
        Span<byte> prefix = stackalloc byte[4096];
        var count = RandomAccess.Read(stream.SafeFileHandle, prefix, 0);
        if (count == 0 || !prefix[..count].ContainsAnyExcept((byte)0))
            return FileStart.Empty;
        return prefix[..count] is [0x1A, 0x45, 0xDF, 0xA3, ..] ? FileStart.Matroska : FileStart.Other;
    }

    internal static bool StillWriting(string root, string relative, bool hasPreview)
    {
        var path = Path.GetFullPath(relative, root);
        if (!path.StartsWith(root + '\\', StringComparison.OrdinalIgnoreCase) ||
            !MediaFolder.CanUse(Path.GetDirectoryName(path)!))
            return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
            if (info.Length == 0)
                return true;
            if (hasPreview || !path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
                return HasWriter(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
            var start = ReadStart(stream, path);
            return start == FileStart.Empty || start == FileStart.Other && HasWriter(path);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool HasWriter(string path)
    {
        // Мгновенно закрываем дескриптор. Windows отклоняет такое открытие,
        // даже если пишущий процесс разрешил другим читать незавершённый файл.
        try
        {
            using var check = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return false;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            return true;
        }
    }
}
