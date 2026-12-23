using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cinplex.Server;

internal sealed class ReportArchive(string directory)
{
    internal string DirectoryPath => directory;
    private readonly Lock gate = new();
    private static readonly HashSet<string> Kinds =
    [
        "device", "start", "stop", "video", "sample", "state", "play", "seek", "ready", "frame", "audio",
        "recover", "dropped", "error", "mark", "hdr", "track", "renderer", "underrun", "open", "headers",
        "firstRead", "close", "timeout", "probe", "exit", "stall", "resumed", "sync", "limit", "network",
        "nextFrame", "loadError", "audioOutput", "decoder", "end"
    ];
    private static readonly HashSet<string> Numbers =
    [
        "ms", "request", "positionMs", "bufferMs", "playing", "loading", "state", "ready", "seek", "targetMs",
        "elapsedMs", "width", "height", "fpsMilli", "bitrate", "dv", "hdr10", "plus", "fel", "track", "channels",
        "heapMiB", "usedMiB", "blockKiB", "bufferMiB", "bytes", "playerBytes", "dropped", "reads", "blocks",
        "status", "offset", "size", "underruns", "android", "build", "rttMs", "speedMbps", "rebufferMs",
        "rebuffers", "audioReady", "videoReady", "stream", "firstMs", "soundMs", "suppressed", "signal",
        "rate", "selected", "paused", "timeMs", "pending", "videoMs", "compatibility", "durationMs"
    ];
    private static readonly HashSet<string> Labels =
    [
        "model", "version", "codec", "container", "layer", "network", "mode", "decoder", "type", "code", "output"
    ];

    // Не принимать вложенные объекты, произвольные сообщения об ошибках,
    // URL, пути, заголовки или неизвестные поля от другого приложения.
    internal static bool Valid(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("ms", out var ms) ||
            ms.ValueKind != JsonValueKind.Number || !ms.TryGetInt64(out var time) || time is < 0 or > 8000000000000L ||
            !row.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
            !Kinds.Contains(kind.GetString()!)) return false;
        var keys = new HashSet<string>();
        foreach (var field in row.EnumerateObject())
        {
            if (!keys.Add(field.Name)) return false;
            if (field.Name == "kind") continue;
            if (Numbers.Contains(field.Name))
            {
                if (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt64(out _)) return false;
            }
            else if (!Labels.Contains(field.Name) || field.Value.ValueKind != JsonValueKind.String ||
                field.Value.GetString() is not { Length: <= 80 } text ||
                !Regex.IsMatch(text, @"\A[A-Za-z0-9 _.,()+-]*\z") ||
                Regex.IsMatch(text, @"\d+\.\d+\.\d+\.\d+")) return false;
        }
        return true;
    }

    internal IEnumerable<FileInfo> List() => Directory.Exists(directory)
        ? new DirectoryInfo(directory).EnumerateFiles("Cinplex-*.zip")
            .Where(f => Regex.IsMatch(f.Name, @"^Cinplex-\d{8}-\d{6}-[a-f0-9]{8}\.zip$"))
            .OrderByDescending(f => f.LastWriteTimeUtc) : [];

    internal void Trim()
    {
        lock (gate)
        {
            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var (index, file) in List().Index())
                if (index >= 10 || file.LastWriteTimeUtc < cutoff) file.Delete();
            if (!Directory.Exists(directory)) return;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                if (file.LastWriteTimeUtc < cutoff && Regex.IsMatch(file.Name, @"^(pc|tv-\d+)\.jsonl$"))
                    file.Delete();
        }
    }

    internal string Save(object machine, string[] server, List<JsonElement>? client = null, long offset = 0)
    {
        lock (gate)
        {
            Directory.CreateDirectory(directory);
            var name = $"Cinplex-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}.zip";
            var path = Path.Combine(directory, name);
            var temp = path + ".tmp";
            try
            {
                using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
                {
                    using (var output = new StreamWriter(archive.CreateEntry("server.jsonl").Open()))
                    {
                        output.WriteLine(JsonSerializer.Serialize(new { kind = "server", data = machine, offsetMs = offset }));
                        foreach (var line in server) output.WriteLine(line);
                    }
                    if (client != null)
                    {
                        using var data = new StreamWriter(archive.CreateEntry("client.jsonl").Open());
                        foreach (var row in client) data.WriteLine(JsonSerializer.Serialize(row));
                    }
                    using var summary = new StreamWriter(archive.CreateEntry("summary.txt").Open(), Encoding.UTF8);
                    summary.Write(ReportSummary.Create(machine, server, client, offset));
                }
                File.Move(temp, path);
                Trim();
                return name;
            }
            finally { File.Delete(temp); }
        }
    }
}
