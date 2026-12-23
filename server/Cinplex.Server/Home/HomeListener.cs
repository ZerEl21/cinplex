using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace Cinplex.Server.Home;

internal static class HomeListener
{
    internal static readonly int[] TvPorts = [HomeBinding.HomePort, 38403, 38405, 38407, 38409];
    internal static readonly int[] PanelPorts = [38400, 38402, 38404, 38406, 38408];

    // Занимаем порт прямо в транспорте Kestrel. Повторный запуск приложения
    // ради порта панели запустил бы повторно сканер и фоновые задачи.
    internal static Socket PanelSocket(EndPoint endpoint)
    {
        if (endpoint is not IPEndPoint { Port: 0 } ip || !ip.Address.Equals(IPAddress.Loopback))
            throw new InvalidOperationException("Панель доступна только на этом компьютере.");
        foreach (var port in PanelPorts)
        {
            try { return SocketTransportOptions.CreateDefaultBoundListenSocket(new IPEndPoint(ip.Address, port)); }
            catch (SocketException e) when (PortUnavailable(e)) { }
        }
        return SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
    }

    internal static async Task<(WebApplication Server, int Port)> StartAsync(
        int preferred, HomeStore store, Func<int, WebApplication> build)
    {
        // На обычном запуске используем только порты, для которых можно
        // заранее разрешить входящие подключения. Стенды запрашивают порт 0.
        var saved = preferred == 0 ? 0 : store.FallbackPort();
        int[] ports = preferred switch
        {
            HomeBinding.HomePort => [.. TvPorts.OrderBy(p => p == preferred ? 0 : p == saved ? 1 : 2)],
            0 => [0],
            _ => [.. new[] { preferred, saved, 0 }.Distinct()]
        };
        for (var i = 0; ; i++)
        {
            var requested = ports[i];
            var server = build(requested);
            try
            {
                await server.StartAsync();
                var port = new Uri(server.Urls.Single()).Port;
                if (port != preferred && preferred != 0 && port != saved)
                    store.RememberFallback(port);
                return (server, port);
            }
            catch (Exception error)
            {
                await server.DisposeAsync();
                if (i == ports.Length - 1 || !PortUnavailable(error))
                    throw;
            }
        }
    }

    internal static bool PortUnavailable(Exception error) =>
        error.GetBaseException() is SocketException
        {
            SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied
        };
}
