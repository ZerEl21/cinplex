using System.Net;
using System.Net.Sockets;

namespace Cinplex.Server.Home;

internal sealed class MdnsPublisher
{
    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);
    private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource stop = new();
    private readonly ServiceRecords records;
    private readonly Task worker;

    internal bool Running => !worker.IsCompleted;

    internal MdnsPublisher(HomeBinding binding, string name)
    {
        records = new ServiceRecords(name, binding.Host, binding.Port);
        try
        {
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, binding.Listen.GetAddressBytes());
            // Для получения multicast Winsock требует INADDR_ANY. Членство,
            // входящие пакеты и отправка ограничены выбранным интерфейсом.
            socket.Bind(new IPEndPoint(IPAddress.Any, Group.Port));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                new MulticastOption(Group.Address, binding.Listen));
            worker = PublishAsync(binding, stop.Token);
        }
        catch
        {
            socket.Dispose();
            stop.Dispose();
            throw;
        }
    }

    internal static bool Accepts(HomeBinding binding, IPAddress destination, int index, IPEndPoint peer) =>
        binding.InterfaceIndex > 0 && binding.InterfaceIndex == index && destination.Equals(Group.Address) &&
        peer.Port == Group.Port && binding.Allows(peer.Address);

    private async Task PublishAsync(HomeBinding binding, CancellationToken token)
    {
        var response = records.Response();
        var buffer = new byte[9000];
        EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            await socket.SendToAsync(response, Group, token);
            await Task.Delay(1000, token);
            await socket.SendToAsync(response, Group, token);
            var last = Environment.TickCount64;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                SocketReceiveMessageFromResult result;
                try
                {
                    result = await socket.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, sender, token);
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize)
                {
                    continue;
                }

                var info = result.PacketInformation;
                if (!Accepts(binding, info.Address, info.Interface, (IPEndPoint)result.RemoteEndPoint) ||
                    Environment.TickCount64 - last < 1000 ||
                    !records.Requested(buffer.AsSpan(0, result.ReceivedBytes)))
                    continue;

                await Task.Delay(Random.Shared.Next(20, 121), token);
                await socket.SendToAsync(response, Group, token);
                last = Environment.TickCount64;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) { } // Потеря multicast не должна закрывать HTTPS.
    }

    internal async Task StopAsync(bool withdraw)
    {
        stop.Cancel();
        try
        {
            await worker;
            if (withdraw)
                await socket.SendToAsync(records.Response(goodbye: true), Group);
        }
        catch (SocketException) { }
        finally
        {
            socket.Dispose();
            stop.Dispose();
        }
    }
}
