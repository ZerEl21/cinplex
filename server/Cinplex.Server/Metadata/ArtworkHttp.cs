using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace Cinplex.Server.Metadata;

internal sealed record ArtworkDownload(byte[] Bytes, ArtworkImage Image, DateTime Until);

internal sealed partial class TmdbImages
{
    internal const int MaxDownloads = 8;
    private readonly SemaphoreSlim downloads = new(MaxDownloads, MaxDownloads);
    private readonly ConcurrentDictionary<string, DateTime> paused = new();

    // Поздний ответ соседней загрузки не должен сократить паузу из Retry-After.
    private void Pause(string host, DateTime until) =>
        paused.AddOrUpdate(host, until, (_, previous) => previous > until ? previous : until);

    private bool ReserveDownload(string host, DateTime now)
    {
        if (paused.GetValueOrDefault(host) > now)
            return false;
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO artwork_budget(host, requests, reset_utc) VALUES ($host, 1, $reset)
            ON CONFLICT DO UPDATE SET requests = CASE WHEN reset_utc <= $now THEN 1 ELSE requests + 1 END,
                reset_utc = CASE WHEN reset_utc <= $now THEN $reset ELSE reset_utc END
            WHERE requests < 1000 OR reset_utc <= $now
            """;
        command.Parameters.AddWithValue("$host", host);
        command.Parameters.AddWithValue("$reset", now.AddDays(1).Ticks);
        command.Parameters.AddWithValue("$now", now.Ticks);
        return command.ExecuteNonQuery() == 1;
    }

    private static bool Redirect(Uri from, Uri? to)
    {
        if (to is not { IsAbsoluteUri: true })
            return false;
        if (from.Host == "kinopoiskapiunofficial.tech")
            return to.OriginalString == "https://st.kp.yandex.net/images/film_big/" + from.Segments[^1];
        return from.Host == "st.kp.yandex.net" &&
            to.OriginalString.StartsWith("https://avatars.mds.yandex.net/get-kinopoisk-image/", StringComparison.Ordinal) &&
            ArtworkLinks.Public(to.OriginalString) != null;
    }

    // Ключи и базовый адрес API этому клиенту неизвестны. Для всех
    // поставщиков используем один маршрут изображений TMDB из настроек.
    internal async Task<ArtworkDownload?> DownloadAsync(string url, ArtworkCandidate candidate,
        long revision, CancellationToken token, Action? retry = null, Action? tooLarge = null, bool selection = false)
    {
        await downloads.WaitAsync(token);
        try { return await DownloadCoreAsync(url, candidate, revision, token, retry, tooLarge, selection); }
        finally { downloads.Release(); }
    }

    // Цепочка разрешённых перенаправлений занимает одно место. Повторный
    // захват здесь заблокировал бы восемь одновременных перенаправлений.
    private async Task<ArtworkDownload?> DownloadCoreAsync(string url, ArtworkCandidate candidate,
        long revision, CancellationToken token, Action? retry, Action? tooLarge, bool selection)
    {
        if (ArtworkLinks.Public(url) == null)
            return null;
        var uri = new Uri(url);
        var host = uri.Host;
        try
        {
            if (host == "image.tmdb.org")
            {
                if (PanelAddress.Url is not { } address)
                {
                    retry?.Invoke();
                    return null;
                }
                if (TmdbRoutes.Image(new(address), url) is not { } route)
                    return null;
                uri = route;
                host += "-" + revision;
            }
            for (int hop = 0; hop <= 1; hop++)
            {
                token.ThrowIfCancellationRequested();
                if (!ReserveDownload(host, DateTime.UtcNow))
                {
                    retry?.Invoke();
                    return null;
                }
                using var response = await GetImageAsync(uri, selection, token);
                if (url.StartsWith("https://kinopoiskapiunofficial.tech/", StringComparison.Ordinal) &&
                    response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found &&
                    Redirect(uri, response.Headers.Location))
                {
                    uri = response.Headers.Location!;
                    host = uri.Host;
                    if (hop == 1)
                    {
                        // Разрешён только конечный публичный адрес Яндекса.
                        foreach (var version in ArtworkLinks.Versions(uri.OriginalString))
                            if (await DownloadCoreAsync(version, candidate, revision, token, retry, tooLarge, selection) is { } imageFile)
                                return imageFile;
                        return null;
                    }
                    continue;
                }
                var now = DateTime.UtcNow;
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    if (selection && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                        return null;
                    retry?.Invoke();
                    if (response.StatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError)
                    {
                        var after = response.Headers.RetryAfter;
                        var until = after?.Date?.UtcDateTime ?? (after?.Delta is { } span && span < DateTime.MaxValue - now ?
                            now.Add(span) : now.AddMinutes(2));
                        Pause(host, until > now ? until : now.AddMinutes(2));
                    }
                    return null;
                }
                var expires = MovieProvider.RetainUntil(response, now, url.StartsWith(TmdbRoutes.Images, StringComparison.Ordinal));
                if (expires <= now || response.Content.Headers.ContentEncoding.Count != 0)
                    return null;
                var bytes = await response.Content.ReadAsByteArrayAsync(token);
                var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                return ArtworkCache.Inspect(candidate, mime, bytes, tooLarge) is { } image ? new(bytes, image, expires) : null;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or CryptographicException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            if (ex is HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded })
                tooLarge?.Invoke();
            else
            {
                Pause(host, DateTime.UtcNow.AddMinutes(2));
                retry?.Invoke();
            }
        }
        return null;
    }
}
