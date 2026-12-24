using System.Net;
using System.Net.Sockets;
using Cinplex.Server.Home;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class HomeStartupTests
{
    private static readonly NetworkChoice Wifi = new(new HomeBinding(IPAddress.Loopback, IPAddress.Loopback,
        32, HomeBinding.HomePort, Guid.NewGuid(), Guid.NewGuid()), "Wi-Fi", "Тест");
    private static readonly NetworkChoice Cable = new(Wifi.Binding with { Adapter = Guid.NewGuid(), Port = 0 },
        "Ethernet", "Кабель");

    private static async Task WaitFor(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready())
            await Task.Delay(20, limit.Token);
    }

    private static TcpListener Occupy(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        listener.Start();
        return listener;
    }

    [TestMethod]
    public void AmbiguousChoiceNeverGuessesOrUsesStaleAddress()
    {
        var both = new NetworkSnapshot([Wifi, Cable]);
        Assert.IsNull(both.Select(null, Guid.Empty));
        Assert.AreEqual(Cable.Binding, both.Select(null, Cable.Binding.Adapter));
        Assert.AreEqual(Wifi.Binding, both.Select(Wifi.Binding, Guid.Empty));
        var one = new NetworkSnapshot([Cable]);
        Assert.AreEqual(Cable.Binding, one.Select(Wifi.Binding, Wifi.Binding.Adapter));
        Assert.IsNull(new NetworkSnapshot([]).Select(Cable.Binding, Cable.Binding.Adapter));
        var dhcp = Wifi with { Binding = Wifi.Binding with { Listen = IPAddress.Parse("192.0.2.1") } };
        Assert.AreEqual(dhcp.Binding, new NetworkSnapshot([Cable, dhcp]).Select(Wifi.Binding, Guid.Empty));
    }

    [TestMethod]
    public void FirewallChecksBothSinglePortsAndRanges()
    {
        Assert.IsTrue(TvFirewall.Includes("*", 38401));
        Assert.IsTrue(TvFirewall.Includes("38401,38403,38405", 38405));
        Assert.IsTrue(TvFirewall.Includes("38400-38409", 38409));
        Assert.IsFalse(TvFirewall.Includes("38400-38409", 38410));
        Assert.IsFalse(TvFirewall.Includes("5353", 38401));
        Assert.IsFalse(HomeListener.PanelPorts.Intersect(HomeListener.TvPorts).Any());
    }

    [TestMethod]
    public void UpgradeKeepsNetworkSelectionAndExplicitOff()
    {
        using var temp = new TestFolders();
        var folders = new FolderStore(temp.Data);
        using (var db = folders.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                ALTER TABLE home_settings DROP COLUMN firewall_requested;
                INSERT INTO home_settings(id, enabled, adapter) VALUES(1, 0, $adapter);
                """;
            command.Parameters.AddWithValue("$adapter", Wifi.Binding.Adapter.ToString());
            command.ExecuteNonQuery();
        }

        var settings = new HomeStore(new FolderStore(temp.Data)).Settings();
        Assert.IsFalse(settings.Enabled);
        Assert.AreEqual(Wifi.Binding.Adapter, settings.Adapter);
        Assert.IsFalse(settings.FirewallRequested);
    }

    [TestMethod]
    public async Task PrivateNetworkRecoversAndExplicitOffSurvivesRestart()
    {
        using var temp = new TestFolders();
        NetworkSnapshot snapshot = new([]);
        var permission = FirewallState.NeedsPermission;
        var runtime = new HomeRuntime(() => snapshot, () => permission);
        WebApplication Build() => LocalServer.Build(temp.Data, _ => throw new InvalidOperationException(), home: runtime);
        // Рабочая панель может занимать первый порт. Занимаем первый
        // свободный и проверяем возврат именно к нему после освобождения.
        var used = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners().Where(ep => ep.Address.Equals(IPAddress.Loopback) || ep.Address.Equals(IPAddress.Any))
            .Select(ep => ep.Port).ToHashSet();
        var ports = HomeListener.PanelPorts.Where(p => !used.Contains(p)).ToArray();
        using var panelPort = Occupy(ports[0]);
        using var tvPort = Occupy(HomeBinding.HomePort);
        var store = new HomeStore(new FolderStore(temp.Data));
        store.RememberFallback(54001); // Прежний динамический порт не входит в новые правила.
        var grant = store.Add("Тест", new byte[32]);
        await using (var app = Build())
        {
            await app.StartAsync();
            var home = app.Services.GetRequiredService<HomeNetwork>();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            Assert.AreEqual(ports[1], client.BaseAddress.Port);
            Assert.AreEqual("127.0.0.1", client.BaseAddress.Host);
            Assert.Contains("ok", await client.GetStringAsync("/health"));
            Assert.IsTrue(home.Enabled);
            Assert.IsNull(home.Address);

            snapshot = new([Wifi]);
            home.Recheck();
            await WaitFor(() => home.Status.Action == TvAction.Firewall);
            Assert.IsNull(home.Address);
            Assert.Contains("Разрешить подключение ТВ", WebUtility.HtmlDecode(await client.GetStringAsync("/devices")));
            permission = FirewallState.Blocked;
            home.Recheck();
            await WaitFor(() => home.Status.Text.Contains("запрещены"));
            Assert.IsNull(home.Address);
            permission = FirewallState.Allowed;
            home.Recheck();
            await WaitFor(() => home.Address != null);
            Assert.AreEqual(HomeListener.TvPorts[1], home.Address!.Port);
            Assert.AreEqual(home.Address.Port, store.FallbackPort());
            Assert.IsTrue(home.Access.Invite());
            snapshot = new([], true, new NetworkProfile(Wifi.Binding.Profile, "Тест", NetworkCategory.Public));
            home.Recheck();
            await WaitFor(() => home.Status.Action == TvAction.Private);
            Assert.IsNull(home.Address);
            Assert.IsNull(home.Access.Current);
            Assert.IsFalse(await home.StartAutomaticAsync(Wifi.Binding));
            Assert.Contains("ok", await client.GetStringAsync("/health"));

            snapshot = new([Wifi]);
            home.Recheck();
            await WaitFor(() => home.Address != null);
            Assert.AreEqual(grant.Id, home.Access.Devices.Single().Id);
            await app.StopAsync();
        }

        panelPort.Stop();
        tvPort.Stop();
        snapshot = new([Wifi, Cable]);
        await using (var app = Build())
        {
            await app.StartAsync();
            var home = app.Services.GetRequiredService<HomeNetwork>();
            Assert.AreEqual(ports[0], new Uri(app.Urls.Single()).Port);
            await WaitFor(() => home.Status.Action == TvAction.Choose);
            Assert.IsNull(home.Address);
            Assert.IsTrue(await home.StartAutomaticAsync(Wifi.Binding));
            await WaitFor(() => home.Address != null);
            Assert.AreEqual(HomeBinding.HomePort, home.Address!.Port);
            await app.StopAsync();
        }

        await using (var app = Build())
        {
            await app.StartAsync();
            var home = app.Services.GetRequiredService<HomeNetwork>();
            await WaitFor(() => home.Address != null);
            Assert.AreEqual(HomeBinding.HomePort, home.Address!.Port);
            Assert.AreEqual(grant.Id, home.Access.Devices.Single().Id);
            await home.DisableAsync();
            await app.StopAsync();
        }

        await using (var app = Build())
        {
            await app.StartAsync();
            var home = app.Services.GetRequiredService<HomeNetwork>();
            Assert.IsFalse(home.Enabled);
            Assert.IsNull(home.Address);
            Assert.IsTrue(await home.StartAutomaticAsync());
            await WaitFor(() => home.Address != null);
            await app.StopAsync();
        }
    }
}
