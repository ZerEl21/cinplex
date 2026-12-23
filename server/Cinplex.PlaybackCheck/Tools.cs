using System.Diagnostics;

namespace Cinplex.PlaybackCheck;

internal static class Tools
{
    internal static Task<string> Ffmpeg(params string[] args) =>
        Run("ffmpeg.exe", ["-nostdin", "-v", "error", "-xerror", .. args]);

    internal static async Task<string[]> Hashes(string path, double? seconds = null)
    {
        string[] seek = seconds == null ? [] : ["-ss", seconds.Value.ToString()];
        string[] limit = seconds == null ? [] : ["-frames:v", "6"];
        var output = await Ffmpeg([.. seek, "-threads", "1", "-i", path, .. limit,
            "-map", "0:v:0", "-f", "framehash", "pipe:1"]);
        return output.Split('\n').Where(line => line.StartsWith("0,"))
            .Select(line => line.Split(',')[^1].Trim()).ToArray();
    }

    internal static async Task<string> Run(string tool, params string[] args)
    {
        var info = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        info.Environment.Remove("http_proxy");
        info.Environment["no_proxy"] = "127.0.0.1";
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0)
        {
            // В сообщении FFmpeg может быть весь временный URL.
            var message = await error;
            foreach (var arg in args.Where(arg => arg.StartsWith("http://")))
                message = message.Replace(arg, "[video]");
            throw new InvalidOperationException($"{tool} {process.ExitCode}: {message}");
        }
        return await output;
    }
}
