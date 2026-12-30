using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Cinplex.Server.Metadata;

internal sealed record MetadataJob(long Title, long Generation, string Run, long Configuration,
    int Failures, MetadataRequest Request, bool Manual = false);

internal sealed record MetadataSnapshot(string Provider, string Kind, DateTime FetchedUtc, MatchedTitle Fields);

internal sealed partial class MetadataStore
{
    private static void Prepare(SqliteCommand command, string sql, params (string Key, object? Value)[] parameters)
    {
        command.CommandText = sql;
        command.Parameters.Clear();
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static void Execute(SqliteCommand command, string sql, params (string Key, object? Value)[] parameters)
    {
        Prepare(command, sql, parameters);
        command.ExecuteNonQuery();
    }

    // Один обработчик на поставщика в единственном процессе сервера.
    // После аварийного выхода у прежней попытки уже нет исполнителя.
    internal void Recover(string? run = null)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        Execute(command, """
            UPDATE metadata_jobs SET status = 'Pending', run_id = NULL, next_attempt_utc = 0
            WHERE provider = $provider AND status = 'Running' AND ($run IS NULL OR run_id = $run)
            """, ("$provider", provider), ("$run", run));
    }

    private const string ActiveTitle = """
        FROM metadata_jobs j JOIN metadata_inputs i ON i.title_id = j.title_id
        WHERE j.provider = $provider AND j.kind = 'Title' AND j.season = -1
          AND i.active AND i.dirty = 0 AND i.rules_version = $rules
          AND NOT EXISTS (SELECT 1 FROM metadata_refresh r WHERE r.title_id = j.title_id AND r.state = 'Queued')

        """;
    private const string Due = ActiveTitle + " AND j.next_attempt_utc <= $now ";

    // Приоритет внутри одной карточки. Пауза или исчерпанный бюджет
    // предыдущего сервиса не задерживает следующий. Сведения готовой
    // карточки используем и после добавления нового подключения.
    private const string MovieDue = """
          AND EXISTS (SELECT 1 FROM titles t WHERE t.id = j.title_id AND t.kind IN ('Movie','Series'))
          AND ($available = 2 OR j.priority = 1 OR j.title_id = $opened)
          AND NOT EXISTS (
              SELECT 1 FROM metadata_jobs p
              WHERE p.title_id = j.title_id AND p.kind = 'Title' AND p.season = -1
                AND p.provider IN ($tmdb, $pk, $ku) AND p.provider <> j.provider
                AND (
                    ((p.reason IN ('Conflict', 'Confirmation') OR (p.reason = 'Ambiguous'
                        AND (p.candidates IS NULL OR j.provider = $tmdb)
                        -- Тёзки у запасного источника не отменяют независимый поиск TMDB.
                        AND NOT (j.provider = $tmdb AND p.match_issue IS 'MultipleCandidates'
                            AND EXISTS (SELECT 1 FROM titles t WHERE t.id = j.title_id AND t.kind = 'Movie' AND t.year IS NOT NULL))))
                        AND (j.manual OR NOT EXISTS (SELECT 1 FROM metadata_links k WHERE k.title_id = j.title_id)))
                    OR (p.next_attempt_utc <= $now AND (
                        (p.provider = $tmdb AND $tmdbAvailable > 0) OR
                        (p.provider = $pk AND j.provider = $ku AND $pkAvailable > 0 AND
                            ($pkAvailable = 2 OR p.priority = 1 OR p.title_id = $opened))))
                ))
          AND (j.manual OR NOT EXISTS (
              SELECT 1 FROM metadata_links l JOIN metadata_snapshots s
                ON s.provider = l.provider AND s.external_id = l.external_id AND s.id_namespace = l.id_namespace
                AND s.object_type = l.object_type AND s.role = 'Title' AND s.language = l.language
              WHERE l.title_id = j.title_id AND l.provider <> j.provider
                AND (s.expires_utc IS NULL OR s.expires_utc > $now)
                -- Сводка КП для подтверждения сериала без года не заменяет
                -- основной каталог с порядком серий при обновлении TMDB.
                AND (l.object_type <> 'Series' OR EXISTS (
                    SELECT 1 FROM metadata_series r WHERE r.title_id = l.title_id AND r.provider = l.provider))
              AND s.name IS NOT NULL))

        """;

    // Внешний справочник разрешён только после обычного промаха каждого
    // включённого API. Отказ сети, конфликт и неоднозначность сюда не попадают.
    private const string TranslationDue = """
          AND (j.manual OR NOT EXISTS (SELECT 1 FROM metadata_links l WHERE l.title_id = j.title_id))
          AND EXISTS (SELECT 1 FROM metadata_connections WHERE enabled AND provider IN ($pk, $ku, $tmdb))
          AND NOT EXISTS (
              SELECT 1 FROM metadata_connections c WHERE c.enabled AND c.provider IN ($pk, $ku, $tmdb)
                AND NOT EXISTS (SELECT 1 FROM metadata_jobs p WHERE p.title_id = j.title_id
                  AND p.provider = c.provider AND p.kind = 'Title' AND p.season = -1
                  AND p.status = 'NoMatch' AND p.reason = 'NoMatch'))

        """;

    internal MetadataJob? Take(DateTime now, long configuration, long opened = 0, bool oldest = false,
        bool assistance = false)
    {
        var client = movies?.Find(provider);
        if (client != null && (client.Revision != configuration || client.Availability == 0))
            return null;
        var translating = provider == TranslationLookup.Source;
        if (translating && movies?.Translations.Available != true)
            return null;
        var peer = provider == MovieLookup.PK ? MovieLookup.KU : MovieLookup.PK;
        var revision = movies?.Llm.Revision;
        if (assistance && (provider != TmdbLookup.Source || revision == null || movies?.Llm.Available != true))
            return null;
        var due = assistance ? AssistanceDue : movies == null ? Due : Due + (translating ? TranslationDue : MovieDue);
        using var db = folders.Open();
        using var command = db.CreateCommand();
        Prepare(command, "SELECT j.title_id " + due + """
            ORDER BY (j.title_id = $opened) DESC, j.priority DESC, j.next_attempt_utc, j.title_id LIMIT 1
            """, ("$provider", provider), ("$now", now.Ticks), ("$rules", RulesVersion), ("$opened", opened),
            ("$available", client?.Availability ?? 0), ("$tmdb", TmdbLookup.Source),
            ("$pk", MovieLookup.PK), ("$ku", MovieLookup.KU),
            ("$tmdbAvailable", movies?.Tmdb.Availability ?? 0), ("$pkAvailable", movies?.Primary.Availability ?? 0));
        if (oldest)
            command.CommandText = "SELECT j.title_id " + due + "ORDER BY j.next_attempt_utc, j.title_id LIMIT 1";
        if (command.ExecuteScalar() is not long title)
            return assistance || client == null ? null : TakeSeason(db, command, now, configuration, opened, client.Availability);

        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = "SELECT i.generation, i.fingerprint, j.failures, j.priority, j.manual, j.match_issue, j.llm_outcome " + due + "AND j.title_id = $id";
        command.Parameters.AddWithValue("$id", title);
        long generation;
        string hash;
        int failures;
        bool priority;
        bool manual;
        string? issue;
        bool assisted;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read())
                return null;
            generation = row.GetInt64(0);
            hash = row.GetString(1);
            failures = row.GetInt32(2);
            priority = row.GetBoolean(3) || opened == title;
            manual = row.GetBoolean(4);
            issue = row[5] as string;
            assisted = row[6] as string == "Matched";
        }
        var input = ReadInput(command, title);
        if (input == null || input.Fingerprint != hash)
        {
            Execute(command, "UPDATE metadata_inputs SET dirty = 1, generation = generation + 1 WHERE title_id = $id",
                ("$id", title));
            transaction.Commit();
            return null;
        }
        // Ручной поиск начинается с местных признаков. Исключение — сверка
        // уже принятого выбора модели по ID и подтверждённому названию TMDB.
        var (known, snapshot) = manual && !assisted ? default : ReadLink(command, title, now);
        // Локальные признаки остаются неизменными, модель повторно не нужна.
        var query = assisted && snapshot?.Fields.OriginalName is { } verified
            ? input.Query with { Name = verified, Alternate = null, FallbackNames = null, Year = snapshot.Fields.Year } : input.Query;
        string? imdb = snapshot?.Fields.Imdb;
        string? tmdb = snapshot?.Fields.Tmdb;
        string? original = null;
        long[]? candidates = null;
        MovieTranslation? translation = null;
        if (movies != null && !translating && !manual)
        {
            foreach (var source in movies.Providers)
            {
                if (source.Name == provider)
                    continue;
                var other = ReadLink(command, title, now, source.Name);
                // Между PK и KU допустим один КП ID. Между каталогами
                // передаём только свежие внешние признаки для проверки.
                if (provider != TmdbLookup.Source && source.Name != TmdbLookup.Source)
                    known ??= other.Known;
                imdb ??= other.Snapshot?.Fields.Imdb;
                tmdb ??= other.Snapshot?.Fields.Tmdb;
                if (other.Snapshot?.Fields is { Imdb: not null } fields)
                    original ??= fields.OriginalName;
            }
        }
        if (movies != null && !translating && known == null && provider != TmdbLookup.Source)
        {
            Prepare(command, """
                SELECT candidates FROM metadata_jobs WHERE title_id = $id AND provider = $peer
                  AND kind = 'Title' AND season = -1 AND reason = 'Ambiguous'
                """, ("$id", title), ("$peer", peer));
            if (command.ExecuteScalar() is string ids)
                candidates = JsonSerializer.Deserialize<long[]>(ids);
        }
        if (movies != null && !translating && (known != null || movies.Translations.Revision.HasValue))
        {
            Prepare(command, """
                SELECT translation FROM metadata_jobs WHERE title_id = $id AND provider = $source
                  AND kind = 'Title' AND season = -1 AND status = 'Ready'
                """, ("$id", title), ("$source", TranslationLookup.Source));
            if (command.ExecuteScalar() is string data)
                translation = JsonSerializer.Deserialize<MovieTranslation>(data);
        }
        var previous = manual ? null : snapshot?.Fields;
        var request = new MetadataRequest(query, known, previous?.ETag, previous?.LastModifiedUtc,
            imdb, candidates, priority, configuration, translation, tmdb, original, previous)
        {
            RefreshLlmMatch = assisted && known != null
        };
        if (movies != null && input.Query.Kind == "Series")
        {
            var files = ReadFiles(command, title);
            request = request with
            {
                Series = new(files.Select(f => f.File).ToArray(),
                    manual ? null : ReadSeries(command, title, provider))
            };
        }

        var run = Guid.NewGuid().ToString("N");
        if (assistance)
        {
            Prepare(command, "SELECT 1 FROM metadata_refresh WHERE title_id = $id AND state = 'Searching'", ("$id", title));
            manual = command.ExecuteScalar() != null;
            var attempt = new LlmAttempt(run, generation, configuration, revision!.Value, issue,
                LocalEvidence(command, title));
            request = request with { Assistance = attempt };
        }
        Execute(command, """
            UPDATE metadata_jobs SET status = 'Running', run_id = $run, last_attempt_utc = $now,
                next_attempt_utc = CASE WHEN $assist THEN next_attempt_utc END, priority = 0, manual = $manual
            WHERE title_id = $id AND provider = $provider AND kind = 'Title' AND season = -1
            """, ("$run", run), ("$now", now.Ticks), ("$id", title), ("$provider", provider),
            ("$assist", assistance), ("$manual", manual));
        transaction.Commit();
        return new(title, generation, run, configuration, failures, request, manual);
    }

    internal bool IsCurrent(MetadataJob job)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        return IsCurrent(command, job);
    }

    private bool IsCurrent(SqliteCommand command, MetadataJob job)
    {
        if (job.Request.Assistance is { } attempt && !AssistanceCurrent(command, job.Title, attempt))
            return false;
        if (provider == TranslationLookup.Source && movies?.Providers.Any(p => p.Revision.HasValue) != true)
            return false;
        Prepare(command, """
            SELECT 1 FROM metadata_jobs j JOIN metadata_inputs i ON i.title_id = j.title_id
            WHERE j.title_id = $id AND j.provider = $provider AND j.season = $season
              AND j.run_id = $run AND i.generation = $generation AND i.rules_version = $rules
              AND i.active AND i.dirty = 0
            """, ("$id", job.Title), ("$provider", provider), ("$run", job.Run),
            ("$generation", job.Generation), ("$rules", RulesVersion), ("$season", job.Request.Series?.Season ?? -1));
        return command.ExecuteScalar() != null;
    }

    internal bool Complete(MetadataJob job, MetadataResult result, DateTime now, IMetadataProvider connection,
        CancellationToken token = default, Action? changed = null)
    {
        token.ThrowIfCancellationRequested();
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (connection.Name != provider || connection.Revision != job.Configuration || !IsCurrent(command, job))
            return false;
        if (movies != null)
        {
            Prepare(command, """
                SELECT COALESCE((SELECT CASE WHEN enabled THEN revision ELSE 0 END
                    FROM metadata_connections WHERE provider = $provider), $initial)
                """, ("$provider", provider), ("$initial", provider == TranslationLookup.Source ? 1 : 0));
            if (command.ExecuteScalar() is not long revision || revision != job.Configuration)
                return false;
        }
        var current = ReadInput(command, job.Title);
        if (current == null)
            return false;
        Prepare(command, "SELECT fingerprint FROM metadata_inputs WHERE title_id = $id", ("$id", job.Title));
        if (current.Fingerprint != command.ExecuteScalar() as string)
            return false;
        if (job.Request.Assistance != null && current.Query.DurationMs != job.Request.Title.DurationMs)
            return false;
        // Пока шёл запрос, MKV мог впервые получить заголовок или окончательную
        // длительность. Обычному совпадению без тёзок это не мешает.
        if (result is MatchedTitle { ByDuration: true } or NoMatch { Issue: MatchIssue.MultipleCandidates } &&
            current.Query.DurationMs != job.Request.Title.DurationMs)
            return false;

        if (result is ConfirmedMovie confirmed)
        {
            Prepare(command, "SELECT revision FROM metadata_connections WHERE provider = $provider AND enabled",
                ("$provider", confirmed.Verifier));
            if (provider != TmdbLookup.Source || command.ExecuteScalar() is not long revision || revision != confirmed.Revision)
                return false;
            if (confirmed.PrimaryRevision is { } primary)
            {
                command.Parameters["$provider"].Value = MovieLookup.PK;
                if (command.ExecuteScalar() is not long currentPrimary || currentPrimary != primary)
                    return false;
            }
            result = confirmed.Movie;
        }
        var series = result as MatchedSeries;
        if (series != null)
        {
            if (job.Request.Series is not { Season: -1 } || series.Info.Basis == "Confirm")
                return false;
            if (series.Verifier != null)
            {
                Prepare(command, "SELECT revision FROM metadata_connections WHERE provider = $provider AND enabled",
                    ("$provider", series.Verifier));
                if (command.ExecuteScalar() is not long revision || revision != series.Revision)
                    return false;
                if (series.PrimaryRevision is long primary)
                {
                    command.Parameters["$provider"].Value = MovieLookup.PK;
                    if (command.ExecuteScalar() is not long actual || actual != primary)
                        return false;
                }
            }
            result = series.Title;
        }
        if (result is NeedsConfirmation or NeedsSeriesConfirmation)
            result = new NoMatch(Rejection.Incomplete, Issue: MatchIssue.Confirmation);
        if (movies != null && result is MatchedTitle found)
        {
            // Сравниваем только одинаковые пространства ID. Числа из разных
            // каталогов могут совпасть у совершенно разных фильмов.
            var expected = provider == TmdbLookup.Source ? TmdbLookup.Source : MovieLookup.KpId;
            Prepare(command, """
                SELECT 1 FROM metadata_links l JOIN titles t ON t.id = l.title_id
                JOIN metadata_inputs i ON i.title_id = t.id
                LEFT JOIN metadata_snapshots s ON s.provider = l.provider AND s.external_id = l.external_id
                    AND s.id_namespace = l.id_namespace AND s.object_type = l.object_type
                    AND s.role = 'Title' AND s.language = l.language AND (s.expires_utc IS NULL OR s.expires_utc > $now)
                WHERE l.object_type = $kind AND i.active AND i.dirty = 0
                  AND ((l.id_namespace = $namespace AND l.external_id = $external) OR l.title_id = $title)
                  AND (NOT $manual OR l.title_id <> $title)
                  AND (t.year <> $year OR s.year <> $year OR s.imdb_id <> $imdb OR s.tmdb_id <> $tmdb
                       OR (l.id_namespace = $namespace AND l.external_id <> $external)) LIMIT 1
                """, ("$external", found.Id.Value), ("$year", found.Year), ("$imdb", found.Imdb), ("$now", now.Ticks),
                ("$namespace", expected), ("$title", job.Title), ("$tmdb", found.Tmdb), ("$kind", current.Query.Kind),
                ("$manual", job.Manual));
            var correctYear = current.Query.Year is int year ? found.Year == year :
                (series != null || current.Query.DurationMs >= YearlessLookup.MinimumMs) && found.Year.HasValue;
            if (!correctYear || found.Id.Namespace != expected || command.ExecuteScalar() != null)
                result = new NoMatch(Rejection.Conflict);
        }

        if (job.Request.Assistance != null)
        {
            // Сохраняем исходную причину отказа и срок обычного поиска.
            if (result is not MatchedTitle)
            {
                var outcome = result is LlmSkipped skipped ? skipped.Reason : result is RetryLater ? "Error" : "Rejected";
                Execute(command, """
                    UPDATE metadata_jobs SET status = 'NoMatch', run_id = NULL, manual = 0, llm_outcome = $outcome
                    WHERE title_id = $id AND run_id = $run
                    """, ("$id", job.Title), ("$run", job.Run), ("$outcome", outcome));
                transaction.Commit();
                return true;
            }
            Execute(command, "UPDATE metadata_jobs SET llm_outcome = 'Matched' WHERE title_id = $id AND run_id = $run AND llm_outcome = 'Sent'",
                ("$id", job.Title), ("$run", job.Run));
        }
        string status;
        string reason;
        DateTime? next;
        int failures = 0;
        switch (result)
        {
            case SeasonTranslation text when job.Request.Series is { NamesOnly: true } target:
                if (ReadLink(command, job.Title, now).Snapshot?.Fields.Id != job.Request.KnownId ||
                    ReadSeason(command, job.Title, provider, target.Season, now) == null)
                    return false;
                Prepare(command, "SELECT revision FROM metadata_connections WHERE provider = $provider AND enabled",
                    ("$provider", text.Source));
                if (command.ExecuteScalar() is not long active || active != text.Revision)
                    return false;
                if (text.PrimaryRevision is long pk && text.Source != MovieLookup.PK)
                {
                    command.Parameters["$provider"].Value = MovieLookup.PK;
                    if (command.ExecuteScalar() is not long actual || actual != pk)
                        return false;
                }
                SaveTranslations(command, job.Title, text, now);
                if (job.Manual)
                    foreach (var other in text.Seasons.Where(s => s.Number != target.Season))
                        Execute(command, """
                            UPDATE metadata_jobs SET manual = 0, status = 'Ready', reason = 'SeasonNames',
                                next_attempt_utc = $next
                            WHERE title_id = $id AND provider = $provider AND kind = 'SeasonNames'
                              AND season = $season AND manual AND status <> 'Running'
                            """, ("$id", job.Title), ("$provider", provider), ("$season", other.Number),
                            ("$next", Math.Min(other.ExpiresUtc.Ticks, text.Until.Ticks)));
                next = text.Seasons.Single(s => s.Number == target.Season).ExpiresUtc;
                if (next > text.Until)
                    next = text.Until;
                status = "Ready";
                reason = "SeasonNames";
                break;
            case SeasonResult batch when job.Request.Series is { Season: >= 0, NamesOnly: false } work:
                if (ReadLink(command, job.Title, now).Snapshot?.Fields.Id != job.Request.KnownId)
                    return false;
                SaveSeasons(command, job.Title, batch.Seasons, now);
                var snapshot = batch.Seasons.SingleOrDefault(s => s.Number == work.Season && s.ExpiresUtc > now);
                if (snapshot == null)
                {
                    status = "NoMatch";
                    reason = "MissingSeason";
                    next = now.AddDays(1);
                    break;
                }
                next = Rebind(command, job.Title, ReadFiles(command, job.Title), job.Request.Priority, now, work.Season);
                if (job.Manual)
                    RefreshSeasonDetails(command, job.Title, work.Season, now);
                status = "Ready";
                reason = "Season";
                break;
            case MovieTranslation when provider == TranslationLookup.Source && TranslationLookup.Eligible(current.Query):
                // Только подсказка. Повторяем проверку у подключённых сервисов
                // по ID, не публикуем поля справочника в карточку.
                Execute(command, """
                    UPDATE metadata_jobs SET status = 'Pending', reason = NULL, match_issue = NULL, next_attempt_utc = 0,
                        manual = $manual
                    WHERE title_id = $id AND provider IN ($pk, $ku, $tmdb) AND kind = 'Title' AND season = -1
                      AND status = 'NoMatch' AND reason = 'NoMatch'
                    """, ("$id", job.Title), ("$pk", MovieLookup.PK), ("$ku", MovieLookup.KU),
                    ("$tmdb", TmdbLookup.Source), ("$manual", job.Manual));
                status = "Ready";
                reason = "Translation";
                next = null;
                break;
            case MatchedTitle match when !string.IsNullOrWhiteSpace(match.Id.Namespace)
                && !string.IsNullOrWhiteSpace(match.Id.Value)
                && (job.Request.KnownId == null || job.Request.KnownId == match.Id)
                && !(match.ExpiresUtc <= now) && !(match.RefreshUtc <= now):
                if (job.Manual)
                    PrepareReplacement(command, job.Title, match);
                if (match.ByDuration || job.Manual && !job.Request.RefreshLlmMatch)
                    Execute(command, "UPDATE metadata_inputs SET namesake_ms = $duration WHERE title_id = $id",
                        ("$id", job.Title), ("$duration", match.ByDuration ? current.Query.DurationMs : null));
                Save(command, job.Title, current.Query.Kind, match, now);
                if (series != null)
                    SaveSeries(command, job, series, now);
                if (job.Manual)
                    ScheduleRefreshDetails(command, job.Title, series, now);
                status = "Ready";
                reason = "Matched";
                next = match.RefreshUtc;
                if (match.ExpiresUtc is { } expires && (next == null || expires < next))
                    next = expires;
                if (movies != null && match.Name != null)
                {
                    // Снимаем запасное задание с ближайшей выдачи. Иначе при
                    // каждом такте пришлось бы перепроверять весь готовый каталог.
                    Execute(command, """
                        UPDATE metadata_jobs SET next_attempt_utc = $next, priority = 0, reason = 'Covered', manual = 0
                        WHERE title_id = $id AND provider <> $provider AND provider <> $translations
                          AND kind = 'Title' AND season = -1 AND status IN ('Pending','Retry')
                        """, ("$id", job.Title), ("$provider", provider), ("$translations", TranslationLookup.Source),
                        ("$next", next?.Ticks));
                }
                break;
            case NoMatch miss when job.Request.KnownId == null || miss.Reason != Rejection.NoMatch ||
                job.Request.Series is { Season: >= 0 }:
                if (job.Manual && job.Request.Series is not { Season: >= 0 } &&
                    (miss.Reason is Rejection.Ambiguous or Rejection.Conflict) && miss.Candidates == null)
                    Execute(command, """
                        UPDATE metadata_jobs SET manual = 0, next_attempt_utc = NULL
                        WHERE title_id = $id AND kind = 'Title' AND manual AND provider <> $provider
                          AND NOT ($keepRetry AND provider = 'tmdb' AND status = 'Retry')
                        """, ("$id", job.Title), ("$provider", provider),
                        ("$keepRetry", miss is { Reason: Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates }
                            && current.Query is { Kind: "Movie", Year: not null }));
                status = "NoMatch";
                reason = miss.Reason.ToString();
                next = miss.Reason is Rejection.NoMatch or Rejection.MissingId
                    ? now.AddDays(provider == TranslationLookup.Source ? 7 : 1) : null;
                break;
            default:
                // Не заменяем проверенный объект одноимённым при ошибке обновления.
                status = "Retry";
                reason = result is RetryLater error ? error.Reason : "InvalidResult";
                failures = Math.Min(job.Failures + 1, 10);
                var delay = TimeSpan.FromSeconds(30 * (1 << (failures - 1)) + Random.Shared.Next(15));
                if (result is RetryLater { RetryAfter: { } retry } && retry > delay)
                    delay = retry;
                next = delay > DateTime.MaxValue - now ? DateTime.MaxValue : now + delay;
                break;
        }
        Execute(command, """
            UPDATE metadata_jobs SET status = $status, reason = $reason, next_attempt_utc = $next,
                run_id = NULL, failures = $failures, candidates = $candidates, match_issue = $issue,
                lookup_version = $version, duration_ms = $duration,
                translation = $translation, manual = CASE WHEN $status = 'Retry' THEN manual ELSE 0 END
            WHERE title_id = $id AND provider = $provider AND run_id = $run
            """, ("$status", status), ("$reason", reason), ("$next", next?.Ticks), ("$failures", failures),
            ("$id", job.Title), ("$provider", provider), ("$run", job.Run),
            ("$issue", (result as NoMatch)?.Issue?.ToString()), ("$version", MovieLookup.LookupVersion),
            ("$duration", result is NoMatch { Issue: MatchIssue.MultipleCandidates } ? current.Query.DurationMs : null),
            ("$translation", result is MovieTranslation hint ? JsonSerializer.Serialize(hint) : null),
            ("$candidates", result is NoMatch { Candidates: { } candidates } ? JsonSerializer.Serialize(candidates) : null));
        if (job.Manual && result is NoMatch { Reason: Rejection.NoMatch } && provider != TranslationLookup.Source &&
            movies?.Translations.Revision.HasValue == true && TranslationLookup.Eligible(current.Query))
            Execute(command, """
                UPDATE metadata_jobs SET manual = 1
                WHERE title_id = $id AND kind = 'Title' AND provider = 'wikidata' AND status = 'Pending'
                  AND NOT EXISTS (SELECT 1 FROM metadata_jobs j WHERE j.title_id = $id AND j.kind = 'Title'
                      AND j.provider <> 'wikidata' AND (j.status <> 'NoMatch' OR j.reason <> 'NoMatch'))
                """, ("$id", job.Title));
        token.ThrowIfCancellationRequested();
        if (connection.Revision != job.Configuration)
            return false;
        transaction.Commit();
        if (status == "Ready")
            changed?.Invoke();
        return true;
    }

    private void Save(SqliteCommand command, long title, string kind, MatchedTitle match, DateTime now,
        string? source = null)
    {
        Execute(command, """
            INSERT INTO metadata_links(title_id, provider, id_namespace, object_type, external_id, language)
            VALUES ($id, $provider, $namespace, $kind, $external, $language)
            ON CONFLICT(title_id, provider) DO UPDATE SET language = excluded.language;

            INSERT INTO metadata_snapshots(provider, id_namespace, object_type, external_id, role, language,
                name, original_name, year, fetched_utc, refresh_utc, expires_utc, etag, last_modified_utc,
                imdb_id, backdrop, tmdb_id, aliases)
            VALUES ($provider, $namespace, $kind, $external, 'Title', $language,
                $name, $original, $year, $now, $refresh, $expires, $etag, $modified, $imdb, $backdrop, $tmdb, $aliases)
            ON CONFLICT DO UPDATE SET name = excluded.name, original_name = excluded.original_name,
                year = excluded.year, fetched_utc = excluded.fetched_utc,
                refresh_utc = excluded.refresh_utc, expires_utc = excluded.expires_utc,
                etag = excluded.etag, last_modified_utc = excluded.last_modified_utc,
                imdb_id = excluded.imdb_id, backdrop = excluded.backdrop, tmdb_id = excluded.tmdb_id, aliases = excluded.aliases
            """, ("$id", title), ("$provider", source ?? provider), ("$namespace", match.Id.Namespace), ("$kind", kind),
            ("$external", match.Id.Value), ("$language", match.Language), ("$name", match.Name),
            ("$original", match.OriginalName), ("$year", match.Year),
            ("$now", now.Ticks), ("$refresh", match.RefreshUtc?.Ticks), ("$expires", match.ExpiresUtc?.Ticks),
            ("$etag", match.ETag), ("$modified", match.LastModifiedUtc?.Ticks), ("$imdb", match.Imdb),
            ("$backdrop", match.Backdrop), ("$tmdb", match.Tmdb), ("$aliases", match.Aliases));
        if (movies != null)
            ScheduleTitleArtwork(command, title, source ?? provider, match);
    }

    internal MetadataSnapshot? Snapshot(long title, DateTime now)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        return ReadLink(command, title, now).Snapshot;
    }

    // После предельного срока не читаем поля и валидаторы, даже до очистки.
    // У TMDB срок относится и к идентификатору, полученному через этот API.
    private (ExternalId? Known, MetadataSnapshot? Snapshot) ReadLink(SqliteCommand command, long title, DateTime now,
        string? source = null)
    {
        Prepare(command, """
            SELECT l.id_namespace, l.external_id, l.object_type, l.language, s.fetched_utc,
                   s.name, s.original_name, s.year, s.refresh_utc, s.expires_utc, s.etag, s.last_modified_utc,
                   s.imdb_id, s.backdrop, s.tmdb_id, s.aliases
            FROM metadata_inputs i JOIN metadata_links l ON l.title_id = i.title_id
            LEFT JOIN metadata_snapshots s ON s.provider = l.provider AND s.id_namespace = l.id_namespace
                AND s.object_type = l.object_type AND s.external_id = l.external_id
                AND s.language = l.language AND s.role = 'Title'
                AND (s.expires_utc IS NULL OR s.expires_utc > $now)
            WHERE i.title_id = $id AND l.provider = $provider AND i.active AND i.dirty = 0
                AND i.rules_version = $rules
            """, ("$id", title), ("$provider", source ?? provider), ("$rules", RulesVersion), ("$now", now.Ticks));
        using var row = command.ExecuteReader();
        if (!row.Read())
            return default;
        var id = new ExternalId(row.GetString(0), row.GetString(1));
        if (row.IsDBNull(4))
            return (id.Namespace == TmdbLookup.Source ? null : id, null);
        string? Text(int i) => row.IsDBNull(i) ? null : row.GetString(i);
        DateTime? Utc(int i) => row.IsDBNull(i) ? null : new DateTime(row.GetInt64(i), DateTimeKind.Utc);
        var fields = new MatchedTitle(id, Text(5), Text(6), row.IsDBNull(7) ? null : row.GetInt32(7),
            row.GetString(3), Utc(8), Utc(9), Text(10), Utc(11), Text(12), Text(13), Text(14))
        { Aliases = Text(15) };
        return (id, new(source ?? provider, row.GetString(2), Utc(4)!.Value, fields));
    }

    internal bool Expire(DateTime now)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        Prepare(command, """
            DELETE FROM metadata_links WHERE provider = $source AND NOT EXISTS (
                SELECT 1 FROM metadata_snapshots s WHERE s.provider = $source AND s.id_namespace = metadata_links.id_namespace
                  AND s.object_type = metadata_links.object_type AND s.external_id = metadata_links.external_id
                  AND s.role = 'Title' AND s.language = metadata_links.language AND s.expires_utc > $now);
            UPDATE metadata_jobs SET llm_outcome = NULL
            WHERE provider = $source AND llm_outcome = 'Matched' AND NOT EXISTS (
                SELECT 1 FROM metadata_links WHERE provider = $source AND title_id = metadata_jobs.title_id);
            -- После утраты основной связи одного подтверждения КП недостаточно.
            DELETE FROM metadata_links WHERE object_type = 'Series' AND provider IN ('poiskkino','unofficial')
              AND NOT EXISTS (SELECT 1 FROM metadata_series r WHERE r.title_id = metadata_links.title_id);
            DELETE FROM metadata_seasons WHERE expires_utc <= $now;
            DELETE FROM metadata_season_translations WHERE expires_utc <= $now;
            DELETE FROM metadata_snapshots WHERE expires_utc <= $now;
            DELETE FROM artwork_files WHERE expires_utc <= $now;
            DELETE FROM artwork_picks WHERE expires_utc <= $now;
            DELETE FROM artwork_selection_log WHERE expires_utc <= $now;
            DELETE FROM artwork_galleries WHERE expires_utc <= $now;
            """, ("$source", TmdbLookup.Source), ("$now", now.Ticks));
        return command.ExecuteNonQuery() > 0;
    }
}
