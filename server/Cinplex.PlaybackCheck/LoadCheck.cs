using System.Diagnostics;
using Cinplex.Server.Library;
using Cinplex.Server.Sources;

namespace Cinplex.PlaybackCheck;

internal static class LoadCheck
{
    internal static async Task Run(string path, string url, TransferMeter meter, MediaFolder source, LibraryStore library)
    {
        var length = new FileInfo(path).Length;
        Console.WriteLine($"4K: {length} B, {length * 8 / 45e6:F2} Мбит/с, CPU × {Environment.ProcessorCount}");
        if (length * 8 / 45e6 < 96)
            throw new InvalidDataException("Проверьте битрейт образца.");

        // Сравниваем декодированные видео и звук целиком. Одновременно прогреваем файловый кеш.
        var reference = await Decode(path, false);
        if (reference.Split('\n').Count(l => l.StartsWith("0,")) != 1080)
            throw new InvalidDataException("Неполное видео.");
        foreach (var scan in new[] { false, true })
        {
            foreach (var paced in new[] { false, true })
            {
                using var stop = new CancellationTokenSource();
                var passes = 0;
                var scanning = scan ? Task.Run(() =>
                {
                    var scanner = new MediaScanner(library);
                    while (!stop.IsCancellationRequested)
                    {
                        var (_, status) = scanner.Scan(source, _ => { }, CancellationToken.None);
                        if (status.State != ScanState.Ready || status.Videos != 258)
                            throw new InvalidOperationException("Ошибка сканирования.");
                        Interlocked.Increment(ref passes);
                    }
                }) : Task.CompletedTask;
                try
                {
                    using var process = Process.GetCurrentProcess();
                    var cpu = process.TotalProcessorTime;
                    var watch = Stopwatch.StartNew();
                    var peak = process.WorkingSet64;
                    var start = peak;
                    var requests = 0;
                    var slowest = double.MaxValue;
                    do
                    {
                        var begin = watch.Elapsed;
                        var reader = paced ? Decode(url, true) : Tools.Run("curl.exe", "--disable", "--noproxy", "*",
                            "--fail", "--silent", "--show-error", "--output", "NUL", "--write-out", "%{size_download}", url);
                        while (!reader.IsCompleted)
                        {
                            await Task.WhenAny(reader, Task.Delay(100));
                            process.Refresh();
                            peak = Math.Max(peak, process.WorkingSet64);
                        }
                        var result = await reader;
                        slowest = Math.Min(slowest, length * 8 / (watch.Elapsed - begin).TotalSeconds / 1e6);
                        if (paced ? result != reference : result != length.ToString())
                            throw new InvalidDataException("Неполное чтение или расхождение кадров.");
                        requests++;
                    } while (!paced && watch.Elapsed.TotalSeconds < 8);
                    watch.Stop();
                    var cores = (process.TotalProcessorTime - cpu).TotalSeconds / watch.Elapsed.TotalSeconds;
                    var completed = Volatile.Read(ref passes);
                    stop.Cancel();
                    var reads = await meter.Drain();
                    var total = reads.Sum(r => r.Bytes);
                    Console.WriteLine($"scan={scan}, paced={paced}, scans={completed}, GET={reads.Count}, " +
                        $"{total} B, {watch.Elapsed.TotalSeconds:F2} s, {total * 8 / watch.Elapsed.TotalSeconds / 1e6:F1} Mbps " +
                        $"(min {slowest:F1}), CPU {cores:F3} cores ({cores * 100 / Environment.ProcessorCount:F2}%), " +
                        $"WS start/peak/end {start / 1048576d:F1}/{peak / 1048576d:F1}/{process.WorkingSet64 / 1048576d:F1} MiB");
                    if (scan && completed == 0 || reads.Count != requests || total != length * requests ||
                        reads.Any(r => r.Start != 0 || r.Status is not (200 or 206)))
                        throw new InvalidOperationException("Проверить обход или счётчик передачи.");
                }
                finally
                {
                    stop.Cancel();
                    await scanning;
                }
            }
        }
    }

    private static Task<string> Decode(string source, bool paced)
    {
        string[] rate = paced ? ["-readrate", "1"] : [];
        return Tools.Ffmpeg([.. rate, "-threads", "4", "-i", source, "-map", "0:v", "-map", "0:a",
            "-f", "framemd5", "pipe:1"]);
    }
}
