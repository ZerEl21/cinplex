using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Metadata;

internal sealed record LlmInfo(bool Saved, bool Enabled, string Protocol, string? Address, string Model,
    int Limit, int Requests, DateTime Reset, Problem? Problem, DateTime? Resume, bool Web,
    bool Recognition, bool Artwork, string Effort, Problem? ArtworkProblem);

internal sealed class LlmConnection : IDisposable
{
    internal const string Source = "llm";
    internal const string DefaultAddress = "https://api.openai.com/v1/";
    internal const string DefaultModel = "gpt-6-luna";
    internal const int DefaultLimit = 100;
    private sealed record Settings(string Protocol, string Address, string Model, string Key, bool Web = false);
    private sealed record State(long Revision, byte[]? Secret, int Limit, int Requests,
        DateTime Reset, Problem? Problem = null, DateTime? Resume = null,
        bool Recognition = false, bool Artwork = false, string Effort = "xhigh", Problem? ArtworkProblem = null,
        long ArtRevision = 0)
    {
        internal bool Enabled => Recognition || Artwork;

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
    internal long? Revision => state is { Recognition: true } current ? current.Revision : null;
    internal bool Available => state.At(Now) is { Recognition: true, Problem: null } current && current.Requests < current.Limit;
    internal long? ArtworkRevision => state is { Artwork: true } current ? current.ArtRevision : null;
    internal int ArtworkRemaining => state.At(Now) is { Artwork: true, ArtworkProblem: null } current &&
        (current.Problem is null or Problem.InvalidResponse or Problem.InvalidRequest)
            ? Math.Max(0, current.Limit - current.Requests) : 0;
    internal bool ArtworkAvailable => ArtworkRemaining > 0;

    internal LlmConnection(FolderStore folders, HttpMessageHandler? handler, TimeProvider clock)
    {
        this.folders = folders;
        this.clock = clock;
        http = new(handler ?? TmdbRoutes.Handler())
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 256 * 1024
        };
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT revision, secret, enabled, allowance, requests, reset_utc, problem, resume_utc,
                llm_recognition, llm_artwork, llm_effort, llm_art_problem, llm_art_revision
            FROM metadata_connections WHERE provider = 'llm'
            """;
        using var row = command.ExecuteReader();
        // Раньше выбранные флажки могли храниться при выключенном общем подключении.
        state = row.Read() ? new(row.GetInt64(0), row.IsDBNull(1) ? null : (byte[])row[1],
            row.GetInt32(3), row.GetInt32(4), new(row.GetInt64(5), DateTimeKind.Utc),
            row.IsDBNull(6) ? null : Enum.Parse<Problem>(row.GetString(6)),
            row.IsDBNull(7) ? null : new DateTime(row.GetInt64(7), DateTimeKind.Utc),
            row.GetBoolean(2) && row.GetBoolean(8), row.GetBoolean(2) && row.GetBoolean(9), row.GetString(10),
            row.IsDBNull(11) ? null : Enum.Parse<Problem>(row.GetString(11)), row.GetInt64(12))
            : new(0, null, DefaultLimit, 0, DateTime.MinValue);
        if (state.Enabled && Read(state) == null)
            state = state with { Problem = Problem.Unreadable, Resume = null };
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
                current.Resume, settings?.Web ?? !saved, current.Recognition, current.Artwork, current.Effort, current.ArtworkProblem);
        }
    }

    // Задачи переключаются отдельно. Смена подключения отменяет устаревшие
    // ответы, но сохраняет выбор задач и общий расход за сутки.
    internal string? SaveSettings(string? key, string? address, string? model, string? protocol, int limit, bool web = false,
        string effort = "xhigh")
    {
        if (effort is not ("medium" or "high" or "xhigh"))
            return "Выберите уровень рассуждений для фонов и логотипов.";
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
                var previous = Read(current);
                if (string.IsNullOrEmpty(key))
                    key = previous?.Key;
                if (string.IsNullOrEmpty(key))
                    return "Введите API-ключ.";
                if (key.Length > 4096 || key.Any(c => c is < '!' or > '~'))
                    return "Введите API-ключ без пробелов.";
                var data = new Settings(protocol, root.AbsoluteUri, model, key, web && protocol == "responses");
                var secret = MovieProvider.Protect(JsonSerializer.Serialize(data));
                var changed = previous == null || previous.Address != data.Address || previous.Key != data.Key ||
                    previous.Model != model || previous.Protocol != protocol;
                Write(current with
                {
                    Revision = current.Revision + (changed || previous?.Web != data.Web ? 1 : 0),
                    ArtRevision = current.ArtRevision + (changed || current.Effort != effort ? 1 : 0),
                    Secret = secret, Limit = limit, Effort = effort,
                    Problem = changed ? null : current.Problem, Resume = changed ? null : current.Resume,
                    ArtworkProblem = changed || current.Effort != effort ? null : current.ArtworkProblem
                });
            }
        }
        catch (CryptographicException) { return "Windows не удалось сохранить ключ."; }
        folders.NotifyCatalog();
        return null;
    }

    // Ревизии независимы, чтобы переключение одной задачи не отменяло запрос другой.
    internal bool SetTask(string task, bool enabled)
    {
        lock (gate)
        {
            var current = state.At(Now);
            if (task is not ("recognition" or "artwork") || current.Secret == null || enabled && Read(current) == null)
                return false;
            if ((task == "recognition" ? current.Recognition : current.Artwork) == enabled)
                return true;
            Write(task == "recognition" ? current with
            {
                Revision = current.Revision + 1,
                Recognition = enabled
            } : current with
            {
                ArtRevision = current.ArtRevision + 1,
                Artwork = enabled,
                ArtworkProblem = null
            });
        }
        folders.NotifyCatalog();
        return true;
    }

    internal void Remove()
    {
        lock (gate)
        {
            var current = state.At(Now);
            Write(new(current.Revision + 1, null, current.Limit, current.Requests, current.Reset,
                ArtRevision: current.ArtRevision + 1));
        }
        folders.NotifyCatalog();
    }

    // До HTTP списываем попытку и отмечаем её на карточке. После обрыва
    // соединения или перезапуска нельзя узнать, успел ли поставщик её учесть.
    private bool Write(State next, LlmAttempt? attempt = null, bool continuation = false,
        Func<Microsoft.Data.Sqlite.SqliteCommand, bool>? markArtwork = null)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (markArtwork != null && !markArtwork(command))
            return false;
        command.Parameters.Clear();
        if (attempt != null)
        {
            command.CommandText = """
                UPDATE metadata_jobs SET llm_outcome = 'Sent'
                WHERE run_id = $run AND provider = 'tmdb' AND kind = 'Title' AND llm_outcome IS $expected
                  AND EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND llm_recognition AND revision = $llm)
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
            command.CommandText = """
                UPDATE metadata_refresh SET recognition_calls = recognition_calls + 1
                WHERE state = 'Searching' AND title_id = (SELECT title_id FROM metadata_jobs WHERE run_id = $run AND manual)
                """;
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }
        command.CommandText = """
            INSERT INTO metadata_connections(provider, revision, secret, enabled, allowance, remaining, reset_utc,
                requests, problem, resume_utc, llm_recognition, llm_artwork, llm_effort, llm_art_problem, llm_art_revision)
            VALUES ('llm', $revision, $secret, $enabled, $limit, 0, $reset, $requests, $problem, $resume,
                $recognition, $artwork, $effort, $artProblem, $artRevision)
            ON CONFLICT(provider) DO UPDATE SET revision = $revision, secret = $secret, enabled = $enabled,
                allowance = $limit, reset_utc = $reset, requests = $requests, problem = $problem, resume_utc = $resume,
                llm_recognition = $recognition, llm_artwork = $artwork, llm_effort = $effort, llm_art_problem = $artProblem,
                llm_art_revision = $artRevision
            """;
        command.Parameters.AddWithValue("$revision", next.Revision);
        command.Parameters.AddWithValue("$artRevision", next.ArtRevision);
        command.Parameters.AddWithValue("$secret", (object?)next.Secret ?? DBNull.Value);
        command.Parameters.AddWithValue("$enabled", next.Enabled);
        command.Parameters.AddWithValue("$limit", next.Limit);
        command.Parameters.AddWithValue("$requests", next.Requests);
        command.Parameters.AddWithValue("$reset", next.Reset.Ticks);
        command.Parameters.AddWithValue("$problem", (object?)next.Problem?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$resume", (object?)next.Resume?.Ticks ?? DBNull.Value);
        command.Parameters.AddWithValue("$recognition", next.Recognition);
        command.Parameters.AddWithValue("$artwork", next.Artwork);
        command.Parameters.AddWithValue("$effort", next.Effort);
        command.Parameters.AddWithValue("$artProblem", (object?)next.ArtworkProblem?.ToString() ?? DBNull.Value);
        command.ExecuteNonQuery();
        if (!next.Artwork && state.Artwork)
        {
            command.CommandText = """
                UPDATE artwork_jobs SET improve_stage = NULL, improve_retry_utc = NULL, improve_failures = 0
                WHERE improve_stage IS NOT NULL;
                DELETE FROM artwork_picks WHERE role = 'Draft';
                """;
            command.ExecuteNonQuery();
        }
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
            if (attempt != null && (!current.Recognition || current.Revision != attempt.Revision || current.Problem != null))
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

        var chat = settings.Protocol == "chat";
        var functions = attempt != null && turn + 1 < LlmProtocol.MaxTurns &&
            current.Requests + 1 < current.Limit && session.RemainingFunctions > 0;
        var web = attempt != null && !chat && settings.Web;
        var result = await PostAsync(settings, JsonContent.Create(session.Body(settings.Model, chat, functions, web)), 45, token);
        var answer = result.Bytes != null ? session.Receive(result.Bytes, chat, functions, web) : new(Problem: result.Error);
        if (attempt == null && answer is { Problem: null, Action: not "unknown" })
            answer = new(Problem: Problem.InvalidResponse);
        return Record(current, answer.Problem, result.Retry, false) ? answer : new(Problem: Problem.Changed);
    }

    internal async Task<ArtworkAnswer> ChooseAsync(long revision, LlmArtworkProtocol protocol,
        Func<Microsoft.Data.Sqlite.SqliteCommand, SelectionRequest, bool> mark, CancellationToken token)
    {
        State current;
        Settings settings;
        lock (gate)
        {
            current = state.At(Now);
            if (current.ArtRevision != revision || !ArtworkAvailable || Read(current) is not { } config)
                return new(null, Problem.Changed);
            settings = config;
        }
        var chat = settings.Protocol == "chat";
        using var body = JsonContent.Create(protocol.Body(settings.Model, chat, current.Effort));
        var request = new SelectionRequest(settings.Model, settings.Protocol, current.Effort,
            ArtworkCandidates.Hash(await body.ReadAsByteArrayAsync(token)));
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            current = state.At(Now);
            if (current.ArtRevision != revision || !ArtworkAvailable ||
                !Write(current with { Requests = current.Requests + 1 }, markArtwork: c => mark(c, request)))
                return new(null, Problem.Changed);
        }
        var response = await PostAsync(settings, body, 220, token);
        var answer = response.Bytes == null ? new ArtworkAnswer(null, response.Error) : protocol.Receive(response.Bytes, chat);
        return Record(current, answer.Problem, response.Retry, true) ? answer : new(null, Problem.Changed);
    }

    private async Task<(byte[]? Bytes, Problem? Error, DateTime? Retry)> PostAsync(Settings settings,
        HttpContent body, int seconds, CancellationToken token)
    {
        DateTime? retry = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var chat = settings.Protocol == "chat";
            var uri = new Uri(new Uri(settings.Address), chat ? "chat/completions" : "responses");
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = body
            };
            request.Headers.Authorization = new("Bearer", settings.Key);
            using var response = await http.SendAsync(request, timeout.Token);
            var after = response.Headers.RetryAfter;
            retry = after?.Date?.UtcDateTime ?? (after?.Delta is { } delay && delay <= TimeSpan.FromDays(7) ? Now + delay : null);
            if (response.StatusCode == HttpStatusCode.OK)
                return (await response.Content.ReadAsByteArrayAsync(timeout.Token), null, null);
            return (null, response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => Problem.Key,
                HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired => Problem.Forbidden,
                HttpStatusCode.TooManyRequests => Problem.Rate,
                >= HttpStatusCode.InternalServerError => Problem.ServiceUnavailable,
                _ => Problem.InvalidRequest
            }, retry);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (null, Problem.Timeout, null); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { return (null, Problem.Offline, null); }
    }

    private bool Record(State current, Problem? error, DateTime? retry, bool artwork)
    {
        lock (gate)
        {
            if (artwork ? state.ArtRevision != current.ArtRevision : state.Revision != current.Revision)
                return false;
            // Ответ соседней карточки не снимает новую паузу или отказ по ключу.
            if (artwork && (error is null or Problem.InvalidResponse))
                return true;
            if (artwork && error == Problem.InvalidRequest)
                return Write(state with { ArtworkProblem = error });
            if (error is Problem.Rate or Problem.Offline or Problem.ServiceUnavailable or Problem.Timeout)
                retry = retry > Now ? retry : Now.AddMinutes(15);
            else
                retry = null;
            if ((current.Problem != state.Problem || current.Resume != state.Resume) &&
                state.Problem != null && state.Resume == null)
                return true;
            if (state.Resume > Now && state.Resume != current.Resume && error is not (Problem.Key or Problem.Forbidden)
                && !(retry > state.Resume))
                return true;
            if (error != state.Problem || retry != state.Resume)
                Write(state with { Problem = error, Resume = retry });
            return true;
        }
    }

    public void Dispose() => http.Dispose();
}
