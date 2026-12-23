using Cinplex.Server.Sources;

namespace Cinplex.Server.Library;

internal sealed record ScanTiming
{
    internal TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan CheckRoot { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(3);
    internal TimeSpan Stable { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(30);
}

internal sealed record ScanChanges(string[] Paths, Dictionary<string, string> Renames)
{
    internal static readonly ScanChanges Empty = new([], []);
    internal bool Full { get; init; }
    internal Dictionary<string, DateTime> Writes { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal enum RootChange { None, Lost, Reconnected }

// Наблюдатель сообщает, где проверить фактическое состояние. Порядок и число
// уведомлений Windows не позволяют воспроизводить их как журнал операций.
internal sealed class SourceWatch(MediaFolder folder, ScanTiming timing) : IDisposable
{
    private const int MaxChanges = 4096;
    private readonly Lock lifecycle = new();
    private readonly Lock gate = new();
    // First — срок первого показа, Due — конец тишины либо срок повтора.
    private sealed record Pending(DateTime Due, DateTime? First = null, bool Lookup = false,
        bool Waiting = false, bool Written = false, string? OldName = null,
        bool HasPreview = false, DateTime? CheckAfter = null);
    private readonly Dictionary<string, Pending> pending = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? watcher;
    private bool disposed;
    private volatile bool broken;
    private bool? online;
    private DateTime createdUtc;
    private DateTime nextCheck;
    private DateTime? full;

    internal MediaFolder Folder => folder;

    // Вызывается до первого обхода и затем из фонового таймера, вне блокировки очереди.
    internal RootChange CheckRoot(DateTime now)
    {
        lock (lifecycle)
        {
            if (disposed || (!broken && now < nextCheck))
                return RootChange.None;
            nextCheck = now + timing.CheckRoot;
            var available = MediaFolder.CanUse(folder.Path);
            // Дескриптор Windows может следовать за переименованным каталогом.
            // По прежнему пути за время между проверками уже мог появиться другой.
            var created = default(DateTime);
            if (available)
            {
                try
                {
                    created = Directory.GetCreationTimeUtc(folder.Path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    available = false;
                }
            }
            var previous = online;
            var recover = broken || (online == true && created != createdUtc);
            if (recover || !available)
            {
                watcher?.Dispose();
                watcher = null;
                broken = false;
            }
            if (available && watcher is null)
            {
                try
                {
                    watcher = new FileSystemWatcher(folder.Path)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                            NotifyFilters.LastWrite | NotifyFilters.Size
                    };
                    watcher.Created += OnChange;
                    watcher.Deleted += OnChange;
                    watcher.Changed += OnChange;
                    watcher.Renamed += OnRename;
                    watcher.Error += (_, _) => broken = true;
                    watcher.EnableRaisingEvents = true;
                    recover = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or ArgumentException or System.ComponentModel.Win32Exception)
                {
                    watcher?.Dispose();
                    watcher = null;
                }
            }

            online = available;
            createdUtc = created;
            if (previous is null || (previous == online && !recover))
                return RootChange.None;
            return available ? RootChange.Reconnected : RootChange.Lost;
        }
    }

    private void OnChange(object sender, FileSystemEventArgs e)
    {
        // Изменение даты каталога из-за записи дочернего файла не требует обхода ветки.
        if (e.ChangeType != WatcherChangeTypes.Changed || e.Name is null || MediaScanner.TracksWrites(e.Name))
            Changed(e.Name, DateTime.UtcNow, e.ChangeType);
    }

    private void OnRename(object sender, RenamedEventArgs e)
    {
        var now = DateTime.UtcNow;
        lock (gate)
        {
            Changed(e.OldName, now, WatcherChangeTypes.Deleted);
            Changed(e.Name, now, WatcherChangeTypes.Renamed, e.OldName);
        }
    }

    internal void Changed(string? path, DateTime now, WatcherChangeTypes type = WatcherChangeTypes.Changed,
        string? oldName = null)
    {
        if (string.IsNullOrEmpty(path) || Path.IsPathRooted(path) || path.Contains('/'))
        {
            RequestFull(now + timing.Quiet);
            return;
        }
        foreach (var part in path.Split('\\'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || MediaScanner.IsTemporary(part))
                return;
        }
        lock (gate)
        {
            var previous = pending.GetValueOrDefault(path);
            if (pending.Count >= MaxChanges && previous is null)
                RequestFull(now + timing.Quiet);
            else if (type == WatcherChangeTypes.Changed && previous is not null)
                pending[path] = previous with { Due = now + timing.Quiet, Written = true };
            else
                pending[path] = new Pending(now + timing.Quiet,
                    First: type is WatcherChangeTypes.Created or WatcherChangeTypes.Renamed ? now : null,
                    Lookup: type == WatcherChangeTypes.Changed && MediaScanner.IsVideo(path),
                    Written: type is WatcherChangeTypes.Created or WatcherChangeTypes.Changed ||
                        (type == WatcherChangeTypes.Deleted && previous?.Written == true),
                    OldName: oldName);
        }
    }

    // Первый Changed иногда единственное извещение о новом MKV. Один запрос
    // на такт вне блокировки обработчика, без повторного чтения на каждый блок.
    internal void ResolveChanges(LibraryStore store, DateTime now)
    {
        string[] paths;
        lock (gate)
        {
            if (pending.Count == 0 || full <= now)
                return;
            paths = pending.Where(p => p.Value.Lookup).Select(p => p.Key).ToArray();
        }
        if (paths.Length == 0)
            return;
        var known = store.KnownFiles(folder.Id, paths);
        lock (gate)
        {
            foreach (var path in paths)
                if (pending.TryGetValue(path, out var item) && item.Lookup)
                    pending[path] = item with { Lookup = false, First = known.Contains(path) ? null : now };
        }
    }

    internal bool HasChanges(string path)
    {
        lock (gate)
            return pending.TryGetValue(path, out var item) && (item.Written || !item.Waiting);
    }

    internal void RetryScan(string path, DateTime now)
    {
        if (path.Length == 0)
        {
            // Сбой между двумя проверками доступности может остаться незамеченным.
            // Для заведомо отключённого диска достаточно обычного CheckRoot.
            lock (lifecycle)
                if (online == true)
                    RequestFull(now + timing.Retry);
            return;
        }
        lock (gate)
        {
            if (pending.Count >= MaxChanges)
                RequestFull(now + timing.Retry);
            else
                pending.TryAdd(path, new Pending(now + timing.Retry, First: now + timing.Retry));
        }
    }

    internal void Retry(string path, DateTime now, bool hasPreview)
    {
        lock (gate)
        {
            // Событие после завершения копирования может прийти раньше этой отсрочки.
            if (pending.TryGetValue(path, out var item))
                pending[path] = item with
                {
                    Waiting = item.First is null && !item.Lookup,
                    HasPreview = hasPreview,
                    CheckAfter = now + timing.Retry
                };
            else if (pending.Count < MaxChanges)
                pending.Add(path, new Pending(now + timing.Retry, Waiting: true,
                    HasPreview: hasPreview, CheckAfter: now + timing.Retry));
            else
                RequestFull(now + timing.Retry);
        }
    }

    internal void CheckWriters(DateTime now, CancellationToken token)
    {
        KeyValuePair<string, Pending>[] due;
        lock (gate)
        {
            if (pending.Count == 0 || full <= now)
                return;
            due = pending.Where(item => item.Value.Waiting &&
                (item.Value.Due <= now || item.Value.CheckAfter <= now)).ToArray();
        }
        foreach (var (path, item) in due)
        {
            token.ThrowIfCancellationRequested();
            var busy = VideoAnalyzer.StillWriting(folder.Path, path, item.HasPreview);
            lock (gate)
            {
                if (ReferenceEquals(pending.GetValueOrDefault(path), item))
                    pending[path] = busy ? item with { Due = now + timing.Retry, CheckAfter = now + timing.Retry }
                        : item with { Waiting = false, Due = now, CheckAfter = null };
            }
        }
    }

    internal void RequestFull(DateTime due)
    {
        lock (gate)
        {
            if (full is null || due < full)
                full = due;
        }
    }

    // Забираем события только перед постановкой свободного источника в очередь.
    // При полном обходе тоже передаём подсказки о записи и переименовании.
    internal ScanChanges Take(DateTime now)
    {
        lock (gate)
        {
            var all = full <= now;
            if (all)
                full = null;
            if (pending.Count == 0)
                return all ? new ScanChanges([], []) { Full = true } : ScanChanges.Empty;
            var ready = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, item) in pending)
            {
                if (!all && (item.First is null || item.First > now) && (item.Waiting || item.Due > now))
                    continue;
                ready.Add(path);
                if (item.OldName is { Length: > 0 } old && !old.Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    renames[path.ToUpperInvariant()] = old.ToUpperInvariant();
                    if (pending.ContainsKey(old))
                        ready.Add(old);
                }
            }
            var changes = new ScanChanges(ready.ToArray(), renames) { Full = all };
            foreach (var path in ready)
                if (pending.Remove(path, out var item) && item.Written && MediaScanner.IsVideo(path))
                    changes.Writes[path] = item.Waiting ? now : item.Due;
            return changes;
        }
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            disposed = true;
            watcher?.Dispose();
            watcher = null;
        }
    }
}
