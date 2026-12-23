using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cinplex.Server;

[JsonConverter(typeof(JsonStringEnumConverter<UpdateMode>))]
internal enum UpdateMode { Ask, Automatic, Manual }

internal sealed partial class ServerUpdates
{
    private sealed record Preferences([property: JsonRequired] UpdateMode Mode, DateTimeOffset NextCheck);
    private readonly object settingsLock = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private Preferences preferences = ReadPreferences(dataDirectory);
    internal PlaybackGuard Playback { get; } = new();
    internal UpdateMode Mode { get { lock (settingsLock) return preferences.Mode; } }

    private static string PreferencesPath(string directory) => Path.Combine(directory, "Updates", "settings.json");

    private static Preferences ReadPreferences(string directory)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<Preferences>(File.ReadAllBytes(PreferencesPath(directory)));
            if (saved != null && Enum.IsDefined(saved.Mode))
                return saved;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(UpdateMode.Ask, default);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        // Не угадываем согласие на сетевые запросы по повреждённому файлу.
        return new(UpdateMode.Manual, default);
    }

    private bool Save(Preferences settings)
    {
        var path = PreferencesPath(dataDirectory);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(settings));
            File.Move(path + ".tmp", path, true);
            preferences = settings;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal bool SetMode(UpdateMode mode)
    {
        lock (settingsLock)
            return Pending == null && Enum.IsDefined(mode) &&
                Save(mode == preferences.Mode ? preferences : new(mode, default));
    }

    internal async Task RunAsync(Func<string, CancellationToken, Task<bool>> ask, CancellationToken token)
    {
        // Не задерживаем запуск панели и первоначальный запрос разрешений Windows.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), time);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                await CheckScheduledAsync(ask, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task CheckScheduledAsync(Func<string, CancellationToken, Task<bool>> ask, CancellationToken token)
    {
        Preferences scheduled;
        lock (settingsLock)
            scheduled = preferences;
        if (scheduled.Mode == UpdateMode.Manual || time.GetUtcNow() < scheduled.NextCheck ||
            !Playback.Idle || token.IsCancellationRequested)
            return;

        var result = await RequestAsync(null, scheduled, token);
        var asked = false;
        bool StillDue()
        {
            lock (settingsLock)
                return ReferenceEquals(preferences, scheduled) && !token.IsCancellationRequested && Playback.Idle;
        }
        if (result.Version is { } version)
        {
            if (!StillDue())
                return;
            asked = scheduled.Mode == UpdateMode.Ask;
            if (!asked || await ask(version, token))
            {
                if (!StillDue())
                    return;
                // Повторно сверяем релиз после подтверждения. Подмена версии требует нового решения.
                result = await RequestAsync(version, scheduled, token);
                if (result.Installing)
                {
                    exit();
                    return;
                }
            }
        }

        lock (settingsLock)
        {
            if (!ReferenceEquals(preferences, scheduled) || token.IsCancellationRequested || Pending != null)
                return;
            var next = time.GetUtcNow().AddHours(result.Retry && !asked ? 1 : 24);
            var updated = scheduled with { NextCheck = next };
            if (!Save(updated))
                preferences = updated;
        }
    }
}
