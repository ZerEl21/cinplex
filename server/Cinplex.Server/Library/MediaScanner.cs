using System.Diagnostics;
using Cinplex.Server.BluRay;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Library;

internal sealed class MediaScanner(LibraryStore store, Func<FileSystemInfo, FileStamp>? readStamp = null)
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".webm", ".wmv", ".ts", ".mts", ".m2ts",
        ".mpg", ".mpeg", ".vob", ".flv", ".3gp", ".ogv", ".divx", ".asf", ".m2v", ".mxf"
    };

    internal static bool IsTemporary(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".part" or ".partial" or ".tmp" or ".crdownload"
            or ".download" or ".!qb" or ".!ut" or ".!bt" or ".bc!" or ".td" ||
        name.Equals(".unwanted", StringComparison.OrdinalIgnoreCase);

    internal static bool IsVideo(string name) => Extensions.Contains(Path.GetExtension(name));

    internal static bool TracksWrites(string name) =>
        IsVideo(name) || Path.GetExtension(name).ToLowerInvariant() is ".mpls" or ".clpi"
        || Path.GetFileName(name).Equals("index.bdmv", StringComparison.OrdinalIgnoreCase);

    private sealed record DirectoryTask(string RelativePath, bool InsideDisc, HashSet<string>? Names = null,
        LibraryEntry? Disc = null);

    public (long Scan, ScanStatus Status) Scan(MediaFolder source, Action<ScanStatus> report, CancellationToken token,
        ScanChanges? changes = null, Action<string>? retry = null)
    {
        var scan = Random.Shared.NextInt64();
        var status = new ScanStatus(ScanState.Scanning);
        var queue = new Queue<DirectoryTask>();
        var batch = new List<LibraryEntry>();
        var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identify = readStamp ?? new FileIdentity().Read;
        var elapsed = Stopwatch.StartNew();
        HashSet<string>? targets = null;
        if (changes is null || changes.Full || Path.GetFileName(source.Path).Equals("BDMV", StringComparison.OrdinalIgnoreCase))
            queue.Enqueue(new DirectoryTask("", false));
        else
        {
            targets = store.ScanTargets(source, changes.Paths, token);
            foreach (var group in targets.GroupBy(path => Path.GetDirectoryName(path)!, StringComparer.OrdinalIgnoreCase))
                queue.Enqueue(new DirectoryTask(group.Key, false,
                    group.Select(path => Path.GetFileName(path)).ToHashSet(StringComparer.OrdinalIgnoreCase)));
        }

        void Flush()
        {
            if (batch.Count > 0)
                store.Write(source.Id, scan, batch, identify, changes, unreadable, token);
            batch.Clear();
            report(status);
            elapsed.Restart();
        }

        void Add(LibraryEntry entry)
        {
            batch.Add(entry);
            if (batch.Count >= 256 || elapsed.ElapsedMilliseconds >= 500)
                Flush();
        }

        while (queue.TryDequeue(out var directory))
        {
            token.ThrowIfCancellationRequested();
            var relative = directory.RelativePath;
            var path = Path.Combine(source.Path, relative);
            var contents = ReadDirectory(path, directory.Names, token);
            if (contents is null)
            {
                if (relative == "" || !MediaFolder.CanUse(source.Path))
                {
                    return Finish(ScanState.Unavailable);
                }
                retry?.Invoke(relative);
                unreadable.Add(relative);
                status = status with { Errors = status.Errors + 1 };
                if (directory.Names is { } names)
                    foreach (var name in names)
                        targets!.Remove(Path.Combine(relative, name));
                Add(new LibraryEntry(relative, EntryKind.Folder, Unreadable: true));
                continue;
            }

            // Диск остаётся в дереве и при отсутствии пригодных плейлистов.
            var candidate = !directory.InsideDisc &&
                Path.GetFileName(path).Equals("BDMV", StringComparison.OrdinalIgnoreCase);
            var bdmv = candidate && contents.Any(item => item is DirectoryInfo
                    ? item.Name.Equals("STREAM", StringComparison.OrdinalIgnoreCase)
                    : item.Name.Equals("index.bdmv", StringComparison.OrdinalIgnoreCase));
            if (directory.Names is null)
                status = status with { Folders = status.Folders + 1 };
            LibraryEntry? snapshot = null;
            if (bdmv)
            {
                status = status with { Discs = status.Discs + 1 };
                var disc = relative == "" ? "" : Path.GetDirectoryName(relative)!;
                var analysis = DiscAnalyzer.Analyze(contents.OfType<DirectoryInfo>(), token);
                // Сначала нужны физические исходники STREAM. До публикации нового
                // снимка не заменяем прежний диск промежуточной обычной папкой.
                snapshot = new LibraryEntry(disc, EntryKind.BluRay)
                {
                    Analysis = analysis,
                    Stamp = identify(new DirectoryInfo(path))
                };
            }
            else if (candidate && relative != "")
            {
                Add(new LibraryEntry(Path.GetDirectoryName(relative)!, EntryKind.Folder));
            }
            var insideDisc = directory.InsideDisc || bdmv;
            if (directory.Names is null || directory.Names.Contains("BDMV"))
            {
                // Пока BDMV ждёт своей очереди, сохраняем прежний тип родительской папки.
                var pending = bdmv && relative == "" || !insideDisc && contents.Any(item => item is DirectoryInfo &&
                    item.Name.Equals("BDMV", StringComparison.OrdinalIgnoreCase));
                Add(new LibraryEntry(relative, EntryKind.Folder) { PendingDisc = pending });
            }
            foreach (var item in contents)
            {
                token.ThrowIfCancellationRequested();
                var child = Path.Combine(relative, item.Name);
                if (item is DirectoryInfo)
                {
                    var stream = item.Name.Equals("STREAM", StringComparison.OrdinalIgnoreCase);
                    queue.Enqueue(new DirectoryTask(child, insideDisc, Disc: stream ? snapshot : null));
                    if (stream)
                        snapshot = null;
                    continue;
                }

                var file = (FileInfo)item;
                if (!Extensions.Contains(file.Extension))
                    continue;
                if (!insideDisc)
                    status = status with { Videos = status.Videos + 1 };
                Add(new LibraryEntry(child, insideDisc ? EntryKind.Clip : EntryKind.Video,
                    file.Length, file.LastWriteTimeUtc.Ticks)
                {
                    Stamp = identify(file),
                    Written = changes?.Writes.ContainsKey(child) == true
                });
            }

            // Диск с STREAM публикуем вместе с последней порцией клипов.
            // Если STREAM отсутствует, снимок уже готов после обхода BDMV.
            if ((directory.Disc ?? snapshot) is { } ready)
                Add(ready);
            if (relative == "" || elapsed.ElapsedMilliseconds >= 500)
                Flush();
        }

        Flush();
        var state = !MediaFolder.CanUse(source.Path) ? ScanState.Unavailable :
            status.Errors > 0 ? ScanState.Partial : ScanState.Ready;
        return Finish(state);

        (long, ScanStatus) Finish(ScanState state)
        {
            var result = status with { State = state, CheckedUtc = DateTime.UtcNow };
            if (state == ScanState.Unavailable)
                retry?.Invoke("");
            return (scan, store.Finish(source.Id, scan, result, token, targets));
        }
    }

    private static List<FileSystemInfo>? ReadDirectory(string path, HashSet<string>? names, CancellationToken token)
    {
        if (!MediaFolder.CanUse(path))
            return null;

        try
        {
            var entries = new List<FileSystemInfo>();
            var pattern = names?.Count == 1 ? names.First() : "*";
            foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos(pattern))
            {
                token.ThrowIfCancellationRequested();
                if ((names is not null && !names.Contains(item.Name)) || IsTemporary(item.Name) ||
                    item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;

                if (item is DirectoryInfo || Extensions.Contains(item.Extension) ||
                    item.Name.Equals("index.bdmv", StringComparison.OrdinalIgnoreCase))
                    entries.Add(item);
            }
            return entries;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
