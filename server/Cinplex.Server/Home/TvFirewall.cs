using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace Cinplex.Server.Home;

internal enum FirewallState { Allowed, NeedsPermission, Blocked, Unknown }

// Только правила входящих подключений именно этого EXE. Политики организации,
// явные запреты и правила других программ не изменяем.
internal static class TvFirewall
{
    internal const string Argument = "--allow-private-tv";
    private const int Private = 2, Inbound = 1, Tcp = 6, Udp = 17;
    private static string Executable => Environment.ProcessPath!;
    private static dynamic Create(string name) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(name, throwOnError: true)!)!;

    internal static FirewallState Check()
    {
        try
        {
            dynamic policy = Create("HNetCfg.FwPolicy2");
            if (!policy.FirewallEnabled[Private])
                return FirewallState.Allowed;
            if (policy.BlockAllInboundTraffic[Private])
                return FirewallState.Blocked;
            bool allow = policy.DefaultInboundAction[Private] == 1;
            var missing = allow ? new HashSet<int>() : HomeListener.TvPorts.ToHashSet();
            bool mdns = allow;
            foreach (dynamic rule in policy.Rules)
            {
                string? path = rule.ApplicationName;
                if (path == null || !Executable.Equals(Environment.ExpandEnvironmentVariables(path),
                    StringComparison.OrdinalIgnoreCase) || !rule.Enabled || rule.Direction != Inbound ||
                    (rule.Profiles & Private) == 0)
                    continue;
                int protocol = rule.Protocol;
                if (protocol is not (Tcp or Udp or 256))
                    continue;
                string? ports = protocol == 256 ? "*" : rule.LocalPorts;
                bool forTcp = protocol != Udp && HomeListener.TvPorts.Any(p => Includes(ports, p));
                bool forUdp = protocol != Tcp && Includes(ports, 5353);
                if (rule.Action == 0 && (forTcp || forUdp))
                    return FirewallState.Blocked;
                if (forTcp)
                    missing.RemoveWhere(p => Includes(ports, p));
                mdns |= forUdp;
            }
            if (mdns && missing.Count == 0)
                return FirewallState.Allowed;
            return policy.LocalPolicyModifyState == 0 ? FirewallState.NeedsPermission : FirewallState.Blocked;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or RuntimeBinderException)
        {
            return FirewallState.Unknown;
        }
    }

    internal static bool Includes(string? ports, int port)
    {
        if (string.IsNullOrEmpty(ports) || ports == "*")
            return true;
        foreach (var range in ports.Split(','))
        {
            var ends = range.Split('-', 2);
            if (int.TryParse(ends[0], out var first) && (ends.Length == 1 ? first == port :
                int.TryParse(ends[1], out var last) && first <= port && port <= last))
                return true;
        }
        return false;
    }

    // Короткий запуск с UAC. Нет аргументов с путями, именами правил и портами,
    // не открываем SQLite и не запускаем сам сервер от администратора.
    internal static int Allow()
    {
        try
        {
            if (!IsServer() || Check() != FirewallState.NeedsPermission ||
                HomeBinding.Snapshot().Choices.Length == 0)
                return 1;
            dynamic policy = Create("HNetCfg.FwPolicy2");
            Add(Tcp, string.Join(',', HomeListener.TvPorts));
            Add(Udp, "5353");
            return Check() == FirewallState.Allowed ? 0 : 1;

            void Add(int protocol, string ports)
            {
                dynamic rule = Create("HNetCfg.FWRule");
                rule.Name = protocol == Tcp ? "Cinplex Server — ТВ (HTTPS)" : "Cinplex Server — поиск ТВ (mDNS)";
                rule.ApplicationName = Executable;
                rule.Profiles = Private;
                rule.Direction = Inbound;
                rule.Protocol = protocol;
                rule.LocalPorts = ports;
                rule.RemoteAddresses = "LocalSubnet";
                rule.Action = 1;
                rule.Enabled = true;
                policy.Rules.Add(rule);
            }
        }
        catch (Exception) { return 1; }
    }

    private static bool IsServer() =>
        Path.GetFileName(Executable).Equals("Cinplex.Server.exe", StringComparison.OrdinalIgnoreCase);

    internal static async Task<bool> RequestAsync(string argument)
    {
        if (!IsServer())
            return false;
        try
        {
            using var child = Process.Start(new ProcessStartInfo(Executable)
            {
                UseShellExecute = true,
                Verb = "runas",
                ArgumentList = { argument },
                WorkingDirectory = AppContext.BaseDirectory
            });
            if (child == null)
                return false;
            await child.WaitForExitAsync();
            return child.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }
    }
}
