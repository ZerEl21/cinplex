using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cinplex.Server.Metadata;

internal sealed partial class MovieProvider
{
    private sealed class RequestFailure(Problem code, DateTime? until = null) : Exception
    {
        // Подробность нужна при ручной проверке. В базе и очереди сохраняем прежний код паузы.
        internal Problem CheckCode => code;
        internal Problem Code => code is Problem.Timeout or Problem.ServiceUnavailable ? Problem.Offline : code;
        internal DateTime? Until => until;
    }

    private const int UnofficialBudget = 500;
    private readonly HttpClient http;
    private readonly TimeSpan interval;
    private readonly SemaphoreSlim sending = new(1, 1);
    private long? lastStart;

    public void Dispose()
    {
        http.Dispose();
        sending.Dispose();
    }

    internal async Task<Problem?> CheckAsync(string? replacement, CancellationToken token, string? address = null)
    {
        var current = state.At(Now);
        var replace = replacement != null;
        var changing = replace || address != null;
        if (address != null && !IsTmdb)
            return Problem.Address;
        if (replace && !ValidKey(replacement!))
            return Problem.Key;
        if (!replace && current.Secret == null)
            return Problem.Changed;
        await sending.WaitAsync(token);
        try
        {
            var apiBase = current.ApiBase;
            if (address != null)
            {
                var root = TmdbRoutes.Parse(address, false);
                if (root == null)
                    return Problem.Address;
                apiBase = root.AbsoluteUri == TmdbRoutes.Api ? null : Protect(root.AbsoluteUri);
            }
            var key = replacement ?? Reveal(current);
            var same = !replace;
            if (replace && current.Secret != null)
            {
                try { same = Reveal(current) == key; }
                catch (CryptographicException) { } // Смена профиля не мешает ввести новый ключ.
            }
            var response = await SendAsync(IsTmdb ? "3/authentication" : Primary ? "token" : "films/301", key, apiBase, () =>
            {
                if (state.Version != current.Version)
                    throw new RequestFailure(Problem.Changed);
            }, token);
            var data = response.Data;
            int limit, remaining;
            DateTime reset;
            if (IsTmdb)
            {
                if (data.GetProperty("success").ValueKind != JsonValueKind.True)
                    return Problem.Key;
                limit = remaining = 0;
                reset = same ? current.Reset : Now.AddDays(1);
            }
            else if (Primary)
            {
                limit = data.GetProperty("requestsLimit").GetInt32();
                remaining = data.GetProperty("requestsRemaining").GetInt32();
                if (limit <= 0 || remaining < 0 || remaining > limit)
                    throw new JsonException();
                reset = data.TryGetProperty("resetAt", out var value) && value.ValueKind == JsonValueKind.String &&
                    value.TryGetDateTimeOffset(out var time) && time.UtcDateTime > Now ? time.UtcDateTime :
                    Now.AddSeconds(Math.Clamp(data.GetProperty("ttl").GetInt32(), 1, 86400));
            }
            else
            {
                if (data.GetProperty("kinopoiskId").GetInt64() != 301)
                    throw new JsonException();
                limit = UnofficialBudget;
                var budget = state.At(Now);
                remaining = same ? Math.Max(0, budget.Remaining - 1) : limit - 1;
                reset = same ? budget.Reset : Now.AddDays(1);
            }
            var secret = replace ? Protect(key) : current.Secret;
            lock (gate)
            {
                if (state.Version != current.Version)
                    return Problem.Changed;
                Save(new(current.Version + 1, secret, replace || current.Enabled, limit, remaining, reset,
                    ApiBase: apiBase, Requests: IsTmdb ? (same ? current.Requests : 0) + 1 : 0));
            }
            folders.NotifyCatalog();
            return null;
        }
        catch (RequestFailure error)
        {
            if (!changing)
            {
                // На запросе лимита даже 400 и 404 требуют паузы перед автоповтором.
                var invalidQuota = Primary && current.Allowance == 0 &&
                    error.Code is Problem.InvalidRequest or Problem.Missing or Problem.Pagination;
                Pause(current.Version, invalidQuota ? new(Problem.InvalidResponse) : error);
            }
            return error.CheckCode;
        }
        catch (CryptographicException)
        {
            if (!changing)
                Pause(current.Version, new(Problem.Unreadable));
            return Problem.Unreadable;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            if (!changing && Primary && current.Allowance == 0)
                Pause(current.Version, new(Problem.InvalidResponse));
            return Problem.InvalidResponse;
        }
        finally { sending.Release(); }
    }

    public Task<MetadataResult> FetchAsync(MetadataRequest request, CancellationToken token) =>
        FetchAsync(request, null, token);

    internal Task<MetadataResult> AssistAsync(MetadataRequest request, LlmConnection llm, CancellationToken token) =>
        IsTmdb && request.Assistance != null ? FetchAsync(request, llm, token) :
            throw new InvalidOperationException();

    private async Task<MetadataResult> FetchAsync(MetadataRequest request, LlmConnection? llm, CancellationToken token)
    {
        var partialSearch = false;
        try
        {
            if (request.Gallery && IsTmdb && request.Series is not { Season: >= 0 } &&
                request.KnownId is { Namespace: TmdbLookup.Source } known &&
                TmdbLookup.IsId(known.Value))
            {
                var kind = request.Title.Kind == "Series" ? "tv" : "movie";
                // poster_path зависит от языка карточки. Проверяем его до отбора трёх афиш.
                var path = $"3/{kind}/{known.Value}";
                var response = await Get($"{path}?language=ru-RU&append_to_response=images&include_image_language=ru,en,null");
                var data = response.Data;
                if (MovieLookup.Field(data, "id") != known.Value ||
                    data.TryGetProperty(kind == "tv" ? "release_date" : "first_air_date", out _) ||
                    !data.TryGetProperty("images", out var pictures) || pictures.ValueKind != JsonValueKind.Object)
                    return new NoMatch(Rejection.Conflict);
                var original = MovieLookup.Field(data, "original_language");
                var primary = ArtworkLinks.Tmdb(MovieLookup.Field(data, "poster_path"));
                var backdrop = ArtworkLinks.Tmdb(MovieLookup.Field(data, "backdrop_path"));
                var candidates = ArtworkLinks.Gallery(pictures, original, primaryPoster: primary, primaryBackdrop: backdrop, extended: true);
                var until = response.ExpiresUtc;
                // Если оригинал на другом языке и русской графики не хватает,
                // проверяем также галерею без языкового фильтра.
                if (original is not (null or "ru" or "en") &&
                    (!candidates.Any(c => c.Role == ArtworkRole.Poster && c.Language == "ru" && c.Width >= 500) ||
                     !candidates.Any(c => c.Role == ArtworkRole.Logo && c.Language == "ru" && c.Width >= 500)))
                {
                    var all = await Get($"{path}/images");
                    if (MovieLookup.Field(all.Data, "id") != known.Value)
                        return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
                    candidates = ArtworkLinks.Gallery(all.Data, original, primaryPoster: primary, primaryBackdrop: backdrop, extended: true);
                    if (all.ExpiresUtc < until)
                        until = all.ExpiresUtc;
                }
                return new ArtworkGallery(Name, known.Value, until, candidates);
            }
            var assisted = llm == null ? null : await LlmLookup.FindAsync(request, llm, Get, token);
            if (request.Series != null)
            {
                var answer = assisted ?? await SeriesLookup.FindAsync(Name, request, Get);
                if (!IsTmdb)
                    return answer;
                SeasonSnapshot[] ScheduleSeasons(SeasonSnapshot[] seasons) => seasons.Select(s =>
                    s with { RefreshUtc = Refresh(s.ExpiresUtc) }).ToArray();
                MatchedSeries Scheduled(MatchedSeries s) => s with { Title = Schedule(s.Title), Seasons = ScheduleSeasons(s.Seasons) };
                return answer switch
                {
                    NeedsSeriesConfirmation checkSeries => new NeedsSeriesConfirmation(Scheduled(checkSeries.Candidate)),
                    MatchedSeries series => Scheduled(series),
                    SeasonResult batch => new SeasonResult(ScheduleSeasons(batch.Seasons)),
                    _ => answer
                };
            }
            if (!IsTmdb)
                return await MovieLookup.FindAsync(Name, request, Get);
            var result = assisted ?? await TmdbLookup.FindAsync(request, Get);
            if (result is NeedsConfirmation check)
                return check with { Movie = Schedule(check.Movie) };
            return result is MatchedTitle match ? Schedule(match) : result;

            // Обновляем по ID, пока связь ещё разрешено использовать. Запас
            // для повтора при сбое не продлевает предельный срок снимка.
            MatchedTitle Schedule(MatchedTitle movie) => movie with { RefreshUtc = Refresh(movie.ExpiresUtc) };

            DateTime? Refresh(DateTime? until)
            {
                if (until is not { } expiry || expiry - Now <= TimeSpan.FromMinutes(5))
                    return null;
                var ahead = TimeSpan.FromTicks(Math.Min((expiry - Now).Ticks / 10, TimeSpan.TicksPerDay));
                var refresh = expiry - ahead;
                var planned = Now.AddDays(150);
                return refresh < planned ? refresh : planned;
            }

            async Task<MovieResponse> Get(string path)
            {
                await sending.WaitAsync(token);
                try
                {
                    var current = state;
                    if (!current.Enabled || current.Version != request.Configuration)
                        throw new RequestFailure(Problem.Changed);
                    var previous = IsTmdb && request.KnownId is { } known && request.Previous?.Id == known &&
                        path.StartsWith($"3/movie/{known.Value}?", StringComparison.Ordinal) ? request.Previous : null;
                    var response = await SendAsync(path, Reveal(current), current.ApiBase,
                        () => Reserve(request.Configuration, request.Priority), token, previous);
                    partialSearch = request.ConfirmFilm || request.CanCheckTypes;
                    var details = IsTmdb ? path.StartsWith("3/movie/", StringComparison.Ordinal) : !path.Contains('?');
                    if ((details || request.Series != null || request.Gallery || request.Assistance != null) && response.ExpiresUtc <= Now)
                        throw new RequestFailure(Problem.Cache);
                    lock (gate)
                    {
                        if (Revision != request.Configuration)
                            throw new RequestFailure(Problem.Changed);
                        if (state.Failures != 0)
                            Save(state.At(Now) with { Failures = 0 });
                    }
                    return response;
                }
                catch (RequestFailure ex) when (request.Assistance != null && ex.Code == Problem.Missing &&
                    (path.EndsWith(",credits") || path.Contains(",credits,") ||
                        path.Contains("/season/") && !path.Contains("append_to_response")))
                {
                    // Инструмент может проверять ID из веб-поиска, которого нет в TMDB.
                    return new(default, Now);
                }
                finally { sending.Release(); }
            }
        }
        catch (RequestFailure ex) when (ex.Code == Problem.Missing)
        {
            if (partialSearch)
                return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.IncompleteSearch);
            return new NoMatch(Rejection.MissingId);
        }
        catch (RequestFailure ex) { return Failed(ex); }
        catch (CryptographicException) { return Failed(new(Problem.Unreadable)); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return Failed(new(Problem.InvalidResponse));
        }

        RetryLater Failed(RequestFailure failure)
        {
            if (!request.Gallery || failure.Code is not (Problem.InvalidResponse or Problem.Cache))
                Pause(request.Configuration, failure);
            // После первого ответа PK уже мог вернуть тёзок. Не разрешаем
            // продолжать с KU без них при сбое следующей страницы или деталей.
            if (partialSearch)
                return new((failure.Until ?? Info.Resume) - Now, "Confirmation");
            return new(failure.Until - Now, failure.Code.ToString());
        }
    }

    // Только относительные пути из адаптеров. Клиент с ключом не ходит по
    // перенаправлениям и никогда не используется для изображений.
    private async Task<MovieResponse> SendAsync(string path, string key, byte[]? apiBase, Action beforeSend,
        CancellationToken token, MatchedTitle? previous = null)
    {
        if (lastStart.HasValue)
        {
            var delay = interval - clock.GetElapsedTime(lastStart.Value);
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, clock, token);
        }
        var root = apiBase == null ? http.BaseAddress! :
            TmdbRoutes.Parse(Unprotect(apiBase), false) ?? throw new RequestFailure(Problem.Unreadable);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, path));
        if (!root.IsBaseOf(request.RequestUri!) || !request.RequestUri!.AbsoluteUri.StartsWith(root.AbsoluteUri, StringComparison.Ordinal))
            throw new RequestFailure(Problem.InvalidRequest);
        if (IsTmdb)
            request.Headers.Authorization = new("Bearer", key);
        else
            request.Headers.Add("X-API-KEY", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (previous != null)
        {
            if (EntityTagHeaderValue.TryParse(previous.ETag, out var validator) && validator.Tag != "*")
                request.Headers.IfNoneMatch.Add(validator);
            else if (previous.LastModifiedUtc is { } modified)
                request.Headers.IfModifiedSince = modified;
            else
                previous = null;
        }
        token.ThrowIfCancellationRequested();
        beforeSend();
        lastStart = clock.GetTimestamp();
        try
        {
            using var response = await http.SendAsync(request, token);
            var content = await response.Content.ReadAsByteArrayAsync(token);
            var expires = RetainUntil(response);
            // При обязательной перевалидации запрашиваем полный ответ:
            // 304 без Cache-Control не должен случайно снять ограничение.
            var conditional = response.Headers.CacheControl?.MustRevalidate != true;
            var etag = conditional ? response.Headers.ETag?.ToString() : null;
            var lastModified = conditional ? response.Content.Headers.LastModified?.UtcDateTime : null;
            if (response.StatusCode == HttpStatusCode.NotModified && previous != null)
            {
                if (request.Headers.IfNoneMatch.Count != 0 && response.Headers.ETag is { } other &&
                    request.Headers.IfNoneMatch.Single().Tag != other.Tag)
                    throw new RequestFailure(Problem.InvalidResponse);
                return new(default, expires, Unchanged: previous with
                {
                    RefreshUtc = null,
                    ExpiresUtc = expires,
                    ETag = conditional ? etag ?? previous.ETag : null,
                    LastModifiedUtc = conditional ? lastModified ?? previous.LastModifiedUtc : null
                });
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw Failure(response, content);
            if (response.Content.Headers.ContentType?.MediaType?.Equals("application/json",
                StringComparison.OrdinalIgnoreCase) != true)
                throw new RequestFailure(Problem.InvalidResponse);
            using var json = JsonDocument.Parse(content, new() { MaxDepth = 48 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new RequestFailure(Problem.InvalidResponse);
            return new(json.RootElement.Clone(), expires, etag, lastModified);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RequestFailure(Problem.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new RequestFailure(Problem.Offline);
        }
        catch (JsonException) { throw new RequestFailure(Problem.InvalidResponse); }
    }

    private DateTime RetainUntil(HttpResponseMessage response) => RetainUntil(response, Now, IsTmdb);

    internal static DateTime RetainUntil(HttpResponseMessage response, DateTime now, bool tmdb)
    {
        var cache = response.Headers.CacheControl;
        if (cache?.NoStore == true || cache?.NoCache == true)
            return now;
        // Обычные max-age и Expires относятся к HTTP-кешу. Для полей каталога
        // и выбранных файлов MaxValue означает хранение на время связи.
        // Для изображений учитываем исходный хост даже при своём маршруте TMDB.
        var expires = tmdb ? now.AddMonths(6) : DateTime.MaxValue;
        if (cache?.MustRevalidate != true)
            return expires;
        if (cache?.MaxAge is { } age)
        {
            var remaining = age - (response.Headers.Age ?? TimeSpan.Zero);
            if (remaining <= TimeSpan.Zero)
                return now;
            return remaining < expires - now ? now.Add(remaining) : expires;
        }
        if (response.Content.Headers.Expires?.UtcDateTime is { } until)
            return until < expires ? until : expires;
        return now;
    }

    private RequestFailure Failure(HttpResponseMessage response, byte[] bytes)
    {
        var retry = response.Headers.RetryAfter;
        var until = retry?.Date?.UtcDateTime ?? (retry?.Delta is { } delay ? Now.Add(delay) : (DateTime?)null);
        var text = System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 4096)).ToLowerInvariant();
        var code = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => Problem.Key,
            HttpStatusCode.NotFound when IsTmdb && response.Content.Headers.ContentType?.MediaType != "application/json" => Problem.InvalidResponse,
            HttpStatusCode.NotFound => Problem.Missing,
            HttpStatusCode.TooManyRequests => Problem.Rate,
            HttpStatusCode.Forbidden when Primary && (text.Contains("страниц") || text.Contains("paginat")) => Problem.Pagination,
            HttpStatusCode.Forbidden when Primary && (text.Contains("лимит") || text.Contains("limit")) => Problem.Daily,
            HttpStatusCode.Forbidden => Problem.Forbidden,
            HttpStatusCode.PaymentRequired when IsTmdb => Problem.Forbidden,
            HttpStatusCode.PaymentRequired when !Primary && (text.Contains("общ") || text.Contains("total")) => Problem.Total,
            HttpStatusCode.PaymentRequired when !Primary && (text.Contains("днев") || text.Contains("daily")) => Problem.Daily,
            HttpStatusCode.PaymentRequired when !Primary => Problem.Limit,
            HttpStatusCode.BadRequest => Problem.InvalidRequest,
            HttpStatusCode.GatewayTimeout => Problem.Timeout,
            >= HttpStatusCode.InternalServerError => Problem.ServiceUnavailable,
            _ => Problem.InvalidResponse
        };
        return new(code, until);
    }
}
