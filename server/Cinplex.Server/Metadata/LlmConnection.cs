using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Metadata;

internal sealed record LlmInfo(bool Saved, bool Enabled, string Protocol, string? Address, string Model,
    int Limit, int Requests, DateTime Reset, Problem? Problem, DateTime? Resume, bool Web);

internal sealed class LlmConnection : IDisposable
{
    internal const string Source = "llm";
    internal const string DefaultAddress = "https://api.openai.com/v1/";
    internal const string DefaultModel = "gpt-6-luna";
    internal const int DefaultLimit = 100;
    private sealed record Settings(string Protocol, string Address, string Model, string Key, bool Web = false);
    private sealed record State(long Revision, byte[]? Secret, bool Enabled, int Limit, int Requests,
        DateTime Reset, Problem? Problem = null, DateTime? Resume = null)
    {
        internal State At(DateTime now)
        {
            var next = Reset <= now ? this with { Requests = 0, Reset = now.AddDays(1) } : this;
            return next.Resume <= now ? next with { Problem = null, Resume = null } : next;
        }
    }

    private readonly FolderStore folders;
    private readonly TimeProvider clock;
    private readonly HttpClient http;
    private readonly object gate = new();
    private volatile State state;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    internal long? Revision => state is { Enabled: true } current ? current.Revision : null;
    internal bool Available => state.At(Now) is { Enabled: true, Problem: null } current && current.Requests < current.Limit;

    internal LlmConnection(FolderStore folders, HttpMessageHandler? handler, TimeProvider clock)
    {
        this.folders = folders;
        this.clock = clock;
        http = new(handler ?? TmdbRoutes.Handler())
        {
            Timeout = TimeSpan.FromSeconds(45),
            MaxResponseContentBufferSize = 256 * 1024
        };
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT revision, secret, enabled, allowance, requests, reset_utc, problem, resume_utc
            FROM metadata_connections WHERE provider = 'llm'
            """;
        using var row = command.ExecuteReader();
        state = row.Read() ? new(row.GetInt64(0), row.IsDBNull(1) ? null : (byte[])row[1], row.GetBoolean(2),
            row.GetInt32(3), row.GetInt32(4), new(row.GetInt64(5), DateTimeKind.Utc),
            row.IsDBNull(6) ? null : Enum.Parse<Problem>(row.GetString(6)),
            row.IsDBNull(7) ? null : new DateTime(row.GetInt64(7), DateTimeKind.Utc))
            : new(0, null, false, DefaultLimit, 0, DateTime.MinValue);
    }

    private static Settings? Read(State current)
    {
        if (current.Secret == null)
            return null;
        try { return JsonSerializer.Deserialize<Settings>(MovieProvider.Unprotect(current.Secret)); }
        catch (Exception ex) when (ex is CryptographicException or JsonException) { return null; }
    }

    internal string? ReadKeyForPanel() => Read(state)?.Key;

    internal LlmInfo Info
    {
        get
        {
            var current = state.At(Now);
            var saved = current.Secret != null;
            var settings = Read(current);
            var unreadable = saved && settings == null;
            return new(saved, current.Enabled, settings?.Protocol ?? "responses",
                unreadable ? null : settings?.Address ?? DefaultAddress, settings?.Model ?? DefaultModel,
                current.Limit, current.Requests, current.Reset, unreadable ? Problem.Unreadable : current.Problem,
                current.Resume, settings?.Web ?? !saved);
        }
    }

    // При смене маршрута не передаём сохранённый ключ новому получателю.
    // Сохранение не делает запросов. Включение обработки медиатеки отдельно.
    internal string? SaveSettings(string? key, string? address, string? model, string? protocol, int limit, bool web = false)
    {
        if (protocol is not ("responses" or "chat"))
            return "Выберите формат API.";
        if (address == null || TmdbRoutes.HttpsRoot(address) is not { } root ||
            root.AbsolutePath.EndsWith("/responses/", StringComparison.OrdinalIgnoreCase) ||
            root.AbsolutePath.EndsWith("/chat/completions/", StringComparison.OrdinalIgnoreCase))
            return "Укажите базовый HTTPS-адрес с версией API без названия операции, параметров и фрагмента.";
        if (model is not { Length: > 0 and <= 128 } || model.Any(c => c is < '!' or > '~'))
            return "Введите имя модели без пробелов.";
        if (limit is < 1 or > 1000)
            return "Укажите от 1 до 1000 запросов за 24 часа.";
        try
        {
            lock (gate)
            {
                var current = state.At(Now);
                if (string.IsNullOrEmpty(key))
                {
                    if (Read(current) is not { } saved)
                        return "Введите API-ключ.";
                    if (root.AbsoluteUri != saved.Address)
                        return "Для нового адреса введите ключ заново.";
                    key = saved.Key;
                }
                if (key.Length > 4096 || key.Any(c => c is < '!' or > '~'))
                    return "Введите API-ключ без пробелов.";
                var data = new Settings(protocol, root.AbsoluteUri, model, key, web && protocol == "responses");
                var secret = MovieProvider.Protect(JsonSerializer.Serialize(data));
                Write(new(current.Revision + 1, secret, false, limit, current.Requests, current.Reset));
            }
        }
        catch (CryptographicException) { return "Windows не удалось сохранить ключ."; }
        folders.NotifyCatalog();
        return null;
    }

    internal bool Toggle(bool enabled, bool remove = false)
    {
        lock (gate)
        {
            var current = state.At(Now);
            if (current.Secret == null || enabled && Read(current) == null)
                return false;
            Write(current with
            {
                Revision = current.Revision + 1,
                Enabled = enabled && !remove,
                Secret = remove ? null : current.Secret,
                Problem = remove ? null : current.Problem,
                Resume = remove ? null : current.Resume
            });
        }
        folders.NotifyCatalog();
        return true;
    }

    // До HTTP списываем попытку и отмечаем её на карточке. После обрыва
    // соединения или перезапуска нельзя узнать, успел ли поставщик её учесть.
    private bool Write(State next, LlmAttempt? attempt = null, bool continuation = false)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (attempt != null)
        {
            command.CommandText = """
                UPDATE metadata_jobs SET llm_outcome = 'Sent'
                WHERE run_id = $run AND provider = 'tmdb' AND kind = 'Title' AND llm_outcome IS $expected
                  AND EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND revision = $llm)
                  AND EXISTS (SELECT 1 FROM metadata_inputs WHERE title_id = metadata_jobs.title_id
                    AND active AND NOT dirty AND generation = $generation)
                  AND EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'tmdb' AND enabled AND revision = $tmdb)
                  AND NOT EXISTS (SELECT 1 FROM metadata_links WHERE title_id = metadata_jobs.title_id)
                """;
            command.Parameters.AddWithValue("$run", attempt.Run);
            command.Parameters.AddWithValue("$expected", continuation ? "Sent" : DBNull.Value);
            command.Parameters.AddWithValue("$llm", attempt.Revision);
            command.Parameters.AddWithValue("$generation", attempt.Generation);
            command.Parameters.AddWithValue("$tmdb", attempt.TmdbRevision);
            if (command.ExecuteNonQuery() != 1)
                return false;
            command.Parameters.Clear();
        }
        command.CommandText = """
            INSERT INTO metadata_connections(provider, revision, secret, enabled, allowance, remaining, reset_utc,
                requests, problem, resume_utc)
            VALUES ('llm', $revision, $secret, $enabled, $limit, 0, $reset, $requests, $problem, $resume)
            ON CONFLICT(provider) DO UPDATE SET revision = $revision, secret = $secret, enabled = $enabled,
                allowance = $limit, reset_utc = $reset, requests = $requests, problem = $problem, resume_utc = $resume
            """;
        command.Parameters.AddWithValue("$revision", next.Revision);
        command.Parameters.AddWithValue("$secret", (object?)next.Secret ?? DBNull.Value);
        command.Parameters.AddWithValue("$enabled", next.Enabled);
        command.Parameters.AddWithValue("$limit", next.Limit);
        command.Parameters.AddWithValue("$requests", next.Requests);
        command.Parameters.AddWithValue("$reset", next.Reset.Ticks);
        command.Parameters.AddWithValue("$problem", (object?)next.Problem?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$resume", (object?)next.Resume?.Ticks ?? DBNull.Value);
        command.ExecuteNonQuery();
        transaction.Commit();
        state = next;
        return true;
    }

    internal async Task<Problem?> CheckAsync(CancellationToken token) =>
        (await SendAsync(null, new(LlmProtocol.Sample), 0, token)).Problem;

    internal async Task<LlmAnswer> AskAsync(LlmAttempt attempt, string input, LlmTools tools, CancellationToken token)
    {
        var session = new LlmProtocol(input);
        for (var turn = 0; turn < LlmProtocol.MaxTurns; turn++)
        {
            var answer = await SendAsync(attempt, session, turn, token);
            if (answer.Calls == null)
                return answer;
            foreach (var call in answer.Calls)
            {
                token.ThrowIfCancellationRequested();
                if (Revision != attempt.Revision)
                    return new(Problem: Problem.Changed);
                session.Result(call, await tools.ExecuteAsync(call));
            }
        }
        return new(Problem: Problem.InvalidResponse);
    }

    private async Task<LlmAnswer> SendAsync(LlmAttempt? attempt, LlmProtocol session, int turn, CancellationToken token)
    {
        State current;
        Settings settings;
        lock (gate)
        {
            current = state.At(Now);
            if (attempt != null && (!current.Enabled || current.Revision != attempt.Revision || current.Problem != null))
                return new(Problem: Problem.Changed);
            if (current.Requests >= current.Limit)
                return new(Problem: Problem.Daily);
            if (Read(current) is not { } config)
                return new(Problem: Problem.Unreadable);
            settings = config;
            token.ThrowIfCancellationRequested();
            if (!Write(current with { Requests = current.Requests + 1 }, attempt, turn > 0))
                return new(Problem: Problem.Changed);
        }

        LlmAnswer answer;
        DateTime? retry = null;
        try
        {
            var chat = settings.Protocol == "chat";
            var functions = attempt != null && turn + 1 < LlmProtocol.MaxTurns &&
                current.Requests + 1 < current.Limit && session.RemainingFunctions > 0;
            var web = attempt != null && !chat && settings.Web;
            var uri = new Uri(new Uri(settings.Address), chat ? "chat/completions" : "responses");
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = JsonContent.Create(session.Body(settings.Model, chat, functions, web))
            };
            request.Headers.Authorization = new("Bearer", settings.Key);
            using var response = await http.SendAsync(request, token);
            var after = response.Headers.RetryAfter;
            retry = after?.Date?.UtcDateTime ?? (after?.Delta is { } delay && delay <= TimeSpan.FromDays(7) ? Now + delay : null);
            answer = response.StatusCode switch
            {
                HttpStatusCode.OK => session.Receive(await response.Content.ReadAsByteArrayAsync(token), chat, functions, web),
                HttpStatusCode.Unauthorized => new(Problem: Problem.Key),
                HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired => new(Problem: Problem.Forbidden),
                HttpStatusCode.TooManyRequests => new(Problem: Problem.Rate),
                >= HttpStatusCode.InternalServerError => new(Problem: Problem.ServiceUnavailable),
                _ => new(Problem: Problem.InvalidRequest)
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { answer = new(Problem: Problem.Timeout); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { answer = new(Problem: Problem.Offline); }
        if (attempt == null && answer is { Problem: null, Action: not "unknown" })
            answer = new(Problem: Problem.InvalidResponse);
        lock (gate)
        {
            if (state.Revision != current.Revision)
                return new(Problem: Problem.Changed);
            if (answer.Problem is Problem.Rate or Problem.Offline or Problem.ServiceUnavailable or Problem.Timeout)
                retry = retry > Now ? retry : Now.AddMinutes(15);
            else
                retry = null;
            if (answer.Problem != state.Problem || retry != state.Resume)
                Write(state with { Problem = answer.Problem, Resume = retry });
        }
        return answer;
    }

    public void Dispose() => http.Dispose();
}
