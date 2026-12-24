using System.Net;
using System.Net.Sockets;
using System.Windows.Forms;
using Cinplex.Server.Home;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class TrayTests
{
    [STATestMethod]
    [Timeout(30000)]
    public void InstallOpensOnePanelAndCancellationSurvivesRestart()
    {
        using var temp = new TestFolders();
        var binding = new HomeBinding(IPAddress.Loopback, IPAddress.Loopback, 32, 0);
        var requests = new List<string>();
        var runtime = new HomeRuntime(() => new([new(binding, "Wi-Fi", "Тест")]),
            () => FirewallState.NeedsPermission, argument =>
            {
                requests.Add(argument);
                return Task.CompletedTask;
            });
        var opened = new List<string>();
        foreach (var install in new[] { true, false })
        {
            using var tray = new TrayContext(opened.Add);
            using var timer = new System.Windows.Forms.Timer { Interval = 50 };
            var start = Environment.TickCount64;
            var waiting = false;
            timer.Tick += (_, _) =>
            {
                waiting = tray.StatusText.Contains("брандмауэра");
                if (waiting || Environment.TickCount64 - start > 10000)
                {
                    timer.Stop();
                    tray.ExitThread();
                }
            };
            timer.Start();
            Program.Run(temp.Data, tray, runtime, openPanel: install);
            Assert.IsTrue(waiting);
            Assert.AreEqual(TvFirewall.Argument, requests.Single());
            Assert.AreEqual("/", new Uri(opened.Single()).AbsolutePath);
        }
    }

    [STATestMethod]
    [Timeout(30000)]
    public void RestartFromTrayRestoresAccessWithoutOpeningPanel()
    {
        using var temp = new TestFolders();
        var store = new HomeStore(new FolderStore(temp.Data));
        store.Add("Тест", new byte[32]);
        var binding = new HomeBinding(IPAddress.Loopback, IPAddress.Loopback, 32, 0);
        var runtime = new HomeRuntime(() => new([new(binding, "Wi-Fi", "Тест")]), () => FirewallState.Allowed);
        for (var i = 0; i < 2; i++)
        {
            bool opened = false, ready = false;
            string?[] commands = [];
            using var tray = new TrayContext(_ => opened = true);
            _ = tray.Menu.Handle;
            using var timer = new System.Windows.Forms.Timer { Interval = 50 };
            var start = Environment.TickCount64;
            timer.Tick += (_, _) =>
            {
                ready = tray.StatusText.Contains("Доступ для ТВ включён");
                if (ready || Environment.TickCount64 - start > 10000)
                {
                    timer.Stop();
                    commands = tray.Menu.Items.OfType<ToolStripMenuItem>().Select(item => item.Text).ToArray();
                    tray.Menu.Items[tray.Menu.Items.Count - 1].PerformClick();
                }
            };
            timer.Start();
            Program.Run(temp.Data, tray, runtime);
            CollectionAssert.AreEqual(new[] { "Открыть Cinplex", "Выход" }, commands);
            Assert.IsFalse(opened);
            Assert.IsTrue(ready);
        }
    }

    [STATestMethod]
    public void OpenUsesServerAddressAndExitReleasesPort()
    {
        using var folders = new TestFolders();
        string? address = null;
        using var tray = new TrayContext(url => address = url);
        _ = tray.Menu.Handle;
        var exited = false;
        var exitHandled = false;
        tray.ThreadExit += (_, _) => exited = true;
        tray.Menu.BeginInvoke(() =>
        {
            tray.Menu.Items[0].PerformClick();
            tray.Menu.Items[2].PerformClick();
            exitHandled = exited;
            if (!exited)
                tray.ExitThread();
        });

        Program.Run(folders.Data, tray);

        Assert.IsTrue(exitHandled);
        Assert.IsNotNull(address);
        var url = new Uri(address);
        Assert.AreEqual("127.0.0.1", url.Host);
        using var listener = new TcpListener(IPAddress.Loopback, url.Port);
        listener.Start();
    }
}
