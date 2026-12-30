using System.Drawing;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Cinplex.Server.Metadata;
using Index = Cinplex.Server.Tests.CatalogTests.Index;

namespace Cinplex.Server.Tests;

public sealed partial class ArtworkTests
{
    private static byte[] Envelope(bool chat, object reply)
    {
        var text = JsonSerializer.Serialize(reply);
        return chat ? JsonSerializer.SerializeToUtf8Bytes(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = text } } }
        }) : JsonSerializer.SerializeToUtf8Bytes(new
        {
            status = "completed",
            output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } }
        });
    }

    private static object Review(bool logo, bool reject) => logo
        ? new { readable = true, fit = reject ? "Не подходит" : "Подходит", note = "Заголовок" }
        : new { kind = "Арт", fit = reject ? "Не подходит" : "Подходит", note = "Портрет" };

    private sealed class Designer : HttpMessageHandler
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<JsonElement> Requests = [];
        internal bool RejectBackdrop;
        internal bool RejectLogo;
        internal int PreferredBackdrop;
        internal Func<CancellationToken, Task>? BeforeReply;
        internal HttpStatusCode Code = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var chat = request.RequestUri!.AbsolutePath.EndsWith("chat/completions", StringComparison.Ordinal);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Requests.Enqueue(body);
            var input = chat ? body.GetProperty("messages")[1] : body.GetProperty("input")[0];
            var content = input.GetProperty("content").EnumerateArray().ToArray();
            var codes = content.Skip(1).Where((_, i) => i % 2 == 0).Select(c => c.GetProperty("text").GetString()!).ToArray();
            if (BeforeReply != null)
                await BeforeReply(token);
            var logo = codes[0].StartsWith('L');
            var reject = logo ? RejectLogo : RejectBackdrop;
            return new(Code)
            {
                Content = new ByteArrayContent(Envelope(chat, new
                {
                    reviews = codes.ToDictionary(code => code, _ => Review(logo, reject)),
                    ranking = codes.Skip(logo ? 0 : PreferredBackdrop).Take(reject ? 0 : 1)
                        .Select(c => new { code = c, reason = "Композиция" })
                }))
            };
        }
    }

    private static void EnableArtwork(MovieConnections clients, bool chat = false, int limit = 100, bool recognition = false,
        string effort = "medium")
    {
        Assert.IsNull(clients.Llm.SaveSettings("synthetic", "https://example.org/v1/", "test-model",
            chat ? "chat" : "responses", limit, true, effort));
        Assert.IsTrue(clients.Llm.SetTask("artwork", true));
        if (recognition)
            Assert.IsTrue(clients.Llm.SetTask("recognition", true));
    }

    private static async Task Improve(Index index, MovieConnections clients, string expected = "Done")
    {
        var normal = new ArtworkWorker(index.Store, clients, () => { });
        var worker = new ArtworkSelectionWorker(index.Store, clients, normal, () => { }, () => { });
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                worker.Tick(DateTime.UtcNow, 0, timeout.Token);
                await Task.Delay(20, timeout.Token);
                var stage = index.Sql("SELECT improve_stage FROM artwork_jobs WHERE season = -1") as string;
                if (stage == "Error" || stage == expected)
                {
                    Assert.AreEqual(expected, stage);
                    return;
                }
            }
        }
        finally { await worker.StopAsync(); }
    }

    [TestMethod]
    [DataRow(false, "medium")]
    [DataRow(false, "high")]
    [DataRow(false, "xhigh")]
    [DataRow(true, "medium")]
    [DataRow(true, "high")]
    [DataRow(true, "xhigh")]
    public async Task SelectionUsesOneRequestPerRoleAndOnlyPublicPreviews(bool chat, string effort)
    {
        using var index = new Index();
        index.Add(1, "Local.Name.2019.mkv");
        index.Scan(1);
        var designer = new Designer();
        var api = new Fixture { Model = designer };
        using var clients = api.Build(index);
        EnableArtwork(clients, chat, effort: effort);
        var store = await api.Prepare(index, clients, Tm);
        Assert.IsNull(clients.Llm.Revision);
        Assert.AreEqual("Waiting", index.Sql("SELECT improve_stage FROM artwork_jobs"));
        await Run(index, clients);
        var card = index.Movie.Title;
        Assert.AreEqual("Backdrop", index.Sql("SELECT improve_stage FROM artwork_jobs"));
        Assert.IsEmpty(designer.Requests);
        api.Calls.Clear();
        await Improve(index, clients);
        Assert.IsEmpty(api.Calls);
        Assert.AreEqual(2, clients.Llm.Info.Requests);
        Assert.HasCount(2, designer.Requests);
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM artwork_picks WHERE role IN ('Backdrop','Logo')"));
        Assert.AreEqual(3L, index.Sql("SELECT count(*) FROM artwork_files"));
        Assert.AreEqual(card.PosterUrl, index.Movie.Title.PosterUrl);
        Assert.IsNotNull(index.Movie.Title.Backdrop);
        Assert.IsNotNull(index.Movie.Title.Logo);
        foreach (var (body, i) in designer.Requests.Select((b, i) => (b, i)))
        {
            var logo = i == 1;
            var instruction = chat ? body.GetProperty("messages")[0].GetProperty("content") : body.GetProperty("instructions");
            Assert.Contains(logo ? "отдельного сезона" : "Символ", instruction.GetString()!);
            if (logo)
                Assert.DoesNotContain("Стандартный фон —", instruction.GetString()!);
            else
                Assert.Contains("Стандартный фон — B1.", instruction.GetString()!);
            Assert.IsFalse(body.TryGetProperty("tools", out _));
            Assert.AreEqual(effort, (chat ? body.GetProperty("reasoning_effort") :
                body.GetProperty("reasoning").GetProperty("effort")).GetString());
            var content = (chat ? body.GetProperty("messages")[1] : body.GetProperty("input")[0]).GetProperty("content");
            Assert.AreEqual(3, content.GetArrayLength());
            var input = content[0].GetProperty("text").GetString()!;
            Assert.Contains("Маяк", input);
            Assert.DoesNotContain("Local", input);
            Assert.AreEqual(logo ? "L1" : "B1", content[1].GetProperty("text").GetString());
            var uri = content[2].GetProperty("image_url");
            var url = (chat ? uri.GetProperty("url") : uri).GetString()!;
            Assert.StartsWith("data:image/jpeg;base64,", url);
            using var bytes = new MemoryStream(Convert.FromBase64String(url.Split(',')[1]));
            var role = logo ? "Logo" : "Backdrop";
            var logged = (string)index.Sql($"SELECT inputs FROM artwork_selection_log WHERE role='{role}' AND outcome='Accepted'")!;
            var item = JsonSerializer.Deserialize<SelectionInput[]>(logged)!.Single();
            Assert.AreEqual(logo ? "L1" : "B1", item.Code);
            Assert.AreEqual(!logo, item.Standard);
            Assert.AreEqual(logo ? "Logo-v3" : "Designer-v5",
                index.Sql($"SELECT prompt FROM artwork_selection_log WHERE role='{role}'"));
            Assert.AreEqual(ArtworkCandidates.Hash(bytes.ToArray()), item.Preview);
            Assert.AreEqual(index.Sql($"SELECT file_key FROM artwork_picks WHERE role='{role}'"), item.Original);
            Assert.AreEqual(ArtworkCandidates.Hash(Encoding.UTF8.GetBytes(body.GetRawText())),
                index.Sql($"SELECT request_hash FROM artwork_selection_log WHERE role='{role}' AND effort='{effort}'"));
            var evaluation = (string)index.Sql($"SELECT evaluation FROM artwork_selection_log WHERE role='{role}'")!;
            var report = JsonSerializer.Deserialize<JsonElement>(evaluation);
            var review = report.GetProperty("reviews").GetProperty(item.Code);
            Assert.AreEqual("Подходит", review.GetProperty("fit").GetString());
            Assert.AreEqual(logo ? "Заголовок" : "Портрет", review.GetProperty("note").GetString());
            Assert.AreEqual(item.Code, report.GetProperty("ranking")[0].GetProperty("code").GetString());
            Assert.AreEqual("Композиция", report.GetProperty("ranking")[0].GetProperty("reason").GetString());
            Assert.AreEqual(2, report.EnumerateObject().Count());
            using var preview = new Bitmap(bytes);
            Assert.AreEqual(logo ? new Size(1280, 720) : new Size(800, 450), preview.Size);
        }
        index.Scan(1);
        store.Reconcile(default);
        index.Restart();
        using var again = api.Build(index);
        Assert.IsNull(new MetadataStore(index.Store, Tm, again).TakeArtwork(DateTime.UtcNow, 0, again.Llm.ArtworkRevision));
        Assert.AreEqual(card.Backdrop, index.Movie.Title.Backdrop);
        Assert.IsTrue(again.Tmdb.Toggle(false, remove: true));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_picks"));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_selection_log"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SelectionDefersIncompleteSetAndResumesOnlyTheAffectedStage(bool logo)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var designer = new Designer();
        var normal = Picture(1920, 1080);
        var alternative = logo ? Picture(700, 100, true) : Picture(2048, 1152);
        var label = Picture(800, 75, true);
        var extra = Cdn + (logo ? "extra.png" : "extra.jpg");
        var available = false;
        var fixture = new Fixture
        {
            Model = designer,
            Images = new ImageHandler((url, _) =>
            {
                if (url == extra && !available)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestTimeout));
                var png = url.EndsWith(".png", StringComparison.Ordinal);
                var bytes = url == extra ? alternative : png ? label : normal;
                return Task.FromResult(ImageResponse(bytes, png ? "image/png" : "image/jpeg"));
            })
        };
        using var clients = fixture.Build(index);
        EnableArtwork(clients);
        var store = await fixture.Prepare(index, clients, Tm);
        var job = store.TakeArtwork(DateTime.UtcNow.AddSeconds(5))!;
        var role = logo ? ArtworkRole.Logo : ArtworkRole.Backdrop;
        var gallery = new List<ArtworkCandidate> { new(ArtworkRole.Backdrop, Cdn + "main.jpg") { Primary = true } };
        if (logo)
            gallery.Add(new(ArtworkRole.Logo, Cdn + "main.png", "ru") { Primary = false });
        gallery.Add(new(role, extra) { Primary = false });
        Assert.IsTrue(store.CacheGallery(job, new(Tm, "80", DateTime.UtcNow.AddMonths(6), [.. gallery]), DateTime.UtcNow));
        await Run(index, clients);
        index.Sql("""
            INSERT INTO metadata_refresh(title_id, state, artwork_calls) SELECT id, 'Matched', 0 FROM titles;
            UPDATE artwork_jobs SET improve_manual = 1;
            """);
        var before = index.Movie.Title.Backdrop;
        await WaitForSelectionRetry(index, clients);
        Assert.AreEqual(before, index.Movie.Title.Backdrop);
        Assert.AreEqual(logo ? 1 : 0, clients.Llm.Info.Requests);
        Assert.AreEqual(logo ? 1L : 0L, index.Sql("SELECT count(*) FROM artwork_selection_log"));
        Assert.AreEqual(logo ? 1L : 0L, index.Sql("SELECT count(*) FROM artwork_picks WHERE role='Draft'"));
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow, 0, clients.Llm.ArtworkRevision));
        Assert.IsTrue(store.Progress() is { Busy: false, Remaining: 1, WaitingForImages: 1, ArtworkRetryUtc: not null });
        available = true;
        index.Sql("UPDATE artwork_jobs SET improve_retry_utc = 0");
        await Improve(index, clients);
        Assert.AreEqual(logo ? 2 : 1, clients.Llm.Info.Requests);
        Assert.AreEqual(clients.Llm.Info.Requests, store.Progress().ArtworkCalls);
        Assert.AreEqual(0, store.Progress().Remaining);
        var input = designer.Requests.Last().GetProperty("input")[0].GetProperty("content");
        Assert.AreEqual(5, input.GetArrayLength());
        var logged = (string)index.Sql($"SELECT inputs FROM artwork_selection_log WHERE role='{role}' AND outcome='Accepted'")!;
        var items = JsonSerializer.Deserialize<SelectionInput[]>(logged)!;
        Assert.HasCount(2, items);
        if (logo)
            Assert.IsFalse(items.Any(x => x.Standard));
        else
            Assert.AreEqual(before!.Split('/')[^1], items.Single(x => x.Standard).Original);
        for (var i = 0; i < items.Length; i++)
        {
            Assert.AreEqual(input[i * 2 + 1].GetProperty("text").GetString(), items[i].Code);
            var url = input[i * 2 + 2].GetProperty("image_url").GetString()!;
            Assert.AreEqual(ArtworkCandidates.Hash(Convert.FromBase64String(url.Split(',')[1])), items[i].Preview);
        }
        Assert.IsTrue(store.Expire(DateTime.UtcNow.AddDays(8)));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_selection_log"));
    }

    private static async Task WaitForSelectionRetry(Index index, MovieConnections clients)
    {
        var normal = new ArtworkWorker(index.Store, clients, () => { });
        var worker = new ArtworkSelectionWorker(index.Store, clients, normal, () => { }, () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            while (index.Sql("SELECT improve_retry_utc FROM artwork_jobs") is not long retry || retry <= 0)
            {
                worker.Tick(DateTime.UtcNow, 0, stop.Token);
                await Task.Delay(20, stop.Token);
            }
        }
        finally { await worker.StopAsync(); }
    }

    [TestMethod]
    [DataRow(3, "Done")]
    [DataRow(29, "Error")]
    public async Task SelectionDistinguishesMissingImagesFromAnUnexaminedRemainder(int count, string expected)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var designer = new Designer();
        var normal = Picture(1920, 1080);
        var fixture = new Fixture
        {
            Model = designer,
            Images = new ImageHandler((url, _) => Task.FromResult(url == Cdn + "0.jpg"
                ? ImageResponse(normal) : new HttpResponseMessage(url == Cdn + "1.jpg"
                    ? HttpStatusCode.NotFound : HttpStatusCode.Gone)))
        };
        using var clients = fixture.Build(index);
        EnableArtwork(clients);
        var store = await fixture.Prepare(index, clients, Tm);
        var job = store.TakeArtwork(DateTime.UtcNow.AddSeconds(5))!;
        var candidates = Enumerable.Range(0, count).Select(i => new ArtworkCandidate(ArtworkRole.Backdrop,
            Cdn + i + ".jpg", Width: 1920, Height: 1080)
        { Primary = i == 0 }).ToArray();
        Assert.IsTrue(store.CacheGallery(job, new(Tm, "80", DateTime.UtcNow.AddMonths(6), candidates), DateTime.UtcNow));
        await Run(index, clients);
        await Improve(index, clients, expected);
        Assert.HasCount(expected == "Done" ? 1 : 0, designer.Requests);
        Assert.AreEqual((long)Math.Min(count, 28), index.Sql("SELECT sum(requests) FROM artwork_budget"));
    }

    [TestMethod]
    public async Task SelectionTimeoutKeepsPreviousArtworkWithoutSpendingAnyModelRequests()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var designer = new Designer();
        var normal = Picture(1920, 1080);
        var fixture = new Fixture
        {
            Model = designer,
            Images = new ImageHandler((url, _) => url == Cdn + "main.jpg"
                ? Task.FromResult(ImageResponse(normal)) : throw new TaskCanceledException())
        };
        using var clients = fixture.Build(index);
        EnableArtwork(clients);
        var store = await fixture.Prepare(index, clients, Tm);
        var job = store.TakeArtwork(DateTime.UtcNow.AddSeconds(5))!;
        Assert.IsTrue(store.CacheGallery(job, new(Tm, "80", DateTime.UtcNow.AddMonths(6),
            [new(ArtworkRole.Backdrop, Cdn + "main.jpg") { Primary = true },
             new(ArtworkRole.Backdrop, Cdn + "slow.jpg") { Primary = false }]), DateTime.UtcNow));
        await Run(index, clients);
        var baseline = index.Movie.Title.Backdrop;
        Assert.IsNotNull(baseline);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await WaitForSelectionRetry(index, clients);
            Assert.AreEqual((long)attempt, index.Sql("SELECT improve_failures FROM artwork_jobs"));
            index.Sql("UPDATE artwork_jobs SET improve_retry_utc = 0");
        }
        await Improve(index, clients, "Error");
        Assert.IsEmpty(designer.Requests);
        Assert.AreEqual(0, clients.Llm.Info.Requests);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_selection_log"));
        Assert.AreEqual(baseline, index.Movie.Title.Backdrop);
    }

    [TestMethod]
    public async Task SelectionPublishesAlternativeAndRestoresStandardIfTheWinnerDisappears()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var designer = new Designer();
        var api = new Fixture { Model = designer };
        using var clients = api.Build(index);
        EnableArtwork(clients);
        await api.Prepare(index, clients, Tm, Pk);
        await Run(index, clients);
        var before = index.Movie.Title;
        Assert.AreEqual(Pk, before.BackgroundImage!.Provider);
        var random = new Random((int)before.Id);
        designer.PreferredBackdrop = random.Next() < random.Next() ? 1 : 0;
        await Improve(index, clients);
        var after = index.Movie.Title;
        Assert.AreEqual(Tm, after.BackgroundImage!.Provider);
        Assert.AreNotEqual(before.Backdrop, after.Backdrop);
        Assert.AreEqual(before.PosterUrl, after.PosterUrl);
        var old = before.Backdrop!.Split('/')[^1];
        var winner = after.Backdrop!.Split('/')[^1];
        var inputs = JsonSerializer.Deserialize<SelectionInput[]>((string)index.Sql(
            "SELECT inputs FROM artwork_selection_log WHERE role = 'Backdrop'")!)!;
        var standard = inputs.Single(x => x.Standard);
        Assert.AreEqual(old, standard.Original);
        Assert.AreEqual(winner, inputs[designer.PreferredBackdrop].Original);
        Assert.IsFalse(inputs[designer.PreferredBackdrop].Standard);
        var request = designer.Requests.First();
        Assert.Contains($"Стандартный фон — {standard.Code}.", request.GetProperty("instructions").GetString()!);
        Assert.DoesNotContain(old, request.GetRawText());
        Assert.DoesNotContain(Pk, request.GetRawText());
        Assert.AreEqual("Designer-v5", index.Sql("SELECT prompt FROM artwork_picks WHERE role='Backdrop'"));
        index.Store.Artwork.Prune(index.Store);
        Assert.IsNull(index.Library.Artwork(after.Id, "Backdrop", -1, 0, old, () => { }));
        Assert.IsNotNull(index.Library.Artwork(after.Id, "Backdrop", -1, 0, winner, () => { }));
        index.Sql("UPDATE artwork_picks SET refresh_utc = 0");
        await Run(index, clients);
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_picks WHERE refresh_utc = 0"));
        Assert.AreEqual("Done", index.Sql("SELECT improve_stage FROM artwork_jobs"));
        Assert.HasCount(2, designer.Requests);
        ArtworkCache.Invalidate(index.Store, winner);
        Assert.AreEqual(before.Backdrop, index.Movie.Title.Backdrop);
        Assert.IsNotNull(index.Library.Artwork(after.Id, "Backdrop", -1, 0, old, () => { }));
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_picks"));
    }

    [TestMethod]
    [DataRow(true, false, 1)]
    [DataRow(false, true, 2)]
    public async Task SelectionExistingLibraryOnlyOnManualRefreshAndRejectKeepsDefault(bool rejectBackdrop, bool rejectLogo, int calls)
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var designer = new Designer { RejectBackdrop = rejectBackdrop, RejectLogo = rejectLogo };
        var api = new Fixture { Model = designer };
        using var clients = api.Build(index);
        var store = await api.Prepare(index, clients, Tm);
        await Run(index, clients);
        var original = index.Movie.Title;
        EnableArtwork(clients);
        Assert.IsNull(store.TakeArtwork(DateTime.UtcNow, 0, clients.Llm.ArtworkRevision));
        Assert.IsTrue(store.RequestRefresh());
        store.Reconcile(default);
        var job = store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
        var match = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019, ExpiresUtc: DateTime.UtcNow.AddMonths(6));
        Assert.IsTrue(store.Complete(job, match, DateTime.UtcNow, clients.Tmdb));
        Assert.IsTrue(store.Progress() is { Remaining: 1, WaitingForImages: 1, ImagesLeft: 1, ArtworkCalls: 0 });
        await Run(index, clients, false);
        Assert.AreEqual(1, store.Progress().Improvements);
        Assert.IsTrue(store.Progress().Busy);
        designer.BeforeReply = _ =>
        {
            // Смена задачи распознавания не отменяет уже отправленный запрос оформления.
            clients.Llm.SetTask("recognition", !clients.Llm.Info.Recognition);
            return Task.CompletedTask;
        };
        await Improve(index, clients);
        Assert.IsFalse(store.Progress().Busy);
        Assert.AreEqual(0, store.Progress().Remaining);
        Assert.AreEqual(calls, store.Progress().ArtworkCalls);
        Assert.AreEqual(0, store.Progress().RecognitionCalls);
        Assert.AreEqual(calls, clients.Llm.Info.Requests);
        Assert.AreEqual(1L, index.Sql("""
            SELECT COUNT(*) FROM artwork_selection_log WHERE outcome = 'Accepted'
                AND json_array_length(evaluation, '$.ranking') = 0
                AND json_extract(evaluation, '$.reviews.' || CASE role WHEN 'Logo' THEN 'L1' ELSE 'B1' END || '.fit') = 'Не подходит'
            """));
        Assert.AreEqual(rejectBackdrop ? 0L : 1L, index.Sql("SELECT count(*) FROM artwork_picks"));
        Assert.AreEqual(original.Logo, index.Movie.Title.Logo);
        Assert.AreEqual(original.Backdrop, index.Movie.Title.Backdrop);
    }

    [TestMethod]
    public async Task SelectionQueueKeepsSeasonAndEpisodeImagesStandardWhileModelWaits()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.S01E01.mkv");
        index.Scan(1);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var designer = new Designer { BeforeReply = token => barrier.Task.WaitAsync(token) };
        var api = new Fixture { Model = designer };
        using var clients = api.Build(index);
        EnableArtwork(clients);
        Assert.IsNull(await clients.Tmdb.CheckAsync("synthetic", default));
        var store = new MetadataStore(index.Store, Tm, clients);
        store.Reconcile(default);
        var revision = clients.Tmdb.Revision!.Value;
        var job = store.Take(DateTime.UtcNow, revision)!;
        var now = DateTime.UtcNow;
        var title = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019, ExpiresUtc: now.AddMonths(6), Tmdb: "80");
        Assert.IsTrue(store.Complete(job, new MatchedSeries(title, new([1], [], "Year"), []), now, clients.Tmdb));
        var season = store.Take(now, revision)!;
        var episode = new RemoteEpisode(1, 1, 1, "123", "Начало", null, Still: Cdn + "background.jpg");
        var snapshot = new SeasonSnapshot(1, null, [new(EpisodeMatcher.Standard, [episode])],
            now.AddMonths(6), Posters: [new(ArtworkRole.Season, api.Poster)]);
        Assert.IsTrue(store.Complete(season, new SeasonResult([snapshot]), now, clients.Tmdb));
        index.Sql("UPDATE artwork_jobs SET next_utc = 0");
        using var queue = new MetadataQueue(index.Store, () => { }, null, clients);
        await queue.StartAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            while (designer.Requests.IsEmpty || index.Sql("SELECT count(*) FROM artwork_files WHERE season = 1") is not 2L)
                await Task.Delay(50, timeout.Token);
            var before = index.Show;
            Assert.IsNotNull(before.Title.Backdrop);
            Assert.IsNotNull(before.Title.Logo);
            Assert.IsNotNull(before.Seasons[1].Poster);
            Assert.IsNotNull(before.Sources.Single().Still);
            Assert.HasCount(1, designer.Requests);
            barrier.SetResult();
            while (index.Sql("SELECT improve_stage FROM artwork_jobs WHERE season = -1") as string != "Done")
                await Task.Delay(50, timeout.Token);
            var after = index.Show;
            Assert.AreEqual(before.Seasons[1].Poster, after.Seasons[1].Poster);
            Assert.AreEqual(before.Sources.Single().Still, after.Sources.Single().Still);
            Assert.HasCount(2, designer.Requests);
            foreach (var request in designer.Requests)
                Assert.Contains("Сериал «Маяк»", request.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString()!);
        }
        finally { await queue.StopAsync(default); }
    }

    [TestMethod]
    public async Task SelectionStopsAtSharedLimitAndResumesWithTheSavedBackdrop()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var designer = new Designer();
        var api = new Fixture { Model = designer };
        using var clients = api.Build(index);
        EnableArtwork(clients, limit: 1, recognition: true);
        await api.Prepare(index, clients, Tm);
        await Run(index, clients);
        var original = index.Movie.Title;
        await Improve(index, clients, "Logo");
        Assert.AreEqual(Problem.Daily, await clients.Llm.CheckAsync(default));
        Assert.AreEqual(original.Backdrop, index.Movie.Title.Backdrop);
        Assert.AreEqual("Draft", index.Sql("SELECT role FROM artwork_picks"));
        index.Store.Artwork.Prune(index.Store);
        index.Sql("UPDATE metadata_connections SET reset_utc = 0 WHERE provider = 'llm'");
        index.Restart();
        using var again = api.Build(index);
        await Improve(index, again);
        Assert.AreEqual(1, again.Llm.Info.Requests);
        Assert.HasCount(2, designer.Requests);
        Assert.AreEqual(2L, index.Sql("SELECT count(*) FROM artwork_picks"));
    }

    [TestMethod]
    public async Task SelectionProtocolFailureDoesNotPauseRecognition()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var designer = new Designer { Code = HttpStatusCode.BadRequest };
        var api = new Fixture { Model = designer };
        using var clients = api.Build(index);
        EnableArtwork(clients, recognition: true);
        await api.Prepare(index, clients, Tm);
        await Run(index, clients);
        var title = index.Movie.Title;
        await Improve(index, clients, "Error");
        Assert.AreEqual(Problem.InvalidRequest, clients.Llm.Info.ArtworkProblem);
        Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM artwork_selection_log WHERE outcome='Error' AND evaluation IS NULL"));
        Assert.IsTrue(clients.Llm.Available);
        Assert.IsFalse(clients.Llm.ArtworkAvailable);
        Assert.AreEqual(title.Backdrop, index.Movie.Title.Backdrop);
    }

    [TestMethod]
    public async Task SelectionDoesNotPublishAfterSettingsChange()
    {
        using var index = new Index();
        index.Add(1, "Маяк.2019.mkv");
        index.Scan(1);
        var designer = new Designer();
        var api = new Fixture { Model = designer };
        using var clients = api.Build(index);
        EnableArtwork(clients);
        await api.Prepare(index, clients, Tm);
        await Run(index, clients);
        var original = index.Movie.Title;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        designer.BeforeReply = _ =>
        {
            clients.Llm.SetTask("artwork", false);
            done.TrySetResult();
            return Task.CompletedTask;
        };
        var normal = new ArtworkWorker(index.Store, clients, () => { });
        var worker = new ArtworkSelectionWorker(index.Store, clients, normal, () => { }, () => { });
        try
        {
            worker.Tick(DateTime.UtcNow, 0, default);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { await worker.StopAsync(); }
        Assert.AreEqual(0L, index.Sql("SELECT count(*) FROM artwork_picks"));
        Assert.AreEqual(1, clients.Llm.Info.Requests);
        Assert.AreEqual(original.Backdrop, index.Movie.Title.Backdrop);
    }

    [TestMethod]
    public async Task SelectionRunsFourDistinctTitlesAndNeverOverdrawsTheLastRequest()
    {
        using var index = new Index();
        foreach (var name in new[] { "Маяк", "Туман", "Озеро", "Свет", "Город", "Дом" })
            index.Add(1, name + ".2019.mkv");
        index.Scan(1);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var designer = new Designer { BeforeReply = token => barrier.Task.WaitAsync(token), RejectBackdrop = true };
        var api = new Fixture { Model = designer };
        using var clients = api.Build(index);
        EnableArtwork(clients, limit: 5);
        var store = await api.Prepare(index, clients, Tm);
        for (var n = 1; n < 6; n++)
        {
            var job = store.Take(DateTime.UtcNow, clients.Tmdb.Revision!.Value)!;
            Assert.IsNotNull(job);
            var match = new MatchedTitle(new(Tm, "80"), "Маяк", "Beacon", 2019, ExpiresUtc: DateTime.UtcNow.AddMonths(6));
            Assert.IsTrue(store.Complete(job, match, DateTime.UtcNow, clients.Tmdb));
        }
        await Run(index, clients);
        var normal = new ArtworkWorker(index.Store, clients, () => { });
        var worker = new ArtworkSelectionWorker(index.Store, clients, normal, () => { }, () => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            worker.Tick(DateTime.UtcNow, 0, timeout.Token);
            while (designer.Requests.Count < 4)
                await Task.Delay(20, timeout.Token);
            await Task.Delay(200, timeout.Token);
            Assert.HasCount(4, designer.Requests);
            Assert.AreEqual(4L, index.Sql("SELECT count(*) FROM artwork_jobs WHERE improve_stage = 'BackdropSent'"));
            barrier.SetResult();
            while (index.Sql("SELECT count(*) FROM artwork_jobs WHERE improve_stage = 'Done'") is not 5L)
            {
                worker.Tick(DateTime.UtcNow, 0, timeout.Token);
                await Task.Delay(20, timeout.Token);
            }
            Assert.HasCount(5, designer.Requests);
            Assert.AreEqual(5, clients.Llm.Info.Requests);
            Assert.AreEqual(1L, index.Sql("SELECT count(*) FROM artwork_jobs WHERE improve_stage = 'Backdrop'"));
        }
        finally { await worker.StopAsync(); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SelectionOnlyStandardBackdropCanCompeteAsFrameAgainstArt(bool chat)
    {
        var protocol = new LlmArtworkProtocol("Тест", true, 2020, false, [[1], [2], [3], [4], [5]], standardBackdropIndex: 2);
        var body = JsonSerializer.SerializeToElement(protocol.Body("test", chat, "xhigh"));
        var instructions = (chat ? body.GetProperty("messages")[0].GetProperty("content") : body.GetProperty("instructions")).GetString()!;
        Assert.Contains("Стандартный фон — B3.", instructions);
        var frame = new { kind = "Кадр", fit = "Подходит", note = "Сцена" };
        var art = Review(false, false);
        var symbol = new { kind = "Символ", fit = "Подходит", note = "Узор" };
        ArtworkAnswer Reply(object reviews, params string[] codes) => protocol.Receive(Envelope(chat, new
        {
            reviews,
            ranking = codes.Select(code => new { code, reason = "Композиция" })
        }), chat);

        var mixed = new { B1 = art, B2 = frame, B3 = frame, B4 = symbol, B5 = art };
        // Штатный фон участвует наравне с остальными, в том числе вне тройки.
        CollectionAssert.AreEqual(new[] { 2, 0, 3 }, Reply(mixed, "B3", "B1", "B4").Ranking);
        CollectionAssert.AreEqual(new[] { 0, 3, 2 }, Reply(mixed, "B1", "B4", "B3").Ranking);
        CollectionAssert.AreEqual(new[] { 0, 3, 4 }, Reply(mixed, "B1", "B4", "B5").Ranking);
        Assert.AreEqual(Problem.InvalidResponse, Reply(mixed, "B2", "B1").Problem);
        Assert.AreEqual(Problem.InvalidResponse, Reply(mixed, "B1", "B3", "B2").Problem);
        Assert.AreEqual(Problem.InvalidResponse, Reply(mixed, "B3", "B3").Problem);
        var caution = mixed with { B3 = frame with { fit = "С оговоркой" } };
        Assert.IsNull(Reply(caution, "B4", "B3").Problem);
        var bad = mixed with { B3 = frame with { fit = "Не подходит" } };
        Assert.AreEqual(Problem.InvalidResponse, Reply(bad, "B3").Problem);
        Assert.IsNull(Reply(bad, "B4").Problem);
        var onlySymbol = new { B1 = frame, B2 = frame, B3 = frame, B4 = symbol, B5 = frame };
        Assert.IsNull(Reply(onlySymbol, "B4", "B3").Problem);
        Assert.AreEqual(Problem.InvalidResponse, Reply(onlySymbol, "B4", "B1").Problem);
        var allFrames = new { B1 = frame, B2 = frame, B3 = frame, B4 = frame, B5 = frame };
        Assert.IsNull(Reply(allFrames, "B1").Problem);
        Assert.IsNull(Reply(allFrames, "B3").Problem);
        Assert.AreEqual(Problem.InvalidResponse, Reply(allFrames, "B3", "B1").Problem);
    }

    [TestMethod]
    public void SelectionDoesNotInferTheStandardFromTheTitleOrFirstPosition()
    {
        var protocol = new LlmArtworkProtocol("Стандартный фон — B1.", false, null, false, [[1], [2]]);
        var body = JsonSerializer.SerializeToElement(protocol.Body("test", false, "xhigh"));
        Assert.DoesNotContain("Стандартный фон — B1.", body.GetProperty("instructions").GetString()!);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new LlmArtworkProtocol("Тест", false, null, false, [[1]], 1).Body("test", false, "xhigh"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new LlmArtworkProtocol("Тест", false, null, true, [[1]], 0).Body("test", false, "xhigh"));
    }

    [TestMethod]
    public void SelectionRejectsInvalidRankingAndKeepsFramesOnlyAsFallback()
    {
        var protocol = new LlmArtworkProtocol("Тест", false, 2020, false, [[1], [2]]);
        var frame = new { kind = "Кадр", fit = "Подходит", note = "Сцена" };
        ArtworkAnswer Reply(object reviews, params string[] codes) => protocol.Receive(Envelope(false, new
        {
            reviews,
            ranking = codes.Select(code => new { code, reason = "Тест" })
        }), false);
        var art = new { B1 = frame, B2 = Review(false, false) };
        Assert.AreEqual(Problem.InvalidResponse, Reply(art, "B1").Problem);
        Assert.AreEqual(Problem.InvalidResponse, Reply(art, "B2", "B1").Problem);
        Assert.AreEqual(Problem.InvalidResponse, Reply(art, "B2", "B2").Problem);
        Assert.AreEqual(Problem.InvalidResponse, Reply(art, "B3").Problem);
        Assert.AreEqual(Problem.InvalidResponse, Reply(art).Problem);
        Assert.AreEqual(1, Reply(art, "B2").Ranking!.Single());
        Assert.AreEqual(0, Reply(new { B1 = frame, B2 = frame }, "B1").Ranking!.Single());
        Assert.AreEqual(Problem.InvalidResponse, Reply(new { B1 = frame, B2 = frame }, "B1", "B2").Problem);
    }

    [TestMethod]
    public void SelectionMatchesAndroidBackdropLightReferencePoints()
    {
        // Те же цвета и координаты, что в Android BackdropLightTest.
        using var bitmap = new Bitmap(640, 360);
        using (var g = Graphics.FromImage(bitmap))
        using (var red = new SolidBrush(Color.FromArgb(0x99, 0x1C, 0x36)))
        using (var cyan = new SolidBrush(Color.FromArgb(0x1C, 0xBF, 0xD4)))
        {
            g.Clear(Color.FromArgb(0x19, 0x27, 0x37));
            g.FillRectangle(red, 0, 0, 250, 360);
            g.FillRectangle(cyan, 500, 0, 140, 200);
        }
        var colors = BackdropLight.Render(bitmap);
        void Check(int x, int y, int r, int g, int b)
        {
            var p = Color.FromArgb(colors[y * BackdropLight.Width + x]);
            Assert.AreEqual(255, (int)p.A);
            Assert.IsTrue(Math.Abs(r - p.R) <= 2 && Math.Abs(g - p.G) <= 2 && Math.Abs(b - p.B) <= 2);
        }
        Check(5, 5, 84, 30, 53);
        Check(20, 80, 38, 39, 56);
        Check(90, 155, 7, 81, 99);
        Check(310, 175, 7, 97, 116);
        var mask = BackdropLight.Mask;
        Assert.AreEqual(255, (int)mask[239]);
        Assert.AreEqual(0, (int)mask[^1]);
        Assert.IsTrue(mask[90 * 240 + 239] is > 0 and < 255);
    }

    [TestMethod]
    public void SelectionPreservesExpandedGalleryAndTvGeometry()
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            backdrops = Enumerable.Range(1, 25).Select(n => new { file_path = $"/a{n}.jpg", width = 3840, height = 2160 }),
            logos = Enumerable.Range(1, 9).Select(n => new { file_path = $"/l{n}.png", width = 900, height = 90 }),
            posters = Enumerable.Range(1, 9).Select(n => new { file_path = $"/p{n}.jpg", width = 900, height = 1350 })
        });
        var rows = ArtworkLinks.Gallery(data, "en", extended: true);
        Assert.AreEqual(3, rows.Count(r => r.Role == ArtworkRole.Poster));
        var gallery = new ArtworkGallery(Tm, "80", DateTime.MaxValue, rows);
        var order = ArtworkCandidates.Order([gallery], false).Select(x => x.Candidate).ToArray();
        Assert.HasCount(25, order);
        Assert.AreEqual(rows.Where(r => r.Role == ArtworkRole.Backdrop).ElementAt(15), order[10]);
        Assert.AreEqual(9, ArtworkCandidates.Order([gallery], true).Count());
        Assert.AreEqual(new Rectangle(104, 132, 360, 180), ArtworkPreviewRenderer.LogoBounds(400, 200));
        Assert.AreEqual(new Rectangle(104, 228, 844, 84), ArtworkPreviewRenderer.LogoBounds(1000, 100));
    }
}
