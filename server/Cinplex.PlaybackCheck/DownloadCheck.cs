using System.Net;
using Cinplex.Server;
using Cinplex.Server.Library;
using Cinplex.Server.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace Cinplex.PlaybackCheck;

internal static class DownloadCheck
{
    internal static async Task Run(DirectoryInfo work)
    {
        var original = Path.Combine(work.FullName, "reference.mkv");
        await Tools.Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=2:d=1800", "-c:v", "libx264",
            "-threads", "4", "-g", "4", "-sc_threshold", "0", "-bf", "0", "-cluster_time_limit", "1900", original);
        var bytes = await File.ReadAllBytesAsync(original);
        var offsets = (await Tools.Run("ffprobe.exe", "-v", "error", "-show_entries", "packet=pos",
            "-of", "csv=p=0", original)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
        if (offsets.Length != 3600)
            throw new InvalidDataException();

        var source = work.CreateSubdirectory("Видео");
        var path = Path.Combine(source.FullName, "Маяк.2019.mkv");
        var timing = new ScanTiming { Stable = TimeSpan.FromHours(1) };
        await using var app = LocalServer.Build(Path.Combine(work.FullName, "db"),
            _ => Task.FromResult<string?>(null), timing: timing);
        var folders = app.Services.GetRequiredService<FolderStore>();
        var library = app.Services.GetRequiredService<LibraryStore>();
        if (folders.Add(source.FullName) != null)
            throw new InvalidOperationException();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 })
            {
                BaseAddress = new Uri(app.Urls.Single()),
                Timeout = TimeSpan.FromSeconds(10)
            };
            if (!IPAddress.IsLoopback(IPAddress.Parse(client.BaseAddress.Host)))
                throw new InvalidOperationException();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (library.Results().GetValueOrDefault(1)?.State != ScanState.Ready)
                await Task.Delay(20, timeout.Token);

            using var writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            writer.SetLength(bytes.Length);
            writer.Position = bytes.Length - 65536;
            writer.Write(bytes.AsSpan(^65536..));
            writer.Flush();
            writer.Position = 0;
            void Fill(int until)
            {
                writer.Write(bytes.AsSpan((int)writer.Position..until));
                writer.Flush();
            }
            while (library.Browse(1)!.Children.Count == 0)
                await Task.Delay(50, timeout.Token);
            var file = library.Browse(1)!.Children.Single();
            var id = $"/media/{file.VariantId}";
            using var empty = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, id));
            Console.WriteLine($"В дереве {file.Size} B, на диске {writer.Length} B, только конец: {empty.StatusCode}");
            if (empty.StatusCode != HttpStatusCode.NotFound)
                throw new InvalidDataException();
            Fill(offsets[1800]);
            using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, id));
            Console.WriteLine($"Начало до 15:00, {writer.Position} B, HEAD: {head.StatusCode}");
            head.EnsureSuccessStatusCode();
            var url = new Uri(client.BaseAddress, head.Content.Headers.ContentLocation!).AbsoluteUri;
            var reference = await Tools.Hashes(original);
            async Task Seek(int seconds)
            {
                var hashes = await Tools.Hashes(url, seconds);
                if (!hashes.SequenceEqual(reference.Skip(seconds * 2).Take(6)))
                    throw new InvalidDataException($"Перемотка {seconds}");
                Console.WriteLine($"{seconds} с: совпали все {hashes.Length} кадров");
            }
            await Seek(0);
            await Seek(750);
            await Seek(30);
            var reading = Tools.Ffmpeg("-re", "-ss", "894", "-threads", "1", "-i", url,
                "-frames:v", "24", "-f", "framehash", "pipe:1");
            for (var second = 1; second <= 12; second++)
            {
                await Task.Delay(1000);
                Fill(offsets[2 * (900 + 3 * second)]);
            }
            var frames = (await reading).Split('\n').Where(line => line.StartsWith("0,"))
                .Select(line => line.Split(',')[^1].Trim());
            if (!frames.SequenceEqual(reference.Skip(894 * 2).Take(24)))
                throw new InvalidDataException("Переход границы 15:00");
            Console.WriteLine("14:54–15:06: совпали 24 кадра при 3 с/с");
            await Seek(930);
            Fill(bytes.Length - 65536);
            writer.Dispose();
            await Seek(1200);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
