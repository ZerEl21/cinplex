using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Sources;
using Microsoft.Extensions.DependencyInjection;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class MovieConnectionTests
{
    private const string Secret = "synthetic-only-private-token";
    private const string Pk = MovieLookup.PK;
    private const string Ku = MovieLookup.KU;

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Time;
    }

    private sealed class Api
    {
        internal readonly Clock Clock = new();
        internal readonly ConcurrentQueue<(string Name, string Path)> Requests = new();
        internal int Balance = 200;
        internal Func<Task<HttpResponseMessage>>? CheckUnofficial;
        internal Func<string, string, CancellationToken, Task<HttpResponseMessage>>? Answer;

        private sealed class Handler(Api api, string name) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                if (name == TranslationLookup.Source)
                {
                    Assert.AreEqual("https://query.wikidata.org/sparql", request.RequestUri!.GetLeftPart(UriPartial.Path));
                    Assert.AreEqual($"Cinplex/{ServerUpdates.Current} (https://github.com/ZerEl21/cinplex)",
                        request.Headers.UserAgent.ToString());
                    Assert.IsFalse(request.Headers.Contains("X-API-KEY"));
                    Assert.IsNull(request.Headers.Authorization);
                    var query = Uri.UnescapeDataString(request.RequestUri.Query);
                    api.Requests.Enqueue((name, query));
                    return api.Answer!(name, query, token);
                }
                var prefix = name == Pk ? "https://api.poiskkino.dev/v1.5/" : "https://kinopoiskapiunofficial.tech/api/v2.2/";
                var url = request.RequestUri!.AbsoluteUri;
                Assert.StartsWith(prefix, url);
                Assert.DoesNotContain(Secret, url);
                var path = Uri.UnescapeDataString(url[prefix.Length..]);
                var key = request.Headers.GetValues("X-API-KEY").Single();
                if (key != Secret + name && key != Secret + name + "-new")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                if (path == "token")
                    return Task.FromResult(Json(new { requestsLimit = 200, requestsRemaining = api.Balance, ttl = 7200 }));
                if (path == "films/301")
                    return api.CheckUnofficial?.Invoke() ?? Task.FromResult(Json(new { kinopoiskId = 301 }));
                api.Requests.Enqueue((name, path));
                return api.Answer?.Invoke(name, path, token) ?? Task.FromResult(AnswerMovie(name, path));
            }
        }

        internal MovieConnections Build(FolderStore folders) =>
            new(folders, name => new Handler(this, name), Clock, TimeSpan.Zero);
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static HttpResponseMessage AnswerMovie(string name, string path, bool description = true,
        string imdb = "tt0001234", bool russian = true)
    {
        var pk = name == Pk;
        var movie = new
        {
            id = 42,
            kinopoiskId = 42,
            type = pk ? "movie" : "FILM",
            name = russian ? "Маяк" : "The Lighthouse",
            names = new[] { new { name = "Маяк" } },
            nameRu = "Маяк",
            alternativeName = "The Lighthouse",
            nameOriginal = "The Lighthouse",
            year = 2019,
            externalId = new { imdb },
            imdbId = imdb,
            backdrop = new { url = "https://avatars.mds.yandex.net/get-ott/1234/abcde/1344x756" },
            shortDescription = description ? "Краткое описание <script> " + name : null,
            description = description ? "Полное описание" : null,
            logo = new { url = "https://image.tmdb.org/blocked" }
        };
        return path.Contains('?') ? Json(new { docs = new[] { movie }, items = new[] { movie } }) : Json(movie);
    }

    private static async Task Until(Func<bool> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!done())
            await Task.Delay(25, limit.Token);
    }

    private static async Task Connect(MovieProvider client) =>
        Assert.IsNull(await client.CheckAsync(Secret + client.Name, default));

    private static HttpResponseMessage Translation(string mode)
    {
        var binding = new
        {
            name = new { value = "Свет вдали" },
            year = new { value = "2019" },
            kp = new { value = mode == "id" ? "77" : "42" },
            imdb = new { value = mode == "imdb" ? "tt0999999" : "tt0001234" },
            orig = new { value = mode == "original" ? "A Different Film" : "The Lighthouse" }
        };
        return Json(new { results = new { bindings = mode == "tie" ? new[] { binding, binding } : new[] { binding } } });
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task TranslationAfterAllEnabledSearchesMustBeConfirmedAndSurviveRestart(bool primary, bool backup)
    {
        using var index = new Index();
        index.Add(1, "Свет.вдали.2019.1080p.x264-GRP.mkv");
        index.Scan(1);
        var original = index.Movie;
        var api = new Api
        {
            Answer = (name, path, _) => Task.FromResult(name == TranslationLookup.Source ? Translation("valid") :
                path.Contains('?') ? Json(new { docs = Array.Empty<object>(), items = Array.Empty<object>() }) :
                AnswerMovie(name, path))
        };
        using var services = api.Build(index.Store);
        Assert.IsNull(services.Translations.Revision);
        if (primary)
            await Connect(services.Primary);
        if (backup)
            await Connect(services.Backup);
        using var queue = new MetadataQueue(index.Store, () => { }, null, services);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Movies.Single().Credits?.Name != null);
            Assert.AreEqual("Маяк", index.Movie.Title.Name);
            Assert.AreEqual("The Lighthouse", index.Movie.Title.Alternate);
            Assert.AreEqual(original.Title.Id, index.Movie.Title.Id);
            Assert.AreEqual(original.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
            Assert.AreEqual("Свет вдали", index.Sql("SELECT name FROM title_names WHERE role = 'Display'"));
            var requests = api.Requests.ToArray();
            Assert.HasCount(primary && backup ? 4 : 3, requests);
            Assert.AreEqual(TranslationLookup.Source, requests[^2].Name);
            Assert.Contains("Свет вдали", requests[^2].Path);
            Assert.Contains("2019", requests[^2].Path);
            Assert.DoesNotContain("GRP", requests[^2].Path);
            Assert.DoesNotContain("1080p", requests[^2].Path);
            Assert.AreEqual(primary ? (Pk, "movie/42") : (Ku, "films/42"), requests[^1]);
            Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_links"));
            Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
        }
        finally { await queue.StopAsync(default); }
        index.Restart();
        using var again = api.Build(index.Store);
        var now = api.Clock.Time.UtcDateTime.AddHours(1);
        foreach (var client in new IMetadataProvider[] { again.Primary, again.Backup, again.Translations })
            if (client.Revision.HasValue)
                Assert.IsNull(new MetadataStore(index.Store, client.Name, again).Take(now, client.Revision.Value));
    }

    [TestMethod]
    [DataRow("tie")]
    [DataRow("id")]
    [DataRow("imdb")]
    [DataRow("original")]
    [DataRow("offline")]
    public async Task TranslationAloneCannotPublish(string mode)
    {
        using var index = new Index();
        index.Add(1, "Свет.вдали.2019.mkv");
        index.Scan(1);
        var api = new Api
        {
            Answer = (name, path, _) => Task.FromResult(name == TranslationLookup.Source ?
                mode == "offline" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Translation(mode) :
                path.Contains('?') ? Json(new { docs = Array.Empty<object>() }) : AnswerMovie(name, path))
        };
        using var services = api.Build(index.Store);
        await Connect(services.Primary);
        using var queue = new MetadataQueue(index.Store, () => { }, null, services);
        await queue.StartAsync(default);
        try
        {
            var expected = mode switch { "tie" => "Ambiguous", "offline" => "Unavailable", _ => "Conflict" };
            await Until(() => index.Sql($"SELECT 1 FROM metadata_jobs WHERE reason = '{expected}'") is 1L);
            Assert.IsNull(index.Movie.Title.Credits?.Name);
            Assert.AreEqual("Свет вдали", index.Movie.Title.Name);
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_links"));
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
            Assert.AreEqual(mode is "tie" or "offline" ? 2 : 3, api.Requests.Count);
            Assert.IsNull(services.Primary.Info.Problem);
        }
        finally { await queue.StopAsync(default); }
    }

    [TestMethod]
    public async Task TranslationCanBeDisabledAndLateResponsesAreDiscarded()
    {
        using var index = new Index();
        index.Add(1, "Свет.вдали.2019.mkv");
        index.Scan(1);
        var api = new Api();
        using var services = api.Build(index.Store);
        await Connect(services.Primary);
        var primary = new MetadataStore(index.Store, Pk, services);
        var lookup = new MetadataStore(index.Store, TranslationLookup.Source, services);
        var now = DateTime.UtcNow;
        primary.Reconcile(default);
        Assert.IsNull(lookup.Take(now, 1));
        var job = primary.Take(now, 1)!;
        Assert.IsTrue(primary.Complete(job, new NoMatch(), now, services.Primary));
        var waiting = lookup.Take(now, 1)!;
        services.Translations.SetEnabled(false);
        using var reopened = api.Build(index.Store);
        Assert.IsFalse(reopened.Translations.Enabled);
        services.Translations.SetEnabled(true);
        Assert.IsFalse(lookup.Complete(waiting, new MovieTranslation("42", "tt0001234", "The Lighthouse"),
            now, services.Translations));
        Assert.IsNull(index.Movie.Title.Credits?.Name);
        Assert.IsEmpty(api.Requests);
    }

    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, false)]
    [DataRow(true, true, true)]
    public async Task MoviesDoNotFetchMissingPlotForEitherRoot(bool primary, bool backup, bool gap)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.1080p.x264-GRP.mkv");
        index.Add(1, "Маяк.2019-трейлер.mkv");
        index.Add(1, "Орбита.S01E01.mkv");
        index.Add(1, "Дюна.mkv");
        index.Add(2, "Маяк.2019.Directors.Cut.mkv");
        index.Scan(2);
        index.Scan(1);
        var original = index.Movie;
        var api = new Api
        {
            Answer = (name, path, _) => Task.FromResult(AnswerMovie(name, path, !gap || name != Pk))
        };
        using var services = api.Build(index.Store);
        if (primary)
        {
            await Connect(services.Primary);
        }
        if (backup)
            await Connect(services.Backup);
        // Запрос films/42 за изображениями не относится к заполнению полей карточки.
        using var queue = new MetadataQueue(index.Store, () => { }, null, services, loadArtwork: false);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Movies.Single().Credits?.Name != null);
            var card = index.Movie;
            Assert.AreEqual(original.Title.Id, card.Title.Id);
            Assert.AreEqual(2, card.Title.Variants);
            Assert.AreEqual("The Lighthouse", card.Title.Alternate);
            Assert.AreEqual(primary ? Pk : Ku, card.Title.Credits?.Name);
            Assert.AreEqual(0L, index.Sql("SELECT count(description) FROM metadata_snapshots"));
            CollectionAssert.AreEqual(original.Sources.Select(s => s.Variant).ToArray(),
                card.Sources.Select(s => s.Variant).ToArray());
            Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_jobs j JOIN titles t ON t.id=j.title_id WHERE t.kind='Series'"));
            index.Scan(1);
            index.Scan(2);
            index.Add(1, "Маяк.2019.Extended.Cut.mkv");
            index.Scan(1);
            await Until(() => index.Movie.Title.Credits?.Name != null && index.Movie.Title.Variants == 3);
            await Task.Delay(150);
            var requests = api.Requests.ToArray();
            Assert.HasCount(2, requests);
            Assert.AreEqual(primary ? (Pk, "movie/search?query=Маяк&limit=50") :
                (Ku, "films?keyword=Маяк&type=FILM&yearFrom=2019&yearTo=2019"), requests[0]);
            Assert.AreEqual(primary ? (Pk, "movie/42") : (Ku, "films/42"), requests[1]);
            Assert.AreEqual(primary ? 198 : 0, services.Primary.Info.Remaining);
            if (primary)
                Assert.AreEqual("https://avatars.mds.yandex.net/get-ott/1234/abcde/1344x756",
                    new MetadataStore(index.Store, Pk).Snapshot(card.Title.Id, DateTime.UtcNow)!.Fields.Backdrop);
            if (backup)
                Assert.AreEqual(primary ? 499 : 497, services.Backup.Info.Remaining);
        }
        finally { await queue.StopAsync(default); }
    }

    [TestMethod]
    [DataRow("unauthorized")]
    [DataRow("empty")]
    [DataRow("timeout")]
    [DataRow("mismatch")]
    public async Task FallbackDoesNotOverrideVerifiedMovie(string mode)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var api = new Api
        {
            Answer = (name, path, _) => Task.FromResult(name != Pk ?
                AnswerMovie(name, path, imdb: mode == "mismatch" ? "tt0999999" : "tt0001234") : mode switch
                {
                    "unauthorized" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                    "timeout" => throw new HttpRequestException(Secret),
                    "empty" => Json(new { docs = Array.Empty<object>() }),
                    _ => AnswerMovie(name, path, russian: false)
                })
        };
        using var services = api.Build(index.Store);
        await Connect(services.Primary);
        await Connect(services.Backup);
        using var queue = new MetadataQueue(index.Store, () => { }, null, services);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT status FROM metadata_jobs WHERE provider='unofficial'") is "Ready" or "NoMatch");
            Assert.HasCount(3, api.Requests);
            if (mode == "mismatch")
            {
                Assert.IsNull(index.Movie.Title.Credits?.Name);
                Assert.AreEqual("Conflict", index.Sql("SELECT reason FROM metadata_jobs WHERE provider='unofficial'"));
            }
            else
                Assert.AreEqual(Ku, index.Movie.Title.Credits?.Name);
            if (mode is "unauthorized" or "timeout")
            {
                index.Add(2, "Море.2021.mkv");
                index.Scan(2);
                await Until(() => api.Requests.Count >= 4);
                Assert.AreEqual(1, api.Requests.Count(r => r.Name == Pk));
                Assert.AreEqual(mode == "timeout" ? Problem.Offline : Problem.Key, services.Primary.Info.Problem);
            }
        }
        finally { await queue.StopAsync(default); }
    }

    [TestMethod]
    [DataRow(401, "", "Key")]
    [DataRow(403, "исчерпан суточный лимит", "Daily")]
    [DataRow(403, "доступ запрещён", "Forbidden")]
    [DataRow(402, "превышен общий лимит", "Total")]
    [DataRow(402, "превышен дневной лимит", "Daily")]
    [DataRow(402, "", "Limit")]
    [DataRow(429, "", "Rate")]
    [DataRow(503, "", "Offline")]
    [DataRow(302, "", "InvalidResponse")]
    [DataRow(200, "<html>error</html>", "InvalidResponse")]
    public async Task FailurePausesOneConnectionAcrossRestart(int status, string message, string reason)
    {
        using var index = new Index();
        var api = new Api
        {
            Answer = (_, _, _) =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(message) };
                response.Headers.RetryAfter = new(TimeSpan.FromMinutes(5));
                response.Headers.Location = new Uri("https://example.invalid/");
                return Task.FromResult(response);
            }
        };
        var name = status == 402 ? Ku : Pk;
        using var services = api.Build(index.Store);
        var client = services.Find(name)!;
        await Connect(client);
        var request = new MetadataRequest(new("Movie", "Маяк", null, 2019, []), null, null, null,
            Configuration: client.Revision!.Value);
        var result = await client.FetchAsync(request, default);
        Assert.AreEqual(reason, ((RetryLater)result).Reason);
        Assert.AreEqual(0, client.Availability);
        index.Restart();
        using var again = api.Build(index.Store);
        Assert.AreEqual(client.Info, again.Find(name)!.Info);
        if (status == 429)
        {
            api.Clock.Time = api.Clock.Time.AddMinutes(4);
            Assert.AreEqual(0, again.Primary.Availability);
            api.Clock.Time = api.Clock.Time.AddMinutes(2);
            Assert.AreEqual(2, again.Primary.Availability);
        }
        Assert.HasCount(1, api.Requests);
    }

    [TestMethod]
    public async Task DailyLimitSurvivesRestartAndRetriesTheSameJobAfter24Hours()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var movie = index.Movie;
        var api = new Api
        {
            Answer = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.PaymentRequired)
            {
                Content = new StringContent("Превышен дневной лимит")
            })
        };
        var start = api.Clock.Time;
        using (var services = api.Build(index.Store))
        {
            var client = services.Backup;
            await Connect(client);
            var store = new MetadataStore(index.Store, Ku, services);
            store.Reconcile(default);
            var job = store.Take(start.UtcDateTime, client.Revision!.Value)!;
            var failure = await client.FetchAsync(job.Request, default);
            Assert.AreEqual("Daily", ((RetryLater)failure).Reason);
            Assert.IsTrue(store.Complete(job, failure, start.UtcDateTime, client));
            Assert.AreEqual(start.UtcDateTime.AddDays(1), client.Info.Resume);
        }

        index.Restart();
        api.Answer = null;
        using var again = api.Build(index.Store);
        var backup = again.Backup;
        var jobs = new MetadataStore(index.Store, Ku, again);
        var revision = backup.Revision!.Value;
        api.Clock.Time = start.AddDays(1).AddTicks(-1);
        Assert.IsNull(jobs.Take(api.Clock.Time.UtcDateTime, revision, movie.Title.Id));
        Assert.HasCount(1, api.Requests);
        Assert.IsNull(index.Movie.Title.Credits?.Name);

        api.Clock.Time = start.AddDays(1);
        var now = api.Clock.Time.UtcDateTime;
        var retry = jobs.Take(now, revision)!;
        Assert.AreEqual(movie.Title.Id, retry.Title);
        var result = await backup.FetchAsync(retry.Request, default);
        Assert.IsTrue(jobs.Complete(retry, result, now, backup));
        Assert.IsNotNull(index.Movie.Title.Credits?.Name);
        Assert.AreEqual(movie.Sources.Single().Variant, index.Movie.Sources.Single().Variant);
        Assert.AreEqual(498, backup.Info.Remaining);
        Assert.HasCount(3, api.Requests);
        Assert.IsNull(jobs.Take(now, revision));
    }

    [TestMethod]
    public async Task DailyReserveGoesToAnOpenMovieAndRestartsWithoutFreshSearch()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var title = index.Movie.Title.Id;
        var api = new Api { Balance = 20 };
        using var services = api.Build(index.Store);
        var store = new MetadataStore(index.Store, Pk, services);
        store.Reconcile(default);
        await Connect(services.Primary);
        long after = 0;
        Assert.AreEqual(1, store.Backfill(ref after, default));
        var now = api.Clock.Time.UtcDateTime;
        Assert.IsNull(store.Take(now, 1));
        var job = store.Take(now, 1, title)!;
        var result = await services.Primary.FetchAsync(job.Request, default);
        Assert.IsTrue(store.Complete(job, result, now, services.Primary));
        Assert.AreEqual(18, services.Primary.Info.Remaining);
        index.Restart();
        using var again = api.Build(index.Store);
        Assert.AreEqual(18, again.Primary.Info.Remaining);
        api.Clock.Time = api.Clock.Time.AddHours(3);
        Assert.AreEqual(200, again.Primary.Info.Remaining);
        Assert.IsNull(new MetadataStore(index.Store, Pk, again).Take(api.Clock.Time.UtcDateTime, 1, title));
        Assert.HasCount(2, api.Requests);
    }

    [TestMethod]
    public async Task ReenabledKeyRejectsOldAnswerAndDoesNotAffectSecondConnection()
    {
        using var index = new Index();
        var api = new Api();
        using var services = api.Build(index.Store);
        await Connect(services.Primary);
        await Connect(services.Backup);
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var store = new MetadataStore(index.Store, Pk, services);
        store.Reconcile(default);
        var now = api.Clock.Time.UtcDateTime;
        var job = store.Take(now, 1)!;
        var result = await services.Primary.FetchAsync(job.Request, default);
        var backup = services.Backup.Info;
        services.Primary.Toggle(false);
        services.Primary.Toggle(true);
        Assert.IsFalse(store.Complete(job, result, now, services.Primary));
        Assert.IsNull(index.Movie.Title.Credits?.Name);
        Assert.AreEqual(backup, services.Backup.Info);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_snapshots"));
    }

    [TestMethod]
    public async Task UnofficialCheckDistinguishesTimeoutFromRejectedKeyWithoutReplacingCredentials()
    {
        using var index = new Index();
        var api = new Api();
        using var services = api.Build(index.Store);
        var provider = services.Backup;
        var key = Secret + Ku;
        api.CheckUnofficial = () => throw new TaskCanceledException();
        Assert.AreEqual(Problem.Timeout, await provider.CheckAsync(key, default));
        Assert.IsFalse(provider.Info.Saved);
        api.CheckUnofficial = null;
        await Connect(provider);
        var original = provider.Info;
        foreach (var (status, problem) in new[]
        {
            (HttpStatusCode.GatewayTimeout, Problem.Timeout),
            (HttpStatusCode.BadGateway, Problem.ServiceUnavailable),
            (HttpStatusCode.Unauthorized, Problem.Key)
        })
        {
            api.CheckUnofficial = () => Task.FromResult(new HttpResponseMessage(status));
            Assert.AreEqual(problem, await provider.CheckAsync(key + "-new", default));
            Assert.AreEqual(original, provider.Info);
            Assert.AreEqual(key, provider.ReadKeyForPanel());
        }
        api.CheckUnofficial = () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
        Assert.AreEqual(Problem.Timeout, await provider.CheckAsync(null, default));
        Assert.AreEqual(Problem.Offline, provider.Info.Problem);
    }

    [TestMethod]
    public async Task LocalFormsProtectSecretsAndPreserveSettingsAcrossRestarts()
    {
        using var index = new Index();
        var api = new Api();
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null), connections: api.Build);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var settings = app.Services.GetRequiredService<MovieConnections>();
            var html = await client.GetStringAsync("/settings/metadata");
            Assert.Contains("ПоискКино", WebUtility.HtmlDecode(html));
            Assert.Contains("Kinopoisk API Unofficial", html);
            Assert.DoesNotContain("type=\"password\"", html);
            Assert.DoesNotContain("new-password", html);
            Assert.AreEqual(3, Regex.Matches(html, """<input type="text" class="provider-key"[^>]+autocomplete="off" """).Count);
            var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            Assert.IsNotEmpty(token);
            async Task<string> Post(string name, string action, string? key = null)
            {
                var form = new Dictionary<string, string> { ["provider"] = name, ["action"] = action, ["__RequestVerificationToken"] = token };
                if (key != null)
                    form.Add("key", key);
                using var response = await client.PostAsync("/settings/metadata", new FormUrlEncodedContent(form));
                response.EnsureSuccessStatusCode();
                var result = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
                Assert.DoesNotContain(Secret, result);
                return result;
            }
            using var denied = await client.PostAsync("/settings/metadata", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["provider"] = Pk, ["action"] = "save", ["key"] = Secret + Pk }));
            Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.IsFalse(settings.Primary.Info.Saved);
            Assert.Contains("Другие переводы названий", await Post(TranslationLookup.Source, "disable"));
            Assert.IsFalse(settings.Translations.Enabled);
            await Post(TranslationLookup.Source, "enable");
            Assert.IsTrue(settings.Translations.Enabled);
            var checks = 0;
            api.CheckUnofficial = () =>
            {
                checks++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
            };
            Assert.Contains("Настройки сохранены", await Post(Ku, "save", Secret + Ku));
            Assert.AreEqual(0, checks);
            Assert.AreEqual(Secret + Ku, settings.Backup.ReadKeyForPanel());
            Assert.Contains("не ответил вовремя", await Post(Ku, "check"));
            Assert.AreEqual(1, checks);
            Assert.AreEqual(Secret + Ku, settings.Backup.ReadKeyForPanel());
            api.CheckUnofficial = null;
            Assert.Contains("Проверка пройдена", await Post(Ku, "check"));
            var remaining = settings.Backup.Info.Remaining;
            await Post(Ku, "save", Secret + Ku);
            Assert.AreEqual(remaining, settings.Backup.Info.Remaining);
            await Post(Pk, "save", Secret + Pk);
            await Until(() => settings.Primary.Info.Allowance == 200);
            var version = settings.Primary.Revision;
            Assert.Contains("без пробелов", await Post(Pk, "save", "bad key"));
            Assert.AreEqual(version, settings.Primary.Revision);
            Assert.AreEqual(Secret + Pk, settings.Primary.ReadKeyForPanel());
            await Post(Pk, "save", Secret + Pk + "-new");
            Assert.AreNotEqual(version, settings.Primary.Revision);
            await Until(() => settings.Primary.Info.Allowance == 200);
            await Post(Pk, "disable");
            Assert.IsNull(settings.Primary.Revision);
            Assert.IsTrue(settings.Primary.Info.Saved);
            Assert.IsTrue(settings.Backup.Info.Enabled);
            await Post(Pk, "enable");
            Assert.AreNotEqual(version, settings.Primary.Revision);
            await Post(Ku, "remove");
            Assert.IsFalse(settings.Backup.Info.Saved);
            Assert.IsTrue(settings.Primary.Info.Enabled);
            Assert.IsInstanceOfType<byte[]>(index.Sql("SELECT secret FROM metadata_connections WHERE provider='poiskkino'"));
            Assert.AreEqual(0L, index.Sql($"SELECT count(*) FROM metadata_connections WHERE instr(CAST(secret AS TEXT),'{Secret}') > 0"));
            index.Add(1, "Маяк.2019.mkv");
            app.Services.GetRequiredService<ScanQueue>().Schedule(1);
            await Until(() => index.Movies.SingleOrDefault()?.Credits?.Name != null);
            var card = await client.GetStringAsync("/movies/" + index.Movie.Title.Id);
            Assert.DoesNotContain("&lt;script&gt;", card);
            Assert.DoesNotContain("description", await client.GetStringAsync("/api/v1/movies/" + index.Movie.Title.Id));
            Assert.DoesNotContain(Secret, card);
            Assert.DoesNotContain("image.tmdb.org", card);
            Assert.DoesNotContain("yandex.net", card);
            Assert.DoesNotContain("Фильмы с описанием", WebUtility.HtmlDecode(await client.GetStringAsync("/settings/metadata")));
        }
        finally { await app.StopAsync(); }

        index.Restart();
        using var reopened = api.Build(index.Store);
        Assert.IsFalse(reopened.Backup.Info.Saved);
        Assert.IsTrue(reopened.Primary.Info.Enabled);
        Assert.AreEqual(198, reopened.Primary.Info.Remaining);
        Assert.IsNull(await reopened.Primary.CheckAsync(null, default));
        Assert.IsNotNull(index.Movie.Title.Credits?.Name);
        Assert.AreEqual(2, api.Requests.Count);
    }
}
