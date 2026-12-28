using System.Security.Cryptography;
using System.Text;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Metadata;

internal sealed class MovieConnections : IDisposable
{
    internal MovieProvider Primary { get; }
    internal MovieProvider Backup { get; }
    internal MovieProvider Tmdb { get; }
    internal TmdbImages Images { get; }
    internal MovieProvider[] Providers { get; }
    internal TranslationLookup Translations { get; }
    internal LlmConnection Llm { get; }

    internal MovieConnections(FolderStore folders, Func<string, HttpMessageHandler>? handler = null,
        TimeProvider? clock = null, TimeSpan? interval = null)
    {
        MovieProvider Create(string name) =>
            new(folders, name, handler?.Invoke(name), clock ?? TimeProvider.System, interval ?? TimeSpan.FromSeconds(1));
        Primary = Create(MovieLookup.PK);
        Backup = Create(MovieLookup.KU);
        Tmdb = Create(TmdbLookup.Source);
        Images = new(folders, handler?.Invoke(TmdbImages.Source)) { Interval = interval ?? TimeSpan.FromSeconds(1) };
        Providers = [Tmdb, Primary, Backup];
        Translations = new(folders, handler?.Invoke(TranslationLookup.Source), clock ?? TimeProvider.System,
            () => Providers.Any(p => p.Revision.HasValue));
        Llm = new(folders, handler?.Invoke(LlmConnection.Source), clock ?? TimeProvider.System);
    }

    internal MovieProvider? Find(string? name) => name switch
    {
        MovieLookup.PK => Primary,
        MovieLookup.KU => Backup,
        TmdbLookup.Source => Tmdb,
        _ => null
    };

    // Вторая выдача нужна только для пограничного хронометража или перевода.
    // Не подсказываем найденный ID и год: второй каталог должен увидеть и тёзок.
    internal async Task<MetadataResult> ConfirmAsync(MetadataRequest request, MatchedTitle movie, CancellationToken token)
    {
        RetryLater? retry = null;
        CheckFilmTypes? types = null;
        long? primaryRevision = null;
        foreach (var verifier in new[] { Primary, Backup })
        {
            if (verifier.Revision is not long revision)
                continue;
            if (verifier.Availability == 0 || verifier.Availability == 1 && !request.Priority)
            {
                var info = verifier.Info;
                var until = info.Resume ?? (info.Problem == null ? info.Reset : (DateTime?)null);
                if (until != null)
                    retry = new(until - DateTime.UtcNow);
                continue;
            }
            var query = new MetadataRequest(request.Title, null, null, null, Priority: request.Priority, Configuration: revision)
            {
                ConfirmFilm = verifier == Primary,
                CanCheckTypes = verifier == Primary && Backup.Revision.HasValue,
                FilmTypes = types
            };
            var answer = await verifier.FetchAsync(query, token);
            if (answer is CheckFilmTypes check)
            {
                types = check;
                primaryRevision = revision;
                continue;
            }
            if (verifier == Primary && !query.CanCheckTypes && answer is NoMatch { Issue: MatchIssue.IncompleteSearch })
                return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.Confirmation);
            if (answer is RetryLater later)
            {
                if (later.Reason == "Confirmation")
                    return later;
                retry = later;
                continue;
            }
            if (answer is NoMatch { Reason: Rejection.NoMatch or Rejection.MissingId })
                continue;
            var other = answer is NeedsConfirmation pending ? pending.Movie : answer as MatchedTitle;
            if (other == null)
                return answer is NoMatch { Reason: Rejection.Incomplete }
                    ? new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.Confirmation) : answer;
            if (other.Imdb != movie.Imdb || other.Year != movie.Year ||
                other.Tmdb != null && other.Tmdb != movie.Tmdb ||
                MovieLookup.Key(other.OriginalName!) != MovieLookup.Key(movie.OriginalName!))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Confirmation);
            return new ConfirmedMovie(movie, verifier.Name, revision, primaryRevision);
        }
        return retry is null ? new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.Confirmation) :
            retry with { Reason = "Confirmation" };
    }

    internal async Task<MetadataResult> ConfirmSeriesAsync(MetadataRequest request, MatchedSeries series,
        CancellationToken token)
    {
        RetryLater? retry = null;
        SeriesRivals? rivals = null;
        long? primaryRevision = null;
        foreach (var verifier in new[] { Primary, Backup })
        {
            if (verifier.Revision is not long revision)
                continue;
            if (verifier.Availability == 0 || verifier.Availability == 1 && !request.Priority)
            {
                var info = verifier.Info;
                if ((info.Resume ?? (info.Problem == null ? info.Reset : (DateTime?)null)) is { } until)
                    retry = new(until - DateTime.UtcNow);
                continue;
            }
            // Независимая выдача по локальному имени без ID и года из TMDB.
            var query = new MetadataRequest(request.Title, null, null, null, Priority: request.Priority, Configuration: revision)
            {
                Series = new(request.Series!.Files, Verify: true)
            };
            var result = await verifier.FetchAsync(query, token);
            if (result is SeriesRivals partial)
            {
                rivals = partial;
                primaryRevision = revision;
                continue;
            }
            if (result is RetryLater later)
            {
                retry = later;
                continue;
            }
            if (result is NoMatch { Reason: Rejection.NoMatch or Rejection.MissingId })
                continue;
            if (result is not MatchedSeries other)
                return result;
            var hit = other.Title;
            if (hit.OriginalName == null || MovieLookup.Key(hit.OriginalName) != MovieLookup.Key(series.Title.OriginalName!) ||
                hit.Year != series.Title.Year || hit.Imdb != series.Title.Imdb ||
                hit.Tmdb != null && hit.Tmdb != series.Title.Tmdb)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Confirmation);
            // Широкая выдача PK не отменяет полного поиска KU. При этом
            // ни один уже увиденный точный тёзка не должен потеряться.
            if (rivals != null && rivals.Matches.Any(c =>
                c.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) != hit.Id.Value ||
                c.Year != null && c.Year != hit.Year || c.Imdb != null && c.Imdb != hit.Imdb ||
                c.Tmdb != null && c.Tmdb != series.Title.Tmdb ||
                c.Original != null && MovieLookup.Key(c.Original) != MovieLookup.Key(hit.OriginalName)))
                return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
            return series with
            {
                Info = series.Info with { Basis = "Catalogs" },
                Verifier = verifier.Name,
                Revision = revision,
                PrimaryRevision = primaryRevision,
                Confirmation = other
            };
        }
        return retry is null ? new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.Confirmation) :
            retry with { Reason = "Confirmation" };
    }

    // Отдельное задание после публикации основного сезона. Оформление
    // сериала и определённый порядок не зависят от успеха дополнения.
    internal async Task<MetadataResult> SeasonNamesAsync(string source, MetadataRequest request, CancellationToken token)
    {
        var series = request.Series!;
        var main = request.Previous!;
        RetryLater? retry = null;
        var kp = series.KpId;
        // Перевод привязан к общему сезону через metadata_series. При потере
        // связи он удалится каскадом, при обычном обновлении TMDB пригодится снова.
        var expires = DateTime.MaxValue;
        long? primaryRevision = null;
        if (kp == null && (main.Imdb == null || main.OriginalName == null))
            return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.ExternalId);

        foreach (var client in new[] { Primary, Backup })
        {
            if (client.Name == source || client.Revision is not long revision)
                continue;
            if (client.Availability == 0 || client.Availability == 1 && !request.Priority)
            {
                var info = client.Info;
                if ((info.Resume ?? (info.Problem == null ? info.Reset : (DateTime?)null)) is { } until)
                    retry = new(until - DateTime.UtcNow);
                continue;
            }
            // Ищем по проверенному IMDb только при отсутствии связи с КП.
            // Обе службы КП используют один числовой ID.
            var title = new TitleQuery("Series", main.OriginalName ?? request.Title.Name, null, main.Year, []);
            var query = new MetadataRequest(title, kp, null, null, main.Imdb, Priority: request.Priority,
                Configuration: revision, Tmdb: main.Tmdb);
            MetadataResult? result = null;
            if (kp == null)
            {
                result = await client.FetchAsync(query with { Series = new(series.Files, Verify: true) }, token);
                if (result is MatchedSeries verified)
                {
                    if (verified.Title.Imdb != main.Imdb || verified.Title.Year != main.Year ||
                        verified.Title.OriginalName == null ||
                        MovieLookup.Key(verified.Title.OriginalName) != MovieLookup.Key(main.OriginalName!))
                        return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
                    kp = verified.Title.Id;
                    if (client == Primary)
                        primaryRevision = revision;
                    if (verified.Title.ExpiresUtc < expires)
                        expires = verified.Title.ExpiresUtc.Value;
                    result = new SeasonResult(verified.Seasons);
                }
            }
            if (result is null or SeasonResult { Seasons.Length: 0 } && kp != null)
                result = await client.FetchAsync(query with
                {
                    KnownId = kp,
                    Series = new(series.Files, series.Info, series.Season)
                }, token);
            if (result is SeasonResult batch && kp != null &&
                batch.Seasons.SingleOrDefault(s => s.Number == series.Season) is { } candidate)
            {
                var original = series.Cached!;
                var filled = EpisodeMatcher.Supplement(original, candidate);
                var needed = EpisodeMatcher.Bind(series.Files, original)
                    .Where(d => EpisodeMatcher.NeedsName(d, series.Files)).Select(d => d.Episode!.Number).ToHashSet();
                if (filled.Orders[0].Episodes.Any(e => needed.Contains(e.Number) && SeasonLookup.Ru(e.Name) != null))
                    return new SeasonTranslation(client.Name, revision, kp, batch.Seasons, expires, primaryRevision);
            }
            if (result is NoMatch { Reason: Rejection.Conflict or Rejection.Ambiguous })
                return result;
            if (result is RetryLater later)
                retry = later;
        }
        return retry is null ? new NoMatch(Issue: MatchIssue.Season) : retry;
    }

    public void Dispose()
    {
        foreach (var client in Providers)
            client.Dispose();
        Images.Dispose();
        Translations.Dispose();
        Llm.Dispose();
    }
}

internal enum Problem
{
    Key, Forbidden, Daily, Total, Limit, Rate, Offline, InvalidResponse, InvalidRequest, Pagination,
    Unreadable, Missing, Cache, Changed, Address, Timeout, ServiceUnavailable
}

internal sealed record ConnectionInfo(string Name, bool Saved, bool Enabled, int Allowance, int Remaining,
    DateTime Reset, Problem? Problem, DateTime? Resume, bool Custom = false, int Requests = 0);

internal sealed partial class MovieProvider : IMetadataProvider, IDisposable
{
    private sealed record State(long Version, byte[]? Secret, bool Enabled, int Allowance, int Remaining,
        DateTime Reset, Problem? Problem = null, DateTime? Resume = null, int Failures = 0,
        byte[]? ApiBase = null, int Requests = 0)
    {
        internal State At(DateTime now)
        {
            var current = Reset <= now ? this with { Remaining = Allowance, Reset = now.AddDays(1), Requests = 0 } : this;
            return current.Resume <= now ? current with { Problem = null, Resume = null } : current;
        }
    }

    private readonly FolderStore folders;
    private readonly TimeProvider clock;
    private readonly object gate = new();
    private volatile State state;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    public string Name { get; }
    private bool IsTmdb => Name == TmdbLookup.Source;
    private bool Primary => Name == MovieLookup.PK;
    public long? Revision => state is { Enabled: true } current ? current.Version : null;
    // Удаление доступа запрещает и автоматическую загрузку с CDN по ссылкам
    // других API. До первого подключения и при паузе сохраняем прежний режим.
    internal bool TmdbRemoved => IsTmdb && state is { Version: > 0, Secret: null };
    internal string? TmdbApiAddress => TmdbRoutes.DisplayAddress(state.ApiBase, false);
    internal ConnectionInfo Info
    {
        get
        {
            var current = state.At(Now);
            return new(Name, current.Secret != null, current.Enabled, current.Allowance, current.Remaining,
                current.Reset, current.Problem, current.Resume, current.ApiBase != null, current.Requests);
        }
    }

    // 0 — пауза, 1 — только новые и открытые, 2 — в том числе старый индекс.
    internal int Availability
    {
        get
        {
            var current = state.At(Now);
            if (!current.Enabled || current.Problem != null || !IsTmdb && current.Remaining <= 0)
                return 0;
            return !IsTmdb && current.Remaining * 10L <= current.Allowance ? 1 : 2;
        }
    }

    internal MovieProvider(FolderStore folders, string name, HttpMessageHandler? handler, TimeProvider clock, TimeSpan interval)
    {
        this.folders = folders;
        this.clock = clock;
        this.interval = interval;
        Name = name;
        http = new HttpClient(handler ?? (IsTmdb ? TmdbRoutes.Handler() : new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        }))
        {
            BaseAddress = new Uri(IsTmdb ? TmdbRoutes.Api : Primary ? "https://api.poiskkino.dev/v1.5/" : "https://kinopoiskapiunofficial.tech/api/v2.2/"),
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };
        state = Read();
    }

    private State Read()
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT revision, secret, enabled, allowance, remaining, reset_utc, problem, resume_utc, failures, api_base, requests
            FROM metadata_connections WHERE provider = $provider
            """;
        command.Parameters.AddWithValue("$provider", Name);
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetInt64(0), row.IsDBNull(1) ? null : (byte[])row[1], row.GetBoolean(2),
            row.GetInt32(3), row.GetInt32(4), new DateTime(row.GetInt64(5), DateTimeKind.Utc),
            row.IsDBNull(6) ? null : Enum.Parse<Problem>(row.GetString(6)),
            row.IsDBNull(7) ? null : new DateTime(row.GetInt64(7), DateTimeKind.Utc), row.GetInt32(8),
            row.IsDBNull(9) ? null : (byte[])row[9], row.GetInt32(10))
            : new(0, null, false, 0, 0, DateTime.MinValue);
    }

    // Вызывается под gate. Изменение подключения и запись секрета атомарны.
    // Результат HTTP может обновить только ту ревизию, с которой был начат.
    private void Save(State next, bool purgeTmdb = false, Uri? images = null)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO metadata_connections
                (provider, revision, secret, enabled, allowance, remaining, reset_utc, problem, resume_utc, failures, api_base, requests)
            VALUES ($provider, $revision, $secret, $enabled, $limit, $remaining, $reset, $problem, $resume, $failures, $base, $requests)
            ON CONFLICT(provider) DO UPDATE SET revision = $revision, secret = $secret, enabled = $enabled,
                allowance = $limit, remaining = $remaining, reset_utc = $reset, problem = $problem,
                resume_utc = $resume, failures = $failures, api_base = $base, requests = $requests
            """;
        command.Parameters.AddWithValue("$provider", Name);
        command.Parameters.AddWithValue("$revision", next.Version);
        command.Parameters.AddWithValue("$secret", (object?)next.Secret ?? DBNull.Value);
        command.Parameters.AddWithValue("$enabled", next.Enabled);
        command.Parameters.AddWithValue("$limit", next.Allowance);
        command.Parameters.AddWithValue("$remaining", next.Remaining);
        command.Parameters.AddWithValue("$reset", next.Reset.Ticks);
        command.Parameters.AddWithValue("$problem", (object?)next.Problem?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$resume", (object?)next.Resume?.Ticks ?? DBNull.Value);
        command.Parameters.AddWithValue("$failures", next.Failures);
        command.Parameters.AddWithValue("$base", (object?)next.ApiBase ?? DBNull.Value);
        command.Parameters.AddWithValue("$requests", next.Requests);
        command.ExecuteNonQuery();
        if (purgeTmdb)
            MetadataStore.PurgeTmdb(command);
        else if (next.Version != state.Version && IsTmdb)
        {
            // Валидатор одного маршрута не передаём другому.
            command.CommandText = "UPDATE metadata_snapshots SET etag = NULL, last_modified_utc = NULL WHERE provider = 'tmdb'";
            command.ExecuteNonQuery();
        }
        if (next.Version != state.Version && !next.Enabled)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$provider", Name);
            command.CommandText = """
                UPDATE metadata_jobs SET manual = 0 WHERE manual AND (provider = $provider
                    OR (kind = 'SeasonNames' AND NOT EXISTS (
                        SELECT 1 FROM metadata_connections c WHERE c.enabled AND c.provider IN ('poiskkino','unofficial')
                          AND c.provider <> metadata_jobs.provider)));
                """;
            command.ExecuteNonQuery();
        }
        if (next.Version != state.Version && next.Enabled)
        {
            command.CommandText = "UPDATE artwork_jobs SET next_utc = 0, revision = revision + 1";
            command.ExecuteNonQuery();
            command.CommandText = """
                UPDATE metadata_jobs SET status = 'Pending', next_attempt_utc = 0, failures = 0
                WHERE provider = $provider AND status = 'Retry' AND reason <> 'Covered'
                """;
            command.ExecuteNonQuery();
            if (!IsTmdb)
            {
                command.CommandText = """
                    UPDATE metadata_jobs SET status = 'Pending', reason = NULL, next_attempt_utc = 0
                    WHERE provider = 'tmdb' AND reason = 'Ambiguous' AND match_issue = 'Confirmation'
                    """;
                command.ExecuteNonQuery();
            }
        }
        if (images != null)
            TmdbImages.Save(command, images);
        transaction.Commit();
        state = next;
    }

    private bool ValidKey(string key) =>
        key.Length >= 1 && key.Length <= (IsTmdb ? 4096 : 512) && key.All(c => c is >= '!' and <= '~');

    // Сохранение не зависит от сети. У TMDB оба адреса и секрет меняются
    // одной транзакцией. Пустое поле при редактировании оставляет прежний ключ.
    internal Problem? SaveSettings(string? key, string? address, string? images)
    {
        if (key != null && !ValidKey(key))
            return Problem.Key;
        var apiRoot = address == null ? null : TmdbRoutes.Parse(address, false);
        var imageRoot = images == null ? null : TmdbRoutes.Parse(images, true);
        if (address != null && (!IsTmdb || apiRoot == null) || images != null && (!IsTmdb || imageRoot == null))
            return Problem.Address;

        try
        {
            lock (gate)
            {
                var current = state.At(Now);
                if (key == null && current.Secret == null && apiRoot == null && imageRoot == null)
                    return Problem.Key;

                var next = current;
                if (key != null && key != ReadKeyForPanel())
                {
                    // Лимит ПоискКино узнаем в фоне до первого запроса данных.
                    var limit = Name == MovieLookup.KU ? UnofficialBudget : 0;
                    next = new(current.Version, Protect(key), true, limit, limit, Now.AddDays(1),
                        ApiBase: current.ApiBase);
                }
                if (apiRoot != null && apiRoot.AbsoluteUri != TmdbApiAddress)
                {
                    next = next with
                    {
                        ApiBase = apiRoot.AbsoluteUri == TmdbRoutes.Api ? null : Protect(apiRoot.AbsoluteUri),
                        Problem = null, Resume = null, Failures = 0
                    };
                }
                // Пока нет токена, настройка адресов не должна означать
                // удаление доступа к CDN или отменять явную очистку TMDB.
                if (next != current && next.Secret != null)
                    next = next with { Version = current.Version + 1 };
                Save(next, images: imageRoot);
            }
        }
        catch (CryptographicException) { return Problem.Unreadable; }
        folders.NotifyCatalog();
        return null;
    }

    internal bool Toggle(bool enabled, bool remove = false)
    {
        var purge = IsTmdb && remove;
        lock (gate)
        {
            if (state.Secret == null && !purge)
                return false;
            Save(state with
            {
                Version = state.Version + 1,
                Secret = remove ? null : state.Secret,
                ApiBase = remove ? null : state.ApiBase,
                Enabled = enabled && !remove,
                Problem = remove ? null : state.Problem,
                Resume = remove ? null : state.Resume
            }, purge);
        }
        if (purge)
            folders.Artwork.RequestPrune();
        folders.NotifyCatalog();
        return true;
    }

    internal static byte[] Protect(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        try { return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string Reveal(State current)
    {
        if (current.Secret == null)
            throw new RequestFailure(Problem.Changed);
        return Unprotect(current.Secret);
    }

    internal static string Unprotect(byte[] secret)
    {
        var bytes = ProtectedData.Unprotect(secret, null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // Не включаем ключ в ConnectionInfo. Локальная панель запрашивает
    // один сохранённый ключ отдельным действием, в том числе при отключении.
    internal string? ReadKeyForPanel()
    {
        var secret = state.Secret;
        if (secret == null)
            return null;
        try { return Unprotect(secret); }
        catch (CryptographicException) { return null; }
    }

    private void Pause(long version, RequestFailure failure)
    {
        if (failure.Code is Problem.Changed or Problem.InvalidRequest or Problem.Missing or Problem.Pagination)
            return;
        lock (gate)
        {
            var current = state.At(Now);
            if (current.Version != version)
                return;
            var count = Math.Min(10, current.Failures + 1);
            DateTime? resume = failure.Code switch
            {
                Problem.Key or Problem.Forbidden or Problem.Unreadable or Problem.Total => null,
                Problem.Limit or Problem.Daily => current.Reset,
                Problem.Cache => Now.AddDays(1),
                _ => Now.AddSeconds(30 * (1 << (count - 1)) + Random.Shared.Next(15))
            };
            if (failure.Until > resume)
                resume = failure.Until;
            Save(current with { Problem = failure.Code, Resume = resume, Failures = count });
        }
    }

    private void Reserve(long version, bool priority)
    {
        lock (gate)
        {
            var current = state.At(Now);
            if (current.Version != version || !current.Enabled)
                throw new RequestFailure(Problem.Changed);
            if (current.Problem != null || !IsTmdb && (current.Remaining <= 0 ||
                !priority && current.Remaining * 10L <= current.Allowance))
                throw new RequestFailure(Problem.Changed, current.Resume ?? current.Reset);
            Save(IsTmdb ? current with { Requests = current.Requests + 1 } : current with { Remaining = current.Remaining - 1 });
        }
    }
}
