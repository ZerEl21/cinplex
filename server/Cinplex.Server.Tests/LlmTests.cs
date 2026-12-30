using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Sources;
using Microsoft.Extensions.DependencyInjection;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    private const string ModelKey = "synthetic-llm-secret";
    private const string Root = "https://api.example.org/prefix/ai/v1/";
    private const string Unknown = """{"action":"unknown","kind":null,"id":null}""";
    private const string Choose = """{"action":"match","kind":"Movie","id":"80"}""";
    private const string ChooseSeries = """{"action":"match","kind":"Series","id":"80"}""";
    private const string Correct = """{"action":"search","id":null,"query":"The Lighthouse"}""";

    private static object ToolCall(bool chat, string name, object args, string callId = "tool_1", bool web = false)
    {
        var arguments = JsonSerializer.Serialize(args);
        if (chat)
        {
            var message = new
            {
                role = "assistant",
                content = (string?)null,
                tool_calls = new[] { new { id = callId, type = "function", function = new { name, arguments } } }
            };
            return new { choices = new[] { new { finish_reason = "tool_calls", message } } };
        }
        var output = new List<object> { new { type = "reasoning", encrypted_content = "synthetic" } };
        if (web)
            output.Add(new { type = "web_search_call", status = "completed", id = "ws_test" });
        output.Add(new { type = "function_call", status = "completed", call_id = callId, name, arguments });
        return new { status = "completed", output };
    }

    private sealed class ModelHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    private static object Envelope(string answer, bool chat) => chat ? new
    {
        choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = answer } } }
    } : new
    {
        status = "completed",
        output = new object[]
        {
            new { type = "reasoning" },
            new { type = "message", status = "completed", role = "assistant",
                content = new[] { new { type = "output_text", text = answer } } }
        }
    };

    private sealed class ModelApi
    {
        internal readonly ConcurrentQueue<(string Url, string? Authorization, string Input)> Calls = new();
        internal readonly ConcurrentQueue<string> Searches = new();
        internal string Reply = Unknown;
        internal Func<string, object> Catalog = path => path.Contains("/search/")
            ? TvSearch(YearlessDetails()) : YearlessDetails();
        internal Func<CancellationToken, Task<HttpResponseMessage>>? Override;

        internal MovieConnections Build(FolderStore store) => new(store, name => new ModelHandler(async (message, token) =>
        {
            var url = message.RequestUri!.AbsoluteUri;
            if (name == LlmConnection.Source)
            {
                var body = await message.Content!.ReadAsStringAsync(token);
                Calls.Enqueue((url, message.Headers.Authorization?.ToString(), body));
                return Override == null ? Json(Envelope(Reply, url.EndsWith("chat/completions"))) : await Override(token);
            }
            if (name != Tm || message.Headers.Authorization?.Parameter != Key)
                return new(HttpStatusCode.Forbidden);
            Searches.Enqueue(Uri.UnescapeDataString(url));
            return Json(Catalog(Uri.UnescapeDataString(url)));
        }), interval: TimeSpan.Zero);

        internal static void Connect(MovieConnections clients, bool chat = false, int limit = 100, bool web = true)
        {
            Assert.IsNull(clients.Tmdb.SaveSettings(Key, Api, Images));
            Assert.IsNull(clients.Llm.SaveSettings(ModelKey, Root, "test-model", chat ? "chat" : "responses", limit, web));
            Assert.IsTrue(clients.Llm.SetTask("recognition", true));
        }
    }

    private static void AddFilm(Index index, string name = "The.Lighthous.2019.1080p.mkv")
    {
        index.Add(1, name);
        var file = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        Assert.IsTrue(index.Library.TrySaveVideo(1, file, new(FfprobeTests.Parse()) { Metadata = null }, default));
    }

    private static MetadataJob Miss(MetadataStore store, MovieConnections clients, MetadataResult? miss = null)
    {
        store.Reconcile(default);
        var now = DateTime.UtcNow;
        var job = store.Take(now, clients.Tmdb.Revision!.Value)!;
        Assert.IsNotNull(job);
        Assert.IsTrue(store.Complete(job, miss ?? new NoMatch(Issue: MatchIssue.Name), now, clients.Tmdb));
        return job;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LlmPanelRequiresExplicitActivationAndUsesOnlyTheSavedRoute(bool chat)
    {
        using var index = new Index();
        var api = new ModelApi();
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null), connections: api.Build);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string page = "/settings/metadata";
            var html = WebUtility.HtmlDecode(await client.GetStringAsync(page));
            Assert.Contains("Языковая модель", html);
            Assert.Contains("Поиск в интернете", html);
            Assert.Contains("Помогать распознавать фильмы и сериалы", html);
            Assert.Contains("Улучшать выбор фонов и логотипов", html);
            Assert.Contains("Уровень рассуждений для фонов и логотипов", html);
            Assert.Contains("На распознавание фильмов и сериалов эта настройка не влияет", html);
            Assert.Contains("""value="xhigh" selected""", html);
            var tasks = Regex.Matches(html, """<button[^>]*role="switch"[^>]*>""");
            Assert.HasCount(2, tasks);
            foreach (Match toggle in tasks)
            {
                Assert.Contains("aria-checked=\"false\"", toggle.Value);
                Assert.Contains("disabled", toggle.Value);
                Assert.DoesNotContain("data-confirm", toggle.Value);
            }
            Assert.Contains("gpt-6-luna", html);
            Assert.Contains("value=\"100\"", html);
            var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            var settings = app.Services.GetRequiredService<MovieConnections>().Llm;
            Assert.IsNull(settings.Revision);
            async Task<string> Post(string action, string? key = null, string address = Root, string effort = "xhigh")
            {
                var form = new Dictionary<string, string>
                {
                    ["provider"] = "llm",
                    ["action"] = action,
                    ["__RequestVerificationToken"] = token,
                    ["address"] = address,
                    ["protocol"] = chat ? "chat" : "responses",
                    ["limit"] = "2",
                    ["web"] = "true",
                    ["model"] = "some-model",
                    ["effort"] = effort
                };
                if (key != null)
                    form.Add("key", key);
                using var result = await client.PostAsync(page, new FormUrlEncodedContent(form));
                result.EnsureSuccessStatusCode();
                var text = WebUtility.HtmlDecode(await result.Content.ReadAsStringAsync());
                if (action != "show")
                    Assert.DoesNotContain(ModelKey, text);
                return text;
            }
            var saved = await Post("save", ModelKey);
            Assert.Contains("Обе задачи выключены", saved);
            var block = Regex.Match(saved, """id="provider-llm".*?</details>""", RegexOptions.Singleline).Value;
            Assert.Contains("recognition-on", block);
            Assert.DoesNotContain("value=\"enable\"", block);
            Assert.IsNull(settings.Revision);
            Assert.AreEqual(!chat, settings.Info.Web);
            Assert.AreEqual(ModelKey, await Post("show"));
            await Post("recognition-on");
            await Post("artwork-on");
            var oldRecognition = settings.Revision;
            var oldArtwork = settings.ArtworkRevision;
            const string other = "https://elsewhere.example.org/v1/";
            await Post("save", address: other);
            Assert.AreEqual(other, settings.Info.Address);
            Assert.IsTrue(settings.Info is { Enabled: true, Recognition: true, Artwork: true });
            Assert.AreNotEqual(oldRecognition, settings.Revision);
            Assert.AreNotEqual(oldArtwork, settings.ArtworkRevision);
            Assert.AreEqual(ModelKey, await Post("show"));
            await Post("recognition-off");
            var beforeKeyChange = settings.ArtworkRevision;
            await Post("save", "replacement", other);
            Assert.AreEqual(other, settings.Info.Address);
            Assert.IsTrue(settings.Info is { Recognition: false, Artwork: true });
            Assert.AreNotEqual(beforeKeyChange, settings.ArtworkRevision);
            Assert.AreEqual("replacement", await Post("show"));
            await Post("recognition-on");
            await Post("artwork-off");
            await Post("save", ModelKey);
            Assert.IsTrue(settings.Info is { Recognition: true, Artwork: false });
            await Post("recognition-off");
            await Post("save", ModelKey);
            Assert.IsFalse(settings.Info.Enabled);
            Assert.Contains("HTTPS", await Post("save", ModelKey, "http://example.org/v1"));
            Assert.IsEmpty(api.Calls);
            Assert.Contains("Проверка пройдена", await Post("check"));
            Assert.IsNull(settings.Revision);
            var request = api.Calls.Single();
            Assert.AreEqual(Root + (chat ? "chat/completions" : "responses"), request.Url);
            Assert.AreEqual("Bearer " + ModelKey, request.Authorization);
            using var json = JsonDocument.Parse(request.Input);
            var body = json.RootElement;
            Assert.IsFalse(body.TryGetProperty("tools", out _));
            Assert.AreEqual("some-model", body.GetProperty("model").GetString());
            if (chat)
            {
                var sample = body.GetProperty("messages")[1].GetProperty("content").GetString()!;
                Assert.Contains(LlmProtocol.Sample, sample);
                Assert.Contains("test=true", sample);
                Assert.AreEqual("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
            }
            else
            {
                Assert.AreEqual(LlmProtocol.Sample, body.GetProperty("input").GetString());
                Assert.IsFalse(body.GetProperty("store").GetBoolean());
                Assert.IsTrue(body.GetProperty("text").GetProperty("format").GetProperty("strict").GetBoolean());
            }
            Assert.Contains("Распознавание включено", await Post("recognition-on"));
            Assert.AreEqual(1, settings.Info.Requests);
            Assert.IsTrue(settings.Info.Enabled);
            Assert.AreEqual(0L, index.Sql($"SELECT count(*) FROM metadata_connections WHERE instr(CAST(secret AS TEXT),'{ModelKey}') > 0 OR instr(CAST(secret AS TEXT),'{Root}') > 0"));
            var recognitionRevision = settings.Revision;
            await Post("artwork-on");
            Assert.IsTrue(settings.Info.Recognition);
            Assert.IsTrue(settings.Info.Artwork);
            Assert.AreEqual(recognitionRevision, settings.Revision);
            var artRevision = settings.ArtworkRevision;
            await Post("recognition-off");
            Assert.AreEqual(artRevision, settings.ArtworkRevision);
            Assert.IsNull(settings.Revision);
            Assert.IsTrue(settings.ArtworkAvailable);
            await Post("artwork-off");
            Assert.IsFalse(settings.Info.Enabled);
            Assert.IsTrue(settings.Info.Saved);
            Assert.IsNull(settings.ArtworkRevision);
            await Post("artwork-on");
            await Post("save", effort: "medium");
            Assert.IsNotNull(settings.ArtworkRevision);
            Assert.IsFalse(settings.Available);
            Assert.IsTrue(settings.ArtworkAvailable);
            Assert.AreEqual(1, settings.Info.Requests);
            Assert.HasCount(1, api.Calls);
        }
        finally { await app.StopAsync(); }

        index.Restart();
        using var reopened = api.Build(index.Store);
        Assert.AreEqual(Root, reopened.Llm.Info.Address);
        Assert.IsFalse(reopened.Llm.Info.Recognition);
        Assert.IsTrue(reopened.Llm.Info.Artwork);
        Assert.AreEqual("medium", reopened.Llm.Info.Effort);
        Assert.AreEqual(!chat, reopened.Llm.Info.Web);
        Assert.AreEqual(1, reopened.Llm.Info.Requests);
        Assert.AreEqual(ModelKey, reopened.Llm.ReadKeyForPanel());
        Assert.IsNull(await reopened.Llm.CheckAsync(default));
        Assert.AreEqual(Problem.Daily, await reopened.Llm.CheckAsync(default));
        Assert.HasCount(2, api.Calls);
        reopened.Llm.Remove();
        Assert.IsNull(reopened.Llm.ReadKeyForPanel());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LlmQueueCorrectsMovieOnceAndNeverRechecksConfirmedMatches(bool noYear)
    {
        using var index = new Index();
        AddFilm(index, noYear ? "The.Lighthous.mkv" : "The.Lighthous.2019.1080p.mkv");
        var api = new ModelApi { Reply = Choose };
        if (noYear)
        {
            api.Catalog = path => path.Contains("query=The Lighthous&") ? TvSearch() :
                path.Contains("/search/") ? TvSearch(YearlessDetails()) : YearlessDetails();
            api.Override = _ => Task.FromResult(Json(api.Calls.Count == 1
                ? ToolCall(false, "search_movies", new { query = "The Lighthouse", year = (int?)null, page = 1 })
                : Envelope(Choose, false)));
        }
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients);
        var store = new MetadataStore(index.Store, Tm, clients);
        using var queue = new MetadataQueue(index.Store, () => { }, null, clients, loadArtwork: false);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT count(*) FROM metadata_jobs WHERE llm_outcome IS NOT NULL AND status <> 'Running'") is 1L);
            Assert.AreEqual("Matched", index.Sql("SELECT llm_outcome FROM metadata_jobs WHERE provider='tmdb' AND kind='Title'"));
            Assert.AreEqual("80", store.Snapshot(index.Movie.Title.Id, DateTime.UtcNow)!.Fields.Id.Value);
            var call = api.Calls.First();
            using var json = JsonDocument.Parse(call.Input);
            var input = json.RootElement.GetProperty("input").GetString()!;
            Assert.Contains("The Lighthous", input);
            Assert.Contains(@"""minutes"":105", input);
            Assert.Contains(".mkv", input);
            foreach (var secret in new[] { index.Root(1), Key, ModelKey, Api, "Описание фильма" })
                Assert.DoesNotContain(secret, input);
            Assert.IsTrue(api.Searches.All(s => s.StartsWith(Api) && !s.Contains(ModelKey)));
            index.Scan(1);
            Assert.IsTrue(store.RequestRefresh());
            await Until(() => store.Progress() is { Pending: 0, Updated: 1 });
            Assert.AreEqual("Matched", index.Sql("SELECT llm_outcome FROM metadata_jobs WHERE provider='tmdb' AND kind='Title'"));
            Assert.IsNull(store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value, assistance: true));
            Assert.HasCount(noYear ? 2 : 1, api.Calls);
        }
        finally { await queue.StopAsync(default); }
    }

    [TestMethod]
    [DataRow("unknown")]
    [DataRow("other")]
    [DataRow("wrongId")]
    [DataRow("type")]
    [DataRow("sequel")]
    [DataRow("expired")]
    [DataRow("year")]
    [DataRow("outage")]
    [DataRow("missing")]
    [DataRow("changed")]
    [DataRow("removed")]
    public async Task LlmNeverPublishesUnverifiedOrObsoleteAnswers(string mode)
    {
        using var index = new Index();
        AddFilm(index, mode == "sequel" ? "The.Lighthous.2.2019.mkv" : "The.Lighthous.2019.mkv");
        var api = new ModelApi
        {
            Reply = mode switch
            {
                "other" => Unknown.Replace("unknown", "other"),
                "unknown" => Unknown,
                "wrongId" => Choose.Replace("80", "99"),
                "type" => ChooseSeries,
                _ => Choose
            }
        };
        if (mode == "outage")
            api.Override = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        if (mode == "sequel")
            api.Catalog = path => path.Contains("/search/") ? TvSearch(YearlessDetails(original: "The Lighthouse 3")) :
                YearlessDetails(original: "The Lighthouse 3");
        if (mode == "year")
            api.Catalog = path => path.Contains("/search/") ? TvSearch(YearlessDetails()) :
                YearlessDetails(year: path.Contains("movie/80") ? 2017 : 2019);
        if (mode == "missing")
            api.Catalog = _ => TvSearch();
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients);
        var store = new MetadataStore(index.Store, Tm, clients);
        var first = Miss(store, clients);
        var job = store.Take(DateTime.UtcNow, first.Configuration, assistance: true)!;
        Assert.IsNotNull(job);
        var result = await clients.Tmdb.AssistAsync(job.Request, clients.Llm, default);
        if (mode == "expired")
        {
            clients.Llm.SetTask("recognition", false);
            clients.Llm.SetTask("recognition", true);
        }
        if (mode == "changed")
            Assert.IsTrue(store.RequestRefresh());
        if (mode == "removed")
            clients.Tmdb.Toggle(false, true);
        var outdated = mode is "expired" or "changed" or "removed";
        Assert.AreEqual(!outdated, store.Complete(job, result, DateTime.UtcNow, clients.Tmdb));
        Assert.IsNull(store.Snapshot(job.Title, DateTime.UtcNow));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM metadata_links"));
        Assert.AreEqual(mode == "year" ? 0 : 1, api.Calls.Count);
        if (!outdated)
        {
            Assert.IsNull(store.Take(DateTime.UtcNow, first.Configuration, assistance: true));
            Assert.AreEqual("Name", index.Sql("SELECT match_issue FROM metadata_jobs WHERE provider='tmdb'"));
        }
        if (mode == "outage")
        {
            Assert.AreEqual(Problem.Rate, clients.Llm.Info.Problem);
            Assert.IsNull(clients.Tmdb.Info.Problem);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LlmCanInspectSeasonsButOnlySelectsTheSeries(bool tie)
    {
        using var index = new Index();
        index.Add(1, "Orbit.S01E01.Рассвет.mkv");
        index.Add(1, "Orbit.S01E02.Встреча.mkv");
        index.Scan(1);
        var local = index.Show;
        var api = new ModelApi
        {
            Catalog = path => path.Contains("/search/tv?") ? TvSearch(Tv(), Tv(81, 2004)) :
                path.Contains("/81/season/") ? new
                {
                    season_number = 1,
                    episodes = new[]
                    {
                        new { id = 901, show_id = 81, season_number = 1, episode_number = 1, name = tie ? "Рассвет" : "Шторм" },
                        new { id = 902, show_id = 81, season_number = 1, episode_number = 2, name = tie ? "Встреча" : "Снег" }
                    }
                } : path.Contains("/season/") ? TvSeason(1) : path.Contains("/81?") ? Tv(81, 2004) : Tv()
        };
        api.Override = _ => Task.FromResult(Json(api.Calls.Count switch
        {
            1 => ToolCall(true, "get_season", new { id = "80", season = 1 }),
            2 => ToolCall(true, "get_season", new { id = "81", season = 1 }, "tool_2"),
            _ => Envelope(tie ? Unknown : ChooseSeries, true)
        }));
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients, chat: true);
        var store = new MetadataStore(index.Store, Tm, clients);
        using var queue = new MetadataQueue(index.Store, () => { }, null, clients, loadArtwork: false);
        await queue.StartAsync(default);
        try
        {
            await Until(() => index.Sql("SELECT count(*) FROM metadata_jobs WHERE llm_outcome IS NOT NULL AND status <> 'Running'") is 1L);
            Assert.AreEqual(tie ? "Unknown" : "Matched", index.Sql("SELECT llm_outcome FROM metadata_jobs WHERE kind='Title'"));
            Assert.AreEqual(tie ? null : "80", store.Snapshot(local.Title.Id, DateTime.UtcNow)?.Fields.Id.Value);
            CollectionAssert.AreEqual(local.Sources.Select(s => s.EpisodeId).ToArray(),
                index.Show.Sources.Select(s => s.EpisodeId).ToArray());
            if (!tie)
                await Until(() => index.Show.Sources.Single(s => s.Episode == 1).ExternalEpisode?.Id == "201");
            Assert.HasCount(3, api.Calls);
            using var request = JsonDocument.Parse(api.Calls.First().Input);
            var input = request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            Assert.Contains("Рассвет", input);
            Assert.Contains("Встреча", input);
            Assert.DoesNotContain("Описание сериала", input);
            Assert.DoesNotContain(index.Root(1), input);
            using var last = JsonDocument.Parse(api.Calls.Last().Input);
            var messages = last.RootElement.GetProperty("messages");
            Assert.AreEqual("tool", messages[3].GetProperty("role").GetString());
            Assert.AreEqual("tool_2", messages[5].GetProperty("tool_call_id").GetString());
            Assert.Contains(tie ? "Рассвет" : "Шторм", messages[5].GetProperty("content").GetString()!);
            Assert.DoesNotContain("Сюжет", messages[3].GetProperty("content").GetString()!);
            Assert.IsTrue(api.Searches.Any(s => s.Contains("/81/season/")));
        }
        finally { await queue.StopAsync(default); }
    }

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("unavailable")]
    [DataRow("retry")]
    [DataRow("known")]
    [DataRow("conflict")]
    [DataRow("reserved")]
    [DataRow("backup")]
    [DataRow("camera")]
    public async Task LlmSkipsUnauthorisedOrUnnecessaryCalls(string mode)
    {
        using var index = new Index();
        AddFilm(index, mode == "camera" ? "GOPR4556.2019.mkv" : "The.Lighthous.2019.mkv");
        var api = new ModelApi();
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients);
        if (mode == "disabled")
            clients.Llm.SetTask("recognition", false);
        if (mode == "backup")
            Assert.IsNull(clients.Backup.SaveSettings(Key, null, null));
        var store = new MetadataStore(index.Store, Tm, clients);
        var first = Miss(store, clients, mode switch
        {
            "retry" => new RetryLater(),
            "conflict" => new NoMatch(Rejection.Conflict, Issue: MatchIssue.Year),
            _ => new NoMatch(Issue: MatchIssue.EmptySearch)
        });
        if (mode == "known")
            index.Sql($"INSERT INTO metadata_links VALUES({first.Title},'unofficial','kinopoisk','Movie','44','ru')");
        if (mode == "unavailable")
            clients.Tmdb.Toggle(false);
        var job = store.Take(DateTime.UtcNow, first.Configuration, assistance: true);
        if (mode is "reserved" or "camera")
        {
            Assert.IsNotNull(job);
            if (mode == "reserved")
                clients.Llm.SetTask("recognition", false);
            var answer = await clients.Tmdb.AssistAsync(job.Request, clients.Llm, default);
            Assert.IsInstanceOfType<LlmSkipped>(answer);
        }
        else
            Assert.IsNull(job);
        Assert.IsEmpty(api.Calls);
        Assert.AreEqual(0, clients.Llm.Info.Requests);
    }

    [TestMethod]
    public async Task LlmWaitsForRuntimeAndDoesNotRepeatOnRescanOrRestart()
    {
        using var index = new Index();
        index.Add(1, "The.Lighthous.2019.mkv");
        var file = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        var api = new ModelApi();
        using (var clients = api.Build(index.Store))
        {
            ModelApi.Connect(clients);
            var store = new MetadataStore(index.Store, Tm, clients);
            var first = Miss(store, clients);
            async Task Attempt(string expected)
            {
                var job = store.Take(DateTime.UtcNow, first.Configuration, assistance: true)!;
                Assert.IsNotNull(job);
                var result = await clients.Tmdb.AssistAsync(job.Request, clients.Llm, default);
                Assert.AreEqual(new LlmSkipped(expected), result);
                Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, clients.Tmdb));
                Assert.IsNull(store.Take(DateTime.UtcNow, first.Configuration, assistance: true));
            }
            await Attempt("Waiting");
            Assert.IsEmpty(api.Calls);
            Assert.IsTrue(index.Library.TrySaveVideo(1, file, new(FfprobeTests.Parse()) { Metadata = null }, default));
            store.Reconcile(default);
            await Attempt("Unknown");
            index.Scan(1);
            store.Reconcile(default);
            Assert.IsNull(store.Take(DateTime.UtcNow, first.Configuration, assistance: true));
        }
        index.Restart();
        using var reopened = api.Build(index.Store);
        var resumed = new MetadataStore(index.Store, Tm, reopened);
        Assert.IsNull(resumed.Take(DateTime.UtcNow, reopened.Tmdb.Revision!.Value, assistance: true));
        Assert.HasCount(1, api.Calls);
    }

    [TestMethod]
    public async Task LlmRetriesMissesDuringBothPanelUpdatesAndPeriodicScan()
    {
        using var index = new Index();
        AddFilm(index);
        var api = new ModelApi();
        using (var setup = api.Build(index.Store))
            ModelApi.Connect(setup);
        await using var app = LocalServer.Build(index.Temp.Data, _ => Task.FromResult<string?>(null),
            new AutoScanTests.Probe(), connections: api.Build);
        await app.StartAsync();
        try
        {
            var scans = app.Services.GetRequiredService<ScanQueue>();
            var store = new MetadataStore(index.Store, Tm);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var html = await client.GetStringAsync("/refresh");
            var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            async Task Post(string handler)
            {
                using var result = await client.PostAsync("/refresh?handler=" + handler,
                    new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
                result.EnsureSuccessStatusCode();
            }
            Task WaitFor(int count) => Until(() => scans.Work.Scans == 0 && api.Calls.Count >= count &&
                index.Sql("SELECT llm_outcome FROM metadata_jobs WHERE provider='tmdb' AND kind='Title'") as string == "Unknown");
            await WaitFor(1);
            await Post("Scan");
            await WaitFor(2);
            scans.CheckSchedule(DateTime.UtcNow.AddHours(scans.IntervalHours + 1));
            await WaitFor(3);

            var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Override = cancel => release.Task.WaitAsync(cancel);
            await Post("RefreshMetadata");
            await Until(() => api.Calls.Count >= 4);
            Assert.IsTrue(store.Progress() is { Busy: true, Pending: 1, Remaining: 1, Recognizing: 1, RecognitionCalls: 1 });
            var status = WebUtility.HtmlDecode(await client.GetStringAsync("/refresh"));
            Assert.Contains("Модель уточняет название", status);
            Assert.Contains("Распознавание 1", status);
            Assert.Contains("Осталось 1 из 1", status);
            release.SetResult(Json(Envelope(Unknown, false)));
            await WaitFor(4);
            Assert.IsTrue(store.Progress() is { Busy: false, Missed: 1, Remaining: 0, RecognitionCalls: 1, ArtworkCalls: 0 });
            Assert.HasCount(4, api.Calls);
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    public void LlmChatSeparatesTaskFromEvidenceAndRejectsAnEcho()
    {
        const string input = """{"kind":"Movie","names":["Beacon"],"year":2019,"candidates":[{"id":"80"}]}""";
        var session = new LlmProtocol(input);
        var body = JsonSerializer.SerializeToElement(session.Body("test-model", true, true, false));
        Assert.AreEqual(5, body.GetProperty("tools").GetArrayLength());
        Assert.IsFalse(body.TryGetProperty("response_format", out _));
        var last = JsonSerializer.SerializeToElement(session.Body("test-model", true, false, false));
        Assert.IsFalse(last.TryGetProperty("tools", out _));
        Assert.AreEqual("json_object", last.GetProperty("response_format").GetProperty("type").GetString());
        var content = body.GetProperty("messages")[1].GetProperty("content").GetString()!;
        var position = content.IndexOf(input, StringComparison.Ordinal);
        Assert.IsGreaterThan(0, position);
        Assert.Contains("action, kind, id", content[(position + input.Length)..]);
        var echo = JsonSerializer.SerializeToUtf8Bytes(Envelope(input, true));
        Assert.AreEqual(Problem.InvalidResponse, session.Receive(echo, true, true, false).Problem);
        var arguments = JsonSerializer.SerializeToUtf8Bytes(Envelope("""{"id":"80"}""", true));
        Assert.AreEqual(Problem.InvalidResponse, session.Receive(arguments, true, true, false).Problem);
        var final = JsonSerializer.SerializeToUtf8Bytes(Envelope(Choose, true));
        Assert.AreEqual("80", session.Receive(final, true, true, false).Id);
        var responses = JsonSerializer.SerializeToElement(new LlmProtocol(input).Body("test-model", false, true, true));
        Assert.AreEqual(input, responses.GetProperty("input").GetString());
    }

    [TestMethod]
    public void LlmRejectsBrokenResponsesAndUnsafeSearchText()
    {
        foreach (var chat in new[] { true, false })
        {
            foreach (var text in new[] { "{}", "null", "[]", "no", Choose + Choose, Choose.Replace("80", "-2"),
                Choose.Replace("Movie", "Episode"), Correct, Correct.Replace("The Lighthouse", "https://example.org"),
                Correct.Replace("The Lighthouse", "name@example.org"), Correct.Replace("The Lighthouse", "Folder/Film"),
                Choose.Replace("\"id\":", "\"id\":null,\"id\":"), Unknown.Replace("unknown", "confirm") })
                Assert.AreEqual(Problem.InvalidResponse,
                    LlmProtocol.Parse(JsonSerializer.SerializeToUtf8Bytes(Envelope(text, chat)), chat).Problem);
            var broken = JsonSerializer.Serialize(Envelope(Choose, chat))
                .Replace("completed", "incomplete").Replace("stop", "length");
            Assert.AreEqual(Problem.InvalidResponse, LlmProtocol.Parse(Encoding.UTF8.GetBytes(broken), chat).Problem);
        }
    }
}
