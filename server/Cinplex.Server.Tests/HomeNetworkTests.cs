using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinplex.Server.Home;
using Cinplex.Server.Library;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class HomeNetworkTests
{
    private readonly TestFolders temp = new();
    private WebApplication panel;
    private HomeNetwork home;
    private readonly HomeBinding binding = new(IPAddress.Loopback, IPAddress.Loopback, 32, 0);
    private readonly HttpClient owner = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
    private readonly byte[] token = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] pin;

    public HomeNetworkTests()
    {
        panel = LocalServer.Build(temp.Data, _ => throw new InvalidOperationException(),
            timing: new ScanTiming { Stable = TimeSpan.FromHours(1), Tick = TimeSpan.FromHours(1) });
        home = panel.Services.GetRequiredService<HomeNetwork>();
        using var cert = new HomeStore(Folders).Certificate(binding.Host);
        pin = SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo());
    }

    private FolderStore Folders => panel.Services.GetRequiredService<FolderStore>();

    private async Task StartAutomatic(Func<NetworkSnapshot> snapshot, Func<FirewallState>? firewall = null)
    {
        await panel.DisposeAsync();
        panel = LocalServer.Build(temp.Data, _ => throw new InvalidOperationException(),
            home: new HomeRuntime(snapshot, firewall ?? (() => FirewallState.Allowed)));
        home = panel.Services.GetRequiredService<HomeNetwork>();
        await panel.StartAsync();
        owner.BaseAddress = new Uri(panel.Urls.Single());
        await home.RefreshAsync(CancellationToken.None);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        owner.Dispose();
        await panel.StopAsync();
        await panel.DisposeAsync();
        temp.Dispose();
    }

    private async Task Start()
    {
        await panel.StartAsync();
        owner.BaseAddress = new Uri(panel.Urls.Single());
        Assert.IsNull(home.Address);
        Assert.IsFalse(home.Access.Invite());
        Assert.IsTrue(await home.EnableAsync(binding));
    }

    private HttpClient Client(byte[]? bearer = null)
    {
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        handler.ServerCertificateCustomValidationCallback = (_, peer, _, errors) =>
            peer != null && errors == System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors &&
            peer.MatchesHostname(binding.Host.ToString()) && DateTime.Now >= peer.NotBefore &&
            DateTime.Now < peer.NotAfter && CryptographicOperations.FixedTimeEquals(pin,
                SHA256.HashData(peer.PublicKey.ExportSubjectPublicKeyInfo()));
        var client = new HttpClient(handler) { BaseAddress = home.Address };
        if (bearer != null)
            client.DefaultRequestHeaders.Authorization = new("Bearer", Convert.ToBase64String(bearer));
        return client;
    }

    private async Task<HttpStatusCode> Post(string action, Guid invitation = default, long device = 0, Guid profile = default)
    {
        var html = await owner.GetStringAsync("/devices");
        var csrf = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
        using var result = await owner.PostAsync("/devices", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf,
            ["action"] = action,
            ["profile"] = profile.ToString(),
            ["name"] = "TV",
            ["invitation"] = invitation.ToString(),
            ["device"] = device.ToString()
        }));
        return result.StatusCode;
    }

    [TestMethod]
    public async Task FirstTvInvitationStartsOnlyFromThePanel()
    {
        await StartAutomatic(() => new([new(binding, "Wi-Fi", "Тест")]));
        Assert.IsNotNull(home.Address);
        Assert.IsEmpty(home.Access.Devices);
        Assert.AreEqual(TvAction.None, home.Status.Action);
        Assert.Contains("Добавить устройство", WebUtility.HtmlDecode(await owner.GetStringAsync("/devices")));
        Assert.IsNull(home.Access.Current);

        Assert.AreEqual(HttpStatusCode.Found, await Post("invite"));
        var invitation = home.Access.Current;
        Assert.IsNotNull(invitation);
        Assert.AreEqual(HttpStatusCode.Found, await Post("cancel", invitation.Id));
        await home.RefreshAsync(default);
        Assert.IsNull(home.Access.Current);
        Assert.AreEqual(TvAction.None, home.Status.Action);
    }

    [TestMethod]
    public async Task FirewallRequestWaitsForPrivateNetworkAndRetriesOnlyFromPanel()
    {
        NetworkSnapshot snapshot = new([]);
        var permission = FirewallState.NeedsPermission;
        await StartAutomatic(() => snapshot, () => permission);
        var prompts = new List<TvStatus>();
        home.RequestPermission = prompts.Add;
        snapshot = new([], true, new NetworkProfile(Guid.NewGuid(), "Тест", NetworkCategory.Public));
        await home.RefreshAsync(default);
        Assert.AreEqual(TvAction.Private, home.Status.Action);
        Assert.IsEmpty(prompts);

        snapshot = new([new(binding, "Wi-Fi", "Тест")]);
        permission = FirewallState.Blocked;
        home.Recheck();
        await home.RefreshAsync(default);
        Assert.IsEmpty(prompts);
        Assert.AreEqual(HttpStatusCode.BadRequest, await Post("firewall"));
        permission = FirewallState.NeedsPermission;
        home.Recheck();
        await home.RefreshAsync(default);
        Assert.AreEqual(TvAction.Firewall, prompts.Single().Action);
        Assert.IsNull(home.Address);
        Assert.Contains("Повторить запрос разрешения", WebUtility.HtmlDecode(await owner.GetStringAsync("/devices")));

        await home.DisableAsync();
        Assert.IsTrue(await home.StartAutomaticAsync());
        await home.RefreshAsync(default);
        Assert.HasCount(1, prompts);
        Assert.AreEqual(HttpStatusCode.Found, await Post("firewall"));
        Assert.HasCount(2, prompts);
        permission = FirewallState.Allowed;
        home.Recheck();
        await home.RefreshAsync(default);
        Assert.IsNotNull(home.Address);
        Assert.IsNull(home.Access.Current);
        Assert.AreEqual(TvAction.None, home.Status.Action);
        Assert.AreEqual(HttpStatusCode.BadRequest, await Post("firewall"));
        Assert.HasCount(2, prompts);
    }

    [TestMethod]
    public async Task PanelRequestsOnlyTheCurrentNetworkPrompt()
    {
        var id = Guid.NewGuid();
        NetworkSnapshot snapshot = new([], true, new NetworkProfile(id, "Тест", NetworkCategory.Public));
        await StartAutomatic(() => snapshot);
        var prompts = new List<TvStatus>();
        home.RequestPermission = prompts.Add;
        var page = WebUtility.HtmlDecode(await owner.GetStringAsync("/devices"));
        Assert.Contains("Сделать домашнюю сеть частной", page);
        Assert.DoesNotContain("правой кнопкой", page);
        Assert.AreEqual(HttpStatusCode.BadRequest, await Post("private", profile: Guid.NewGuid()));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Post("firewall"));
        Assert.IsEmpty(prompts);
        Assert.AreEqual(HttpStatusCode.Found, await Post("private", profile: id));
        Assert.AreEqual(TvAction.Private, prompts.Single().Action);
        snapshot = new([]);
        await home.RefreshAsync(default);
        Assert.AreEqual(HttpStatusCode.BadRequest, await Post("private", profile: id));
        Assert.HasCount(1, prompts);
    }

    private async Task Pair(byte[] secret)
    {
        using var tv = Client();
        Assert.AreEqual(HttpStatusCode.Found, await Post("invite"));
        var hash = SHA256.HashData(secret);
        var commit = SHA256.HashData([.. pin, .. hash]);
        tv.DefaultRequestHeaders.Add("X-Cinplex-Commit", Convert.ToBase64String(commit));
        using var begin = await tv.PostAsync("/pair/begin", null);
        var nonce = Convert.FromBase64String(await begin.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await tv.PostAsync("/pair/begin", null)).StatusCode);
        tv.DefaultRequestHeaders.Add("X-Cinplex-Digest", Convert.ToBase64String(hash));
        Assert.AreEqual(HttpStatusCode.NoContent, (await tv.PostAsync("/pair/finish", null)).StatusCode);
        var request = home.Access.Current!;
        var digest = SHA256.HashData([.. pin, .. nonce, .. hash]);
        var code = (BinaryPrimitives.ReadUInt32BigEndian(digest) % 10_000).ToString("D4");
        Assert.AreEqual(code, request.Code);
        var html = await owner.GetStringAsync("/devices");
        Assert.Contains($"<div class=\"code\">{code}</div>", html);
        var approve = html.IndexOf("value=\"approve\"", StringComparison.Ordinal);
        Assert.IsTrue(approve >= 0 && approve < html.IndexOf("value=\"disable\"", StringComparison.Ordinal));
        var status = await owner.GetStringAsync("/tv-status");
        Assert.Contains("waiting", status);
        Assert.DoesNotContain("code", status);
        Assert.DoesNotContain(Convert.ToBase64String(hash), html);
        using var pending = Client(secret);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await pending.GetAsync("/api/v1/server")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Found, await Post("approve", request.Id));
        Assert.IsNull(home.Access.Current);
        Assert.IsFalse(home.Access.Decide(request.Id, "stale"));
    }

    [TestMethod]
    public async Task ServerDiagnosticsWithoutTv()
    {
        await panel.StartAsync();
        owner.BaseAddress = new Uri(panel.Urls.Single());
        Assert.IsNull(home.Address);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await owner.PostAsync("/diagnostics", null)).StatusCode);
        async Task Command(string action)
        {
            var html = await owner.GetStringAsync("/diagnostics");
            var csrf = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            using var response = await owner.PostAsync("/diagnostics", new FormUrlEncodedContent(
                new Dictionary<string, string> { ["__RequestVerificationToken"] = csrf, ["action"] = action }));
            Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
        }
        await Command("start");
        Assert.IsTrue(home.Reports.Local.Recording);
        await Command("stop");
        Assert.IsFalse(home.Reports.Local.Recording);
        await Command("save");
        var archive = home.Reports.Archive.List().Single();
        using (var zip = System.IO.Compression.ZipFile.OpenRead(archive.FullName))
        {
            Assert.IsNotNull(zip.GetEntry("summary.txt"));
            Assert.IsNotNull(zip.GetEntry("server.jsonl"));
            Assert.IsNull(zip.GetEntry("client.jsonl"));
        }
        Assert.Contains(archive.Name, await owner.GetStringAsync("/diagnostics"));
        await Command("discard");
        Assert.IsFalse(home.Reports.Local.Exists);
        Assert.IsTrue(File.Exists(archive.FullName));
        Assert.IsNull(home.Address);
    }

    [TestMethod]
    public async Task PrivateDiagnosticsWithPlayback()
    {
        var source = temp.Create("video");
        var content = new byte[200000];
        Random.Shared.NextBytes(content);
        File.WriteAllBytes(Path.Combine(source, "PrivateName.mkv"), content);
        Assert.IsNull(Folders.Add(source));
        await Start();
        using var anonymous = Client();
        const string api = "/api/v1/diagnostics";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(api + "/start", null)).StatusCode);
        await Pair(token);
        using var tv = Client(token);
        Assert.AreEqual(HttpStatusCode.NotFound, (await tv.GetAsync("/diagnostics")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await owner.PostAsync(api + "/start", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await owner.GetAsync("/diagnostics")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await tv.PostAsync(api + "/start", null)).StatusCode);
        var library = panel.Services.GetRequiredService<LibraryStore>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (library.Results().GetValueOrDefault(1)?.State != ScanState.Ready)
            await Task.Delay(20, limit.Token);
        var file = library.Browse(1)!.Children.Single();
        using var head = await tv.SendAsync(new(HttpMethod.Head, $"/media/{file.VariantId}"));
        var url = head.Content.Headers.ContentLocation!;
        tv.DefaultRequestHeaders.Add("X-Cinplex-Request", "124");
        tv.DefaultRequestHeaders.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 150099);
        CollectionAssert.AreEqual(content[100..150100], await tv.GetByteArrayAsync(url));
        tv.DefaultRequestHeaders.Range = null;
        async Task<HttpStatusCode> Upload(string body)
        {
            using var data = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));
            data.Headers.ContentType = new("application/x-ndjson");
            using var result = await tv.PostAsync(api + "/send/full", data);
            return result.StatusCode;
        }
        tv.DefaultRequestHeaders.Add("X-Cinplex-Offset", "17");
        tv.DefaultRequestHeaders.ExpectContinue = true;
        Assert.AreEqual(HttpStatusCode.BadRequest, await Upload("""{"ms":12,"kind":"error","secret":"abc"}"""));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Upload(new string('a', ReportWindow.Limit + 1)));
        Assert.AreEqual(HttpStatusCode.NoContent, (await tv.PostAsync(api + "/stop", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, await Upload("""{"ms":1200,"kind":"mark","positionMs":32000}"""));
        var archive = home.Reports.Archive.List().Single();
        using var zip = System.IO.Compression.ZipFile.OpenRead(archive.FullName);
        Assert.AreEqual(3, zip.Entries.Count);
        using var serverLog = new StreamReader(zip.GetEntry("server.jsonl")!.Open());
        var lines = serverLog.ReadToEnd();
        StringAssert.Contains(lines, "\"request\":124");
        // Такт фонового замера может разделить даже короткий ответ.
        var intervals = lines.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(item => item.GetProperty("kind").GetString() == "transfer" &&
                           item.GetProperty("request").GetInt64() == 124)
            .Select(item => item.GetProperty("data")).ToArray();
        Assert.AreEqual(150000L, intervals.Sum(item => item.GetProperty("readBytes").GetInt64()));
        Assert.AreEqual(150000L, intervals.Sum(item => item.GetProperty("sentBytes").GetInt64()));
        Assert.DoesNotContain("PrivateName", lines);
        Assert.DoesNotContain(url.ToString(), lines);
        Assert.DoesNotContain(Convert.ToBase64String(token), lines);
        using var summary = new StreamReader(zip.GetEntry("summary.txt")!.Open());
        StringAssert.Contains(summary.ReadToEnd(), "00:00:32");
        Assert.AreEqual(HttpStatusCode.NoContent, (await tv.PostAsync(api + "/discard", null)).StatusCode);
    }

    [TestMethod]
    public async Task OnlyClientRoutesAfterLocalApproval()
    {
        await Start();
        using var guest = Client();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await owner.PostAsync("/devices", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await guest.PostAsync("/pair/begin", null)).StatusCode);
        foreach (var path in new[] { "/api/v1/server", "/api/v1/sources", "/artwork/1/x/1/1/x", "/posters/1/key",
            "/api/v1/images/posters/1/key", "/api/v1/continue", "/api/v1/movies", "/api/v1/series",
            "/api/v1/search?q=test", "/api/v1/variants/1", "/api/v1/series/1/seasons/1",
            "/media/1", "/media/1/version", "/devices", "/settings", "/tv-status", "/health" })
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await guest.GetAsync(path)).StatusCode);
        await Pair(token);
        using var tv = Client(token);
        foreach (var path in new[] { "/", "/settings", "/devices", "/videos", "/health", "/tv-status", "/panel.js", "/brand.svg", "/lens.png", "/archive.png",
            "/library-version", "/artwork/1/x/1/1/x", "/posters/1/key" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await tv.GetAsync(path)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await tv.PostAsync("/devices", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await tv.GetAsync("/api/v1/server")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await tv.GetAsync("/api/v1/server?x=y")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await tv.GetAsync("/api/v1/search?q=test&limit=10")).StatusCode);
        foreach (var path in new[] { "/api/v1/movies?limit=101", "/api/v1/movies?offset=-1", "/api/v1/series?q=x",
            "/api/v1/search", "/api/v1/search?q=x&q=y", "/api/v1/search?q=" + new string('a', 513),
            "/api/v1/continue?limit=0", "/api/v1/movies/1?limit=1", "/media/1?x=y", "/api/v1/search?q=test&token=x" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await tv.GetAsync(path)).StatusCode, path);
        tv.DefaultRequestHeaders.Host = $"{binding.Host}:1";
        Assert.AreEqual(HttpStatusCode.BadRequest, (await tv.GetAsync("/api/v1/server")).StatusCode);
        using var wrong = Client(RandomNumberGenerator.GetBytes(32));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/v1/sources")).StatusCode);
    }

    [TestMethod]
    public async Task WatchWritesRequirePairedDeviceVersionSessionAndOrderedPoints()
    {
        var source = temp.Create("video");
        File.WriteAllText(Path.Combine(source, "Маяк.2019.mkv"), "synthetic");
        Assert.IsNull(Folders.Add(source));
        await Start();
        var library = panel.Services.GetRequiredService<LibraryStore>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (library.Results().GetValueOrDefault(1)?.State != ScanState.Ready)
            await Task.Delay(20, limit.Token);
        var file = library.Browse(1)!.Children.Single();
        var path = $"/api/v1/playback/{file.VariantId}";
        using var guest = Client();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await guest.PostAsync(path + "/start", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await owner.PostAsync(path + "/start", null)).StatusCode);
        await Pair(token);
        using var tv = Client(token);
        Assert.AreEqual(HttpStatusCode.NotFound, (await tv.PostAsync(path + "/start", null)).StatusCode);
        using var head = await tv.SendAsync(new(HttpMethod.Head, $"/media/{file.VariantId}"));
        var version = head.Content.Headers.ContentLocation!.ToString().Split('/')[^1];
        tv.DefaultRequestHeaders.Add("X-Cinplex-Version", version);
        using var started = await tv.PostAsync(path + "/start", null);
        started.EnsureSuccessStatusCode();
        var playback = panel.Services.GetRequiredService<PlaybackGuard>();
        Assert.IsFalse(playback.Idle);
        using var reply = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var session = reply.RootElement.GetProperty("sessionId").GetString();
        async Task<HttpStatusCode> Report(HttpClient client, string sequence, string position, string reason,
            string duration = "60000")
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, path + "/progress");
            request.Headers.Add("X-Cinplex-Session", session);
            request.Headers.Add("X-Cinplex-Sequence", sequence);
            request.Headers.Add("X-Cinplex-Position", position);
            request.Headers.Add("X-Cinplex-Duration", duration);
            request.Headers.Add("X-Cinplex-Event", reason);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
        Assert.AreEqual(HttpStatusCode.BadRequest, await Report(tv, "0", "35000", "save"));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Report(tv, "1", "-1", "save"));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Report(tv, "1", "65000", "save"));
        Assert.AreEqual(HttpStatusCode.BadRequest, await Report(tv, "1", "50000", "other"));
        var other = RandomNumberGenerator.GetBytes(32);
        await Pair(other);
        using var another = Client(other);
        Assert.AreEqual(HttpStatusCode.Conflict, await Report(another, "1", "35000", "save"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Report(tv, "2", "54000", "save"));
        Assert.AreEqual(HttpStatusCode.Conflict, await Report(tv, "1", "35000", "exit"));
        Assert.IsFalse(playback.Idle);
        Assert.AreEqual(HttpStatusCode.Conflict, await Report(tv, "1", "35000", "save"));
        var detail = await tv.GetStringAsync($"/api/v1/sources/1/videos/{file.Id}");
        Assert.DoesNotContain(session!, detail);
        Assert.DoesNotContain("deviceId", detail);
        var card = $"/movies/{library.Titles(false).Single().Id}";
        Assert.Contains("00:00:54", await owner.GetStringAsync(card));
        Assert.Contains("00:00:54", await owner.GetStringAsync("/videos?source=1"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Report(tv, "3", "54000", "exit"));
        Assert.IsTrue(playback.Idle);
        Assert.AreEqual(HttpStatusCode.Conflict, await Report(tv, "4", "35000", "save"));
        Assert.Contains("Просмотрено", WebUtility.HtmlDecode(await owner.GetStringAsync(card)));
        Assert.Contains("Просмотрено", WebUtility.HtmlDecode(await owner.GetStringAsync("/videos?source=1")));
        using var next = await tv.PostAsync(path + "/start", null);
        using var nextReply = JsonDocument.Parse(await next.Content.ReadAsStringAsync());
        session = nextReply.RootElement.GetProperty("sessionId").GetString();
        Assert.AreEqual(HttpStatusCode.BadRequest, await Report(tv, "1", "0", "unwatched"));
        Assert.AreEqual(HttpStatusCode.Conflict, await Report(another, "1", "0", "unwatched", "0"));
        Assert.AreEqual(HttpStatusCode.NoContent, await Report(tv, "1", "0", "unwatched", "0"));
        Assert.IsTrue(playback.Idle);
        Assert.AreEqual(HttpStatusCode.Conflict, await Report(tv, "2", "0", "ended"));
        Assert.DoesNotContain("Просмотрено", WebUtility.HtmlDecode(await owner.GetStringAsync(card)));
        Assert.DoesNotContain("Просмотрено", WebUtility.HtmlDecode(await owner.GetStringAsync("/videos?source=1")));
    }

    [TestMethod]
    public async Task RevokeAbortsOpenResponseAndBlocksVersionWhileOtherDeviceWorks()
    {
        var source = temp.Create("video");
        using (var stream = File.Create(Path.Combine(source, "sample.mp4")))
        {
            TestFolders.SetSparseLength(stream, 512L << 20);
            stream.Write([1, 2, 3]);
        }
        Assert.IsNull(Folders.Add(source));
        await Start();
        var library = panel.Services.GetRequiredService<LibraryStore>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (library.Results().GetValueOrDefault(1)?.State != ScanState.Ready)
            await Task.Delay(20, limit.Token);
        var root = library.ClientSources().Single();
        var file = library.ClientDirectory(root.Id, root.RootId)!.Single();
        await Pair(token);
        var id = home.Access.Devices.Single().Id;
        var second = RandomNumberGenerator.GetBytes(32);
        await Pair(second);
        using var tv = Client(token);
        using var head = await tv.SendAsync(new(HttpMethod.Head, $"/media/{file.VariantId}"));
        var path = head.Content.Headers.ContentLocation!;
        using var transfer = await tv.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        var input = await transfer.Content.ReadAsStreamAsync();
        Assert.AreEqual(1, input.ReadByte());
        Assert.AreEqual(HttpStatusCode.Found, await Post("revoke", device: id));
        await Assert.ThrowsAsync<IOException>(() => input.CopyToAsync(Stream.Null, limit.Token));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await tv.GetAsync(path)).StatusCode);
        using var other = Client(second);
        other.DefaultRequestHeaders.Range = new(1, 2);
        using var range = await other.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.PartialContent, range.StatusCode);
        CollectionAssert.AreEqual(new byte[] { 2, 3 }, await range.Content.ReadAsByteArrayAsync());
        using var streaming = Client(second);
        using var active = await streaming.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        var body = await active.Content.ReadAsStreamAsync();
        Assert.AreEqual(1, body.ReadByte());
        Assert.AreEqual(HttpStatusCode.Found, await Post("disable"));
        await Assert.ThrowsAsync<IOException>(() => body.CopyToAsync(Stream.Null, limit.Token));
        Assert.IsNull(home.Address);
        Assert.IsTrue(await home.EnableAsync(binding));
        using var again = Client(second);
        Assert.AreEqual(HttpStatusCode.OK, (await again.GetAsync("/api/v1/server")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await again.GetAsync(path)).StatusCode);
        var saved = home.Access.Devices.Single();
        await panel.StopAsync();
        await using var restarted = LocalServer.Build(temp.Data, _ => throw new InvalidOperationException(),
            timing: new ScanTiming { Stable = TimeSpan.FromHours(1), Tick = TimeSpan.FromHours(1) });
        await restarted.StartAsync();
        try
        {
            var network = restarted.Services.GetRequiredService<HomeNetwork>();
            Assert.IsNull(network.Address);
            Assert.AreEqual(saved, network.Access.Devices.Single());
            Assert.IsTrue(await network.EnableAsync(binding));
            using var accepted = Client(second);
            using var denied = Client(token);
            accepted.BaseAddress = denied.BaseAddress = network.Address;
            Assert.AreEqual(HttpStatusCode.OK, (await accepted.GetAsync("/api/v1/server")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await denied.GetAsync("/api/v1/server")).StatusCode);
        }
        finally { await restarted.StopAsync(); }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public void ExpiredCancelledOrChangedExchangeCannotGrantAccess()
    {
        var time = new Clock();
        var access = new DeviceAccess(new HomeStore(Folders), time);
        access.SetServer(pin);
        Assert.IsTrue(access.Invite());
        var first = access.Current!;
        Assert.IsNull(access.Begin("bad"));
        Assert.IsNotNull(access.Begin(Convert.ToBase64String(SHA256.HashData([.. pin, .. token]))));
        Assert.IsFalse(access.Finish(Convert.ToBase64String(pin)));
        Assert.IsFalse(access.Decide(first.Id, "TV"));
        Assert.IsTrue(access.Finish(Convert.ToBase64String(token)));
        time.Now = first.Expires;
        Assert.IsFalse(access.Decide(first.Id, "TV"));
        Assert.IsTrue(access.Invite());
        Assert.IsFalse(access.Decide(first.Id, null));
        Assert.IsTrue(access.Decide(access.Current!.Id, null));
        Assert.IsFalse(access.Finish(Convert.ToBase64String(token)));
        Assert.IsEmpty(access.Devices);
    }

    [TestMethod]
    public async Task BrokenProtectedKeyNeverEnablesListenerOrReplacesIdentity()
    {
        await panel.StartAsync();
        using var db = Folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE home_identity SET protected_key = zeroblob(32)";
        command.ExecuteNonQuery();
        await Assert.ThrowsAsync<CryptographicException>(() => home.EnableAsync(binding));
        Assert.IsNull(home.Address);
        Assert.IsFalse(home.Access.Invite());
        command.CommandText = "SELECT protected_key FROM home_identity";
        CollectionAssert.AreEqual(new byte[32], (byte[])command.ExecuteScalar()!);
    }

    [TestMethod]
    public async Task BusyPortsFallBackWithoutResettingTheListenerOrTheGrant()
    {
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.ExclusiveAddressUse = true;
        taken.Start();
        var preferred = binding with { Port = ((IPEndPoint)taken.LocalEndpoint).Port };
        await StartAutomatic(() => new([new(preferred, "Wi-Fi", "Тест")]));
        var first = home.Address!;
        Assert.AreNotEqual(preferred.Port, first.Port);
        Assert.Contains(first.Authority, await owner.GetStringAsync("/devices"));
        Assert.IsTrue(home.Access.Invite());
        var invitation = home.Access.Current;
        await home.RefreshAsync(CancellationToken.None);
        Assert.AreSame(invitation, home.Access.Current);
        Assert.AreEqual(first, home.Address);

        Assert.IsTrue(home.Access.Decide(invitation!.Id, null));
        await Pair(token);
        await home.DisableAsync();
        taken.Stop();
        Assert.IsTrue(await home.StartAutomaticAsync());
        await home.RefreshAsync(CancellationToken.None);
        Assert.AreEqual(preferred.Port, home.Address!.Port);
        using var connected = Client(token);
        Assert.AreEqual(HttpStatusCode.OK, (await connected.GetAsync("/api/v1/server")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await connected.GetAsync("/devices")).StatusCode);
    }

    [TestMethod]
    public async Task WatcherWaitsForPrivateNetworkAndKeepsGrants()
    {
        var first = binding with { Adapter = Guid.NewGuid(), Profile = Guid.NewGuid() };
        NetworkSnapshot snapshot = new([new(first, "Wi-Fi", "Тест")]);
        await StartAutomatic(() => snapshot);
        Assert.IsNull(home.DiscoveryName);
        await Pair(token);
        var address = home.Address;
        await home.RefreshAsync(CancellationToken.None);
        Assert.AreEqual(address, home.Address);
        Assert.IsTrue(home.Access.Invite());
        snapshot = new([], true, new NetworkProfile(first.Profile, "Тест", NetworkCategory.Public));
        await home.RefreshAsync(CancellationToken.None);
        Assert.IsNull(home.Address);
        Assert.IsNull(home.Access.Current);
        Assert.IsTrue(home.Enabled);
        snapshot = new([]);
        await home.RefreshAsync(CancellationToken.None);
        Assert.IsNull(home.Address);
        var other = first with { Adapter = Guid.NewGuid(), Profile = Guid.NewGuid() };
        snapshot = new([new(other, "Ethernet", "Другая частная сеть")]);
        await home.RefreshAsync(CancellationToken.None);
        using var connected = Client(token);
        Assert.AreEqual(HttpStatusCode.OK, (await connected.GetAsync("/api/v1/server")).StatusCode);
        await home.DisableAsync();
        await home.RefreshAsync(CancellationToken.None);
        Assert.IsFalse(home.Enabled);
        Assert.IsNull(home.Address);
    }

    [TestMethod]
    public void DhcpFollowsOnlyUnambiguousAddressOnSameNetwork()
    {
        var before = binding with { Profile = Guid.NewGuid(), Adapter = Guid.NewGuid() };
        var ip = IPAddress.Parse("192.0.2.42");
        var next = before with { Listen = ip, Host = ip };
        Assert.AreEqual(next, before.Follow([next]));
        Assert.AreEqual(before, before.Follow([next, before]));
        Assert.IsNull(before.Follow([next, next with { Listen = IPAddress.Parse("192.0.2.43") }]));
        Assert.IsNull(before.Follow([next with { Adapter = Guid.NewGuid() }]));
        Assert.IsNull(before.Follow([next with { Profile = Guid.NewGuid() }]));
        Assert.IsNull((before with { Profile = Guid.Empty }).Follow([next with { Profile = Guid.Empty }]));
    }

    [TestMethod]
    public void NewAddressChangesCertificateNameButKeepsPairedKey()
    {
        var next = IPAddress.Parse("192.0.2.42");
        using var cert = new HomeStore(Folders).Certificate(next);
        Assert.IsTrue(cert.MatchesHostname(next.ToString()));
        Assert.IsFalse(cert.MatchesHostname(binding.Host.ToString()));
        CollectionAssert.AreEqual(pin, SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));
    }

    [TestMethod]
    public void HomeBindingRequiresPrivatePeerOnSelectedSubnet()
    {
        var ip = IPAddress.Parse("192.168.10.17");
        var subnet = new HomeBinding(ip, ip, 25, HomeBinding.HomePort);
        Assert.IsTrue(subnet.Allows(IPAddress.Parse("192.168.10.110")));
        Assert.IsFalse(subnet.Allows(IPAddress.Parse("192.168.10.150")));
        Assert.IsFalse(subnet.Allows(IPAddress.Parse("203.0.113.1")));
        Assert.IsFalse(subnet.Allows(IPAddress.Loopback));
    }
}
