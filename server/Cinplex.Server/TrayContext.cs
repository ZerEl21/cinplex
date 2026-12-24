using System.ComponentModel;
using System.Diagnostics;
using Cinplex.Server.Home;

namespace Cinplex.Server;

public delegate Task<string?> PickFolder(CancellationToken cancellationToken);

internal sealed class TrayContext(Action<string> openPanel, bool development = false) : ApplicationContext
{
    internal bool Development { get; } = development;
    private string Caption => Development ? "Cinplex · Разработка" : "Cinplex Server";
    internal ContextMenuStrip Menu { get; } = new();
    private readonly NotifyIcon tray = new();
    internal string StatusText => tray.Text;
    private Form? pickerOwner;
    private readonly System.Windows.Forms.Timer tvTimer = new() { Interval = 750 };

    public TrayContext(bool development) : this(OpenPanel, development) { }

    internal Task<bool> ConfirmUpdateAsync(string version, CancellationToken token) =>
        Menu.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested)
                return false;
            var install = new TaskDialogButton("Обновить");
            var later = new TaskDialogButton("Напомнить завтра");
            var choice = TaskDialog.ShowDialog(new TaskDialogPage
            {
                Caption = "Cinplex Server",
                Heading = $"Доступна новая версия Cinplex Server {version}",
                Buttons = { install, later },
                DefaultButton = later,
                AllowCancel = true
            });
            return choice == install;
        }, token);

    public void Show(string url)
    {
        // Создаём дескриптор в потоке трея до первого InvokeAsync из Razor Pages.
        _ = Menu.Handle;
        Menu.Items.Add(Development ? "Открыть Cinplex · Разработка" : "Открыть Cinplex", null, (_, _) => openPanel(url));
        Menu.Items.Add(new ToolStripSeparator());
        Menu.Items.Add("Выход", null, (_, _) => ExitThread());
        tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        tray.Text = Caption;
        tray.ContextMenuStrip = Menu;
        tray.Visible = true;
        tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                openPanel(url);
        };
    }

    internal void ShowTv(HomeNetwork home, Func<string, Task>? request)
    {
        var busy = false;
        if (request != null)
        {
            home.RequestPermission = status => Menu.BeginInvoke(async () =>
            {
                if (busy || home.Status != status)
                    return;
                var argument = status.Action switch
                {
                    TvAction.Firewall => TvFirewall.Argument,
                    TvAction.Private when status.Network is { } network => NetworkProfiles.PrivateArgument + network.Id,
                    _ => null
                };
                if (argument == null)
                    return;
                busy = true;
                try { await request(argument); }
                finally
                {
                    busy = false;
                    home.Recheck();
                }
            });
            // Сеть могла определиться до создания значка в трее.
            home.Recheck();
        }

        string? shown = null;
        tvTimer.Tick += (_, _) =>
        {
            var text = home.Status.Text;
            if (shown != text)
            {
                tray.Text = Caption + "\n" + text;
                shown = text;
            }
        };
        tvTimer.Start();
    }

    public Task<string?> PickFolderAsync(CancellationToken token) =>
        Menu.InvokeAsync(() =>
        {
            if (pickerOwner is not null)
            {
                pickerOwner.Activate();
                return null;
            }

            // У трея нет главного окна. Даём диалогу владельца на панели задач,
            // чтобы его можно было найти, даже если браузер сохранил фокус.
            using var owner = new Form
            {
                Text = Caption,
                Icon = tray.Icon,
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.CenterScreen,
                Size = new Size(1, 1),
                Opacity = 0,
                TopMost = true
            };
            using var dialog = new FolderBrowserDialog
            {
                Description = "Выберите папку с видео",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false
            };
            pickerOwner = owner;
            try
            {
                owner.Show();
                return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.SelectedPath : null;
            }
            finally
            {
                pickerOwner = null;
            }
        }, token);

    private static void OpenPanel(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            MessageBox.Show($"Откройте адрес в браузере вручную.\n{url}", "Cinplex Server");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tvTimer.Dispose();
            tray.Dispose();
            Menu.Dispose();
        }
        base.Dispose(disposing);
    }
}
