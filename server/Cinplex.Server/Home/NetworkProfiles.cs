using System.Runtime.InteropServices;

namespace Cinplex.Server.Home;

internal enum NetworkCategory { Public, Private, Domain }
internal sealed record NetworkProfile(Guid Id, string Name, NetworkCategory Category);

// Network List Manager. GUID профиля отличает две сети даже на одном
// Wi-Fi адаптере с одинаковыми диапазонами адресов. Ничего не сохраняем.
internal static class NetworkProfiles
{
    internal const string PrivateArgument = "--private-network=";

    private static IManager Manager() => (IManager)Activator.CreateInstance(
        Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), true)!)!;

    // Только по отдельному запросу из трея. Не переносим подтверждение на новую сеть,
    // если пользователь переключился на неё во время запроса Windows.
    internal static int MakePrivate(Guid id)
    {
        try
        {
            if (id == Guid.Empty || HomeBinding.Snapshot() is not { Choices.Length: 0, Public: { } profile } ||
                profile.Id != id || string.IsNullOrWhiteSpace(profile.Name))
                return 1;
            var connections = Manager().GetNetworkConnections();
            while (connections.Next(1, out var item, out var count) == 0 && count == 1)
            {
                var network = item.GetNetwork();
                if (network.GetNetworkId() == id && network.GetCategory() == NetworkCategory.Public)
                {
                    if (MessageBox.Show($"Сделать сеть «{profile.Name}» частной в Windows?\n\n" +
                        "Соглашайтесь только в своей доверенной сети. Windows применит правила частной сети " +
                        "также к другим программам и общим папкам.", "Cinplex Server",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes ||
                        HomeBinding.Snapshot().Public != profile || network.GetCategory() != NetworkCategory.Public)
                        return 1;
                    network.SetCategory(NetworkCategory.Private);
                    return network.GetCategory() == NetworkCategory.Private ? 0 : 1;
                }
            }
        }
        catch (Exception) { return 1; }
        return 1;
    }

    internal static Dictionary<Guid, NetworkProfile?> Read()
    {
        try
        {
            var connections = Manager().GetNetworkConnections();
            var profiles = new Dictionary<Guid, NetworkProfile?>();
            while (connections.Next(1, out var item, out var count) == 0 && count == 1)
            {
                var adapter = item.GetAdapterId();
                var network = item.GetNetwork();
                var profile = new NetworkProfile(network.GetNetworkId(), network.GetName(), network.GetCategory());
                if (!profiles.TryAdd(adapter, profile) && profiles[adapter] != profile)
                    profiles[adapter] = null;
            }
            return profiles;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            // Не удалось убедиться, что сеть частная. Ждём следующей проверки.
            return [];
        }
    }

    // У некоторых VPN тип Ethernet. Проверяем флаг HardwareInterface из MIB_IF_ROW2
    // и GUID, поскольку Windows может повторно использовать индекс интерфейса.
    internal static bool IsHardware(int index, Guid adapter)
    {
        var row = new InterfaceRow { Index = index };
        return GetIfEntry2(ref row) == 0 && row.Id == adapter && (row.Flags & 1) != 0;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref InterfaceRow row);

    // netioapi.h, MIB_IF_ROW2. Буфер под всю запись, читаем только три поля.
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    private struct InterfaceRow
    {
        [FieldOffset(8)] internal int Index;
        [FieldOffset(12)] internal Guid Id;
        [FieldOffset(1152)] internal byte Flags;
    }

    // Порядок методов соответствует netlistmgr.h. GUID читаем напрямую
    // через типизированные интерфейсы, не через позднее связывание IDispatch.
    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IManager
    {
        void SkipGetNetworks();
        void SkipGetNetwork();
        IConnections GetNetworkConnections();
    }

    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IConnections
    {
        void SkipNewEnum();
        [PreserveSig] int Next(uint requested, out IConnection item, out uint fetched);
    }

    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IConnection
    {
        INetwork GetNetwork();
        void SkipInternet();
        void SkipConnected();
        void SkipConnectivity();
        void SkipConnectionId();
        Guid GetAdapterId();
    }

    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork
    {
        [return: MarshalAs(UnmanagedType.BStr)] string GetName();
        void SkipSetName();
        void SkipDescription();
        void SkipSetDescription();
        Guid GetNetworkId();
        void SkipDomainType();
        void SkipConnections();
        void SkipTimeCreatedAndConnected();
        void SkipInternet();
        void SkipConnected();
        void SkipConnectivity();
        NetworkCategory GetCategory();
        void SetCategory(NetworkCategory value);
    }
}
