using System.Net;
using System.Security.Cryptography;
using Cinplex.Server;
using Cinplex.Server.Home;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.Extensions.DependencyInjection;

namespace Cinplex.PlaybackCheck;

// Стенд для теста Kotlin на компьютере. Управление только через stdin
// дочернего процесса. Ни дополнительных HTTP-команд, ни параметров путей.
internal static class ClientCheck
{
    internal static async Task Run(DirectoryInfo work, string mode)
    {
        var emulator = mode == "--tv-emulator";
        var duration = emulator ? "1350" : mode == "--tv-api" ? "65" : "4";
        var source = work.CreateSubdirectory("Образцы");
        var video = Path.Combine(source.CreateSubdirectory("Архив").FullName, "00017.mkv");
        var subtitles = Path.Combine(work.FullName, "sample.srt");
        await File.WriteAllTextAsync(subtitles, "1\n00:00:00,000 --> 00:00:02,000\nТест\n");
        await Tools.Ffmpeg("-f", "lavfi", "-i", $"testsrc2=s=320x180:r=4:d={duration}",
            "-f", "lavfi", "-i", $"sine=frequency=440:duration={duration}", "-i", subtitles,
            "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-c:a", "aac", "-c:s", "srt",
            "-metadata:s:a:0", "title=Тест", "-metadata:s:s:0", "language=rus", video);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(video)));
        var probe = new PausedProbe();
        await using var app = LocalServer.Build(Path.Combine(work.FullName, "db"),
            _ => throw new InvalidOperationException(), probe, new ScanTiming { Stable = TimeSpan.Zero });
        var folders = app.Services.GetRequiredService<FolderStore>();
        if (folders.Add(source.FullName) != null)
            throw new InvalidOperationException();
        await app.StartAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(emulator ? 20 : 2));
            var address = new Uri(app.Urls.Single());
            if (address.Host != IPAddress.Loopback.ToString())
                throw new InvalidOperationException();
            await probe.Started.Task.WaitAsync(timeout.Token);
            var home = app.Services.GetRequiredService<HomeNetwork>();
            if (mode != "--client-api")
            {
                // Специальный адрес эмулятора маршрутизируется к loopback хоста.
                // Сертификат и Host должны соответствовать именно адресу клиента.
                var host = emulator ? IPAddress.Parse("10.0.2.2") : IPAddress.Loopback;
                await home.EnableAsync(new HomeBinding(IPAddress.Loopback, host, 32, emulator ? HomeBinding.HomePort : 0));
                address = home.Address!;
                home.Access.Invite();
            }
            Console.WriteLine($"{address.Port} {hash}");
            if (mode != "--client-api")
            {
                var code = await Console.In.ReadLineAsync(timeout.Token);
                if (home.Access.Current is not { Code: not null } request || request.Code != code ||
                    !home.Access.Decide(request.Id, "Test"))
                    return;
                Console.WriteLine("paired");
            }
            if (await Console.In.ReadLineAsync(timeout.Token) != "analyze")
                return;
            probe.Resume.SetResult();
            var queue = app.Services.GetRequiredService<ScanQueue>();
            while (queue.Sources().Single().Status?.Busy != false)
                await Task.Delay(20, timeout.Token);
            Console.WriteLine("ready");
            var command = await Console.In.ReadLineAsync(timeout.Token);
            if (mode == "--tv-api" && command == "rebind")
            {
                await home.DisableAsync();
                await home.EnableAsync(new HomeBinding(IPAddress.Loopback, IPAddress.Loopback, 32, 0));
                Console.WriteLine(home.Address!.Port);
                command = await Console.In.ReadLineAsync(timeout.Token);
            }
            if (!emulator && command == "catalog")
            {
                var poster = Path.Combine(work.FullName, "poster.jpg");
                await Tools.Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=600x900", "-frames:v", "1", poster);
                var movie = Path.Combine(work.FullName, "Маяк.2019.mkv");
                await Tools.Ffmpeg("-i", video, "-map", "0", "-c", "copy", "-attach", poster,
                    "-metadata:s:t:0", "filename=poster.jpg", "-metadata:s:t:0", "mimetype=image/jpeg", movie);
                File.Move(movie, Path.Combine(source.FullName, Path.GetFileName(movie)));
                File.Copy(video, Path.Combine(source.FullName, "Орбита.S02E01.mkv"));
                File.Copy(video, Path.Combine(source.FullName, "Орбита.S02E02.mkv"));
                queue.Schedule();
                var library = app.Services.GetRequiredService<LibraryStore>();
                while (queue.Sources().Single().Status?.Busy != false)
                    await Task.Delay(50, timeout.Token);
                var film = library.Titles(false).SingleOrDefault();
                var series = library.Titles(true).SingleOrDefault();
                if (film?.Poster == null || series?.Episodes != 2)
                    throw new InvalidDataException($"Фильм {film?.Name}, постер {film?.Poster != null}, серий {series?.Episodes}");
                Console.WriteLine("catalog");
                command = await Console.In.ReadLineAsync(timeout.Token);
            }
            if (command == "bluray" && mode != "--client-api")
            {
                await DiscCheck.Create(work, source, emulator);
                queue.Schedule();
                while (queue.Sources().Single().Status?.Busy != false)
                    await Task.Delay(50, timeout.Token);
                Console.WriteLine("bluray");
                command = await Console.In.ReadLineAsync(timeout.Token);
            }
            if (command == "download" && mode != "--client-api")
            {
                var bytes = await File.ReadAllBytesAsync(video);
                var partial = Path.Combine(source.FullName, "Загрузка.mkv");
                using var writer = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                writer.SetLength(bytes.Length);
                writer.Position = bytes.Length - 65536;
                writer.Write(bytes.AsSpan(^65536..));
                writer.Position = 0;
                writer.Write(bytes.AsSpan(0, bytes.Length / 2));
                writer.Flush();
                var library = app.Services.GetRequiredService<LibraryStore>();
                while (library.Browse(1)!.Children.All(e => e.Name != Path.GetFileName(partial)))
                    await Task.Delay(50, timeout.Token);
                Console.WriteLine("download");
                if (await Console.In.ReadLineAsync(timeout.Token) != "complete")
                    return;
                writer.Write(bytes.AsSpan((bytes.Length / 2)..^65536));
                writer.Dispose();
                queue.Schedule();
                while (queue.Sources().Single().Status?.Busy != false)
                    await Task.Delay(50, timeout.Token);
                Console.WriteLine("complete");
                command = await Console.In.ReadLineAsync(timeout.Token);
            }
            if (command == "revoke" && mode != "--client-api")
            {
                home.Access.Revoke(home.Access.Devices.Single().Id);
                Console.WriteLine("revoked");
                await Console.In.ReadLineAsync(timeout.Token);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private sealed class PausedProbe : IVideoProbe
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ProbeResult> AnalyzeAsync(string path, long size, CancellationToken token)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(token);
            var probe = new Ffprobe(Ffprobe.Find(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH")),
                TimeSpan.FromSeconds(15));
            return await probe.AnalyzeAsync(path, size, token);
        }
    }
}
