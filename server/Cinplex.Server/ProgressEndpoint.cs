using System.Globalization;
using Cinplex.Server.Home;
using Cinplex.Server.Library;

namespace Cinplex.Server;

// Только у домашнего HTTPS-входа. Как при привязке, тело запроса не требуется.
internal static class ProgressEndpoint
{
    internal static void Map(WebApplication app, Action changed)
    {
        var playback = app.Services.GetRequiredService<PlaybackGuard>();
        var group = app.MapGroup("/api/v1/playback/{variantId:long}");
        group.MapPost("/start", (long variantId, HttpContext context, LibraryStore library) =>
        {
            using var starting = playback.TryRead();
            if (starting == null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var token = context.Request.Headers["X-Cinplex-Version"].ToString();
            if (context.Items[typeof(Device)] is not Device device ||
                VideoEndpoint.ReadVersion(context, variantId, token) is not { } version ||
                library.StartWatching(variantId, version, device.Id) is not { } session)
                return Results.NotFound();
            playback.Start(device.Id, session.SessionId);
            return Results.Ok(session);
        });
        group.MapPut("/progress", (long variantId, HttpContext context, LibraryStore library) =>
        {
            var headers = context.Request.Headers;
            bool Number(string name, out long value) => long.TryParse(headers["X-Cinplex-" + name],
                NumberStyles.None, CultureInfo.InvariantCulture, out value);

            var kind = headers["X-Cinplex-Event"].ToString() switch
            {
                "save" => WatchEvent.Save,
                "stop" => WatchEvent.Stop,
                "exit" => WatchEvent.Exit,
                "ended" => WatchEvent.Ended,
                "unwatched" => WatchEvent.Unwatched,
                _ => (WatchEvent?)null
            };
            if (context.Items[typeof(Device)] is not Device device ||
                !Guid.TryParseExact(headers["X-Cinplex-Session"], "D", out var session) || kind == null ||
                !Number("Sequence", out var sequence) || !Number("Position", out var position) ||
                !Number("Duration", out var duration))
                return Results.BadRequest();

            var update = new WatchUpdate(session, sequence, position, duration, kind.Value);
            if (!update.Valid)
                return Results.BadRequest();
            var result = library.ReportWatching(variantId, device.Id, update);
            if (result == WatchResult.Stale)
                return Results.Conflict();
            if (update.Event != WatchEvent.Save)
                playback.Finish(device.Id, session);
            if (result == WatchResult.Saved)
                changed();
            return Results.NoContent();
        });
    }
}
