namespace Cinplex.Server.Probe;

internal sealed record VideoInfo(string? Container, long? DurationMs, long? TotalBitRate, string? Codec,
    int? Width, int? Height, bool Interlaced, double? Fps, long? BitRate,
    bool Pq, bool Hdr10, bool Hdr10Plus, bool DolbyVision, int? DvProfile)
{
    public string? DvLayer { get; init; }
    public bool DvSeparate { get; init; }

    // Размер класса учитывает фильмы без чёрных полос и портретные видео.
    internal string? Quality
    {
        get
        {
            if (Width is not int width || Height is not int height)
                return null;
            var longer = Math.Max(width, height);
            var shorter = Math.Min(width, height);
            if (longer >= 3840 || shorter >= 2160)
                return "4K";
            if (longer >= 1920 || shorter >= 1080)
                return Interlaced ? "1080i" : "1080p";
            if (longer >= 1280 || shorter >= 720)
                return Interlaced ? "720i" : "720p";
            return null;
        }
    }
}

internal sealed record Track(int Index, string? Language, string? Title, string? Codec, bool Default,
    bool Forced, int? Channels, string? Layout, long? BitRate, bool AtmosConfirmed)
{
    public int? Pid { get; init; }
    public long? FirstFrameBitRate { get; init; }
}

internal sealed record Tracks(Track[] Audio, Track[] Subtitles);

internal sealed record VideoAnalysis(VideoInfo Video, Tracks Tracks)
{
    internal EmbeddedInfo Embedded { get; init; } = new(null, []);
}

internal sealed record Picture(int Index, string? Name, string? Description, string? Mime, string? Codec,
    bool Attached, int? Width, int? Height);

// Снимок для повторного сопоставления и восстановления кеша без запуска ffprobe.
internal sealed record EmbeddedInfo(string? Title, Picture[] Pictures, string? Cover = null,
    int? Selected = null, string? Poster = null);

internal enum ProbeIssue { Unavailable, Changed, Invalid, Timeout, MissingTool, Waiting }

internal sealed record ProbeResult(VideoAnalysis? Analysis, ProbeIssue? Issue = null)
{
    internal EmbeddedInfo? Metadata { get; init; } = Analysis?.Embedded;
    internal VideoAnalysis? Preview { get; init; }
    internal static ProbeResult Failure(ProbeIssue issue) => new(null, issue);
}
