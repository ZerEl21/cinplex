using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cinplex.Server.BluRay;
using Cinplex.Server.Library;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Net.Http.Headers;

namespace Cinplex.Server;

internal static class VideoEndpoint
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/variants/{variantId:long}/playlist", Playlist);
        // Адрес без версии годится только для выбора файла. Все GET плеера,
        // включая повторные запросы без If-Match, идут на один и тот же URL.
        app.MapMethods("/media/{variantId:long}", ["HEAD"],
            (long variantId, HttpContext context, LibraryStore library) => Serve(variantId, null, context, library));
        app.MapMethods("/media/{variantId:long}/{version}", ["GET", "HEAD"], Serve);
        app.MapGet("/media/{variantId:long}/{version}/index", Index);
    }

    private static async Task Index(long variantId, string version, HttpContext context, LibraryStore library)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        if (ReadVersion(context, variantId, version) is not { Download: null, Montage: null } expected)
            return;
        using var reading = context.RequestServices.GetRequiredService<PlaybackGuard>().TryRead();
        if (reading == null)
            return;
        using var video = library.OpenVideo(variantId, expected, context.RequestAborted);
        if (video?.ClipInfoPath is not { } path)
            return;
        using var stopped = video.SourceStopped.Register(context.Abort);
        byte[] body;
        try
        {
            var file = new FileInfo(path);
            if (!MediaFolder.CanUse(file.DirectoryName!) || file.Length > DiscAnalyzer.MaxFileBytes)
                return;
            using var input = FileIdentity.OpenOriginal(path, new FileIdentity().Read(file), file.Length,
                file.LastWriteTimeUtc.Ticks, out _);
            if (input == null)
                return;
            var data = new byte[file.Length];
            await input.ReadExactlyAsync(data, context.RequestAborted);
            body = NavigationReader.ReadClipIndex(data, video.Stream.Length).Encode();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return;
        }
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    private static IResult Playlist(long variantId, HttpContext context, LibraryStore library)
    {
        var plan = library.PrepareDisc(variantId, context.RequestAborted);
        if (plan == null)
            return Results.NotFound();

        string Protect(long id, VideoVersion version) => context.RequestServices
            .GetDataProtector($"Cinplex.Video.v1.{id}").Protect(JsonSerializer.Serialize(version));
        var locations = plan.Parts.DistinctBy(p => p.ClipId).ToDictionary(p => p.ClipId,
            p => $"/media/{p.ClipId}/{Protect(p.ClipId, p.Version)}");
        return Results.Ok(new
        {
            variantId,
            version = Protect(variantId, plan.Version),
            parts = plan.Parts.Select(p => new { p.ClipId, location = locations[p.ClipId], p.Start45, p.Duration45 })
        });
    }

    internal static VideoVersion? ReadVersion(HttpContext context, long variantId, string version)
    {
        try
        {
            var protector = context.RequestServices.GetDataProtector($"Cinplex.Video.v1.{variantId}");
            return JsonSerializer.Deserialize<VideoVersion>(protector.Unprotect(version));
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    private static async Task Serve(long variantId, string? version, HttpContext context, LibraryStore library)
    {
        using var reading = context.RequestServices.GetRequiredService<PlaybackGuard>().TryRead();
        if (reading == null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        using var meter = context.RequestServices.GetService<ReportBook>()?.Begin(context);
        var protector = context.RequestServices.GetDataProtector($"Cinplex.Video.v1.{variantId}");
        var expected = version == null ? null : ReadVersion(context, variantId, version);
        if (version != null && expected == null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var video = library.OpenVideo(variantId, expected, context.RequestAborted);
        meter?.Opened(video);
        if (video == null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var stopped = video.SourceStopped.Register(context.Abort);
        var data = JsonSerializer.Serialize(video.Version);
        var download = video.Version.Download;
        // Заполняемые байты не имеют сильного валидатора HTTP.
        var tag = download == null ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data))) : null;
        var headers = context.Response.Headers;
        if (video.ClipInfoPath != null)
            headers["X-Cinplex-Index"] = "CPI1";
        if (version == null)
            headers.ContentLocation = $"/media/{variantId}/{protector.Protect(data)}";

        // ASP.NET Core обрабатывает Range и для HEAD, и для произвольных
        // единиц. Разрешаем только байты в GET. Для If-Range есть только ETag.
        var request = context.Request.GetTypedHeaders();
        var ranges = HttpMethods.IsGet(context.Request.Method) &&
            request.Range?.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) == true &&
            request.IfRange?.LastModified == null && (download == null || request.IfRange == null);
        if (!ranges)
            headers.AcceptRanges = "bytes";

        try
        {
            Stream body = download == null ? video.Stream : new DownloadStream(video.Stream, download.Length, meter);
            if (meter != null && HttpMethods.IsGet(context.Request.Method))
            {
                if (download == null)
                    body = new MeasuredStream(body, meter);
                context.Response.Body = new MeasuredStream(context.Response.Body, meter);
            }
            var result = TypedResults.Stream(body, ContentType(video.Extension),
                entityTag: tag == null ? null : new EntityTagHeaderValue($"\"{tag}\""), enableRangeProcessing: ranges);
            await result.ExecuteAsync(context);
        }
        catch (EndOfStreamException) when (download != null && !context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
        }
        catch (IOException)
        {
            meter?.Failed();
            // Диск или клиент пропал. Не дописываем в ответ текст ошибки
            // и не пытаемся открыть другое видео по тому же имени.
            context.Abort();
        }
    }

    private static string ContentType(string extension) => extension.ToLowerInvariant() switch
    {
        ".mkv" => "video/x-matroska",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".avi" or ".divx" => "video/x-msvideo",
        ".ts" or ".mts" or ".m2ts" => "video/mp2t",
        ".mpeg" or ".mpg" or ".vob" or ".m2v" => "video/mpeg",
        ".wmv" => "video/x-ms-wmv",
        ".asf" => "video/x-ms-asf",
        ".flv" => "video/x-flv",
        ".3gp" => "video/3gpp",
        ".ogv" => "video/ogg",
        ".mxf" => "application/mxf",
        _ => "application/octet-stream"
    };
}
