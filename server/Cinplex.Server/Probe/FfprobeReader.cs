using System.Globalization;
using System.Text.Json;

namespace Cinplex.Server.Probe;

internal static class FfprobeReader
{
    internal static VideoAnalysis? Read(ReadOnlyMemory<byte> json, string extension, long size)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var format = Field(root, "format");
        var streams = Items(root, "streams").ToArray();
        var container = Container(format, extension);
        var videos = streams.Where(s => Text(s, "codec_type") == "video" && !IsAttachment(s))
            .OrderByDescending(s => container == "M2TS" && Text(s, "id") == "0x1011")
            .ThenByDescending(s => Flag(s, "default")).ToArray();
        var video = videos.FirstOrDefault();
        if (video.ValueKind == JsonValueKind.Undefined)
            return null;

        var index = Integer(video, "index");
        var streamData = Items(video, "side_data_list").ToArray();
        var frameData = Items(root, "frames").Where(f => index.HasValue && Integer(f, "stream_index") == index)
            .SelectMany(f => Items(f, "side_data_list")).ToArray();
        var sideData = streamData.Concat(frameData);
        bool Has(string type) => sideData.Any(item =>
            Text(item, "side_data_type")?.Contains(type, StringComparison.OrdinalIgnoreCase) == true);

        var profile = streamData.Select(s => Positive(s, "dv_profile")).FirstOrDefault(p => p.HasValue);
        var dv = profile.HasValue || Has("DOVI configuration") || Has("Dolby Vision") ||
            Text(video, "codec_tag_string") is "dvhe" or "dvh1" or "dva1" or "dvav" or "dav1";
        var hdrPlus = Has("HDR10+") || Has("2094-40");
        var pq = Text(video, "color_transfer") == "smpte2084";
        var tenBit = Text(video, "pix_fmt")?.Contains("p10", StringComparison.Ordinal) == true ||
            Text(video, "pix_fmt") is "p010le" or "p010be" || Positive(video, "bits_per_raw_sample") == 10;
        // Само наличие DV, 10 бит или PQ ещё не подтверждает базу HDR10.
        var hdr = pq && tenBit && Text(video, "color_primaries") == "bt2020" &&
            (Has("Mastering display metadata") || hdrPlus);

        var duration = Duration(format) ?? Duration(video);
        var total = Rate(format);
        if (total is null && duration is > 0 && size > 0)
        {
            var average = Math.Round(size * 8000d / duration.Value);
            if (average is > 0 and < long.MaxValue)
                total = (long)average;
        }
        var separate = container == "M2TS" && hdr && !dv ? DiscRpu(root, videos) : null;
        var info = new VideoInfo(container, duration, total, Codec(video),
            Positive(video, "width"), Positive(video, "height"), Text(video, "field_order") is "tt" or "bb" or "tb" or "bt",
            Fps(video, "avg_frame_rate") ?? Fps(video, "r_frame_rate"), Rate(video), pq, hdr, hdrPlus,
            dv || separate != null, separate != null ? 7 : profile)
        {
            DvLayer = separate != null ? LayerFromRpu(separate) : profile == 7 ? EnhancementLayer(streamData, frameData) : null,
            DvSeparate = separate != null
        };

        Track[] ReadTracks(string type) => streams.Where(s => Text(s, "codec_type") == type)
            .Select(s => ReadTrack(s, root, container == "M2TS")).ToArray();
        var pictures = streams.Where(IsAttachment).Select(ReadPicture).OfType<Picture>().Take(64).ToArray();
        return new VideoAnalysis(info, new Tracks(ReadTracks("audio"), ReadTracks("subtitle")))
        {
            Embedded = new(Tag(Field(format, "tags"), "title", 512), pictures)
        };
    }

    // У UHD Blu-ray нет обязательной конфигурации DV на основном потоке.
    // Не считаем второе видео слоем только по разрешению или низкому битрейту.
    private static JsonElement[]? DiscRpu(JsonElement root, JsonElement[] videos)
    {
        if (videos is not [var basis, var layer] || Text(basis, "id") != "0x1011" || Text(layer, "id") != "0x1015" ||
            videos.Any(s => Text(s, "codec_name") != "hevc" || Text(s, "pix_fmt") != "yuv420p10le") ||
            Integer(basis, "width") != 3840 || Integer(basis, "height") != 2160 ||
            Integer(layer, "width") != 1920 || Integer(layer, "height") != 1080 ||
            Integer(basis, "index") is not int bl || Integer(layer, "index") is not int el || bl == el ||
            Fps(basis, "r_frame_rate") is not double fps || fps != Fps(layer, "r_frame_rate"))
            return null;
        var frames = Items(root, "frames").ToArray();
        var times = frames.Where(f => Integer(f, "stream_index") == bl).Select(f => Text(f, "pts")).OfType<string>().ToHashSet();
        var rpus = new List<JsonElement>();
        foreach (var frame in frames.Where(f => Integer(f, "stream_index") == el))
        {
            if (Text(frame, "pts") is not string pts || !times.Contains(pts))
                continue;
            foreach (var rpu in Items(frame, "side_data_list").Where(s => Text(s, "side_data_type") == "Dolby Vision Metadata"))
            {
                if (Integer(rpu, "rpu_type") != 2 || Integer(rpu, "bl_bit_depth") != 10 ||
                    Integer(rpu, "el_bit_depth") != 10 || Integer(rpu, "disable_residual_flag") != 0)
                    return null;
                rpus.Add(rpu);
            }
        }
        return rpus.Count > 0 ? rpus.ToArray() : null;
    }

    private static string? EnhancementLayer(JsonElement[] streamData, JsonElement[] frameData)
    {
        var configs = streamData.Where(s => Text(s, "side_data_type") == "DOVI configuration record").ToArray();
        if (configs is not [var config] || Integer(config, "dv_profile") != 7 ||
            Integer(config, "bl_present_flag") != 1 || Integer(config, "el_present_flag") != 1 ||
            Integer(config, "rpu_present_flag") != 1)
            return null;

        return LayerFromRpu(frameData);
    }

    private static string? LayerFromRpu(JsonElement[] frameData)
    {
        // Dolby Vision Profiles, Annex II. У MEL все три компоненты имеют
        // одинаковые параметры. ffprobe объединяет целую и дробную части.
        string? layer = null;
        foreach (var rpu in frameData.Where(s => Text(s, "side_data_type") == "Dolby Vision Metadata"))
        {
            if (Integer(rpu, "nlq_method_idc") != 0 || Integer(rpu, "disable_residual_flag") != 0 ||
                Integer(rpu, "coef_log2_denom") is not int shift || shift is < 13 or > 32 ||
                Field(rpu, "components") is not { ValueKind: JsonValueKind.Array } components ||
                components.GetArrayLength() != 3)
                return null;

            var current = "MEL";
            foreach (var component in components.EnumerateArray())
            {
                if (Unsigned(component, "nlq_offset") is not ulong offset ||
                    Unsigned(component, "vdr_in_max") is not ulong maximum ||
                    Unsigned(component, "linear_deadzone_slope") is not ulong slope ||
                    Unsigned(component, "linear_deadzone_threshold") is not ulong threshold)
                    return null;
                if (offset != 0 || maximum != (1UL << shift) || slope != 0 || threshold != 0)
                    current = "FEL";
            }
            if (layer != null && layer != current)
                return null;
            layer = current;
        }
        return layer;

        static ulong? Unsigned(JsonElement element, string key) =>
            Field(element, key) is { ValueKind: JsonValueKind.Number } number && number.TryGetUInt64(out var value)
                ? value : null;
    }

    private static bool IsAttachment(JsonElement stream) =>
        Flag(stream, "attached_pic") || Text(stream, "codec_type") == "attachment" ||
        Tag(Field(stream, "tags"), "mimetype", 64)?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ||
        Text(stream, "codec_name") is "mjpeg" or "png" &&
        Path.GetExtension(Tag(Field(stream, "tags"), "filename", 255))?.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png";

    private static Picture? ReadPicture(JsonElement stream)
    {
        var tags = Field(stream, "tags");
        var mime = Tag(tags, "mimetype", 64)?.ToLowerInvariant();
        var codec = Text(stream, "codec_name");
        if (mime?.StartsWith("image/", StringComparison.Ordinal) != true && codec is not ("mjpeg" or "png"))
            return null;
        return new(Integer(stream, "index") ?? -1, Tag(tags, "filename", 255), Tag(tags, "title", 128),
            mime, codec, Flag(stream, "attached_pic"), Positive(stream, "width"), Positive(stream, "height"));
    }

    private static string? Tag(JsonElement tags, string key, int limit)
    {
        var value = Text(tags, key) ?? Text(tags, key.ToUpperInvariant());
        return value != null && value.Length <= limit && !value.Any(char.IsControl) &&
            !value.Contains("://", StringComparison.Ordinal) && !value.Contains('\\') &&
            (key == "mimetype" || !value.StartsWith('/') && (key == "title" || !value.Contains('/'))) ? value : null;
    }

    private static Track ReadTrack(JsonElement stream, JsonElement root, bool m2ts)
    {
        var tags = Field(stream, "tags");
        var language = Text(tags, "language");
        var audio = Text(stream, "codec_type") == "audio";
        var atmos = audio && Text(stream, "codec_name") is "eac3" or "truehd" &&
            Text(stream, "profile")?.Contains("Dolby Atmos", StringComparison.OrdinalIgnoreCase) == true;
        var index = Integer(stream, "index") ?? -1;
        var rate = audio ? Rate(stream) : null;
        return new Track(index, language is "und" ? null : language, Text(tags, "title"),
            Codec(stream), Flag(stream, "default"), Flag(stream, "forced"), audio ? Positive(stream, "channels") : null,
            audio ? Text(stream, "channel_layout") : null, rate, atmos)
        {
            Pid = m2ts && Text(stream, "id") is ['0', 'x', ..] id &&
                int.TryParse(id.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var pid) &&
                pid is > 0 and < 0x1fff ? pid : null,
            FirstFrameBitRate = m2ts && rate == null && Text(stream, "codec_name") == "truehd"
                ? FirstFrameRate(root, stream, index) : null
        };
    }

    // У TrueHD переменный битрейт. Данные первого кадра не заменяют среднее по дорожке.
    private static long? FirstFrameRate(JsonElement root, JsonElement stream, int index)
    {
        var frame = Items(root, "frames").FirstOrDefault(f => Integer(f, "stream_index") == index);
        if (Positive(frame, "pkt_size") is not int bytes || Positive(frame, "nb_samples") is not int samples ||
            Positive(stream, "sample_rate") is not int frequency || frequency > 384000)
            return null;
        return bytes * 8L * frequency / samples;
    }

    private static string? Container(JsonElement format, string extension)
    {
        var name = Text(format, "format_name")?.Split(',')[0];
        var ext = extension.ToLowerInvariant();
        var brand = Text(Field(format, "tags"), "major_brand");
        return name switch
        {
            "matroska" => ext == ".webm" ? "WebM" : "MKV",
            "mov" when brand == "qt" || (brand is null && ext == ".mov") => "MOV",
            "mov" when brand?.StartsWith("3g", StringComparison.Ordinal) == true || ext == ".3gp" => "3GP",
            "mov" => "MP4",
            "mpegts" => ext is ".m2ts" or ".mts" ? "M2TS" : "MPEG-TS",
            "mpeg" => "MPEG-PS",
            "ogg" => "Ogg",
            _ => name?.ToUpperInvariant()
        };
    }

    private static string? Codec(JsonElement stream)
    {
        var name = Text(stream, "codec_name");
        var profile = Text(stream, "profile");
        return name switch
        {
            "h264" => "H.264",
            "hevc" => "HEVC",
            "mpeg2video" => "MPEG-2",
            "ac3" => "Dolby Digital",
            "eac3" => "Dolby Digital+",
            "truehd" => "Dolby TrueHD",
            "dts" when profile?.StartsWith("DTS", StringComparison.Ordinal) == true => profile,
            "hdmv_pgs_subtitle" => "PGS",
            "dvd_subtitle" => "VobSub",
            "subrip" => "SRT",
            "mov_text" => "Timed Text",
            _ => name?.ToUpperInvariant()
        };
    }

    private static long? Duration(JsonElement element)
    {
        if (!double.TryParse(Text(element, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            return null;
        var ms = Math.Round(seconds * 1000);
        return ms is > 0 and < long.MaxValue ? (long)ms : null;
    }

    private static double? Fps(JsonElement stream, string key)
    {
        var parts = Text(stream, key)?.Split('/');
        if (parts is not [var numerator, var denominator] ||
            !int.TryParse(numerator, out var n) || !int.TryParse(denominator, out var d) || n <= 0 || d <= 0)
            return null;
        return (double)n / d;
    }

    private static long? Rate(JsonElement stream)
    {
        var tags = Field(stream, "tags");
        foreach (var value in new[] { Text(stream, "bit_rate"), Text(tags, "BPS"), Text(tags, "BPS-eng"), Text(tags, "BPS-rus") })
            if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var rate) && rate > 0)
                return rate;
        return null;
    }

    private static bool Flag(JsonElement stream, string key) => Integer(Field(stream, "disposition"), key) == 1;
    private static int? Positive(JsonElement element, string key) => Integer(element, key) is int value && value > 0 ? value : null;
    private static int? Integer(JsonElement element, string key) =>
        int.TryParse(Text(element, key), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string? Text(JsonElement element, string key)
    {
        var item = Field(element, key);
        var text = item.ValueKind is JsonValueKind.String or JsonValueKind.Number ? item.ToString().Trim() : null;
        return text is "" or "N/A" or "unknown" ? null : text;
    }

    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var item) ? item : default;

    private static IEnumerable<JsonElement> Items(JsonElement element, string key) =>
        Field(element, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
}
