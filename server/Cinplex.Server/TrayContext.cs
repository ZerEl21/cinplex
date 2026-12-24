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

    internal void ShowTv(HomeNetwork home, string devices)
    {
        TvStatus? shown = null;
        var busy = false;
        var offered = new HashSet<TvAction>();
        home.RequestPermission = status => Menu.BeginInvoke(async () => await Handle(status));
        tray.BalloonTipClicked += async (_, _) =>
        {
            if (home.Status.Action == TvAction.Private)
                await Handle(home.Status);
            else
                openPanel(devices);
        };
        tvTimer.Tick += async (_, _) =>
        {
            var status = home.Status;
            if (busy || shown == status)
                return;
            shown = status;
            tray.Text = Caption + "\n" + status.Text;
            if (status.Action == TvAction.None || !offered.Add(status.Action))
                return;
            if (status.Action == TvAction.Private)
                tray.ShowBalloonTip(6000, Caption, status.Text + " Нажмите для подробностей.", ToolTipIcon.Info);
            else
                await Handle(status);
        };
        tvTimer.Start();

        async Task Handle(TvStatus status)
        {
            if (busy || home.Status != status)
                return;
            busy = true;
            try
            {
                string argument;
                string prompt;
                switch (status.Action)
                {
                    case TvAction.Firewall:
                        prompt = "Чтобы телевизор находил сервер и открывал медиатеку, разрешите подключения к Cinplex " +
                            "в брандмауэре Windows. Только из локальной подсети в частных сетях. Панель останется на компьютере.\n\n" +
                            "Разрешить? Windows запросит права администратора для добавления правил.";
                        argument = TvFirewall.Argument;
                        break;
                    case TvAction.Private when status.Network is { } network:
                        prompt = $"Windows считает сеть «{network.Name}» общедоступной. В кафе или гостинице оставьте её такой.\n\n" +
                            "Если это ваша сеть, можно сделать её частной. Это затронет и другие приложения Windows. " +
                            "Запросить смену профиля?";
                        argument = NetworkProfiles.PrivateArgument + network.Id;
                        break;
                    case TvAction.Pair:
                        if (Ask("Сервер готов. Подключить телевизор сейчас?\n\n" +
                            "Откроется приглашение на три минуты. Сравните четыре цифры на компьютере и ТВ."))
                        {
                            home.Access.Invite();
                            openPanel(devices);
                        }
                        return;
                    default:
                        home.Recheck();
                        openPanel(devices);
                        return;
                }
                if (!Ask(prompt) || home.Status != status)
                    return;
                var accepted = await TvFirewall.RequestAsync(argument);
                home.Recheck();
                if (!accepted && !Menu.IsDisposed)
                    tray.ShowBalloonTip(6000, Caption,
                        "Разрешение не получено. Повторите в настройках домашней сети.", ToolTipIcon.Info);
            }
            finally { busy = false; }
        }

        bool Ask(string text) => MessageBox.Show(text, Caption,
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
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
