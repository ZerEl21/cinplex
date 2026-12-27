using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Cinplex.Server.Probe;

internal interface IVideoProbe
{
    Task<ProbeResult> AnalyzeAsync(string path, long size, CancellationToken token);
    Task<ProbeResult> ReadHeadersAsync(string path, long size, CancellationToken token) =>
        AnalyzeAsync(path, size, token);
}

internal sealed class Ffprobe(string? executable, TimeSpan timeout) : IVideoProbe
{
    private const int MaxOutput = 2 * 1024 * 1024;
    private static readonly string[] Common =
    [
        "-v", "quiet", "-protocol_whitelist", "file",
        "-format_whitelist", "matroska,webm,mov,mp4,m4a,3gp,3g2,mj2,avi,mpegts,mpeg,flv,asf,ogg,mxf,mpegvideo,m4v",
        "-max_alloc", "67108864", "-max_pixels", "67108864", "-threads", "1"
    ];
    private const string Headers = "format=format_name:format_tags=major_brand,title:" +
        "stream=index,codec_type,codec_name,width,height:stream_disposition=default,forced,attached_pic:" +
        "stream_tags=filename,mimetype,title,language,BPS,BPS-eng,BPS-rus";
    private static readonly string[] MetadataOnly =
    [
        .. Common, "-probesize", "32768", "-analyzeduration", "100000",
        "-show_entries", Headers + ":format=duration:stream=profile,channels,channel_layout,avg_frame_rate,field_order",
        "-of", "json", "-i"
    ];
    private static readonly string[] Arguments =
    [
        .. Common, "-probesize", "5242880", "-analyzeduration", "3000000",
        // Только начальные пакеты. HDR10+ и RPU могут быть видны лишь на кадре.
        "-skip_frame", "nokey", "-read_intervals", "%+#24",
        "-show_entries", Headers + ":format=duration,bit_rate:" +
            "stream=id,codec_tag_string,profile,field_order,duration,sample_rate," +
            "avg_frame_rate,r_frame_rate,bit_rate,channels,channel_layout,pix_fmt,color_transfer,color_primaries,bits_per_raw_sample:" +
            "stream_side_data=side_data_type,dv_profile,bl_present_flag,el_present_flag,rpu_present_flag:" +
            // Секция целиком включает три component RPU. Отдельный запрос component
            // в ffprobe 6.1 также выводит справочник всех форматов пикселей.
            "frame=stream_index,pts,pkt_size,nb_samples:frame_side_data",
        "-of", "json=compact=1", "-i"
    ];

    internal static string? Find(string baseDirectory, string? searchPath)
    {
        var bundled = Path.Combine(baseDirectory, "tools", "ffprobe.exe");
        if (File.Exists(bundled))
            return bundled;
        // Не ищем в текущей папке, в относительных путях и на сетевых ресурсах.
        foreach (var part in (searchPath ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = part.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory) || directory[1] != ':' ||
                directory.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                continue;
            var candidate = Path.Combine(directory, "ffprobe.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public Task<ProbeResult> AnalyzeAsync(string path, long size, CancellationToken token) =>
        RunAsync(path, size, Arguments, token);

    public Task<ProbeResult> ReadHeadersAsync(string path, long size, CancellationToken token) =>
        RunAsync(path, size, MetadataOnly, token);

    private async Task<ProbeResult> RunAsync(string path, long size, string[] arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (executable is null)
            return ProbeResult.Failure(ProbeIssue.MissingTool);

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.Environment.Remove("FFREPORT");
        foreach (var arg in arguments)
            start.ArgumentList.Add(arg);
        start.ArgumentList.Add(path);

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return ProbeResult.Failure(ProbeIssue.MissingTool);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            using var job = ProbeMemory.Limit(process);
            if (job == null && !process.HasExited)
                return ProbeResult.Failure(ProbeIssue.Unavailable);
            var json = await ReadOutputAsync(process.StandardOutput.BaseStream).WaitAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode == 0 && FfprobeReader.Read(json, Path.GetExtension(path), size) is { } analysis)
                return new ProbeResult(analysis);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ProbeResult.Failure(ProbeIssue.Timeout);
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException)
        {
            return ProbeResult.Failure(ProbeIssue.Invalid);
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) { } // Успел завершиться.
                await process.WaitForExitAsync();
            }
        }
        return ProbeResult.Failure(ProbeIssue.Invalid);
    }

    private static async Task<ReadOnlyMemory<byte>> ReadOutputAsync(Stream stream)
    {
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            if (data.Length + read > MaxOutput)
                throw new InvalidDataException();
            data.Write(buffer, 0, read);
        }
        return data.GetBuffer().AsMemory(0, (int)data.Length);
    }
}
