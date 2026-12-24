using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Cinplex.Server.Library;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Cinplex.Server.Home;

// Только обычный запуск из трея передаёт системные источники. Тестовые
// приложения и стенды не видят сеть ноутбука и не спрашивают разрешений.
internal sealed record HomeRuntime(Func<NetworkSnapshot> Snapshot, Func<FirewallState> Firewall,
    Func<string, Task>? Request = null)
{
    internal static readonly HomeRuntime Windows = new(HomeBinding.Snapshot, TvFirewall.Check, TvFirewall.RequestAsync);
}

internal enum TvAction { None, Firewall, Private, Choose }
internal sealed record TvStatus(string Text, TvAction Action = TvAction.None, NetworkProfile? Network = null);

// Отдельный Kestrel в процессе трея. Никогда не регистрирует Razor,
// статику, настройки или чтение отчётов, даже для привязанного ТВ.
internal sealed class HomeNetwork(FolderStore folders, LibraryStore library, ScanQueue scans,
    PlaybackGuard playback, HomeRuntime? runtime = null) : IHostedService
{
    private readonly SemaphoreSlim changes = new(1, 1);
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly CancellationTokenSource monitoring = new();
    private readonly HomeStore store = new(folders);
    private Task? watcher;
    private WebApplication? server;
    private X509Certificate2? certificate;
    private CancellationTokenSource? shutdown;
    private HomeBinding? selected;
    private HomeBinding? current;
    private Guid preferred;
    private MdnsPublisher? publisher;
    private readonly string serviceName = $"Cinplex-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}";
    internal string? DiscoveryName => publisher?.Running == true ? serviceName : null;
    internal bool Enabled { get; private set; }
    internal bool FirewallRequested { get; private set; }
    internal TvStatus Status { get; private set; } = new("Доступ с ТВ отключён.");
    internal Action<TvStatus>? RequestPermission { get; set; }
    internal NetworkChoice[] Choices { get; private set; } = [];
    internal DeviceAccess Access { get; } = new(new HomeStore(folders), TimeProvider.System);
    internal ReportBook Reports { get; } = new(folders.ReportsDirectory, scans);
    internal Uri? Address { get; private set; }
    private FirewallState? firewall;
    private long checkedAt;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Reports.NetworkStatus = () => new
        {
            enabled = Enabled,
            https = Address != null,
            discovery = DiscoveryName != null,
            networks = Choices.Length,
            firewall = firewall?.ToString(),
            action = Status.Action.ToString()
        };
        if (runtime != null)
        {
            (Enabled, preferred, FirewallRequested) = store.Settings();
            if (Enabled)
                Status = new("Проверяем подключение для ТВ…");
            if (runtime == HomeRuntime.Windows)
                NetworkChange.NetworkAddressChanged += OnNetworkChange;
            watcher = Task.Run(() => WatchAsync(monitoring.Token));
        }
        return Task.CompletedTask;
    }

    private void OnNetworkChange(object? sender, EventArgs args) => Recheck();

    internal void Recheck()
    {
        Interlocked.Exchange(ref checkedAt, 0);
        try { signal.Release(); }
        catch (SemaphoreFullException) { } // Уже есть запрос на свежий снимок.
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (runtime == HomeRuntime.Windows)
            NetworkChange.NetworkAddressChanged -= OnNetworkChange;
        monitoring.Cancel();
        if (watcher != null)
            await watcher;
        await DisableAsync(stopping: true);
    }

    internal async Task<bool> StartAutomaticAsync(HomeBinding? choice = null)
    {
        await changes.WaitAsync();
        try
        {
            if (runtime == null || monitoring.IsCancellationRequested)
                return false;
            if (choice != null && !runtime.Snapshot().Choices.Any(c => c.Binding == choice))
                return false;
            var adapter = choice?.Adapter ?? preferred;
            store.RememberSettings(true, adapter, FirewallRequested);
            preferred = adapter;
            Enabled = true;
            if (choice != null)
                selected = choice;
            Recheck();
            return true;
        }
        finally { changes.Release(); }
    }

    // Явная привязка без наблюдения нужна только локальным стендам.
    internal async Task<bool> EnableAsync(HomeBinding binding)
    {
        await changes.WaitAsync();
        try
        {
            if (runtime != null || !IPAddress.IsLoopback(binding.Listen) ||
                monitoring.IsCancellationRequested || Enabled)
                return false;
            await OpenAsync(binding);
            Enabled = true;
            return true;
        }
        finally { changes.Release(); }
    }

    private async Task OpenAsync(HomeBinding binding)
    {
        try
        {
            certificate = store.Certificate(binding.Host);
            shutdown = new CancellationTokenSource();
            var listener = await HomeListener.StartAsync(binding.Port, store,
                port => Build(binding with { Port = port }, certificate, shutdown.Token));
            server = listener.Server;
            Access.SetServer(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
            Address = new Uri($"https://{binding.Host}:{listener.Port}");
            current = binding;
            await EnsureDiscoveryAsync();
        }
        catch
        {
            await CloseAsync(withdraw: false);
            throw;
        }
    }

    private async Task EnsureDiscoveryAsync()
    {
        if (current == null || IPAddress.IsLoopback(current.Listen) || publisher?.Running == true)
            return;
        if (publisher != null)
            await publisher.StopAsync(withdraw: false);
        publisher = null;
        try { publisher = new MdnsPublisher(current with { Port = Address!.Port }, serviceName); }
        catch (SocketException) { } // При следующем опросе повторяем отдельно от HTTPS.
    }

    private async Task WatchAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await RefreshAsync(token);
                await signal.WaitAsync(TimeSpan.FromSeconds(4), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task UpdateAsync()
    {
        var snapshot = runtime!.Snapshot();
        Choices = snapshot.Choices;
        var next = snapshot.Select(selected, preferred);
        if (current != null && current != next)
            await CloseAsync(withdraw: false);
        if (next == null)
        {
            Status = Choices.Length > 0
                ? new("Есть несколько подключений. Выберите сеть, к которой подключён ТВ.", TvAction.Choose)
                : snapshot.Public is { } network
                    ? new("Windows считает сеть общедоступной. Доступ с ТВ приостановлен.", TvAction.Private, network)
                    : new(snapshot.HasAddress ? "Ждём подтверждения частной сети от Windows." : "Ждём подключения Wi-Fi или Ethernet.");
            return;
        }

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref checkedAt);
        if (firewall == null || last == 0 || now - last >= 60000 || next != selected)
        {
            Interlocked.Exchange(ref checkedAt, now);
            firewall = runtime.Firewall();
        }
        selected = next;
        if (firewall != FirewallState.Allowed)
        {
            if (current != null)
                await CloseAsync();
            Status = firewall switch
            {
                FirewallState.NeedsPermission => new("Для подключения ТВ нужно разрешение брандмауэра Windows.", TvAction.Firewall),
                FirewallState.Blocked => new("Подключения запрещены брандмауэром или политикой Windows. Запреты не изменены."),
                _ => new("Не удалось проверить разрешения брандмауэра Windows. Повторим автоматически.")
            };
            if (Status.Action == TvAction.Firewall && !folders.Development && !FirewallRequested &&
                RequestPermission is { } request)
            {
                // После отмены в Windows повтор возможен только из панели, в том числе после перезапуска.
                store.RememberSettings(true, preferred, firewallRequested: true);
                FirewallRequested = true;
                request(Status);
            }
            return;
        }

        if (current == null)
        {
            // Между запросом политики и открытием сокета сеть могла смениться.
            if (!runtime.Snapshot().Choices.Any(c => c.Binding == next))
                return;
            await OpenAsync(next);
        }
        else
            await EnsureDiscoveryAsync();

        Status = DiscoveryName == null && !IPAddress.IsLoopback(next.Listen)
            ? new("HTTPS включён. Восстанавливаем автопоиск…")
            : new("Доступ для ТВ включён.");
    }

    internal async Task RefreshAsync(CancellationToken token)
    {
        await changes.WaitAsync(token);
        try
        {
            if (runtime != null && Enabled && !token.IsCancellationRequested)
                await UpdateAsync();
        }
        catch (Exception e)
        {
            await CloseAsync(withdraw: false);
            Status = new(e is CryptographicException
                ? "Не удалось открыть ключ сервера в профиле Windows. Привязки сохранены."
                : HomeListener.PortUnavailable(e)
                    ? "Порты для ТВ заняты или недоступны. Повторим автоматически."
                    : "Не удалось подготовить доступ с ТВ. Повторим автоматически.");
        }
        finally { changes.Release(); }
    }

    internal async Task DisableAsync(bool stopping = false)
    {
        await changes.WaitAsync();
        try
        {
            if (runtime != null && !stopping)
                store.RememberSettings(false, preferred, FirewallRequested);
            Enabled = false;
            selected = null;
            Choices = [];
            Status = new("Доступ с ТВ отключён.");
            await CloseAsync();
        }
        finally { changes.Release(); }
    }

    private async Task CloseAsync(bool withdraw = true)
    {
        Access.SetServer(null);
        Address = null;
        current = null;
        shutdown?.Cancel();
        try
        {
            if (publisher != null)
                await publisher.StopAsync(withdraw);
        }
        finally
        {
            publisher = null;
            await StopListenerAsync();
        }
    }

    private async Task StopListenerAsync()
    {
        try
        {
            if (server != null)
            {
                await using var old = server;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await old.StopAsync(timeout.Token);
            }
        }
        finally
        {
            server = null;
            shutdown?.Dispose();
            shutdown = null;
            certificate?.Dispose();
            certificate = null;
        }
    }

    private WebApplication Build(HomeBinding binding, X509Certificate2 identity, CancellationToken stop)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(HomeNetwork).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton(scans);
        builder.Services.AddSingleton(Reports);
        builder.Services.AddSingleton(playback);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Listen(binding.Listen, binding.Port, endpoint =>
            {
                endpoint.Protocols = HttpProtocols.Http1;
                endpoint.UseHttps(identity, tls => tls.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13);
            });
        });

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var connection = context.Connection;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (!request.IsHttps || request.Host.Value != $"{binding.Host}:{connection.LocalPort}" ||
                !binding.Allows(connection.RemoteIpAddress) ||
                (request.QueryString.HasValue && context.GetEndpoint()?.Metadata.GetMetadata<ClientApi.ListQuery>() == null) ||
                request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var closed = stop.Register(context.Abort);
            if (context.GetEndpoint()?.Metadata.GetMetadata<Pairing>() != null)
            {
                await next();
                return;
            }
            using var authorized = Access.Authorize(context);
            if (authorized == null)
            {
                Reports.Local.Event("accessDenied");
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next();
        });

        app.MapPost("/pair/begin", (HttpRequest request) =>
            Access.Begin(request.Headers["X-Cinplex-Commit"].ToString()) is { } nonce
                ? Results.Text(nonce) : Results.StatusCode(403)).WithMetadata(new Pairing());
        app.MapPost("/pair/finish", (HttpRequest request) =>
            Access.Finish(request.Headers["X-Cinplex-Digest"].ToString())
                ? Results.NoContent() : Results.StatusCode(403)).WithMetadata(new Pairing());
        ClientApi.Map(app);
        ProgressEndpoint.Map(app, scans.Changed);
        VideoEndpoint.Map(app);
        ReportEndpoint.Map(app, Reports);
        Reports.Bind(binding);
        return app;
    }

    private sealed class Pairing;
}
