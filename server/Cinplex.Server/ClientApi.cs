using Cinplex.Server.Library;
using Cinplex.Server.Probe;

namespace Cinplex.Server;

internal static partial class ClientApi
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1");
        api.MapGet("/server", () => new { name = "Cinplex Server", apiVersion = 1 });
        api.MapGet("/sources", (LibraryStore library) => library.ClientSources());
        api.MapGet("/sources/{source:long}/directories/{directory:long}", Directory);
        api.MapGet("/sources/{source:long}/videos/{entry:long}", Video);
        MapCatalog(api);
    }

    private static IResult Directory(long source, long directory, LibraryStore library)
    {
        if (library.ClientDirectory(source, directory) is not { } children)
            return Results.NotFound();

        return Results.Ok(children.Select(item => new
        {
            item.Id,
            item.Name,
            kind = Kind(item.Kind),
            item.VariantId
        }));
    }

    private static string Kind(EntryKind kind) => kind switch
    {
        EntryKind.Folder => "folder",
        EntryKind.BluRay => "bluray",
        EntryKind.Clip => "clip",
        EntryKind.Video => "video",
        _ => throw new InvalidOperationException()
    };

    private static IResult Video(long source, long entry, LibraryStore library)
    {
        if (library.ClientVideo(source, entry) is not { } item)
            return Results.NotFound();

        return Results.Ok(new
        {
            item.Id,
            item.Name,
            item.VariantId,
            sizeBytes = item.Size,
            progress = item.Progress,
            analysis = Analysis(item)
        });
    }

    private static object? Analysis(LibraryEntry item) =>
        item.Video is { } info && item.Tracks is { } tracks ? new
        {
            preliminary = item.Issue == ProbeIssue.Waiting,
            container = Label(info.Container),
            info.DurationMs,
            info.TotalBitRate,
            codec = Label(info.Codec),
            info.Width,
            info.Height,
            info.Interlaced,
            info.Fps,
            videoBitRate = info.BitRate,
            info.Pq,
            info.Hdr10,
            info.Hdr10Plus,
            info.DolbyVision,
            info.DvProfile,
            info.DvLayer,
            info.DvSeparate,
            audio = tracks.Audio.Select(Describe),
            subtitles = tracks.Subtitles.Select(Describe)
        } : null;

    private static object Describe(Track track) => new
    {
        track.Index,
        track.Pid,
        language = Label(track.Language),
        title = Label(track.Title),
        codec = Label(track.Codec),
        track.Default,
        track.Forced,
        track.Channels,
        layout = Label(track.Layout),
        track.BitRate,
        track.FirstFrameBitRate,
        track.AtmosConfirmed
    };

    // Теги дорожек произвольны. В них встречаются пути и ссылки на исходники.
    private static string? Label(string? value) =>
        value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl) &&
        !value.Contains('\\') && !value.Contains(":/") && !value.Contains("//") ? value : null;
}
