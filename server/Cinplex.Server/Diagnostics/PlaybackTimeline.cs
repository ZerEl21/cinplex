using System.Text;
using System.Text.Json;

namespace Cinplex.Server;

internal readonly record struct PlaybackEvent(JsonElement Row)
{
    internal long Ms => Number("ms");
    internal string Kind => Label("kind");
    internal string Type => Label("type");
    internal long Position => Number("positionMs");
    internal bool Has(string key) => Row.TryGetProperty(key, out _);
    internal long Number(string key) => Row.TryGetProperty(key, out var item) ? item.GetInt64() : 0;
    internal string Label(string key) => Row.TryGetProperty(key, out var item) ? item.GetString()! : "";
    internal bool Filling => Number("playing") == 1 && Number("loading") == 1 &&
        Number("paused") == 0 && Number("pending") == 0 && Number("suppressed") == 0;
}

internal sealed class PlaybackTimeline
{
    internal PlaybackEvent[] Events { get; }
    private readonly long origin;
    private readonly List<(PlaybackEvent Start, PlaybackEvent End, int? ResumeIndex)> pauses = [];

    internal PlaybackTimeline(List<JsonElement> client)
    {
        Events = client.Select(r => new PlaybackEvent(r)).OrderBy(e => e.Ms).ToArray();
        if (Events.Length == 0) return;
        // К короткому отчёту может прилагаться более ранняя строка с форматом фильма.
        origin = Events[0].Kind == "video" && Events.Length > 1 && Events[1].Ms - Events[0].Ms > 300000
            ? Events[1].Ms : Events[0].Ms;
        FindPauses();
    }

    private void FindPauses()
    {
        PlaybackEvent? stop = null, pause = null;
        for (var i = 0; i < Events.Length; i++)
        {
            var e = Events[i];
            if (e.Kind == "play" && e.Type == "command" && e.Number("paused") == 1)
                pause = e;
            // В старой версии play=0 встречается и при перемотке, и при
            // буферизации. Нужен замер с явным флагом паузы.
            if (e.Kind == "play" && e.Has("playing") && e.Number("playing") == 0)
                stop = e;
            if (e.Kind == "sample" && e.Number("paused") == 1)
                pause ??= stop ?? e;
            var resume = e.Kind == "play" && (e.Number("playing") == 1 || e.Type == "command" && e.Number("paused") == 0)
                || e.Kind == "sample" && e.Has("paused") && e.Number("paused") == 0;
            if (resume || e.Kind is "video" or "exit" or "stop")
            {
                if (pause is { } start) pauses.Add((start, e, resume ? i : null));
                stop = pause = null;
            }
        }
        if (pause is { } last) pauses.Add((last, Events[^1], null));
    }

    private static string Time(long ms)
    {
        var seconds = Math.Max(ms, 0) / 1000;
        return $"{seconds / 3600:D2}:{seconds / 60 % 60:D2}:{seconds % 60:D2}";
    }

    internal string Stamp(long ms) => ms < origin ? "до начала" : Time(ms - origin);

    internal string WaitContext(long start, long end)
    {
        if (Events.Length == 0) return "нет журнала ТВ";
        var paused = pauses.Any(p => Math.Min(end, p.End.Ms) - Math.Max(start, p.Start.Ms) >= (end - start) / 2);
        var samples = Events.Where(e => e.Kind == "sample" && e.Ms >= start && e.Ms <= end).ToArray();
        var buffered = samples.Where(e => e.Has("bufferMs")).Select(e => e.Number("bufferMs")).DefaultIfEmpty(-1).Min();
        var reserve = buffered >= 0 ? $", запас от {buffered / 1000d:F2} с" : "";
        var idle = samples.Length > 0 && samples.All(e => e.Has("loading") && e.Number("loading") == 0);
        if (paused) return "на паузе" + (idle ? ", загрузка приостановлена" : "") + reserve;
        if (idle) return "загрузка на ТВ приостановлена" + reserve;
        if (samples.Any(e => e.Number("loading") == 1)) return "ТВ загружал данные" + reserve;
        return "недостаточно данных о состоянии ТВ";
    }

    private static string Mode(string value) => value switch
    {
        "DV" => "Dolby Vision", "HDR10_PLUS" => "HDR10+", "AUTO" => "Авто", _ => value
    };

    private static string Codec(string value) => value.ToLowerInvariant() switch
    {
        "ac3" => "AC-3", "eac3" => "E-AC-3", "vnd.dts.hd" => "DTS-HD", "vnd.dts" => "DTS",
        "true-hd" => "TrueHD", _ => value.ToUpperInvariant()
    };

    // Смотрим только до следующей команды. Повторный запуск звука в старом
    // клиенте мог быть помечен номером предыдущей перемотки.
    private PlaybackEvent? Following(int index, Func<PlaybackEvent, bool> match)
    {
        for (var i = index + 1; i < Events.Length; i++)
        {
            var next = Events[i];
            if (next.Ms - Events[index].Ms > 15000 || next.Kind is "track" or "video" or "exit" or "error" ||
                next.Kind == "play" && next.Type == "command") break;
            if (match(next)) return next;
            if (next.Kind == "seek" && !ImageSeek(next, Events[index])) break;
        }
        return null;
    }

    private static bool ImageSeek(PlaybackEvent seek, PlaybackEvent command) =>
        seek.Type == "hdr" || seek.Type == "" && command.Kind == "track" && command.Type == "HDR" &&
        seek.Ms - command.Ms is >= 0 and < 5000 && Math.Abs((double)seek.Position - seek.Number("targetMs")) <= 1000;

    private string AudioDelay(int index, string cause)
    {
        var sound = Following(index, e => e.Kind == "audio" && (e.Type == "" || e.Type == cause));
        if (sound is not { } audio) return "";
        var delay = audio.Type == cause && audio.Has("elapsedMs") ? audio.Number("elapsedMs") : audio.Ms - Events[index].Ms;
        return $" · запуск звука через {delay} мс";
    }

    internal void Describe(StringBuilder text)
    {
        var lines = new List<(long At, string Message)>();
        void Add(PlaybackEvent e, string message) => lines.Add((e.Ms, message));
        foreach (var (pause, end, resumeIndex) in pauses)
        {
            var duration = resumeIndex != null ? $" на {(end.Ms - pause.Ms) / 1000d:F2} с" : "";
            Add(pause, $"Пауза{duration} · {Time(pause.Position)}");
            if (resumeIndex is int index) Add(end, $"Продолжение{AudioDelay(index, "resume")}");
        }

        string mode = "", codec = "";
        PlaybackEvent? hdrCommand = null;
        var seekIndex = -1;
        var count = 0;
        var from = 0L;
        var lastSeek = 0L;
        for (var i = 0; i < Events.Length; i++)
        {
            var e = Events[i];
            if (e.Kind == "play" && (e.Number("playing") == 1 || e.Type == "command") ||
                e.Kind is "track" or "video" or "exit" or "mark" or "error") seekIndex = -1;
            switch (e.Kind)
            {
                case "video":
                    mode = codec = "";
                    hdrCommand = null;
                    if (e.Ms < origin) break;
                    var position = e.Has("positionMs") ? e.Position : Following(i, n => n.Has("positionMs"))?.Position;
                    Add(e, position is { } pos ? $"Открытие видео · {Time(pos)}" : "Открытие видео");
                    break;
                case "sample" when e.Has("codec"):
                    codec = Codec(e.Label("codec"));
                    break;
                case "hdr":
                    mode = Mode(e.Label("mode"));
                    break;
                case "seek":
                    if (e.Type == "hdr" || hdrCommand is { } hdr && ImageSeek(e, hdr))
                    {
                        hdrCommand = null;
                        break;
                    }
                    hdrCommand = null;
                    if (seekIndex < 0 || e.Ms - lastSeek > 1000)
                    {
                        count = 0;
                        from = e.Position;
                        seekIndex = lines.Count;
                        Add(e, "");
                    }
                    count++;
                    lastSeek = e.Ms;
                    var times = count > 1 ? $" ×{count}" : "";
                    lines[seekIndex] = (lines[seekIndex].At, $"Перемотка{times} · {Time(from)} → {Time(e.Number("targetMs"))}");
                    break;
                case "track" when e.Type == "HDR":
                    hdrCommand = e;
                    var change = Following(i, n => n.Kind == "hdr");
                    var target = Mode(change?.Label("mode") ?? e.Label("mode"));
                    var next = Following(i, n => n.Kind == "play" && n.Number("playing") == 1);
                    var took = next is { } play && !pauses.Any(p => p.Start.Ms <= e.Ms && e.Ms <= p.End.Ms)
                        ? $" · воспроизведение через {(play.Ms - e.Ms) / 1000d:F2} с" : "";
                    var old = mode.Length > 0 && target.Length > 0 ? mode + " → " : "";
                    var image = target.Length == 0 ? "" : $" · {old}{target}";
                    Add(e, $"Выбор изображения{image}{took}");
                    break;
                case "track" when e.Type == "AUDIO":
                    var format = Following(i, n => n.Kind == "sample" && n.Has("codec") && Codec(n.Label("codec")) != codec);
                    var names = format is { } sample
                        ? $" · {(codec.Length == 0 ? "" : codec + " → ")}{Codec(sample.Label("codec"))}" : "";
                    Add(e, $"Озвучка №{e.Number("selected") + 1}{names}{AudioDelay(i, "track")}");
                    break;
                case "track" when e.Type == "SUBTITLES":
                    Add(e, e.Number("selected") == 0 ? "Субтитры выключены" : $"Субтитры №{e.Number("selected")}");
                    break;
                case "probe":
                    var name = e.Type switch { "NETWORK" => "Сеть", "DISK" => "Чтение на ПК", _ => "Передача файла" };
                    Add(e, $"{name} · {e.Number("speedMbps")} Мбит/с · {e.Number("bytes")} байт");
                    break;
                case "mark": Add(e, $"Отметка зрителя · {Time(e.Position)}"); break;
                case "error": Add(e, $"Ошибка {e.Label("code")} · {Time(e.Position)}"); break;
                case "stall" when e.Type is "seekReady" or "seekAudio":
                    var reason = e.Type == "seekReady" ? "позиция стоит в READY" : "аудио потеряло готовность";
                    var sound = e.Label("code") == "noAudioEvent" ? ", нет события движения звука" : "";
                    Add(e, $"Остановка после перемотки №{e.Number("seek")} · {Time(e.Position)}, " +
                        $"{reason} уже {e.Number("elapsedMs")} мс, запас {e.Number("bufferMs")} мс{sound}");
                    break;
                case "stall": Add(e, $"Остановка · {Time(e.Position)}, запас {e.Number("bufferMs")} мс"); break;
                case "recover":
                    var wait = e.Has("elapsedMs") ? $" через {e.Number("elapsedMs")} мс без движения" : "";
                    Add(e, $"Автоповтор перемотки{wait} · {Time(e.Position)} → {Time(e.Number("targetMs"))}" +
                        AudioDelay(i, "recover"));
                    break;
                case "state" when e.Type == "seekStalled":
                    Add(e, $"После автоповтора позиция стоит · {Time(e.Position)}, запас {e.Number("bufferMs")} мс");
                    break;
                case "ready" when e.Type == "recover" && e.Number("paused") == 1:
                    Add(e, $"Автоповтор завершён на паузе · {Time(e.Position)}");
                    break;
                case "resumed" when e.Type is "seek" or "recover":
                    Add(e, $"После перемотки подтверждено движение через {e.Number("elapsedMs")} мс · {Time(e.Position)}");
                    break;
                case "resumed": Add(e, $"Движение позиции возобновилось через {e.Number("elapsedMs")} мс"); break;
                case "exit": Add(e, $"Выход из плеера · {Time(e.Position)}"); break;
            }
        }

        if (lines.Count == 0) return;
        text.AppendLine("\nХронология · время от начала отчёта, позиции в видео");
        foreach (var (at, message) in lines.OrderBy(l => l.At).Take(150))
            text.AppendLine($"{Stamp(at)}  {message}");
        if (lines.Count > 150) text.AppendLine($"Ещё событий в журнале — {lines.Count - 150}.");
    }
}
