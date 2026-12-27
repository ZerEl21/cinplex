using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Cinplex.Server.Probe;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class FfprobeTests
{
    internal const string Sample = """
        {
          "format": {"format_name":"matroska,webm","duration":"6300.125","bit_rate":"96000000"},
          "streams": [
            {"index":0,"codec_type":"video","codec_name":"mjpeg","disposition":{"attached_pic":1,"default":1}},
            {"index":1,"codec_type":"video","codec_name":"hevc","width":3840,"height":1608,
             "color_transfer":"smpte2084","color_primaries":"bt2020","pix_fmt":"yuv420p10le",
             "avg_frame_rate":"24000/1001","r_frame_rate":"60/1","tags":{"BPS":"74000000"},
             "side_data_list":[{"side_data_type":"DOVI configuration record","dv_profile":7}]},
            {"index":2,"codec_type":"audio","codec_name":"dts","profile":"DTS-HD MA","channels":6,
             "tags":{"language":"rus","title":"Дубляж <test>","BPS-eng":"1234567"},"disposition":{"default":1}},
            {"index":3,"codec_type":"audio","codec_name":"truehd","profile":"Dolby TrueHD + Dolby Atmos",
             "channels":8,"channel_layout":"7.1","tags":{"language":"eng","title":"Original"},"bit_rate":"3000000"},
            {"index":4,"codec_type":"audio","codec_name":"eac3","tags":{"title":"Atmos","language":"und"}},
            {"index":5,"codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle","tags":{"language":"eng"}},
            {"index":6,"codec_type":"subtitle","codec_name":"subrip","tags":{"language":"rus","title":"Надписи"},
             "disposition":{"forced":1}}
          ],
          "frames":[
            {"stream_index":0,"side_data_list":[{"side_data_type":"HDR10+ Dynamic Metadata (SMPTE 2094-40)"}]},
            {"stream_index":1,"side_data_list":[{"side_data_type":"Mastering display metadata"}]}
          ]
        }
        """;

    internal static VideoAnalysis Parse(string json = Sample) =>
        FfprobeReader.Read(Encoding.UTF8.GetBytes(json), ".mkv", 180_000_000_000)!;

    [TestMethod]
    public void ReadsTracksAndSeparateBitRatesIgnoringCoverAndOtherFrames()
    {
        var (video, tracks) = Parse();
        Assert.AreEqual("MKV", video.Container);
        Assert.AreEqual(6300125L, video.DurationMs);
        Assert.AreEqual(96000000L, video.TotalBitRate);
        Assert.AreEqual(74000000L, video.BitRate);
        Assert.AreEqual("HEVC", video.Codec);
        Assert.AreEqual("4K", video.Quality);
        Assert.AreEqual(24000d / 1001, video.Fps);
        Assert.IsTrue(video.Hdr10);
        Assert.IsFalse(video.Hdr10Plus);
        Assert.IsTrue(video.DolbyVision);
        Assert.AreEqual(7, video.DvProfile);

        Assert.AreEqual(3, tracks.Audio.Length);
        Assert.AreEqual(new Track(2, "rus", "Дубляж <test>", "DTS-HD MA", true, false,
            6, null, 1234567, false), tracks.Audio[0]);
        Assert.AreEqual(new Track(3, "eng", "Original", "Dolby TrueHD", false, false,
            8, "7.1", 3000000, true), tracks.Audio[1]);
        Assert.IsFalse(tracks.Audio[2].AtmosConfirmed);
        Assert.IsNull(tracks.Audio[2].Language);
        Assert.IsNull(tracks.Audio[2].BitRate);
        Assert.AreEqual(2, tracks.Subtitles.Length);
        Assert.AreEqual("PGS", tracks.Subtitles[0].Codec);
        Assert.AreEqual("SRT", tracks.Subtitles[1].Codec);
        Assert.IsTrue(tracks.Subtitles[1].Forced);
        Assert.AreEqual("Надписи", tracks.Subtitles[1].Title);
    }

    [TestMethod]
    public void M2tsKeepsPacketIdsAndTrueHdFrameRateSeparateFromAverage()
    {
        const string sample = """
            {"format":{"format_name":"mpegts"},"streams":[
              {"index":0,"id":"0x1011","codec_type":"video","codec_name":"hevc"},
              {"index":1,"id":"0x1100","codec_type":"audio","codec_name":"truehd","sample_rate":"48000"},
              {"index":2,"id":"0x1100","codec_type":"audio","codec_name":"ac3","bit_rate":"448000"},
              {"index":3,"id":"0x12af","codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle"},
              {"index":4,"id":"0x1fff","codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle"}],
             "frames":[{"stream_index":2,"pkt_size":"20","nb_samples":160},
                       {"stream_index":1,"pkt_size":"750","nb_samples":40},
                       {"stream_index":1,"pkt_size":"125","nb_samples":40}]}
            """;
        static Tracks Read(string value) => FfprobeReader.Read(Encoding.UTF8.GetBytes(value), ".m2ts", 100)!.Tracks;
        var tracks = Read(sample);
        Assert.AreEqual(0x1100, tracks.Audio[0].Pid);
        Assert.AreEqual(0x1100, tracks.Audio[1].Pid);
        Assert.AreEqual(0x12af, tracks.Subtitles[0].Pid);
        Assert.IsNull(tracks.Subtitles[1].Pid);
        Assert.IsNull(tracks.Audio[0].BitRate);
        Assert.AreEqual(7200000L, tracks.Audio[0].FirstFrameBitRate);
        Assert.AreEqual(448000L, tracks.Audio[1].BitRate);
        Assert.IsNull(tracks.Audio[1].FirstFrameBitRate);
        Assert.IsNull(Read(sample.Replace("48000", "0")).Audio[0].FirstFrameBitRate);
        Assert.IsNull(Read(sample.Replace("sample_rate", "bit_rate")).Audio[0].FirstFrameBitRate);
        Assert.IsNull(Read(sample.Replace("nb_samples", "absent")).Audio[0].FirstFrameBitRate);
        Assert.IsNull(Parse(sample).Tracks.Audio[0].Pid);
    }

    [TestMethod]
    public void SeparateDiscLayerRequiresSynchronizedRpuAndHdrBase()
    {
        var rpu = JsonNode.Parse(Mel)!;
        rpu["rpu_type"] = 2;
        rpu["bl_bit_depth"] = 10;
        rpu["el_bit_depth"] = 10;
        var json = $$$"""
            {"format":{"format_name":"mpegts"},"streams":[
              {"index":0,"id":"0x1015","codec_type":"video","codec_name":"hevc","width":1920,"height":1080,
               "pix_fmt":"yuv420p10le","r_frame_rate":"24000/1001","disposition":{"default":1}},
              {"index":1,"id":"0x1011","codec_type":"video","codec_name":"hevc","width":3840,"height":2160,
               "pix_fmt":"yuv420p10le","r_frame_rate":"24000/1001","color_transfer":"smpte2084","color_primaries":"bt2020"}],
             "frames":[{"stream_index":1,"pts":90000,"side_data_list":[{"side_data_type":"Mastering display metadata"}]},
                       {"stream_index":0,"pts":90000,"side_data_list":[{{{rpu.ToJsonString()}}}]}]}
            """;
        static VideoInfo Read(string value) => FfprobeReader.Read(Encoding.UTF8.GetBytes(value), ".M2TS", 100)!.Video;
        var info = Read(json);
        Assert.AreEqual("4K", info.Quality);
        Assert.IsTrue(info.Hdr10 && info.DolbyVision && info.DvSeparate);
        Assert.AreEqual(7, info.DvProfile);
        Assert.AreEqual("MEL", info.DvLayer);
        Assert.AreEqual("FEL", Read(json.Replace("8388608", "8388609")).DvLayer);
        Assert.IsNull(Read(json.Replace("nlq_offset", "missing")).DvLayer);
        foreach (var other in new[]
        {
            json.Replace("0x1015", "0x1012"), json.Replace("0,\"pts\":90000", "0,\"pts\":90001"),
            json.Replace("smpte2084", "bt709"), json.Replace("Dolby Vision Metadata", "Dolby Vision RPU Data"),
            json.Replace("el_bit_depth", "unused"), json.Replace("1920", "1280")
        })
        {
            var video = Read(other);
            Assert.IsFalse(video.DolbyVision || video.DvSeparate);
            Assert.IsNull(video.DvProfile);
            Assert.IsNull(video.DvLayer);
        }
    }

    [TestMethod]
    public void DolbyVisionLayerUsesAllThreeComponentsAndTheFixedPointScale()
    {
        Assert.AreEqual("MEL", Layer(Mel));
        Assert.AreEqual("MEL", Layer(Mel.Replace("23", "32").Replace("8388608", "4294967296")));
        foreach (var key in new[] { "nlq_offset", "linear_deadzone_slope", "linear_deadzone_threshold", "vdr_in_max" })
        {
            var change = JsonNode.Parse(Mel)!;
            change["components"]![2]![key] = key == "vdr_in_max" ? 8388609 : 1;
            Assert.AreEqual("FEL", Layer(change.ToJsonString()), key);
        }
    }

    [TestMethod]
    public void MissingOrConflictingDolbyVisionMetadataNeverImpliesFel()
    {
        Assert.IsNull(Parse().Video.DvLayer);
        Assert.IsNull(Layer(Mel, profile: 8));
        Assert.IsNull(Layer(Mel, el: 0));
        Assert.IsNull(Layer(Mel, index: 0));
        var partial = JsonNode.Parse(Mel)!;
        partial["components"]!.AsArray().RemoveAt(2);
        Assert.IsNull(Layer(partial.ToJsonString()));
        Assert.IsNull(Layer(Mel.Replace("nlq_offset", "missing")));
        Assert.IsNull(Layer(Mel.Replace("8388608", "-1")));
        Assert.IsNull(Layer(Mel.Replace("coef_log2_denom", "missing")));
        Assert.IsNull(Layer(Mel.Replace("nlq_method_idc\":0", "nlq_method_idc\":2")));
        Assert.IsNull(Layer(Mel + "," + Mel.Replace("8388608", "8388607")));
    }

    private const string Mel = """
        {"side_data_type":"Dolby Vision Metadata","coef_log2_denom":23,"disable_residual_flag":0,"nlq_method_idc":0,
         "components":[
           {"nlq_offset":0,"vdr_in_max":8388608,"linear_deadzone_slope":0,"linear_deadzone_threshold":0},
           {"nlq_offset":0,"vdr_in_max":8388608,"linear_deadzone_slope":0,"linear_deadzone_threshold":0},
           {"nlq_offset":0,"vdr_in_max":8388608,"linear_deadzone_slope":0,"linear_deadzone_threshold":0}]}
        """;

    private static string? Layer(string metadata, int profile = 7, int el = 1, int index = 1) =>
        Parse($$"""
            {"streams":[{"index":1,"codec_type":"video","codec_name":"hevc","side_data_list":[
                {"side_data_type":"DOVI configuration record","dv_profile":{{profile}},
                 "bl_present_flag":1,"el_present_flag":{{el}},"rpu_present_flag":1}]}],
             "frames":[{"stream_index":{{index}},"side_data_list":[{{metadata}}]}]}
            """).Video.DvLayer;

    [TestMethod]
    public void DynamicMetadataCanAppearOnlyOnFramesAndProfileCanBeUnknown()
    {
        var (video, tracks) = Parse("""
            {"streams":[
                {"index":3,"codec_type":"video","codec_name":"hevc","width":1920,"height":800,
                 "color_transfer":"smpte2084","color_primaries":"bt2020","pix_fmt":"yuv420p10le",
                 "avg_frame_rate":"0/0","r_frame_rate":"25/1"},
                {"index":4,"codec_type":"audio","codec_name":"eac3","profile":"Dolby Digital Plus + Dolby Atmos"},
                {"index":5,"codec_type":"audio","codec_name":"truehd","channels":8}],
             "frames":[{"stream_index":3,"side_data_list":[{"side_data_type":"Dolby Vision RPU Data"},
                {"side_data_type":"HDR Dynamic Metadata SMPTE2094-40 (HDR10+)"}]}]}
            """);
        Assert.IsTrue(video.Hdr10Plus && video.Hdr10 && video.DolbyVision);
        Assert.IsNull(video.DvProfile);
        Assert.AreEqual(25d, video.Fps);
        Assert.AreEqual("1080p", video.Quality);
        Assert.IsTrue(tracks.Audio[0].AtmosConfirmed);
        Assert.IsFalse(tracks.Audio[1].AtmosConfirmed);
    }

    [TestMethod]
    public void MissingValuesAndPqAloneDoNotInventRatesOrHdr10()
    {
        var (video, tracks) = Parse("""
            {"streams":[{"index":0,"codec_type":"video","codec_name":"h264","duration":"15000",
              "width":1280,"height":534,"pix_fmt":"yuv420p10le","color_transfer":"smpte2084",
              "avg_frame_rate":"0/0","r_frame_rate":"1/0","bit_rate":"N/A","tags":{"BPS":"-1"}}],
             "format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","bit_rate":"0"}}
            """);
        Assert.AreEqual("MP4", video.Container);
        Assert.AreEqual("720p", video.Quality);
        Assert.AreEqual(96_000_000L, video.TotalBitRate);
        Assert.IsNull(video.BitRate);
        Assert.IsNull(video.Fps);
        Assert.IsFalse(video.Hdr10 || video.Hdr10Plus || video.DolbyVision);
        Assert.IsEmpty(tracks.Audio);
        Assert.IsEmpty(tracks.Subtitles);
        Assert.IsNull(FfprobeReader.Read("""{"streams":[{"codec_type":"audio"}]}"""u8.ToArray(), ".mkv", 1));
    }

    [TestMethod]
    public async Task BundledToolWinsAndMissingToolDoesNotStartAnotherProgram()
    {
        using var temp = new TestFolders();
        var app = temp.Create("app");
        var bin = temp.Create("bin");
        var bundled = Path.Combine(temp.Create(@"app\tools"), "ffprobe.exe");
        var installed = Path.Combine(bin, "ffprobe.exe");
        Assert.IsNull(Ffprobe.Find(app, ".;bin"));
        File.WriteAllText(installed, "");
        Assert.AreEqual(installed, Ffprobe.Find(app, bin));
        File.WriteAllText(bundled, "");
        Assert.AreEqual(bundled, Ffprobe.Find(app, bin));
        var probe = new Ffprobe(Path.Combine(app, "missing.exe"), TimeSpan.FromSeconds(1));
        Assert.AreEqual(ProbeIssue.MissingTool, (await probe.AnalyzeAsync("test.mkv", 1, CancellationToken.None)).Issue);
    }

    internal static (string Probe, string Encoder) TestTools()
    {
        var installed = Ffprobe.Find(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH"));
        var ffmpeg = Path.Combine(Path.GetDirectoryName(installed) ?? "", "ffmpeg.exe");
        // Генератор образцов остаётся на машине разработчика. В комплекте сервера его нет.
        if (Environment.GetEnvironmentVariable("CINPLEX_TEST_FFPROBE") is { Length: > 0 } candidate)
        {
            Assert.IsTrue(Path.IsPathFullyQualified(candidate) && File.Exists(candidate), "Не найден тестируемый ffprobe.");
            Assert.IsTrue(installed != null && File.Exists(ffmpeg), "Не найден генератор образцов.");
            return (candidate, ffmpeg);
        }
        if (installed is null || !File.Exists(ffmpeg))
            Assert.Inconclusive("Для интеграционного теста нужны ffmpeg и ffprobe в одной папке.");
        return (installed, ffmpeg);
    }

    [TestMethod]
    public async Task InstalledToolsReadSyntheticMkvWithoutChangingItAndStopOnTimeout()
    {
        var (executable, ffmpeg) = TestTools();
        using var temp = new TestFolders();
        var path = Path.Combine(temp.Create("Кино"), "Тест & фильм.mkv");
        using var encoder = Process.Start(new ProcessStartInfo(ffmpeg)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            ArgumentList = { "-v", "error", "-f", "lavfi", "-i", "color=s=1280x536:r=24:d=1",
                "-f", "lavfi", "-i", "sine=d=1", "-c:v", "mpeg4", "-c:a", "pcm_s16le",
                "-metadata:s:a:0", "language=rus", "-metadata:s:a:0", "title=Тон", path }
        })!;
        await encoder.WaitForExitAsync();
        Assert.AreEqual(0, encoder.ExitCode);
        var bytes = File.ReadAllBytes(path);
        var changed = File.GetLastWriteTimeUtc(path);
        var probe = new Ffprobe(executable, TimeSpan.FromSeconds(15));
        var result = await probe.AnalyzeAsync(path, bytes.Length, CancellationToken.None);
        Assert.IsNotNull(result.Analysis);
        Assert.AreEqual("720p", result.Analysis.Video.Quality);
        Assert.AreEqual(1000L, result.Analysis.Video.DurationMs);
        Assert.AreEqual("Тон", result.Analysis.Tracks.Audio.Single().Title);
        var timeout = new Ffprobe(executable, TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(ProbeIssue.Timeout, (await timeout.AnalyzeAsync(path, bytes.Length, CancellationToken.None)).Issue);
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        Assert.AreEqual(changed, File.GetLastWriteTimeUtc(path));
        var bad = Path.Combine(Path.GetDirectoryName(path)!, "Ошибка.mkv");
        File.WriteAllText(bad, "bad");
        Assert.AreEqual(ProbeIssue.Invalid, (await probe.AnalyzeAsync(bad, 3, CancellationToken.None)).Issue);
    }
}
