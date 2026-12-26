using System.Text;
using System.Text.Json;

namespace Cinplex.Server;

internal static class ReportSummary
{
    internal static string Create(object machine, string[] server, List<JsonElement>? client, long offset)
    {
        var text = new StringBuilder("Cinplex · Диагностика воспроизведения\n\n");
        var transfers = new TransferSummary();
        foreach (var line in server) transfers.Add(line);

        var tv = new PlaybackTimeline(client ?? []);
        text.AppendLine($"Сервер · событий {server.Length}");
        var pc = JsonSerializer.SerializeToElement(machine);
        if (pc.TryGetProperty("version", out var version) && pc.TryGetProperty("os", out var os))
        {
            var link = (pc.TryGetProperty("network", out var network) ? network.GetString() : null) switch
            {
                "Wireless80211" => "Wi-Fi", "Ethernet" => "Ethernet", _ => "тип сети неизвестен"
            };
            text.AppendLine($"Cinplex Server {version} · Windows {os} · {link}");
        }
        transfers.Describe(text, tv, offset);
        if (client == null) return text.ToString();
        if (server.Length == 0) text.AppendLine("Нет событий сервера за этот период.");

        text.AppendLine($"\nТВ · событий {client.Count}. Для времени ПК прибавить к ms клиента {offset} мс.");
        long dropped = 0, minimumBuffer = long.MaxValue, waiting = 0, maxRebuffer = 0;
        var stalls = 0;
        var matched = 0;
        var all = new Rate();
        var filling = new Rate();
        var previousFilling = false;
        foreach (var row in tv.Events)
        {
            long Number(string key) => row.Number(key);
            string Label(string key) => row.Label(key);
            switch (row.Kind)
            {
                case "device":
                    text.AppendLine($"{Label("model")} · Android API {Number("android")} · Cinplex {Label("version")} · {Label("network")}");
                    break;
                case "video":
                    var audio = Label("mode") switch
                    {
                        "DECODE" => "декодирование звука", "PASSTHROUGH" => "сквозной звук", _ => Label("mode")
                    };
                    text.AppendLine($"{Label("container")} {Label("codec")} {Number("width")}×{Number("height")} · {Number("fpsMilli") / 1000d:F3} кадр/с · {Number("bitrate") / 1e6:F1} Мбит/с · {audio}");
                    if (Number("dv") > 0)
                    {
                        var layer = Label("layer") is "MEL" or "FEL" ? $" {Label("layer")}" : "";
                        text.AppendLine($"Исходник · Dolby Vision {Number("dv")}{layer}");
                    }
                    text.AppendLine($"Буфер {Number("bufferMiB")} МиБ, блок {Number("blockKiB")} КиБ.");
                    waiting += maxRebuffer;
                    maxRebuffer = 0;
                    previousFilling = false;
                    break;
                case "decoder" when row.Type == "dvStarted" && Label("mode") == "DV":
                    var stream = Label("output") switch
                    {
                        "ORIGINAL" => " · оригинал", "COMPATIBLE" => " · преобразование в 8.1", _ => ""
                    };
                    text.AppendLine($"Декодер Dolby Vision · {Label("decoder")}{stream}");
                    break;
                case "sample":
                    all.Add(row);
                    // Для первой версии 7.6 доступны только состояния на концах
                    // интервала. Новый клиент замечает и краткие перерывы внутри.
                    var active = row.Filling;
                    if (active && (row.Type == "filling" || row.Type == "" && previousFilling))
                        filling.Add(row);
                    previousFilling = active;
                    maxRebuffer = Math.Max(maxRebuffer, Number("rebufferMs"));
                    if (Number("playing") == 1) minimumBuffer = Math.Min(minimumBuffer, Number("bufferMs"));
                    break;
                case "dropped": dropped += Number("dropped"); break;
                case "stall":
                    stalls++;
                    if (transfers.NearSlowRead(row.Ms + offset)) matched++;
                    break;
                case "play" when Number("playing") == 0:
                case "state" when Number("state") != 3:
                case "track" when row.Type is "HDR" or "AUDIO":
                case "seek" or "recover" or "exit" or "error":
                    previousFilling = false;
                    break;
            }
        }
        text.AppendLine($"Остановок после начала просмотра — {stalls}. Пропущено кадров — {dropped}.");
        if (all.Duration > 0)
        {
            text.AppendLine($"Приём за всё время замеров ({all.Duration / 1000d:F1} с), включая паузы — {all.Mbps:F1} Мбит/с.");
            text.AppendLine(filling.Duration > 0
                ? $"При активном наполнении буфера во время просмотра — {filling.Mbps:F1} Мбит/с за {filling.Duration / 1000d:F1} с."
                : "Для оценки скорости активного наполнения нет полных интервалов.");
            text.AppendLine($"Повторная буферизация с начала просмотров по данным плеера — {waiting + maxRebuffer} мс.");
        }
        if (minimumBuffer != long.MaxValue) text.AppendLine($"Минимальный запас во время воспроизведения — {minimumBuffer} мс.");
        if (matched > 0) text.AppendLine($"Рядом с {matched} остановками было долгое чтение файла. Проверьте нагрузку на накопитель.");
        text.AppendLine("Совпадение по времени само по себе не устанавливает причину.");
        tv.Describe(text);
        return text.ToString();
    }

    private sealed class Rate
    {
        private double bytes;
        public long Duration { get; private set; }
        public double Mbps => bytes * 8 / Duration / 1000;

        public void Add(PlaybackEvent sample)
        {
            var elapsed = sample.Number("elapsedMs");
            if (elapsed is <= 0 or > 1_800_000 || !sample.Has("bytes") || sample.Number("bytes") < 0) return;
            bytes += sample.Number("bytes");
            Duration += elapsed;
        }
    }
}
