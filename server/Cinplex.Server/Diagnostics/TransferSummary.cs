using System.Text;
using System.Text.Json;

namespace Cinplex.Server;

internal sealed class TransferSummary
{
    private sealed record Wait(long Start, double Duration, bool Complete);
    private readonly Dictionary<long, Wait> running = [];
    private readonly List<Wait> waits = [];
    private readonly List<long> slowReads = [];
    private int gaps;
    private long sent;
    private double span, maxRead, maxWrite;

    internal bool NearSlowRead(long ms) => slowReads.Any(t => t >= ms - 5000 && t <= ms + 1000);

    internal void Add(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var row = json.RootElement;
            if (!row.TryGetProperty("kind", out var kind) || !row.TryGetProperty("ms", out var time)) return;
            var at = time.GetInt64();
            var id = row.TryGetProperty("request", out var req) ? req.GetInt64() : 0;
            if (kind.GetString() is "open" or "end")
            {
                FinishPending(id);
                return;
            }
            if (kind.GetString() is not ("transfer" or "writeWait")) return;
            var data = row.GetProperty("data");
            double Value(string key) => data.TryGetProperty(key, out var item) ? item.GetDouble() : 0;
            if (kind.GetString() == "writeWait")
            {
                var duration = Value("elapsedMs");
                running.Remove(id);
                waits.Add(new(at - (long)Math.Round(duration), duration, data.GetProperty("completed").GetBoolean()));
                maxWrite = Math.Max(maxWrite, duration);
                return;
            }

            var read = Math.Max(Value("readMaxMs"), Value("readingMs"));
            var completed = Value("writeMaxMs");
            var pending = Value("writingMs");
            sent += (long)Value("sentBytes");
            span += Value("intervalMs");
            maxRead = Math.Max(maxRead, read);
            maxWrite = Math.Max(maxWrite, Math.Max(completed, pending));
            if (read >= 500) slowReads.Add(at);
            gaps += (int)Value("gapRetries");

            // В старом журнале максимум относится к закончившейся операции,
            // а writingMs — к незавершённой. Они могут быть в одной строке.
            if (!data.TryGetProperty("exactWaits", out _) && completed >= 500)
            {
                var start = running.Remove(id, out var previous) ? previous.Start : at - (long)Math.Round(completed);
                waits.Add(new(start, completed, true));
            }
            if (pending >= 500)
            {
                var start = at - (long)Math.Round(pending);
                if (running.TryGetValue(id, out var previous) && Math.Abs(previous.Start - start) > 50)
                    FinishPending(id);
                running[id] = new(start, pending, false);
            }
            else FinishPending(id);
        }
        catch (JsonException) { } // Последняя строка могла оборваться при закрытии процесса.
    }

    private void FinishPending(long id)
    {
        if (running.Remove(id, out var wait)) waits.Add(wait);
    }

    internal void Describe(StringBuilder text, PlaybackTimeline tv, long offset)
    {
        if (span > 0) text.AppendLine($"Передано {sent / 1048576d:F1} МиБ, средняя скорость за время запросов {sent * 8d / span / 1000:F1} Мбит/с.");
        text.AppendLine($"Максимальное ожидание чтения файла — {maxRead:F1} мс, отправки по HTTPS — {maxWrite:F1} мс.");
        var operations = waits.Concat(running.Values).OrderBy(w => w.Start).ToArray();
        text.AppendLine($"Задержек отправки (от 500 мс) — {operations.Length}. Повторов при дозагрузке MKV — {gaps}.");
        foreach (var wait in operations.Take(30))
        {
            var start = wait.Start - offset;
            var end = start + (long)Math.Round(wait.Duration);
            var duration = (wait.Complete ? "" : "не менее ") + $"{wait.Duration / 1000:F3} с";
            var when = tv.Events.Length == 0 ? "" : tv.Stamp(start) + "  ";
            text.AppendLine($"  {when}{duration} · {tv.WaitContext(start, end)}");
        }
        if (operations.Length > 30) text.AppendLine($"Ещё операций — {operations.Length - 30}.");
    }
}
