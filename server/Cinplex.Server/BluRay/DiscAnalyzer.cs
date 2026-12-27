using System.Xml;
using System.Xml.Linq;
using Cinplex.Server.Sources;

namespace Cinplex.Server.BluRay;

internal static class DiscAnalyzer
{
    // Ограничиваем объём работы и размер снимка даже для испорченной структуры.
    internal const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxPlaylists = 4096;
    private const int MaxItems = 100_000;

    internal static DiscAnalysis Analyze(IEnumerable<DirectoryInfo> directories, CancellationToken token)
    {
        var files = new List<Playlist>();
        try
        {
            var playlists = Files("PLAYLIST", ".mpls");
            if (playlists.Count == 0)
                return new([], SelectionReason.Empty);
            var streams = Files("STREAM", ".m2ts");
            var info = Files("CLIPINF", ".clpi");
            var cache = new ClipCache(streams, info);
            var total = 0;
            var marks = 0;
            foreach (var (number, file) in playlists.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (files.Count == MaxPlaylists)
                    return DiscAnalysis.Choose(files, limited: true);
                try
                {
                    var playlist = NavigationReader.ReadPlaylist(number, Read(file));
                    total += playlist.Items.Length;
                    marks += playlist.ChapterMarks.Length;
                    if (total > MaxItems || marks > MaxItems)
                        return DiscAnalysis.Choose(files, limited: true);

                    for (var i = 0; i < playlist.Items.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = playlist.Items[i];
                        var extent = cache.Extent(item, out var clipStart);
                        // IN относится к STC, а плеер отсчитывает от начала клипа.
                        // При нескольких STC нужен отдельный поиск точки входа.
                        playlist.Items[i] = item with { Extent = extent, ClipStart = clipStart };
                    }
                    var issue = playlist.Issue;
                    if (playlist.Items.Any(item => item.Extent == ClipExtent.Missing))
                        issue = PlaylistIssue.MissingClip;
                    else if (playlist.Items.Any(item => item.Extent == ClipExtent.Outside))
                        issue = PlaylistIssue.OutsideClip;
                    files.Add(playlist with { Issue = issue });
                }
                catch (InvalidDataException)
                {
                    files.Add(new Playlist(number, [], [], Issue: PlaylistIssue.Invalid));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    files.Add(new Playlist(number, [], [], Issue: PlaylistIssue.Unreadable));
                }
            }
            return DiscAnalysis.Choose(files) with
            {
                DiscNames = ReadDiscNames(directories, token),
                Languages = cache.Languages.Count == 0 ? null : cache.Languages
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new([], SelectionReason.Unavailable);
        }

        Dictionary<string, FileInfo> Files(string name, string extension)
        {
            var result = new Dictionary<string, FileInfo>();
            var directory = directories.FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (directory is null)
                return result;
            if (!MediaFolder.CanUse(directory.FullName))
                throw new IOException();
            foreach (var file in directory.EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    !file.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase))
                    continue;
                var number = Path.GetFileNameWithoutExtension(file.Name);
                if (number.Length == 5 && number.All(char.IsAsciiDigit))
                    result.TryAdd(number, file);
            }
            return result;
        }
    }

    // Только названия диска. Даты выпуска издания, имена глав и ссылки
    // на картинки не являются сведениями об основном фильме.
    private static string[]? ReadDiscNames(IEnumerable<DirectoryInfo> directories, CancellationToken token)
    {
        var meta = directories.FirstOrDefault(d => d.Name.Equals("META", StringComparison.OrdinalIgnoreCase));
        if (meta == null)
            return null;
        var directory = Path.Combine(meta.FullName, "DL");
        if (!MediaFolder.CanUse(directory))
            return null;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        XNamespace di = "urn:BDA:bdmv;discinfo";
        const int limit = 128 * 1024;
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("bdmt_???.xml").Take(32))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (file.Length > limit || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = XmlReader.Create(stream, new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                        MaxCharactersInDocument = limit
                    });
                    var xml = XDocument.Load(reader);
                    var name = xml.Root?.Element(di + "discinfo")?.Element(di + "title")?.Element(di + "name")?.Value.Trim();
                    if (name is { Length: > 0 and <= 255 } && name.Any(char.IsLetter) && !name.Any(char.IsControl) &&
                        !name.Equals("Blu-ray", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("Blu-ray Disc", StringComparison.OrdinalIgnoreCase))
                        names.Add(name);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return names.Count == 0 ? null : names.ToArray();
    }

    // У нескольких MPLS может быть общий клип. Читаем CLPI один раз за обход.
    private sealed class ClipCache(Dictionary<string, FileInfo> streams, Dictionary<string, FileInfo> info)
    {
        private readonly Dictionary<string, ClipSequence[]> cache = [];
        private int languageCount;
        internal Dictionary<string, Dictionary<int, ClipLanguage>> Languages { get; } = [];

        internal ClipExtent Extent(PlayItem item, out uint? clipStart)
        {
            clipStart = null;
            if (!streams.TryGetValue(item.Clip, out var stream) || stream.Length == 0)
                return ClipExtent.Missing;
            if (!info.TryGetValue(item.Clip, out var file))
                return ClipExtent.Unknown;
            if (!cache.TryGetValue(item.Clip, out var sequences))
            {
                sequences = ReadInfo(item.Clip, file);
                cache.Add(item.Clip, sequences);
            }
            if (sequences.Length == 0)
                return ClipExtent.Unknown;
            clipStart = sequences is [var only] ? only.Start : null;
            var match = sequences.FirstOrDefault(s => s.Stc == item.Stc && s.Start <= item.In && item.Out <= s.End);
            if (match is null)
                return ClipExtent.Outside;
            return sequences.Length == 1 && match.Start == item.In && match.End == item.Out
                ? ClipExtent.Whole : ClipExtent.Part;
        }

        private ClipSequence[] ReadInfo(string clip, FileInfo file)
        {
            byte[] data;
            ClipSequence[] sequences;
            try
            {
                data = Read(file);
                sequences = NavigationReader.ReadSequences(data);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return [];
            }
            // Ошибка необязательного блока не меняет подтверждённые границы.
            try
            {
                var codes = NavigationReader.ReadLanguages(data);
                if (codes.Count > 0 && languageCount + codes.Count <= MaxItems)
                {
                    Languages.Add(clip, codes);
                    languageCount += codes.Count;
                }
            }
            catch (InvalidDataException) { }
            return sequences;
        }
    }

    private static byte[] Read(FileInfo file)
    {
        if (!MediaFolder.CanUse(file.DirectoryName!) ||
            File.GetAttributes(file.FullName).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException();
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length > MaxFileBytes)
            throw new InvalidDataException();
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
