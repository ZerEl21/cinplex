using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Metadata;

internal static class TmdbRoutes
{
    internal const string Api = "https://api.themoviedb.org/";
    internal const string Images = "https://image.tmdb.org/";

    // Только для локальной страницы настроек. Ошибка DPAPI не означает,
    // что сервер переключился на стандартный адрес.
    internal static string? DisplayAddress(byte[]? protectedUrl, bool images)
    {
        if (protectedUrl == null)
            return images ? Images : Api;
        try { return Parse(MovieProvider.Unprotect(protectedUrl), images)?.AbsoluteUri; }
        catch (CryptographicException) { return null; }
    }

    // Адрес заменяет корень домена. Отвергаем неоднозначные сегменты до
    // нормализации Uri, которая иначе может изменить границу доверенного пути.
    internal static Uri? Parse(string value, bool images)
    {
        var uri = HttpsRoot(value);
        if (uri == null || uri.IdnHost.Equals(images ? "api.themoviedb.org" : "image.tmdb.org", StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.TrimEnd('/').EndsWith(images ? "/t/p" : "/3", StringComparison.OrdinalIgnoreCase))
            return null;
        return uri;
    }

    internal static Uri? HttpsRoot(string value)
    {
        if (value.Length is 0 or > 2048 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            value.IndexOfAny(['\\', '?', '#', '@']) >= 0 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.IsWellFormedOriginalString() || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns ||
            !uri.IdnHost.Contains('.') || uri.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return null;
        var start = value.IndexOf('/', "https://".Length);
        if (start >= 0)
        {
            var path = value[start..];
            if (path.Contains("//") || path.Split('/').Select(Uri.UnescapeDataString).Any(s =>
                s is "." or ".." || s.IndexOfAny(['/', '\\', '%', '?', '#']) >= 0 || s.Any(char.IsControl)))
                return null;
        }
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    // Ссылка от другого поставщика допускается только с исходного CDN TMDB.
    internal static Uri? Image(Uri root, string url)
    {
        if (url.Length > 512 || !url.StartsWith(Images, StringComparison.Ordinal))
            return null;
        var path = url[Images.Length..];
        return Regex.IsMatch(path, @"\At/p/(original|w(?:92|154|185|300|342|500|780|1280)|h632)/[a-zA-Z0-9_-]{1,160}\.(jpg|png)\z",
            RegexOptions.CultureInvariant) ? new Uri(root, path) : null;
    }

    internal static SocketsHttpHandler Handler(int connectSeconds = 5) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(connectSeconds),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectCallback = ConnectAsync
    };

    // Проверяем именно те адреса, к которым подключится сокет. Имя для
    // проверки сертификата и SNI оставляем штатному обработчику HTTPS.
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, token);
        if (addresses.Length == 0 || !addresses.All(Public))
            throw new HttpRequestException();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool Public(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (b.Length == 16)
            return (b[0] & 0xe0) == 0x20 && !address.IsIPv6Teredo && !(b[0] == 32 && b[1] == 2) &&
                !address.Equals(IPAddress.IPv6Loopback) && !(b is [32, 1, 13, 184, ..]);
        return b is not ([0 or 10 or 127 or >= 224, ..] or [100, >= 64 and <= 127, ..] or
            [169, 254, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..] or [192, 0, 0 or 2, ..] or
            [198, 18 or 19, ..] or [198, 51, 100, ..] or [203, 0, 113, ..]);
    }
}

// Отдельная проверка оригинала без ключа, без публикации и кеша графики.
internal sealed partial class TmdbImages(FolderStore folders, HttpMessageHandler? handler) : IDisposable
{
    internal const string Source = "tmdb-images";
    private const string Sample = TmdbRoutes.Images + "t/p/original/tlm8UkiQsitc8rSuIAscQDCnP8d.jpg";
    private readonly HttpClient http = new(handler ?? TmdbRoutes.Handler(connectSeconds: 30))
    {
        MaxResponseContentBufferSize = PosterExtractor.MaxBytes,
        Timeout = TimeSpan.FromSeconds(70)
    };

    // У оригиналов для сравнения тот же запас времени, что на стенде.
    // Штатные загрузки и проверка подключения сохраняют предел 25 секунд.
    private async Task<HttpResponseMessage> GetImageAsync(Uri uri, bool selection, CancellationToken token)
    {
        if (selection)
            return await http.GetAsync(uri, token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        return await http.GetAsync(uri, timeout.Token);
    }

    private readonly SemaphoreSlim sending = new(1, 1);

    internal (string? Url, bool Saved) PanelAddress
    {
        get
        {
            var stored = Read();
            return (TmdbRoutes.DisplayAddress(stored.Address, true), stored.Saved);
        }
    }

    private (byte[]? Address, bool Saved) Read()
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT secret FROM metadata_connections WHERE provider = $provider";
        command.Parameters.AddWithValue("$provider", Source);
        // SQL NULL — выбран стандартный адрес. Нет строки — ещё не сохраняли.
        var value = command.ExecuteScalar();
        return (value as byte[], value != null);
    }

    internal static void Save(SqliteCommand command, Uri root)
    {
        command.Parameters.Clear();
        command.CommandText = "SELECT secret FROM metadata_connections WHERE provider = $provider";
        command.Parameters.AddWithValue("$provider", Source);
        if (command.ExecuteScalar() is { } stored && TmdbRoutes.DisplayAddress(stored as byte[], true) == root.AbsoluteUri)
            return;
        var address = root.AbsoluteUri == TmdbRoutes.Images ? null : MovieProvider.Protect(root.AbsoluteUri);
        command.CommandText = """
            INSERT INTO metadata_connections(provider, revision, enabled, secret, allowance, remaining, reset_utc)
            VALUES ($provider, 1, 0, $address, 0, 0, 0)
            ON CONFLICT(provider) DO UPDATE SET revision = revision + 1, secret = $address
            """;
        command.Parameters.AddWithValue("$address", (object?)address ?? DBNull.Value);
        command.ExecuteNonQuery();
        command.CommandText = "UPDATE artwork_jobs SET next_utc = 0, revision = revision + 1 WHERE failures > 0";
        command.ExecuteNonQuery();
    }

    internal async Task<Problem?> CheckAsync(string? replacement, CancellationToken token)
    {
        await sending.WaitAsync(token);
        try
        {
            await downloads.WaitAsync(token);
            try { return await CheckImageAsync(replacement, token); }
            finally { downloads.Release(); }
        }
        finally { sending.Release(); }
    }

    private async Task<Problem?> CheckImageAsync(string? replacement, CancellationToken token)
    {
        try
        {
            var stored = Read();
            var root = TmdbRoutes.Parse(replacement ?? (stored.Address == null ? TmdbRoutes.Images : MovieProvider.Unprotect(stored.Address)), true);
            if (root == null)
                return Problem.Address;
            using var response = await GetImageAsync(TmdbRoutes.Image(root, Sample)!, false, token);
            if (response.StatusCode != HttpStatusCode.OK)
                return response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => Problem.Rate,
                    HttpStatusCode.Forbidden => Problem.Forbidden,
                    HttpStatusCode.NotFound => Problem.Missing,
                    _ => Problem.Offline
                };
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            if (response.Content.Headers.ContentType?.MediaType != "image/jpeg" ||
                bytes is not [0xff, 0xd8, ..] || !PosterExtractor.Dimensions(bytes, out var w, out var h) ||
                w != 3840 || h != 2160)
                return Problem.InvalidResponse;
            using var stream = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(stream, false, true);
            if (image.Width != w || image.Height != h)
                return Problem.InvalidResponse;
            if (replacement != null)
            {
                using var db = folders.Open();
                using var transaction = db.BeginTransaction();
                using var command = db.CreateCommand();
                command.Transaction = transaction;
                Save(command, root);
                transaction.Commit();
                folders.NotifyCatalog();
            }
            else if (PanelAddress.Url != root.AbsoluteUri)
                return Problem.Changed;
            return null;
        }
        catch (CryptographicException) { return Problem.Unreadable; }
        catch (Exception e) when (e is HttpRequestException or IOException ||
            e is OperationCanceledException && !token.IsCancellationRequested)
        {
            return Problem.Offline;
        }
        catch (Exception e) when (e is ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            return Problem.InvalidResponse;
        }
    }

    public void Dispose()
    {
        http.Dispose();
        sending.Dispose();
        downloads.Dispose();
    }
}
