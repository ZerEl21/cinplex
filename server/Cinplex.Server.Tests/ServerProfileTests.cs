using System.Security.Cryptography;
using Cinplex.Server.Home;
using Cinplex.Server.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class ServerProfileTests
{
    [TestMethod]
    public void OnlyInstalledDirectoryUsesExistingLibrary()
    {
        using var temp = new TestFolders();
        var local = temp.Create("Local");
        var installed = Path.Combine(local, "Programs", "Cinplex Server");
        var main = ServerProfile.Resolve(local, installed.ToUpperInvariant() + @"\");
        Assert.IsFalse(main.Development);
        Assert.AreEqual(Path.Combine(local, "Cinplex"), main.DataDirectory);
        var dev = ServerProfile.Resolve(local, temp.Create("bin"));
        Assert.IsTrue(dev.Development);
        Assert.AreEqual(Path.Combine(local, "Cinplex.Dev"), dev.DataDirectory);
        Assert.AreEqual(dev, ServerProfile.Resolve(local, installed + " Copy"));
        Assert.AreEqual(dev, ServerProfile.Resolve(local, Path.Combine(installed, "build")));
        Assert.IsNull(dev.Updates(() => Assert.Fail()));
        Assert.ThrowsExactly<InvalidOperationException>(() => ServerProfile.Resolve("", installed));
        Assert.IsFalse(Directory.Exists(main.DataDirectory));
    }

    [TestMethod]
    public async Task DevelopmentPanelHasItsOwnDataAndStartsOffline()
    {
        using var temp = new TestFolders();
        var local = temp.Create("Local");
        var main = ServerProfile.Resolve(local, Path.Combine(local, "Programs", "Cinplex Server"));
        var production = new FolderStore(main.DataDirectory);
        var library = temp.Create("Movies");
        Assert.IsNull(production.Add(library));
        production.ScanIntervalHours = 12;
        var home = new HomeStore(production);
        home.Add("TV", RandomNumberGenerator.GetBytes(32));
        Assert.IsTrue(home.Settings().Enabled);
        var db = Path.Combine(main.DataDirectory, "cinplex.db");
        var before = SHA256.HashData(File.ReadAllBytes(db));
        var development = ServerProfile.Resolve(local, temp.Create("Portable"));
        var binding = new HomeBinding(System.Net.IPAddress.Loopback, System.Net.IPAddress.Loopback, 32, 0);
        var runtime = new HomeRuntime(() => new([new(binding, "Wi-Fi", "Тест")]), () => FirewallState.NeedsPermission);
        await using var app = LocalServer.Build(development.DataDirectory, _ => throw new InvalidOperationException(),
            home: runtime, development: development.Development);
        await app.StartAsync();
        try
        {
            var folders = app.Services.GetRequiredService<FolderStore>();
            Assert.IsEmpty(folders.List());
            Assert.AreEqual(6, folders.ScanIntervalHours);
            Assert.IsNull(app.Services.GetService<ServerUpdates>());
            var network = app.Services.GetRequiredService<HomeNetwork>();
            Assert.IsFalse(network.Enabled);
            Assert.IsNull(network.Address);
            Assert.IsEmpty(network.Access.Devices);
            using var panel = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            Assert.AreEqual("127.0.0.1", panel.BaseAddress.Host);
            var html = await panel.GetStringAsync("/settings");
            Assert.Contains("Режим разработки", html);
            Assert.DoesNotContain("data-server-update", html);
            var prompts = new List<TvStatus>();
            network.RequestPermission = prompts.Add;
            Assert.IsTrue(await network.StartAutomaticAsync());
            await network.RefreshAsync(default);
            Assert.AreEqual(TvAction.Firewall, network.Status.Action);
            Assert.IsFalse(network.FirewallRequested);
            Assert.IsEmpty(prompts);
            folders.ScanIntervalHours = 3;
        }
        finally { await app.StopAsync(); }

        var next = ServerProfile.Resolve(local, temp.Create("Other Build"));
        var reopened = new FolderStore(next.DataDirectory) { Development = true };
        Assert.AreEqual(3, reopened.ScanIntervalHours);
        Assert.IsTrue(new HomeStore(reopened).Settings().Enabled);
        CollectionAssert.AreEqual(before, SHA256.HashData(File.ReadAllBytes(db)));
        Assert.AreEqual(12, production.ScanIntervalHours);
        Assert.AreEqual(library, production.List().Single().Path);
        Assert.AreEqual("TV", home.Read().Single().Device.Name);
    }

    [STATestMethod]
    public void DevelopmentTrayIdentifiesItsLibrary()
    {
        using var tray = new TrayContext(_ => Assert.Fail(), development: true);
        tray.Show("http://127.0.0.1/");
        Assert.Contains("Разработка", tray.StatusText);
        Assert.Contains("Разработка", tray.Menu.Items[0].Text!);
        Assert.AreEqual("Выход", tray.Menu.Items[2].Text);
    }
}
