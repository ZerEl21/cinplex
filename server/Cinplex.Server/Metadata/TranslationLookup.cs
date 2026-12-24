using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Metadata;

// Необязательный поиск другого перевода. Здесь нет API-ключей, описаний
// и изображений. Самостоятельно привязать фильм этот источник не может.
internal sealed class TranslationLookup : IMetadataProvider, IDisposable
{
    internal const string Source = "wikidata";
    private readonly FolderStore folders;
    private readonly TimeProvider clock;
    private readonly HttpClient http;
    private readonly Func<bool> connected;
    private long revision;
    private DateTime next;
    public string Name => Source;
    internal bool Enabled => Interlocked.Read(ref revision) > 0;
    public long? Revision => connected() && Interlocked.Read(ref revision) is > 0 and var value ? value : null;
    internal bool Available => Revision != null && clock.GetUtcNow().UtcDateTime >= next;

    internal TranslationLookup(FolderStore folders, HttpMessageHandler? handler, TimeProvider clock, Func<bool> connected)
    {
        this.folders = folders;
        this.clock = clock;
        this.connected = connected;
        http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 64 * 1024
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Cinplex/{ServerUpdates.Current} (https://github.com/ZerEl21/cinplex)");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/sparql-results+json");
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT CASE WHEN enabled THEN revision ELSE 0 END FROM metadata_connections WHERE provider = $provider";
        command.Parameters.AddWithValue("$provider", Source);
        revision = command.ExecuteScalar() as long? ?? 1;
    }

    internal void SetEnabled(bool enabled)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO metadata_connections(provider, revision, enabled, allowance, remaining, reset_utc)
            VALUES ($provider, 2, $enabled, 0, 0, 0)
            ON CONFLICT(provider) DO UPDATE SET revision = revision + 1, enabled = $enabled
            RETURNING revision
            """;
        command.Parameters.AddWithValue("$provider", Source);
        command.Parameters.AddWithValue("$enabled", enabled);
        var version = (long)command.ExecuteScalar()!;
        transaction.Commit();
        Interlocked.Exchange(ref revision, enabled ? version : 0);
        folders.NotifyCatalog();
    }

    internal static bool Eligible(TitleQuery title) => title.Kind == "Movie" && title.Year.HasValue &&
        title.Hints.Length == 0 && title.Alternate == null && title.Name.Length <= 200 &&
        MovieLookup.SafeName(title.Name) && title.Name.Any(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё');

    public async Task<MetadataResult> FetchAsync(MetadataRequest request, CancellationToken token)
    {
        var title = request.Title;
        if (!Eligible(title) || request.KnownId != null || request.Configuration != Revision)
            return new NoMatch(Rejection.Incomplete);

        // Единственное строковое значение внутри запроса. Обратная косая
        // черта и управляющие символы уже отсечены SafeName.
        var name = title.Name.Replace("\"", "\\\"", StringComparison.Ordinal);
        var query = $$"""
            SELECT DISTINCT ?f ?name ?orig ?kp ?imdb ?tmdb ?year WHERE {
                VALUES ?name { "{{name}}"@ru }
                { ?f rdfs:label ?name } UNION { ?f skos:altLabel ?name }
                ?f wdt:P31 wd:Q11424 ; wdt:P577 ?date ; wdt:P1476 ?orig ; wdt:P2603 ?kp ; wdt:P345 ?imdb .
                OPTIONAL { ?f wdt:P4947 ?tmdb }
                BIND(YEAR(?date) AS ?year) FILTER(?year={{title.Year!.Value.ToString(CultureInfo.InvariantCulture)}})
            } LIMIT 2
            """;
        var url = "https://query.wikidata.org/sparql?format=json&query=" + Uri.EscapeDataString(query);
        next = clock.GetUtcNow().UtcDateTime.AddSeconds(2);
        try
        {
            using var response = await http.GetAsync(url, token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var retry = response.Headers.RetryAfter;
                return Pause(retry?.Delta ?? retry?.Date - clock.GetUtcNow());
            }
            using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            var rows = data.RootElement.GetProperty("results").GetProperty("bindings");
            if (rows.GetArrayLength() == 0)
                return new NoMatch(Issue: MatchIssue.EmptySearch);
            if (rows.GetArrayLength() != 1)
                return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
            var row = rows[0];
            string Read(string field) => row.GetProperty(field).GetProperty("value").GetString() ?? "";
            var id = Read("kp");
            var imdb = Read("imdb");
            var original = Read("orig");
            if (Read("name") != title.Name || Read("year") != title.Year.Value.ToString(CultureInfo.InvariantCulture) ||
                !Regex.IsMatch(id, @"\A[1-9][0-9]{0,11}\z") || !Regex.IsMatch(imdb, @"\Att[0-9]{7,12}\z") ||
                string.IsNullOrWhiteSpace(original) || !MovieLookup.SafeName(original))
                return new NoMatch(Rejection.Conflict);
            var tmdb = row.TryGetProperty("tmdb", out _) ? Read("tmdb") : null;
            return new MovieTranslation(id, imdb, original, TmdbLookup.IsId(tmdb) ? tmdb : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
            or KeyNotFoundException or IOException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return Pause(null);
        }
    }

    private RetryLater Pause(TimeSpan? delay)
    {
        var wait = delay > TimeSpan.FromMinutes(5) ? delay.Value : TimeSpan.FromMinutes(5);
        var now = clock.GetUtcNow().UtcDateTime;
        next = wait > DateTime.MaxValue - now ? DateTime.MaxValue : now + wait;
        return new(wait, "Unavailable");
    }

    public void Dispose() => http.Dispose();
}
