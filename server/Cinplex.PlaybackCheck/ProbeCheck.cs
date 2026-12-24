using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;

namespace Cinplex.PlaybackCheck;

// Та же выборка и разбор, что при сканировании. Без базы, сервера и вывода личных данных.
internal static class ProbeCheck
{
    internal static async Task<int> Run(string baseline, string candidate, string folder)
    {
        if (MediaFolder.Normalize(folder) is not { } root || !MediaFolder.CanUse(root) ||
            !File.Exists(baseline) || !File.Exists(candidate))
        {
            Console.Error.WriteLine("Нужны два ffprobe.exe и доступная локальная медиапапка.");
            return 2;
        }

        var probes = new[] { baseline, candidate }
            .Select(path => new Ffprobe(Path.GetFullPath(path), TimeSpan.FromSeconds(30))).ToArray();
        var times = new[] { new Stopwatch(), new Stopwatch() };
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        var total = 0;
        var differences = 0;
        var errors = 0;
        var clips = 0;
        try
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options)
                         .Where(f => MediaScanner.IsVideo(f.Name)).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
            {
                total++;
                if (file.Extension.Equals(".m2ts", StringComparison.OrdinalIgnoreCase))
                    clips++;
                var size = file.Length;
                var modified = file.LastWriteTimeUtc;
                foreach (var headers in new[] { false, true })
                {
                    if (headers && !file.Extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var results = new JsonNode?[2];
                    var issues = new ProbeIssue?[2];
                    for (var i = 0; i < probes.Length; i++)
                    {
                        // Чередуем порядок, чтобы первая утилита не всегда прогревала файловый кеш.
                        var index = (i + total) % 2;
                        EnsureUnchanged();
                        times[index].Start();
                        var result = headers
                            ? await probes[index].ReadHeadersAsync(file.FullName, size, default)
                            : await probes[index].AnalyzeAsync(file.FullName, size, default);
                        times[index].Stop();
                        EnsureUnchanged();
                        issues[index] = result.Issue;
                        results[index] = JsonSerializer.SerializeToNode(result);
                    }

                    var label = $"#{total} {(headers ? "заголовки" : "анализ")}";
                    if (issues.Any(issue => issue.HasValue))
                    {
                        errors++;
                        Console.WriteLine($"{label} — {issues[0]?.ToString() ?? "OK"} / {issues[1]?.ToString() ?? "OK"}");
                    }
                    if (!JsonNode.DeepEquals(results[0], results[1]))
                    {
                        differences++;
                        Console.WriteLine($"{label} — {string.Join(", ", Fields(results[0], results[1], ""))}");
                    }
                }

                void EnsureUnchanged()
                {
                    file.Refresh();
                    if (!MediaFolder.CanUse(file.DirectoryName!) || !file.Exists ||
                        file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                        file.Length != size || file.LastWriteTimeUtc != modified)
                        throw new IOException();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Обход прерван. Проверьте доступность папки и отсутствие изменений файлов.");
            return 2;
        }

        Console.WriteLine($"Видео {total}, из них M2TS {clips}. Отличий {differences}, ошибок {errors}. " +
            $"Время двух версий {times[0].Elapsed.TotalSeconds:F2} с / {times[1].Elapsed.TotalSeconds:F2} с.");
        return total > 0 && differences == 0 && errors == 0 ? 0 : 1;
    }

    private static IEnumerable<string> Fields(JsonNode? a, JsonNode? b, string path)
    {
        if (JsonNode.DeepEquals(a, b))
            return [];
        if (a is JsonObject left && b is JsonObject right)
            return left.SelectMany(p => Fields(p.Value, right[p.Key], path + "." + p.Key));
        if (a is JsonArray first && b is JsonArray second && first.Count == second.Count)
            return first.SelectMany((item, i) => Fields(item, second[i], path + $"[{i}]"));
        return [path.TrimStart('.')];
    }
}
