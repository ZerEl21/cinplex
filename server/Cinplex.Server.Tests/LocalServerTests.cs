using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Cinplex.Server.Library;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class LocalServerTests
{
    [TestMethod]
    public async Task HealthUsesLoopbackAndShutdownReleasesPort()
    {
        using var folders = new TestFolders();
        await using var server = LocalServer.Build(folders.Data, CancelPicker);
        await server.StartAsync();
        var address = new Uri(server.Urls.Single());
        Assert.AreEqual("127.0.0.1", address.Host);
        using var client = new HttpClient { BaseAddress = address };
        using var response = await client.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual("""{"status":"ok"}""", await response.Content.ReadAsStringAsync());
        await server.StopAsync();

        using var listener = new TcpListener(IPAddress.Loopback, address.Port);
        listener.Start();
    }

    [TestMethod]
    public async Task UnexpectedHostIsRejected()
    {
        using var folders = new TestFolders();
        await using var server = LocalServer.Build(folders.Data, CancelPicker);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
        client.DefaultRequestHeaders.Host = "outside.invalid";
        using var response = await client.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        await server.StopAsync();
    }

    private static Task<string?> CancelPicker(CancellationToken token) => Task.FromResult<string?>(null);

    [TestMethod]
    public async Task PanelProtectsChangesAndManagesOnlyExplicitlyAddedFolders()
    {
        using var folders = new TestFolders();
        var path = folders.Create("Фильмы & сериалы");
        var pickerCalls = 0;
        await using var server = LocalServer.Build(folders.Data, _ =>
        {
            pickerCalls++;
            return Task.FromResult(pickerCalls == 1 ? null : path);
        });
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
        async Task<string> StartPage()
        {
            using var home = await client.GetAsync("/");
            Assert.AreEqual("/settings", home.RequestMessage?.RequestUri?.AbsolutePath);
            var body = WebUtility.HtmlDecode(await home.Content.ReadAsStringAsync());
            Assert.Contains("<h1>Настройки</h1>", body);
            return body;
        }
        var settingsPage = await StartPage();
        Assert.Contains("Добавить первую папку", settingsPage);
        foreach (var route in new[] { "/settings/library", "/settings/metadata", "/devices", "/diagnostics", "/settings/updates" })
            Assert.Contains($"href=\"{route}\"", settingsPage);
        Assert.DoesNotContain("provider-key", settingsPage);
        Assert.DoesNotContain("data-server-update", settingsPage);
        const string page = "/settings/library";
        var html = await client.GetStringAsync(page);
        Assert.DoesNotContain("FolderPath", html);
        Assert.Contains("Добавить папку", html);
        Assert.Contains("Папок пока нет", html);
        Assert.Contains(".primary", await client.GetStringAsync("/panel.css"));
        using var database = await client.GetAsync("/cinplex.db");
        Assert.AreEqual(HttpStatusCode.NotFound, database.StatusCode);

        static string Route(string handler) => (handler is "RefreshMetadata" or "Scan" ? "/refresh" : page) + "?handler=" + handler;
        foreach (var handler in new[] { "Add", "SetEnabled", "Remove", "Scan", "RefreshMetadata", "Interval" })
        {
            using var invalid = await client.PostAsync(Route(handler), null);
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        Assert.AreEqual(0, pickerCalls);

        var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
        Assert.IsNotEmpty(token);
        async Task<string> Submit(string handler, params (string Name, string Value)[] fields)
        {
            var form = fields.ToDictionary(field => field.Name, field => field.Value);
            form["__RequestVerificationToken"] = token;
            using var response = await client.PostAsync(Route(handler), new FormUrlEncodedContent(form));
            response.EnsureSuccessStatusCode();
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        }

        var settings = new FolderStore(folders.Data);
        Assert.AreEqual(6, settings.ScanIntervalHours);
        foreach (var invalid in new[] { "0", "169", "1.5", "x" })
        {
            Assert.Contains("Укажите целое число часов", await Submit("Interval", ("hours", invalid)));
            Assert.AreEqual(6, settings.ScanIntervalHours);
        }
        Assert.Contains("value=\"12\"", await Submit("Interval", ("hours", "12")));
        Assert.AreEqual(12, new FolderStore(folders.Data).ScanIntervalHours);
        var revision = await client.GetStringAsync("/library-version");
        var cancelled = await Submit("Add", ("FolderPath", path));
        Assert.AreEqual(1, pickerCalls);
        Assert.Contains("Папок пока нет", cancelled);
        Assert.IsEmpty(settings.List());
        var added = await Submit("Add");
        Assert.AreEqual(2, pickerCalls);
        Assert.Contains(path, added);
        Assert.HasCount(1, settings.List());
        Assert.DoesNotContain("Добавить первую папку", await StartPage());
        Assert.Contains("Обновить медиатеку", added);
        Assert.Contains("Подключить сервис метаданных", await Submit("RefreshMetadata"));
        Assert.Contains("Доступна", await WaitForScan(client, page));
        Assert.AreNotEqual(revision, await client.GetStringAsync("/library-version"));
        var disabled = await Submit("SetEnabled", ("id", "1"), ("enabled", "false"));
        Assert.Contains("Отключена", disabled);
        await Submit("SetEnabled", ("id", "1"), ("enabled", "true"));
        Assert.Contains("Доступна", await WaitForScan(client, page));
        var empty = await Submit("Remove", ("id", "1"));
        Assert.Contains("Папок пока нет", empty);
        Assert.IsTrue(Directory.Exists(path));
        await server.StopAsync();
    }

    [TestMethod]
    public async Task VideosScansEnabledRootsAndProtectsNavigationAndRescan()
    {
        using var folders = new TestFolders();
        var root = folders.Create("Видео");
        var path = folders.Create(@"Видео\Фильм & Дом");
        var stream = folders.Create(@"Видео\Фильм & Дом\BDMV\STREAM");
        File.WriteAllText(Path.Combine(stream, "00001.m2ts"), "synthetic");
        File.WriteAllText(Path.Combine(root, "Эпизод.mkv"), "synthetic");
        var store = new FolderStore(folders.Data);
        Assert.IsNull(store.Add(root));
        Assert.IsNull(store.Add(folders.Create("Другой диск")));
        Assert.IsNull(store.Add(folders.Create("Отключено")));
        store.SetEnabled(3, false);
        await using var server = LocalServer.Build(folders.Data, CancelPicker);
        await server.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
            var home = await WaitForScan(client, "/videos");
            Assert.Contains("Другой диск", home);
            Assert.DoesNotContain("Отключено", home);
            var library = new LibraryStore(store);
            Assert.AreEqual(2, library.Results().Count);
            var tree = await WaitForScan(client, "/videos?source=1");
            Assert.Contains("Эпизод.mkv", tree);
            Assert.Contains("Фильм & Дом", tree);
            Assert.Contains("Blu-ray", tree);
            Assert.DoesNotContain("00001.m2ts", tree);
            var id = library.Browse(1)!.Children.Single(item => item.IsDirectory).Id;
            var page = $"/videos?source=1&directory={id}";
            Assert.Contains(page, tree);
            var disc = await WaitForScan(client, page);
            Assert.Contains("BDMV", disc);
            Assert.Contains("Основной плейлист", disc);
            Assert.DoesNotContain(path, disc);
            foreach (var url in new[] { "/videos?source=3", $"/videos?source=2&directory={id}",
                         "/videos?source=1&directory=99999", "/videos?source=1&directory=../", "/Эпизод.mkv" })
            {
                using var response = await client.GetAsync(url);
                Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, url);
            }

            var action = "/refresh?handler=Scan";
            using var invalid = await client.PostAsync(action, null);
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            File.WriteAllText(Path.Combine(path, "Интервью.mp4"), "extra");
            var token = Regex.Match(disc, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            using var rescan = await client.PostAsync(action, new FormUrlEncodedContent(
                new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
            rescan.EnsureSuccessStatusCode();
            Assert.AreEqual("/refresh", rescan.RequestMessage?.RequestUri?.PathAndQuery);
            Assert.Contains("Интервью.mp4", await WaitForScan(client, page));
            store.SetEnabled(1, false);
            using var disabled = await client.GetAsync(page);
            Assert.AreEqual(HttpStatusCode.NotFound, disabled.StatusCode);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    public async Task PlaylistPreviewAndProtectedSelectionUseTheScannedTimeline()
    {
        using var folders = new TestFolders();
        var disc = new TestDisc(folders.Create("Фильм"));
        disc.Stream("00010");
        disc.Stream("00003");
        disc.ClipInfo("00010", 45_000, 162_045_000);
        disc.Write("00800", ("00010", 45_000, 162_045_000), ("00003", 0, 81_000_000));
        disc.Write("00801", ("00010", 45_000, 162_045_000));
        disc.Write("00802", ("00100", 0, 90_000));
        var store = new FolderStore(folders.Data);
        Assert.IsNull(store.Add(disc.Bdmv));
        await using var server = LocalServer.Build(folders.Data, CancelPicker);
        await server.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
            const string page = "/videos?source=1";
            var home = await WaitForScan(client, page);
            Assert.Contains("несколько возможных версий", home);
            Assert.Contains("Отсутствует или пуст файл M2TS", home);
            Assert.DoesNotContain(disc.Root, home);
            var library = new LibraryStore(store);
            var id = library.Browse(1)!.Trail.Single().Id;
            var discPage = $"{page}&directory={id}";
            var preview = await WaitForScan(client, discPage + "&playlist=00800");
            Assert.Contains("01:30:00", preview);
            Assert.Contains("Весь клип", preview);
            Assert.Contains("01:00:01", preview);
            Assert.IsTrue(preview.IndexOf("00010.m2ts", StringComparison.Ordinal) <
                preview.IndexOf("00003.m2ts", StringComparison.Ordinal));
            Assert.IsNull(library.Browse(1)!.Disc!.Main);
            var token = Regex.Match(preview, """name="__RequestVerificationToken"[^>]*value="([^"]+)""").Groups[1].Value;
            var key = Regex.Match(preview, """name="key" value="([A-F0-9]+)""").Groups[1].Value;
            Assert.IsNotEmpty(key);
            var choose = discPage + "&handler=Choose";
            var automatic = discPage + "&handler=Automatic";
            foreach (var url in new[] { choose, automatic })
            {
                using var invalid = await client.PostAsync(url, null);
                Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            }
            FormUrlEncodedContent Choice(string number) => new(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["number"] = number,
                ["key"] = key
            });
            using var wrong = await client.PostAsync(choose, Choice("00802"));
            Assert.AreEqual(HttpStatusCode.Conflict, wrong.StatusCode);
            using var selected = await client.PostAsync(choose, Choice("00800"));
            selected.EnsureSuccessStatusCode();
            Assert.Contains("Выбран вручную", await WaitForScan(client, discPage));
            using var reset = await client.PostAsync(automatic, Choice("00800"));
            reset.EnsureSuccessStatusCode();
            Assert.IsNull(library.Browse(1)!.Disc!.ManualNumber);
            disc.Write("00800", ("00003", 0, 81_000_000));
            using var scan = await client.PostAsync("/refresh?handler=Scan", Choice("00800"));
            scan.EnsureSuccessStatusCode();
            Assert.AreEqual("/refresh", scan.RequestMessage?.RequestUri?.PathAndQuery);
            await WaitForScan(client, discPage + "&playlist=00800");
            using var stale = await client.PostAsync(choose, Choice("00800"));
            Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.IsNull(library.Browse(1)!.Disc!.ManualNumber);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private static async Task<string> WaitForScan(HttpClient client, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var page = await client.GetStringAsync(path, timeout.Token);
            if (!page.Contains("data-busy=\"true\""))
                return WebUtility.HtmlDecode(page);
            await Task.Delay(50, timeout.Token);
        }
    }
}
