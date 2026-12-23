using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Cinplex.Server.Probe;

internal static class PosterExtractor
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    internal const int MaxThumbnail = 512 * 1024;
    private const int MaxPixels = 12_000_000;
    private const int MaxDimension = 6000;

    // Явное назначение важнее размера. attached_pic сам по себе в MKV
    // бывает и у кадров фильма, логотипов и оборотных сторон обложек.
    private static int Priority(Picture picture, bool mp4)
    {
        if (picture.Mime is not (null or "image/jpeg" or "image/jpg" or "image/png") ||
            picture.Codec is not (null or "mjpeg" or "png"))
            return 0;
        if (mp4)
            return picture.Attached ? 1 : 0;
        if (picture.Name is not { } name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Path.GetExtension(name).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png"))
            return 0;

        static int Rank(string? label) => label?.ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "") switch
        {
            "poster" or "movieposter" or "постер" => 4,
            "cover" or "front" or "coverfront" or "frontcover" or "cover(front)" or "обложка" => 3,
            "folder" or "coverart" => 2,
            "smallcover" or "smallposter" => 1,
            _ => 0
        };
        return Math.Max(Rank(Path.GetFileNameWithoutExtension(name)), Rank(picture.Description));
    }

    internal static (EmbeddedInfo Info, byte[]? Thumbnail) Extract(Stream stream, string? format,
        EmbeddedInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (info.Pictures.Length == 0)
            return (info with { Cover = "None" }, null);
        bool mp4 = format is "MP4" or "MOV" or "3GP";
        if (!mp4 && format is not ("MKV" or "WebM"))
            return (info with { Cover = "Unsupported" }, null);

        if (!info.Pictures.Any(p => Priority(p, mp4) > 0))
            return (info with { Cover = "Unmarked" }, null);
        string reason = "Invalid";
        try
        {
            var reader = new PictureReader(stream, token);
            // Сначала сопоставляем одноимённые вложения по порядку в контейнере.
            // Иначе после сортировки можно записать номер не той картинки.
            var locations = (mp4 ? reader.Mp4() : reader.Matroska()).Take(128)
                .ToLookup(p => p.Name);
            var candidates = info.Pictures.GroupBy(p => mp4 ? null : p.Name)
                .SelectMany(group => group.Zip(locations[group.Key]))
                .Where(pair => Priority(pair.First, mp4) > 0)
                .OrderByDescending(pair => Priority(pair.First, mp4))
                .ThenByDescending(pair => (long?)pair.First.Width * pair.First.Height);
            int remaining = 2 * MaxBytes, attempts = 4;
            foreach (var (picture, payload) in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (payload.Size > MaxBytes || payload.Size > remaining || attempts == 0)
                {
                    reason = "Limit";
                    continue;
                }
                attempts--;
                remaining -= (int)payload.Size;
                var bytes = reader.Read(payload);
                if (!Dimensions(bytes, out var width, out var height))
                    continue;
                if (width is < 80 or > MaxDimension || height is < 100 or > MaxDimension ||
                    width * (long)height > MaxPixels || width > height || height > 2.5 * width)
                {
                    reason = "Dimensions";
                    continue;
                }
                if (Resize(bytes, width, height) is { } jpeg)
                    return (info with { Cover = "Ready", Selected = picture.Index }, jpeg);
            }
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            reason = "Invalid";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            reason = "ReadError";
        }
        return (info with { Cover = reason }, null);
    }

    // Не доверяем размерам в отчёте. Ограничиваем их до создания декодера.
    internal static bool Dimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        if (data.Length < 24)
            return false;
        if (data[0] == 0x89 && data[1..].StartsWith("PNG\r\n\x1a\n"u8))
        {
            if (!data[8..].StartsWith("\0\0\0\rIHDR"u8))
                return false;
            width = ReadInt32BigEndian(data[16..]);
            height = ReadInt32BigEndian(data[20..]);
            for (int i = 8; i <= data.Length - 12;)
            {
                int size = ReadInt32BigEndian(data[i..]);
                if (size < 0 || size > data.Length - i - 12)
                    return false;
                var type = data.Slice(i + 4, 4);
                if (type.SequenceEqual("IEND"u8))
                    return size == 0 && i + 12 == data.Length;
                if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("zTXt"u8) || type.SequenceEqual("iTXt"u8) ||
                    type.SequenceEqual("iCCP"u8) || i > 8 && type.SequenceEqual("IHDR"u8))
                    return false;
                i += 12 + size;
            }
            return false;
        }

        if (data[0] != 0xff || data[1] != 0xd8 || data[^2] != 0xff || data[^1] != 0xd9)
            return false;
        for (int i = 2; i < data.Length - 4;)
        {
            if (data[i++] != 0xff)
                return false;
            while (i < data.Length - 3 && data[i] == 0xff)
                i++;
            int marker = data[i++];
            int length = ReadUInt16BigEndian(data[i..]);
            if (length < 2 || length > data.Length - i)
                return false;
            if (marker == 0xda)
                return width != 0;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xcc))
            {
                if (marker > 0xc2 || length < 8 || width != 0)
                    return false;
                height = ReadUInt16BigEndian(data[(i + 3)..]);
                width = ReadUInt16BigEndian(data[(i + 5)..]);
            }
            i += length;
        }
        return false;
    }

    private static byte[]? Resize(byte[] bytes, int width, int height)
    {
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var original = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: true);
            if (original.Width != width || original.Height != height)
                return null;
            var scale = Math.Min(1, Math.Min(400d / width, 600d / height));
            using var thumbnail = new Bitmap((int)Math.Round(width * scale), (int)Math.Round(height * scale),
                PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(thumbnail))
            {
                graphics.Clear(Color.FromArgb(25, 26, 35));
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(original, 0, 0, thumbnail.Width, thumbnail.Height);
            }
            using var output = new MemoryStream();
            thumbnail.Save(output, ImageFormat.Jpeg);
            return output.Length <= MaxThumbnail ? output.ToArray() : null;
        }
        // GDI+ возвращает OutOfMemory и для некорректного формата изображения.
        catch (Exception error) when (error is ArgumentException or ExternalException or OutOfMemoryException
            or InvalidOperationException)
        {
            return null;
        }
    }
}
