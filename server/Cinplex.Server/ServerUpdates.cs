using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server;

// Только установленный сервер получает адрес релизов и открытый ключ издателя.
internal sealed partial class ServerUpdates(HttpClient client, string repository, byte[] publicKey,
    string dataDirectory, Action exit, TimeProvider? clock = null) : IDisposable
{
    internal static readonly string Current = typeof(ServerUpdates).Assembly.GetName().Version!.ToString(3);
    private const int MaxInstaller = 512 * 1024 * 1024;
    private static readonly HttpClient Github = new(new HttpClientHandler { UseCookies = false });
    private int busy;
    private FileStream? verified;
    internal string? Pending => verified?.Name;
    public void Dispose() => verified?.Dispose();
    internal record Result(string Message, string? Version = null, bool Installing = false, bool Retry = false);

    private static Version? StableVersion(string text) =>
        Regex.IsMatch(text, @"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") &&
        Version.TryParse(text, out var version) && version.ToString(3) == text ? version : null;

    internal static ServerUpdates? Installed(string dataDirectory, Action exit)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "updates.json");
        if (!File.Exists(path))
            return null;
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllBytes(path));
            var repo = config.RootElement.GetProperty("repository").GetString();
            if (repo == null || !Regex.IsMatch(repo, @"\A[A-Za-z0-9-]+/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z"))
                return null;
            var key = config.RootElement.GetProperty("publicKey").GetBytesFromBase64();
            return new(Github, repo, key, dataDirectory, exit);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return null;
        }
    }

    internal Task<Result> RequestAsync(string? installVersion, CancellationToken token) =>
        RequestAsync(installVersion, null, token);

    private async Task<Result> RequestAsync(string? installVersion, Preferences? scheduled, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            return new("Проверка или установка уже идёт.", Retry: true);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await GetAsync($"https://api.github.com/repos/{repository}/releases/latest", timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new("Публичный релиз пока недоступен.");
            response.EnsureSuccessStatusCode();
            using var release = JsonDocument.Parse(await ReadSmallAsync(response, 1024 * 1024, timeout.Token));
            var info = release.RootElement;
            var tag = info.GetProperty("tag_name").GetString();
            if (info.GetProperty("draft").GetBoolean() || info.GetProperty("prerelease").GetBoolean() ||
                tag == null || !tag.StartsWith('v') || StableVersion(tag[1..]) is not { } releaseVersion)
                return new("В релизе нет подходящей версии сервера.");
            var current = Version.Parse(Current);
            if (releaseVersion <= current)
                return new("Установлена последняя версия сервера.");

            // При выпуске только ТВ к новому тегу приложен прежний подписанный EXE.
            const string prefix = "Cinplex-Server-";
            const string suffix = "-win-x64.exe";
            var assets = info.GetProperty("assets").EnumerateArray()
                .Select(asset => asset.GetProperty("name").GetString())
                .OfType<string>().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            var installers = assets.Where(name => name.EndsWith(suffix, StringComparison.Ordinal)).ToArray();
            if (installers is not [var name] || name.Length <= prefix.Length + suffix.Length ||
                StableVersion(name[prefix.Length..^suffix.Length]) is not { } version || version > releaseVersion ||
                assets.Count(file => file == name + ".sig") != 1)
                return new("Релиз ещё не готов. Проверьте установщик и подпись.", Retry: true);
            if (version <= current)
                return new("Установлена последняя версия сервера.");
            if (installVersion != version.ToString(3))
                return new($"Доступна версия {version}. Во время установки сервер перезапустится.", version.ToString(3));
            if (!Playback.Idle)
                return WaitForPlayback(installVersion);

            // Адрес из тела релиза и пути из запроса браузера не используем.
            var url = $"https://github.com/{repository}/releases/download/{tag}/{name}";
            using var signature = await GetAsync(url + ".sig", timeout.Token);
            var bytes = await ReadSmallAsync(signature.EnsureSuccessStatusCode(), 1024, timeout.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            using var setup = await GetAsync(url, timeout.Token);
            setup.EnsureSuccessStatusCode();
            var folder = Directory.CreateDirectory(Path.Combine(dataDirectory, "Updates")).FullName;
            var file = Path.Combine(folder, "Cinplex-Server-Update.exe");
            var installer = await DownloadAsync(setup, file, name, bytes, timeout.Token);
            lock (settingsLock)
            {
                // Пока файл загружался, могли сменить режим или включить фильм.
                if (token.IsCancellationRequested || scheduled != null && !ReferenceEquals(scheduled, preferences))
                {
                    installer.Dispose();
                    return new("Установка отменена.");
                }
                if (!Playback.TryInstall())
                {
                    installer.Dispose();
                    return WaitForPlayback(installVersion);
                }
                verified = installer;
            }
            return new("Сервер перезапускается. После установки откроется новая вкладка панели.", Installing: true);
        }
        catch (Exception e) when (e is InvalidDataException or CryptographicException)
        {
            return new("Не удалось подтвердить подлинность обновления. Установка отменена.");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or IOException or UnauthorizedAccessException)
        {
            return new("Не удалось получить обновление. Проверьте подключение к GitHub и свободное место.", Retry: true);
        }
        finally
        {
            if (Pending == null)
                Volatile.Write(ref busy, 0);
        }
    }

    private static Result WaitForPlayback(string version) =>
        new("Сначала выйдите из плеера на ТВ. Пауза тоже считается просмотром.", version, Retry: true);

    internal Task ExitAfterResponse()
    {
        exit();
        return Task.CompletedTask;
    }

    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"Cinplex-Server/{Current}");
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private static async Task<byte[]> ReadSmallAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        await response.Content.LoadIntoBufferAsync(limit, token);
        return await response.Content.ReadAsByteArrayAsync(token);
    }

    private async Task<FileStream> DownloadAsync(HttpResponseMessage response, string file, string name,
        byte[] signature, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength is > MaxInstaller or 0)
            throw new InvalidDataException();
        var temp = file + ".part";
        try
        {
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await using var input = await response.Content.ReadAsStreamAsync(token);
                var buffer = new byte[81920];
                int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    if (output.Length + count > MaxInstaller)
                        throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
                if (output.Length == 0)
                    throw new InvalidDataException();
            }
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }

        // Проверяем байты на диске и запрещаем замену файла до запуска установщика.
        var locked = File.OpenRead(file);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes(name + "\n"));
            var block = new byte[81920];
            int count;
            while ((count = await locked.ReadAsync(block, token)) != 0)
                hash.AppendData(block, 0, count);
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(publicKey, out _);
            if (!rsa.VerifyHash(hash.GetHashAndReset(), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new InvalidDataException();
            return locked;
        }
        catch
        {
            locked.Dispose();
            File.Delete(file);
            throw;
        }
    }

    // Вызов после штатной остановки сервера. Храним один предыдущий снимок.
    internal void Backup()
    {
        var file = Path.Combine(dataDirectory, "Updates", "before-update.db");
        var temp = file + ".tmp";
        using (var source = Open(Path.Combine(dataDirectory, "cinplex.db"), SqliteOpenMode.ReadOnly))
        using (var backup = Open(temp, SqliteOpenMode.ReadWriteCreate))
        {
            source.BackupDatabase(backup);
            using var command = backup.CreateCommand();
            command.CommandText = "PRAGMA integrity_check";
            if (command.ExecuteScalar() as string != "ok")
                throw new InvalidDataException("Проверка резервной копии не пройдена.");
        }
        File.Move(temp, file, true);

        static SqliteConnection Open(string path, SqliteOpenMode mode)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = mode,
                Pooling = false
            }.ToString());
            connection.Open();
            return connection;
        }
    }
}
