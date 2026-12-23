using System.Net;
using System.Net.Sockets;
using Cinplex.Server.Home;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class HomeListenerTests
{
    // Проверяем привязку Kestrel только на loopback, без API и медиатеки.
    private static WebApplication EmptyServer(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        return builder.Build();
    }

    [TestMethod]
    public async Task DefaultPortOrWindowsReservationPublishesActualPort()
    {
        using var temp = new TestFolders();
        var store = new HomeStore(new FolderStore(temp.Data));
        var (server, port) = await HomeListener.StartAsync(HomeBinding.HomePort, store, EmptyServer);
        await using var listener = server;
        Assert.AreEqual(new Uri(server.Urls.Single()).Port, port);
        Assert.IsTrue(port is >= 1024 and <= 65535);
        Assert.AreEqual(port == HomeBinding.HomePort ? 0 : port, store.FallbackPort());
        await server.StopAsync();
    }

    [TestMethod]
    public async Task BusyPreferredPortThenBusySavedPortAndReturnToPreferred()
    {
        using var temp = new TestFolders();
        HomeStore Reopen() => new(new FolderStore(temp.Data));
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.ExclusiveAddressUse = true;
        taken.Start();
        var preferred = ((IPEndPoint)taken.LocalEndpoint).Port;

        async Task<int> Open()
        {
            var (server, port) = await HomeListener.StartAsync(preferred, Reopen(), EmptyServer);
            await using var listener = server;
            Assert.AreEqual(port, new Uri(server.Urls.Single()).Port);
            await server.StopAsync();
            return port;
        }

        Assert.AreEqual(0, Reopen().FallbackPort());
        var first = await Open();
        Assert.AreNotEqual(preferred, first);
        Assert.AreEqual(first, Reopen().FallbackPort());
        Assert.AreEqual(first, await Open());
        using var alsoTaken = new TcpListener(IPAddress.Loopback, first);
        alsoTaken.ExclusiveAddressUse = true;
        alsoTaken.Start();
        var second = await Open();
        Assert.AreNotEqual(preferred, second);
        Assert.AreNotEqual(first, second);
        Assert.AreEqual(second, Reopen().FallbackPort());
        taken.Stop();
        Assert.AreEqual(preferred, await Open());
    }

    [TestMethod]
    public void OnlyPortConflictsTriggerAnotherBind()
    {
        Assert.IsTrue(HomeListener.PortUnavailable(new SocketException(10013)));
        Assert.IsTrue(HomeListener.PortUnavailable(new IOException("bind", new SocketException(10048))));
        Assert.IsFalse(HomeListener.PortUnavailable(new SocketException(10049)));
        Assert.IsFalse(HomeListener.PortUnavailable(new InvalidOperationException()));
        Assert.IsFalse(HomeListener.PortUnavailable(new IOException()));
    }
}
