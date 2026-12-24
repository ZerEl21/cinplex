using System.Diagnostics;
using Cinplex.Server.Home;

namespace Cinplex.Server;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args is [TvFirewall.Argument])
        {
            Environment.ExitCode = TvFirewall.Allow();
            return;
        }
        if (args is [var option] && option.StartsWith(NetworkProfiles.PrivateArgument, StringComparison.Ordinal))
        {
            Environment.ExitCode = Guid.TryParseExact(option[NetworkProfiles.PrivateArgument.Length..], "D", out var id)
                ? NetworkProfiles.MakePrivate(id) : 1;
            return;
        }
        using var instance = new Mutex(false, @"Local\Cinplex.Server", out var first);
        if (!first)
        {
            if (args is ["--startup"])
                return;
            MessageBox.Show("Cinplex уже запущен. Для смены версии выберите «Выход» в меню значка в трее и повторите запуск.",
                "Cinplex Server", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            var profile = ServerProfile.Resolve(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppContext.BaseDirectory);
            using var tray = new TrayContext(profile.Development);
            using var updates = profile.Updates(() => tray.Menu.BeginInvoke(() => tray.ExitThread()));
            Run(profile.DataDirectory, tray, HomeRuntime.Windows, updates, args is ["--open-panel"]);
            if (updates?.Pending is { } installer)
            {
                updates.Backup();
                instance.Dispose();
                Process.Start(new ProcessStartInfo(installer)
                {
                    UseShellExecute = false,
                    Arguments = "/SILENT /NORESTART /SP-",
                    WorkingDirectory = Path.GetDirectoryName(installer)!
                });
            }
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            MessageBox.Show($"Ошибка Cinplex Server.\n{error.Message}",
                "Cinplex Server", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal static void Run(string dataDirectory, TrayContext tray, HomeRuntime? home = null,
        ServerUpdates? updates = null, bool openPanel = false)
    {
        using var server = LocalServer.Build(dataDirectory, tray.PickFolderAsync, home: home, updates: updates,
            development: tray.Development);
        server.StartAsync().GetAwaiter().GetResult();
        using var stopping = new CancellationTokenSource();
        Task? schedule = null;
        try
        {
            tray.Show(server.Urls.Single());
            if (home != null)
                tray.ShowTv(server.Services.GetRequiredService<HomeNetwork>(), server.Urls.Single() + "/devices");
            if (openPanel)
                tray.Menu.Items[0].PerformClick();
            if (updates != null)
                schedule = Task.Run(() => updates.RunAsync(tray.ConfirmUpdateAsync, stopping.Token));
            Application.Run(tray);
        }
        finally
        {
            stopping.Cancel();
            server.StopAsync().GetAwaiter().GetResult();
            schedule?.GetAwaiter().GetResult();
        }
    }
}
