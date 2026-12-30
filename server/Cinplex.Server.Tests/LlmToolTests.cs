using System.Text.Json;
using Cinplex.Server.Metadata;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class TmdbTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LlmResearchReturnsANewIdWithoutSecondAutomaticSelection(bool chat)
    {
        using var index = new Index();
        index.Add(1, "Unrelated directory/Beacon.Harbour.2019.Extended.Cut.1080p.mkv");
        var entry = index.Library.PendingVideos(1, index.Scan(1), default).Files.Single();
        Assert.IsTrue(index.Library.TrySaveVideo(1, entry, new(FfprobeTests.Parse())
        {
            Metadata = new("Harbour: Beacon (2019)", [])
        }, default));
        var api = new ModelApi();
        api.Catalog = path => path.Contains("/search/") ? TvSearch() :
            path.Contains(",credits") ? new
            {
                id = 80,
                title = "Маяк",
                original_title = "The Lighthouse",
                release_date = "2019-01-01",
                runtime = 87,
                credits = new
                {
                    crew = new[] { new { job = "Director", name = "Test Director" } },
                    cast = new[] { new { name = "Test Actor" } }
                },
                overview = "Сюжет не нужен",
                release_dates = new
                {
                    results = new[] { new { iso_3166_1 = "GB", release_dates = new[] { new { note = "Extended cut" } } } }
                }
            } : YearlessDetails(87);
        api.Override = _ => Task.FromResult(Json(api.Calls.Count == 1
            ? ToolCall(chat, "get_movie", new { id = "80" }, web: !chat)
            : Envelope(Choose, chat)));
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients, chat);
        var store = new MetadataStore(index.Store, Tm, clients);
        var first = Miss(store, clients);
        var job = store.Take(DateTime.UtcNow, first.Configuration, assistance: true)!;
        var result = await clients.Tmdb.AssistAsync(job.Request, clients.Llm, default);
        Assert.IsInstanceOfType<MatchedTitle>(result);
        Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, clients.Tmdb));
        Assert.AreEqual("80", store.Snapshot(first.Title, DateTime.UtcNow)!.Fields.Id.Value);
        Assert.AreEqual(2, clients.Llm.Info.Requests);
        Assert.HasCount(2, api.Calls);
        var (url, auth, sent) = api.Calls.First();
        Assert.AreEqual(Root + (chat ? "chat/completions" : "responses"), url);
        Assert.AreEqual("Bearer " + ModelKey, auth);
        using var firstBody = JsonDocument.Parse(sent);
        var body = firstBody.RootElement;
        var tools = body.GetProperty("tools");
        Assert.AreEqual(chat ? 5 : 6, tools.GetArrayLength());
        var input = chat ? body.GetProperty("messages")[1].GetProperty("content").GetString()! :
            body.GetProperty("input").GetString()!;
        Assert.Contains("Harbour: Beacon", input);
        Assert.Contains("Beacon.Harbour.2019.Extended.Cut.1080p.mkv", input);
        Assert.DoesNotContain("Unrelated directory", input);
        Assert.Contains(@"""candidates"":[]", input);
        using var secondBody = JsonDocument.Parse(api.Calls.Last().Input);
        var next = secondBody.RootElement;
        var list = next.GetProperty(chat ? "messages" : "input");
        if (!chat)
        {
            Assert.AreEqual("web_search", tools[5].GetProperty("type").GetString());
            Assert.AreEqual(2, body.GetProperty("max_tool_calls").GetInt32());
            Assert.AreEqual(1, next.GetProperty("max_tool_calls").GetInt32());
            Assert.AreEqual("user", list[0].GetProperty("role").GetString());
            Assert.AreEqual("synthetic", list[1].GetProperty("encrypted_content").GetString());
            Assert.AreEqual("web_search_call", list[2].GetProperty("type").GetString());
            Assert.AreEqual("function_call", list[3].GetProperty("type").GetString());
            Assert.AreEqual("function_call_output", list[4].GetProperty("type").GetString());
            Assert.IsFalse(next.GetProperty("store").GetBoolean());
            Assert.IsFalse(next.TryGetProperty("previous_response_id", out _));
        }
        var returned = list[list.GetArrayLength() - 1];
        Assert.AreEqual("tool_1", returned.GetProperty(chat ? "tool_call_id" : "call_id").GetString());
        var output = returned.GetProperty(chat ? "content" : "output").GetString()!;
        foreach (var value in new[] { "Test Director", "Test Actor", "Extended cut", "87" })
            Assert.Contains(value, output);
        foreach (var secret in new[] { Key, ModelKey, Api, "Сюжет не нужен" })
            Assert.DoesNotContain(secret, output);
        Assert.IsTrue(api.Searches.All(s => s.StartsWith(Api) && !s.Contains(ModelKey)));
        Assert.IsFalse(api.Searches.Any(s => s.Contains("query=The Lighthouse")));
    }

    [TestMethod]
    [DataRow("duration")]
    [DataRow("namesakes")]
    [DataRow("partial")]
    public async Task LlmCanResolveDifferentCutsNamesakesAndWideSearches(string mode)
    {
        using var index = new Index();
        AddFilm(index, mode == "duration" ? "The.Lighthouse.mkv" : "The.Lighthouse.2019.mkv");
        var api = new ModelApi
        {
            Reply = Choose,
            Catalog = path => !path.Contains("/search/") ? path.Contains("/81?") ? YearlessDetails(91, 81) : YearlessDetails(87) :
                mode == "duration" ? TvSearch(YearlessDetails(87)) :
                mode == "partial" ? new { total_pages = 2, total_results = 25, results = new[] { YearlessDetails(87) } } :
                TvSearch(YearlessDetails(87), YearlessDetails(91, 81))
        };
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients, web: false);
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var initial = store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
        var miss = await clients.Tmdb.FetchAsync(initial.Request, default);
        Assert.IsInstanceOfType<NoMatch>(miss);
        Assert.IsTrue(store.Complete(initial, miss, DateTime.UtcNow, clients.Tmdb));
        var job = store.Take(DateTime.UtcNow, initial.Configuration, assistance: true);
        Assert.IsNotNull(job);
        var result = await clients.Tmdb.AssistAsync(job.Request, clients.Llm, default);
        Assert.IsTrue(result is MatchedTitle { Id.Value: "80", RuntimeMinutes: 87 });
        Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, clients.Tmdb));
        using var body = JsonDocument.Parse(api.Calls.Single().Input);
        var root = body.RootElement;
        Assert.AreEqual(5, root.GetProperty("tools").GetArrayLength());
        Assert.IsFalse(root.TryGetProperty("max_tool_calls", out _));
        using var data = JsonDocument.Parse(root.GetProperty("input").GetString()!);
        Assert.AreEqual(mode == "partial", data.RootElement.GetProperty("partial").GetBoolean());
        Assert.AreEqual(105, data.RootElement.GetProperty("minutes").GetInt32());
        index.Sql("UPDATE metadata_jobs SET next_attempt_utc = 0 WHERE provider='tmdb' AND kind='Title'");
        var verify = store.Take(DateTime.UtcNow, initial.Configuration)!;
        Assert.AreEqual("80", verify.Request.KnownId!.Value);
        Assert.IsInstanceOfType<MatchedTitle>(await clients.Tmdb.FetchAsync(verify.Request, default));
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(100)]
    public async Task LlmLastTurnStopsFunctionsAndCountsEveryPost(int limit)
    {
        using var index = new Index();
        AddFilm(index);
        var api = new ModelApi();
        var count = Math.Min(LlmProtocol.MaxTurns, limit);
        api.Override = _ => Task.FromResult(Json(api.Calls.Count < count
            ? ToolCall(false, "get_movie", new { id = "80" }, $"call_{api.Calls.Count}")
            : Envelope(Unknown, false)));
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients, limit: limit, web: false);
        var store = new MetadataStore(index.Store, Tm, clients);
        var first = Miss(store, clients);
        var job = store.Take(DateTime.UtcNow, first.Configuration, assistance: true)!;
        var result = await clients.Tmdb.AssistAsync(job.Request, clients.Llm, default);
        Assert.AreEqual(new LlmSkipped("Unknown"), result);
        Assert.AreEqual(count, clients.Llm.Info.Requests);
        Assert.HasCount(count, api.Calls);
        Assert.AreEqual(1, api.Searches.Count(p => p.Contains(",credits")));
        using var last = JsonDocument.Parse(api.Calls.Last().Input);
        Assert.IsFalse(last.RootElement.TryGetProperty("tools", out _));
        Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, clients.Tmdb));
        Assert.IsNull(store.Take(DateTime.UtcNow, first.Configuration, assistance: true));
    }

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("refresh")]
    [DataRow("tmdb")]
    public async Task LlmDoesNotSendToolDataForCancelledWork(string mode)
    {
        using var index = new Index();
        AddFilm(index);
        var api = new ModelApi();
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients);
        var store = new MetadataStore(index.Store, Tm, clients);
        var first = Miss(store, clients);
        var job = store.Take(DateTime.UtcNow, first.Configuration, assistance: true)!;
        api.Override = _ => Task.FromResult(Json(ToolCall(false, "get_movie", new { id = "80" })));
        api.Catalog = path =>
        {
            if (path.Contains(",credits"))
            {
                if (mode == "disabled")
                    clients.Llm.SetTask("recognition", false);
                else if (mode == "refresh")
                    Assert.IsTrue(store.RequestRefresh());
                else
                    clients.Tmdb.Toggle(false);
            }
            return path.Contains("/search/") ? TvSearch(YearlessDetails()) : YearlessDetails();
        };
        var answer = await clients.Tmdb.AssistAsync(job.Request, clients.Llm, default);
        Assert.IsFalse(store.Complete(job, answer, DateTime.UtcNow, clients.Tmdb));
        Assert.HasCount(1, api.Calls);
        Assert.AreEqual(1, clients.Llm.Info.Requests);
        Assert.IsNull(store.Snapshot(job.Title, DateTime.UtcNow));
    }

    [TestMethod]
    public async Task LlmCanChooseSeriesWithoutGuessingEpisodeTitles()
    {
        using var index = new Index();
        index.Add(1, "Orbit.S01E01.mkv");
        index.Scan(1);
        var api = new ModelApi
        {
            Reply = ChooseSeries,
            Catalog = path => path.Contains("/search/tv?") ? TvSearch(Tv(), Tv(81, 2004)) : Tv()
        };
        using var clients = api.Build(index.Store);
        ModelApi.Connect(clients);
        var store = new MetadataStore(index.Store, Tm, clients);
        var first = Miss(store, clients, new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates));
        var job = store.Take(DateTime.UtcNow, first.Configuration, assistance: true)!;
        var result = await clients.Tmdb.AssistAsync(job.Request, clients.Llm, default);
        Assert.IsTrue(result is MatchedSeries { Info.Basis: "Llm", Title.Id.Value: "80", Seasons.Length: 0 });
        Assert.IsTrue(store.Complete(job, result, DateTime.UtcNow, clients.Tmdb));
        Assert.HasCount(1, api.Calls);
        var season = store.Take(DateTime.UtcNow, first.Configuration)!;
        Assert.AreEqual(1, season.Request.Series!.Season);
        Assert.IsNull(season.Request.Assistance);
        Assert.IsNull(index.Show.Sources.Single().ExternalEpisode);
    }

    [TestMethod]
    public async Task LlmToolArgumentsAreDataAndOnlyKnownCallsReachTmdb()
    {
        var requests = new List<string>();
        var tools = new LlmTools(path =>
        {
            requests.Add(path);
            return Reply(path.Contains("/search/") ? TvSearch(Tv()) : Tv());
        });
        foreach (var call in new[]
        {
            new LlmCall("a", "web_search", """{"query":"test"}"""),
            new LlmCall("b", "search_movies", """{"query":"https://example.org"}"""),
            new LlmCall("c", "get_movie", """{"id":"80?token=test"}"""),
            new LlmCall("d", "get_season", """{"id":"80","season":1}"""),
            new LlmCall("e", "get_series", """{"id":"80","other":1}"""),
            new LlmCall("f", "search_series", """{"query":"Orbit","page":99}"""),
            new LlmCall("g", "get_movie", """{"id":"80","id":"90"}""")
        })
            Assert.Contains("error", await tools.ExecuteAsync(call));
        Assert.IsEmpty(requests);
        var shows = await tools.ExecuteAsync(new("h", "search_series", """{"query":"Orbit","year":2018,"page":2}"""));
        Assert.Contains("Орбита", shows);
        Assert.IsNotNull(tools.Find(true, "80"));
        Assert.IsNull(tools.Find(false, "80"));
        Assert.Contains("first_air_date_year=2018", requests[0]);
        Assert.Contains("page=2", requests[0]);
        Assert.Contains("seasons", await tools.ExecuteAsync(new("i", "get_series", """{"id":"80"}""")));
    }

    [TestMethod]
    public void LlmBoundsWebAndRejectsDuplicateToolCalls()
    {
        var session = new LlmProtocol("test");
        var call = JsonSerializer.SerializeToUtf8Bytes(ToolCall(false, "get_movie", new { id = "1" }, web: true));
        Assert.AreEqual(Problem.InvalidResponse, new LlmProtocol("test").Receive(call, false, true, false).Problem);
        Assert.IsNotNull(session.Receive(call, false, true, true).Calls);
        Assert.AreEqual(Problem.InvalidResponse, session.Receive(call, false, true, true).Problem);
        var tooMany = JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = "completed",
            output = Enumerable.Repeat(new { type = "web_search_call", status = "completed" }, 3)
        });
        Assert.AreEqual(Problem.InvalidResponse, new LlmProtocol("test").Receive(tooMany, false, true, true).Problem);
    }
}
