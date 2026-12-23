using System.Text;
using System.Text.Json;
using Cinplex.Server.Library;
using Microsoft.AspNetCore.Http.Features;

namespace Cinplex.Server;

internal static class ReportEndpoint
{
    private const int ProbeBytes = 64 * 1024 * 1024;
    private static readonly byte[] Block = new byte[64 * 1024];

    internal static void Map(WebApplication app, ReportBook reports)
    {
        var group = app.MapGroup("/api/v1/diagnostics");
        group.MapPost("/clock", () => Results.Text(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString()));
        group.MapPost("/start", (HttpContext context) => Command(() => reports.For(context).Start()));
        group.MapPost("/stop", (HttpContext context) => Command(() => reports.For(context).Flush(true)));
        group.MapPost("/discard", (HttpContext context) => Command(() => reports.For(context).Discard()));
        group.MapPost("/send/{mode}", Upload);
        group.MapPost("/network", (HttpContext context) => Probe(context, reports, null));
        group.MapPost("/read/{variant:long}", (long variant, HttpContext context) => Probe(context, reports, variant));
    }

    private static IResult Command(Action action)
    {
        try
        {
            action();
            return Results.NoContent();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Results.StatusCode(507);
        }
    }

    private static async Task<IResult> Upload(string mode, HttpContext context, ReportBook reports)
    {
        var request = context.Request;
        if (mode is not ("recent" or "full") || request.ContentType != "application/x-ndjson" ||
            request.ContentLength is not (> 0 and <= ReportWindow.Limit) ||
            !long.TryParse(request.Headers["X-Cinplex-Offset"], out var offset) ||
            offset is < -4000000000000L or > 4000000000000L)
            return Results.BadRequest();

        if (!reports.UploadSlot.Wait(0)) return Results.StatusCode(429);
        try
        {
            var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (limit == null || limit.IsReadOnly) return Results.BadRequest();
            limit.MaxRequestBodySize = ReportWindow.Limit;
            using var reader = new StreamReader(request.Body, new UTF8Encoding(false, true), false);
            var events = new List<JsonElement>();
            while (await reader.ReadLineAsync(context.RequestAborted) is { } line)
            {
                if (line.Length > 2048 || events.Count >= 12000) return Results.BadRequest();
                using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 2 });
                if (!ReportArchive.Valid(doc.RootElement)) return Results.BadRequest();
                events.Add(doc.RootElement.Clone());
            }
            if (events.Count == 0) return Results.BadRequest();
            context.RequestAborted.ThrowIfCancellationRequested();
            return Command(() => reports.Archive.Save(reports.Machine,
                reports.For(context).Snapshot(mode == "full"), events, offset));
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException)
        {
            return Results.BadRequest();
        }
        finally { reports.UploadSlot.Release(); }
    }

    // Вне сеанса прогресса. Для файла нужны те же разрешения и живая версия,
    // что и для Range. Ограничены объём, время и число параллельных проб.
    private static async Task Probe(HttpContext context, ReportBook reports, long? variant)
    {
        if (!reports.ProbeSlot.Wait(0))
        {
            context.Response.StatusCode = 429;
            return;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var token = limit.Token;
            var log = reports.For(context);
            if (variant is not { } id)
            {
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = ProbeBytes;
                for (var sent = 0; sent < ProbeBytes; sent += Block.Length)
                    await context.Response.Body.WriteAsync(Block, token);
                log.Event("networkProbe", new { bytes = ProbeBytes });
                return;
            }

            var version = VideoEndpoint.ReadVersion(context, id, context.Request.Headers["X-Cinplex-Version"].ToString());
            var library = context.RequestServices.GetRequiredService<LibraryStore>();
            using var video = version == null ? null : library.OpenVideo(id, version, token);
            if (video == null || video.Version.Download != null)
            {
                context.Response.StatusCode = 404;
                return;
            }
            using var stopped = video.SourceStopped.Register(limit.Cancel);
            var buffer = new byte[Block.Length];
            var count = 0;
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (count < ProbeBytes)
            {
                var size = await video.Stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, ProbeBytes - count)), token);
                if (size == 0) break;
                count += size;
            }
            var ms = Math.Max(1L, (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            log.Event("diskProbe", new { bytes = count, elapsedMs = ms });
            await context.Response.WriteAsync($"{count} {ms}", token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { context.Abort(); }
        finally { reports.ProbeSlot.Release(); }
    }
}
