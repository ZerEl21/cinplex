using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Cinplex.Server.Home;

internal sealed record HomeBinding(IPAddress Listen, IPAddress Host, int Prefix, int Port,
    Guid Adapter = default, Guid Profile = default, int InterfaceIndex = 0)
{
    internal const int HomePort = 38401;

    internal static NetworkSnapshot Snapshot()
    {
        var profiles = NetworkProfiles.Read();
        var choices = new List<NetworkChoice>();
        var publicNetworks = new HashSet<NetworkProfile>();
        var hasAddress = false;
        var addresses = new HashSet<IPAddress>();
        var duplicates = new HashSet<IPAddress>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !Guid.TryParse(adapter.Id, out var id) ||
                !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;
            var properties = adapter.GetIPProperties();
            var index = properties.GetIPv4Properties().Index;
            var profile = profiles.GetValueOrDefault(id);
            var physical = adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                && NetworkProfiles.IsHardware(index, id);
            foreach (var item in properties.UnicastAddresses)
            {
                if (IsPrivate(item.Address) && item.PrefixLength is > 0 and < 32 &&
                    item.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
                {
                    if (!addresses.Add(item.Address))
                        duplicates.Add(item.Address);
                    if (!physical)
                        continue;
                    hasAddress = true;
                    if (profile == null || profile.Id == Guid.Empty)
                        continue;
                    if (profile.Category == NetworkCategory.Public)
                        publicNetworks.Add(profile);
                    if (profile.Category == NetworkCategory.Private)
                        choices.Add(new NetworkChoice(new HomeBinding(item.Address, item.Address, item.PrefixLength,
                            HomePort, id, profile.Id, index), adapter.Name, profile.Name));
                }
            }
        }
        // Kestrel привязывается к IP. При совпадении с адресом VPN нельзя определить адаптер.
        choices.RemoveAll(c => duplicates.Contains(c.Binding.Listen));
        return new(choices.ToArray(), hasAddress, publicNetworks.Count == 1 ? publicNetworks.Single() : null);
    }

    internal HomeBinding? Follow(IEnumerable<HomeBinding> available)
    {
        var matches = available.Where(b => b.Adapter == Adapter && b.Profile == Profile).ToArray();
        return matches.FirstOrDefault(b => b.Listen.Equals(Listen)) ??
            (Profile != Guid.Empty && matches.Length == 1 ? matches[0] : null);
    }

    private static bool IsPrivate(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork &&
        address.GetAddressBytes() is [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..];

    internal bool Allows(IPAddress? remote)
    {
        if (IPAddress.IsLoopback(Listen))
            return Listen.Equals(remote);
        return remote != null && IsPrivate(remote) && Network(Listen) == Network(remote);

        uint Network(IPAddress address) =>
            BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()) >> (32 - Prefix);
    }
}

internal sealed record NetworkChoice(HomeBinding Binding, string AdapterName, string NetworkName);

internal sealed record NetworkSnapshot(NetworkChoice[] Choices, bool HasAddress = false, NetworkProfile? Public = null)
{
    internal HomeBinding? Select(HomeBinding? current, Guid preferred)
    {
        var available = Choices.Select(c => c.Binding).ToArray();
        if (current?.Follow(available) is { } same)
            return same;
        var matches = available.Where(b => b.Adapter == preferred).ToArray();
        if (matches.Length == 1)
            return matches[0];
        return available.Length == 1 ? available[0] : null;
    }
}
