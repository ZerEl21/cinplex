using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class ServerUpdateTests
{
    private const string Next = "999.1.2";
    private const string Name = "Cinplex-Server-" + Next + "-win-x64.exe";

    private sealed class Releases : HttpMessageHandler
    {
        internal string Tag { get; set; } = "v" + Next;
        internal string Installer { get; set; } = Name;
        internal string[] Extra { get; set; } = [];
        internal bool Prerelease { get; set; }
        internal bool Draft { get; set; }
        internal bool Missing { get; set; }
        internal bool Offline { get; set; }
        internal byte[] Payload { get; } = "synthetic installer"u8.ToArray();
        internal byte[] Signature { get; set; } = [];
        internal int Downloads { get; private set; }
        internal int Checks { get; private set; }
        internal Action? OnDownload { get; set; }

        internal void Sign(RSA key, string name = Name) =>
            Signature = key.SignData([.. Encoding.UTF8.GetBytes(name + "\n"), .. Payload],
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.IsNull(request.Headers.Authorization);
            Assert.AreEqual(HttpMethod.Get, request.Method);
            var url = request.RequestUri!.AbsoluteUri;
            if (Offline)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (url == "https://api.github.com/repos/example/cinplex/releases/latest")
            {
                Checks++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        tag_name = Tag,
                        draft = Draft,
                        prerelease = Prerelease,
                        assets = new[] { Installer, Missing ? "other" : Installer + ".sig" }.Concat(Extra)
                            .Select(name => new { name, browser_download_url = "https://other.invalid/" })
                    })
                });
            }
            var file = $"https://github.com/example/cinplex/releases/download/{Tag}/{Installer}";
            Assert.IsTrue(url == file || url == file + ".sig");
            Downloads++;
            if (url == file)
                OnDownload?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(url == file ? Payload : Signature)
            });
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Task<bool> NoPrompt(string version, CancellationToken token) =>
        throw new AssertFailedException("Неожиданный запрос подтверждения.");

    [TestMethod]
    public async Task TomorrowIsTwentyFourHoursAfterDismissalEvenAcrossRestart()
    {
        using var temp = new TestFolders();
        var releases = new Releases();
        using var http = new HttpClient(releases);
        var clock = new Clock();
        ServerUpdates Start() => new(http, "example/cinplex", [], temp.Data, () => Assert.Fail(), clock);
        using (var updates = Start())
        {
            Assert.AreEqual(UpdateMode.Ask, updates.Mode);
            await updates.CheckScheduledAsync((version, _) =>
            {
                Assert.AreEqual(Next, version);
                clock.Now = clock.Now.AddHours(2);
                return Task.FromResult(false);
            }, default);
        }
        using var again = Start();
        clock.Now = clock.Now.AddHours(24).AddSeconds(-1);
        await again.CheckScheduledAsync(NoPrompt, default);
        Assert.AreEqual(1, releases.Checks);
        clock.Now = clock.Now.AddSeconds(1);
        await again.CheckScheduledAsync((_, _) => Task.FromResult(false), default);
        Assert.AreEqual(2, releases.Checks);
        Assert.AreEqual(0, releases.Downloads);
        Assert.IsTrue(again.SetMode(UpdateMode.Manual));
        using var manual = Start();
        clock.Now = clock.Now.AddDays(10);
        await manual.CheckScheduledAsync(NoPrompt, default);
        Assert.AreEqual(2, releases.Checks);
        Assert.AreEqual(Next, (await manual.RequestAsync(null, default)).Version);
        Assert.AreEqual(3, releases.Checks);
    }

    [TestMethod]
    [DataRow("Ask")]
    [DataRow("Automatic")]
    public async Task OnlyInstallWhileIdleAndAfterVerifyingSignature(string setting)
    {
        using var temp = new TestFolders();
        using var key = RSA.Create(2048);
        var releases = new Releases();
        releases.Sign(key, Name + ".other");
        using var http = new HttpClient(releases);
        var clock = new Clock();
        var exits = 0;
        using var updates = new ServerUpdates(http, "example/cinplex", key.ExportSubjectPublicKeyInfo(),
            temp.Data, () => exits++, clock);
        var mode = Enum.Parse<UpdateMode>(setting);
        Assert.IsTrue(updates.SetMode(mode));
        var asked = 0;
        Task<bool> Confirm(string version, CancellationToken token)
        {
            asked++;
            return Task.FromResult(true);
        }
        var playback = updates.Playback;
        var session = Guid.NewGuid();
        playback.Start(1, session);
        playback.Start(2, Guid.NewGuid());
        playback.Finish(1, Guid.NewGuid());
        playback.Forget(2);
        await updates.CheckScheduledAsync(Confirm, default);
        Assert.AreEqual(0, releases.Checks);
        Assert.IsFalse((await updates.RequestAsync(Next, default)).Installing);
        Assert.AreEqual(0, releases.Downloads);
        playback.Finish(1, session);
        using (playback.TryRead())
            await updates.CheckScheduledAsync(Confirm, default);
        Assert.AreEqual(1, releases.Checks);
        await updates.CheckScheduledAsync(Confirm, default);
        Assert.IsNull(updates.Pending);
        Assert.AreEqual(0, exits);
        releases.Sign(key);
        clock.Now = clock.Now.AddDays(1);
        await updates.CheckScheduledAsync(Confirm, default);
        Assert.AreEqual(mode == UpdateMode.Ask ? 2 : 0, asked);
        Assert.AreEqual(1, exits);
        Assert.IsNotNull(updates.Pending);
        Assert.IsNull(playback.TryRead());
    }

    [TestMethod]
    public async Task StartingPlaybackOrDisablingAutomaticUpdatesDuringDownloadCancelsRestart()
    {
        using var temp = new TestFolders();
        using var key = RSA.Create(2048);
        var releases = new Releases();
        releases.Sign(key);
        using var http = new HttpClient(releases);
        var clock = new Clock();
        using var updates = new ServerUpdates(http, "example/cinplex", key.ExportSubjectPublicKeyInfo(),
            temp.Data, () => Assert.Fail(), clock);
        Assert.IsTrue(updates.SetMode(UpdateMode.Automatic));
        releases.OnDownload = () => updates.Playback.Start(1, Guid.NewGuid());
        await updates.CheckScheduledAsync(NoPrompt, default);
        Assert.IsNull(updates.Pending);
        updates.Playback.Forget(1);
        clock.Now = clock.Now.AddDays(1);
        releases.OnDownload = () => Assert.IsTrue(updates.SetMode(UpdateMode.Manual));
        await updates.CheckScheduledAsync(NoPrompt, default);
        Assert.IsNull(updates.Pending);
        Assert.AreEqual(4, releases.Downloads);
        Assert.AreEqual(UpdateMode.Manual, updates.Mode);
    }

    [TestMethod]
    public async Task OnlyStableNewerCompleteReleaseCanBeSelected()
    {
        using var temp = new TestFolders();
        var releases = new Releases();
        using var http = new HttpClient(releases);
        using var updates = new ServerUpdates(http, "example/cinplex", [], temp.Data, () => Assert.Fail());
        foreach (var tag in new[] { "../other", "v0.0.1", "v" + ServerUpdates.Current, "v1.2.3-beta", "v1.02.3" })
        {
            releases.Tag = tag;
            Assert.IsNull((await updates.RequestAsync(Next, default)).Version);
        }
        releases.Tag = "v" + Next;
        releases.Offline = true;
        Assert.IsNull((await updates.RequestAsync(Next, default)).Version);
        releases.Offline = false;
        releases.Prerelease = true;
        Assert.IsNull((await updates.RequestAsync(Next, default)).Version);
        releases.Prerelease = false;
        releases.Draft = true;
        Assert.IsNull((await updates.RequestAsync(Next, default)).Version);
        releases.Draft = false;
        releases.Missing = true;
        Assert.IsNull((await updates.RequestAsync(Next, default)).Version);
        releases.Missing = false;
        Assert.AreEqual(Next, (await updates.RequestAsync("998.1.2", default)).Version);
        Assert.AreEqual(0, releases.Downloads);
        Assert.IsNull(updates.Pending);
    }

    [TestMethod]
    public async Task TvOnlyReleaseKeepsServerNameAndSignatureUnderNewTag()
    {
        using var temp = new TestFolders();
        using var key = RSA.Create(2048);
        var releases = new Releases { Tag = "v999.2.0", Extra = ["Cinplex-TV-999.2.0.apk"] };
        using var http = new HttpClient(releases);
        using var updates = new ServerUpdates(http, "example/cinplex", key.ExportSubjectPublicKeyInfo(), temp.Data, () => Assert.Fail());
        foreach (var installed in new[] { ServerUpdates.Current, "0.8.0" })
        {
            releases.Installer = Name.Replace(Next, installed);
            var result = await updates.RequestAsync(Next, default);
            Assert.IsNull(result.Version);
            Assert.IsFalse(result.Retry);
        }
        releases.Installer = Name;
        releases.Sign(key);
        Assert.AreEqual(Next, (await updates.RequestAsync("999.2.0", default)).Version);
        Assert.AreEqual(0, releases.Downloads);
        Assert.IsTrue((await updates.RequestAsync(Next, default)).Installing);
        Assert.AreEqual(2, releases.Downloads);
    }

    [TestMethod]
    public async Task AmbiguousOrInvalidServerAssetsAreRejected()
    {
        using var temp = new TestFolders();
        var releases = new Releases();
        using var http = new HttpClient(releases);
        using var updates = new ServerUpdates(http, "example/cinplex", [], temp.Data, () => Assert.Fail());
        foreach (var invalid in new[] { "999.1.3", "999.01.2", "999.1.2.0", "../999.1.2", "999.1.2-beta", "" })
        {
            releases.Installer = Name.Replace(Next, invalid);
            Assert.IsTrue((await updates.RequestAsync(Next, default)).Retry);
        }
        releases.Installer = Name;
        foreach (var extra in new[] { Name, Name + ".sig", Name.Replace(Next, "998.1.2") })
        {
            releases.Extra = [extra];
            Assert.IsTrue((await updates.RequestAsync(Next, default)).Retry);
        }
        Assert.AreEqual(0, releases.Downloads);
    }

    [TestMethod]
    public async Task AlteredOrRenamedInstallerDoesNotStopServer()
    {
        using var temp = new TestFolders();
        using var key = RSA.Create(2048);
        var releases = new Releases();
        using var http = new HttpClient(releases);
        using var updates = new ServerUpdates(http, "example/cinplex", key.ExportSubjectPublicKeyInfo(), temp.Data, () => Assert.Fail());
        releases.Sign(key, Name.Replace(Next, "0.0.1"));
        Assert.IsFalse((await updates.RequestAsync(Next, default)).Installing);
        releases.Sign(key);
        releases.Payload[0]++;
        Assert.IsFalse((await updates.RequestAsync(Next, default)).Installing);
        Assert.IsNull(updates.Pending);
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(temp.Data, "Updates")));
        releases.Payload[0]--;
        Assert.IsTrue((await updates.RequestAsync(Next, default)).Installing);
        Assert.ThrowsExactly<IOException>(() => File.WriteAllText(updates.Pending!, "changed"));
        Assert.IsFalse((await updates.RequestAsync(Next, default)).Installing);
    }

    [TestMethod]
    public async Task LocalPanelRequiresTokenAndBacksUpLibraryBeforeUpgrade()
    {
        using var temp = new TestFolders();
        using var key = RSA.Create(2048);
        var releases = new Releases();
        releases.Sign(key);
        using var http = new HttpClient(releases);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var updates = new ServerUpdates(http, "example/cinplex", key.ExportSubjectPublicKeyInfo(), temp.Data, stopped.SetResult);
        await using var server = LocalServer.Build(temp.Data, _ => Task.FromResult<string?>(null), updates: updates);
        await server.StartAsync();
        using var panel = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
        var html = await panel.GetStringAsync("/settings/updates");
        Assert.Contains("data-server-update", html);
        var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
        const string route = "/settings/updates?handler=Update";
        using var denied = await panel.PostAsync(route, null);
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        var form = new Dictionary<string, string> { ["__RequestVerificationToken"] = token };
        const string modeRoute = "/settings/updates?handler=UpdateMode";
        Assert.AreEqual(HttpStatusCode.BadRequest, (await panel.PostAsync(modeRoute, null)).StatusCode);
        form["mode"] = "42";
        Assert.AreEqual(HttpStatusCode.BadRequest, (await panel.PostAsync(modeRoute, new FormUrlEncodedContent(form))).StatusCode);
        form["mode"] = "Manual";
        using var saved = await panel.PostAsync(modeRoute, new FormUrlEncodedContent(form));
        Assert.Contains("value=\"Manual\" aria-pressed=\"true\"", await saved.Content.ReadAsStringAsync());
        Assert.AreEqual(UpdateMode.Manual, updates.Mode);
        Assert.AreEqual(0, releases.Checks);
        form.Remove("mode");
        using var check = await panel.PostAsync(route, new FormUrlEncodedContent(form));
        Assert.Contains(Next, await check.Content.ReadAsStringAsync());
        Assert.IsFalse(stopped.Task.IsCompleted);
        form["version"] = Next;
        using var install = await panel.PostAsync(route, new FormUrlEncodedContent(form));
        Assert.Contains("\"installing\":true", await install.Content.ReadAsStringAsync());
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await server.StopAsync();
        CollectionAssert.AreEqual(releases.Payload, File.ReadAllBytes(updates.Pending!));
        updates.Backup();
        var path = Path.Combine(temp.Data, "Updates", "before-update.db");
        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        copy.Open();
        using var query = copy.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM media_folders";
        Assert.AreEqual(0L, query.ExecuteScalar());
        Assert.AreEqual(6, new FolderStore(temp.Data).ScanIntervalHours);
    }
}
