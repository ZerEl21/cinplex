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
        internal bool Prerelease { get; set; }
        internal bool Draft { get; set; }
        internal bool Missing { get; set; }
        internal bool Offline { get; set; }
        internal byte[] Payload { get; } = "synthetic installer"u8.ToArray();
        internal byte[] Signature { get; set; } = [];
        internal int Downloads { get; private set; }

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
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        tag_name = Tag,
                        draft = Draft,
                        prerelease = Prerelease,
                        assets = new[] { Name, Missing ? "other" : Name + ".sig" }
                            .Select(name => new { name, browser_download_url = "https://other.invalid/" })
                    })
                });
            var file = $"https://github.com/example/cinplex/releases/download/v{Next}/{Name}";
            Assert.IsTrue(url == file || url == file + ".sig");
            Downloads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(url == file ? Payload : Signature)
            });
        }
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
        var html = await panel.GetStringAsync("/settings");
        Assert.Contains("data-server-update", html);
        var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
        const string route = "/settings?handler=Update";
        using var denied = await panel.PostAsync(route, null);
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        var form = new Dictionary<string, string> { ["__RequestVerificationToken"] = token };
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
