using System.Globalization;
using System.Net;
using Cinplex.PlaybackCheck;
using Cinplex.Server;
using Cinplex.Server.Library;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--compare-probes", var originalProbe, var candidateProbe, var folder])
{
    Environment.ExitCode = await ProbeCheck.Run(originalProbe, candidateProbe, folder);
    return;
}

var work = Directory.CreateTempSubdirectory("Cinplex-MKV-");
try
{
    if (args is ["--download"])
    {
        await DownloadCheck.Run(work);
        return;
    }

    if (args is ["--client-api" or "--tv-api" or "--tv-emulator"])
    {
        await ClientCheck.Run(work, args[0]);
        return;
    }

    var video = work.CreateSubdirectory("Видео");
    var original = Path.Combine(work.FullName, "reference.mkv");
    var sparse = Path.Combine(video.FullName, "sparse.mkv");
    var heavy = Path.Combine(video.FullName, "heavy.mkv");
    await Tools.Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=2:d=1800", "-c:v", "libx264",
        "-g", "4", "-keyint_min", "4", "-sc_threshold", "0", "-bf", "0", "-cluster_time_limit", "1900", original);
    var index = SparseMkv.Create(original, sparse);
    var reference = await Tools.Hashes(original);
    if (reference.Length != 3600)
        throw new InvalidDataException("Неполный эталон.");
    var seekOnly = args is ["--seek-only"];
    if (!seekOnly)
    {
        Console.WriteLine("Генерация плотного MKV 4K, 45 с…");
        await Tools.Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=3840x2160:r=24:d=45", "-f", "lavfi",
            "-i", "sine=frequency=440:duration=45", "-c:v", "libx264", "-threads", "4", "-preset", "ultrafast",
            "-b:v", "160M", "-maxrate", "160M", "-bufsize", "80M", "-x264-params", "nal-hrd=cbr",
            "-g", "48", "-c:a", "aac", heavy);
        var scan = video.CreateSubdirectory("Обход");
        var sample = Path.Combine(work.FullName, "sample.mkv");
        await Tools.Ffmpeg("-i", original, "-t", "4", "-c", "copy", sample);
        for (var i = 0; i < 256; i++)
            File.Copy(sample, Path.Combine(scan.FullName, $"Sample {i:000}.mkv"));
    }

    // В нагрузке участвует обход с обновлением SQLite. Отложим отдельную очередь ffprobe.
    var timing = new ScanTiming { Stable = TimeSpan.FromHours(1), Tick = TimeSpan.FromHours(1) };
    await using var app = LocalServer.Build(Path.Combine(work.FullName, "db"),
        _ => Task.FromResult<string?>(null), timing: timing);
    var meter = new Cinplex.PlaybackCheck.TransferMeter();
    app.Use(meter.Observe);
    var folders = app.Services.GetRequiredService<FolderStore>();
    var library = app.Services.GetRequiredService<LibraryStore>();
    if (folders.Add(video.FullName) is { } error)
        throw new InvalidOperationException(error.ToString());
    await app.StartAsync();
    try
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        if (!IPAddress.IsLoopback(IPAddress.Parse(client.BaseAddress.Host)))
            throw new InvalidOperationException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (library.Results().GetValueOrDefault(1)?.State != ScanState.Ready)
            await Task.Delay(20, timeout.Token);

        async Task<string> Locate(string path)
        {
            var id = library.Browse(1)!.Children.Single(c => c.Name == Path.GetFileName(path)).VariantId;
            using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/media/{id}"));
            head.EnsureSuccessStatusCode();
            var location = head.Content.Headers.ContentLocation;
            if (location is not { IsAbsoluteUri: false } || !location.OriginalString.StartsWith($"/media/{id}/")
                || head.Content.Headers.ContentLength != new FileInfo(path).Length)
                throw new InvalidDataException("Не совпали версия или размер.");
            return new Uri(client.BaseAddress, location).AbsoluteUri;
        }

        var url = await Locate(sparse);
        using var disk = File.OpenRead(sparse);
        foreach (long start in new[] { (4L << 30) + 11, 60_000_000_000, 120_000_000_000, SparseMkv.Length - 4096 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new(start, start + 4095);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            var expected = new byte[4096];
            disk.Position = start;
            disk.ReadExactly(expected);
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentLength != 4096)
                throw new InvalidDataException($"Range {start}");
            var actual = await response.Content.ReadAsByteArrayAsync();
            if (!expected.SequenceEqual(actual))
                throw new InvalidDataException($"Range {start}");
        }
        await meter.Drain();
        foreach (var time in new[] { 0, 1200, 201, 754, 1795.5 })
        {
            var hashes = await Tools.Hashes(url, time);
            var reads = (await meter.Drain()).OrderBy(r => r.Start).ToList();
            var total = reads.Sum(r => r.Bytes);
            Console.WriteLine($"{time} с: {hashes.Length} кадров, {total} B, 206 с {string.Join(", ", reads.Select(r => r.Start))}");
            if (!hashes.SequenceEqual(reference.Skip((int)(time * 2)).Take(6)) ||
                reads.Any(r => r.Status != 206) || !reads.Any(r => r.Start == index) ||
                total is <= 0 or >= 64 * 1024 * 1024 ||
                (time == 1200 && !reads.Any(r => r.Start == 120_000_000_000)) ||
                (time == 201 && !reads.Any(r => r.Start == (4L << 30) + 11)) ||
                (time > 1700 && !reads.Any(r => r.Start > 179_000_000_000 && r.Start < index)))
                throw new InvalidDataException($"Перемотка {time}");
        }

        // Один демультиплексор, последовательные поиски до ближайшего ключевого кадра.
        var frames = await Tools.Run("ffprobe.exe", "-v", "error", "-threads", "1",
            "-read_intervals", "0%+#6,1200%+#6,201%+#6,754%+#6,1795.5%+#6",
            "-show_entries", "frame=pts", "-of", "csv=p=0", url);
        var pts = frames.Split('\n').Select(l => l.Split(',')[0]).Where(s => int.TryParse(s, out _)).Select(int.Parse);
        var session = await meter.Drain();
        Console.WriteLine($"Один сеанс: {session.Count} GET, {session.Sum(r => r.Bytes)} B, PTS {string.Join(", ", pts)}");
        int[] keyframes = [0, 1200000, 200000, 754000, 1794000];
        if (!keyframes.SelectMany(t => Enumerable.Range(0, 6).Select(i => t + i * 500)).SequenceEqual(pts)
            || session.Any(r => r.Status != 206) || session.Sum(r => r.Bytes) is <= 0 or >= 64 * 1024 * 1024)
            throw new InvalidDataException("Проверить переходы в одном сеансе.");

        if (!seekOnly)
            await LoadCheck.Run(heavy, await Locate(heavy), meter, folders.List().Single(), library);
    }
    finally
    {
        await app.StopAsync();
    }
}
finally
{
    work.Delete(recursive: true);
}
