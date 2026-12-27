using Cinplex.Server.BluRay;
using Cinplex.Server.Probe;

namespace Cinplex.Server.Library;

public enum EntryKind { Folder, BluRay, Video, Clip }

public sealed record LibraryEntry(string RelativePath, EntryKind Kind, long? Size = null,
    long? ModifiedUtc = null, long Id = 0, bool Unreadable = false)
{
    public string Name => Path.GetFileName(RelativePath);
    public bool IsDirectory => Kind is EntryKind.Folder or EntryKind.BluRay;
    internal DiscAnalysis? Analysis { get; init; }
    internal bool PendingDisc { get; init; }
    internal VideoInfo? Video { get; init; }
    internal Tracks? Tracks { get; init; }
    internal ProbeIssue? Issue { get; init; }
    internal long DataRevision { get; init; }
    internal long SourceGeneration { get; init; }
    internal bool HasAnalysis { get; init; }
    internal bool RefreshDvLayer { get; init; }
    internal bool RefreshClipTracks { get; init; }
    internal bool HeadersOnly => HasAnalysis && !RefreshDvLayer && !RefreshClipTracks;
    internal string? CachedEmbedded { get; init; }
    internal string? CachedFormat { get; init; }
    internal bool Written { get; init; }
    internal FileStamp? Stamp { get; init; }
    public long? AssetId { get; init; }
    public long? VariantId { get; init; }
    internal WatchProgress? Progress { get; set; }

    // Завершающий разделитель отличает папку от файла с тем же именем.
    internal string Key => IsDirectory ? DirectoryKey(RelativePath) : RelativePath.ToUpperInvariant();
    internal string? ParentKey => RelativePath.Length == 0 ? null : DirectoryKey(Path.GetDirectoryName(RelativePath)!);

    internal static string DirectoryKey(string path) => path.Length == 0 ? "" : path.ToUpperInvariant() + '\\';
}

public sealed record DirectoryView(IReadOnlyList<LibraryEntry> Trail, IReadOnlyList<LibraryEntry> Children)
{
    internal DiscDetails? Disc { get; init; }
    internal IReadOnlyDictionary<long, CardTarget> Cards { get; init; } = new Dictionary<long, CardTarget>();
}

public enum ScanState { Pending, Scanning, Ready, Partial, Unavailable, Failed }

internal sealed record AnalysisProgress(int Total, int Completed = 0, int Errors = 0,
    bool MissingTool = false, bool Failed = false)
{
    internal bool Busy => !MissingTool && !Failed && Completed < Total;
}

public sealed record ScanStatus(ScanState State, int Folders = 0, int Videos = 0, int Discs = 0,
    int Errors = 0, DateTime? CheckedUtc = null)
{
    internal AnalysisProgress? Analysis { get; init; }
    public bool Busy => State is ScanState.Pending or ScanState.Scanning || Analysis?.Busy == true;
}
