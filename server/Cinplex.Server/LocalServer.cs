using System.Net;
using Cinplex.Server.Home;
using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace Cinplex.Server;

internal static class LocalServer
{
    public static WebApplication Build(string dataDirectory, PickFolder pickFolder, IVideoProbe? probe = null,
        ScanTiming? timing = null, IMetadataProvider? metadata = null,
        Func<FolderStore, MovieConnections>? connections = null, HomeRuntime? home = null,
        ServerUpdates? updates = null, bool development = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(LocalServer).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });

        // Переменные окружения и настройки Kestrel не должны открывать панель в сеть.
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        if (home != null)
        {
            builder.Services.AddSingleton(home);
            // Старая вкладка рабочей панели не должна перейти на тестовый сервер.
            if (!development)
                builder.Services.Configure<SocketTransportOptions>(options =>
                    options.CreateBoundListenSocket = HomeListener.PanelSocket);
        }
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddRazorPages();
        if (updates != null)
            builder.Services.AddSingleton(updates);
        builder.Services.AddSingleton(updates?.Playback ?? new PlaybackGuard());
        builder.Services.AddSingleton(new FolderStore(dataDirectory) { Development = development });
        builder.Services.AddSingleton<LibraryStore>();
        builder.Services.AddSingleton<HomeNetwork>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<HomeNetwork>().Reports);
        builder.Services.AddHostedService(provider => provider.GetRequiredService<HomeNetwork>());
        builder.Services.AddSingleton(services =>
        {
            var folders = services.GetRequiredService<FolderStore>();
            return connections?.Invoke(folders) ?? new MovieConnections(folders);
        });
        probe ??= new Ffprobe(Ffprobe.Find(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH")),
            TimeSpan.FromSeconds(30));
        builder.Services.AddSingleton(provider => new ScanQueue(provider.GetRequiredService<FolderStore>(),
            provider.GetRequiredService<LibraryStore>(), probe, timing));
        builder.Services.AddHostedService(provider => provider.GetRequiredService<ScanQueue>());
        builder.Services.AddHostedService(provider => new MetadataQueue(provider.GetRequiredService<FolderStore>(),
            provider.GetRequiredService<ScanQueue>().Changed, metadata,
            metadata == null ? provider.GetRequiredService<MovieConnections>() : null));
        builder.Services.AddSingleton(pickFolder);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var host = context.Request.Host;
            if (host.Value != $"{IPAddress.Loopback}:{context.Connection.LocalPort}" ||
                !IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            await next();
        });
        app.UseStaticFiles();
        app.MapGet("/", () => Results.Redirect("/settings"));
        app.MapRazorPages();
        ClientApi.Map(app);
        VideoEndpoint.Map(app);
        ClientApi.MapImages(app);
        app.MapGet("/tv-status", (HomeNetwork home) => TypedResults.Ok(Pages.PanelTvStatus.Read(home)));
        app.MapGet("/library-version", (ScanQueue scans) => TypedResults.Ok(scans.Revision));
        app.MapGet("/health", () => TypedResults.Ok(new { status = "ok" }));
        return app;
    }
}
