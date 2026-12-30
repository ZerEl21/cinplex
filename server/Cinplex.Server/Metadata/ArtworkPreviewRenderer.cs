using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Cinplex.Server.Metadata;

internal static class ArtworkPreviewRenderer
{
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static Bitmap Draw(int w, int h, Action<Graphics> draw)
    {
        var bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(bitmap);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            draw(g);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static byte[] Encode(Bitmap scene, int width, long quality)
    {
        using var small = Draw(width, width * 9 / 16, g => g.DrawImage(scene, 0, 0, width, width * 9 / 16));
        using var buffer = new MemoryStream();
        using var options = new EncoderParameters(1);
        options.Param[0] = new EncoderParameter(Encoder.Quality, quality);
        small.Save(buffer, Jpeg, options);
        return buffer.ToArray();
    }

    private static MemoryStream Input(byte[] original) => new(original[0] == 0x89
        ? ArtworkCache.WithoutText(original) ?? throw new InvalidDataException() : original, writable: false);

    internal static Bitmap Scene(byte[] original)
    {
        using var stream = Input(original);
        using var image = new Bitmap(stream);
        var colors = BackdropLight.Render(image);
        using var gradient = new Bitmap(BackdropLight.Width, BackdropLight.Height, PixelFormat.Format32bppArgb);
        var data = gradient.LockBits(new(0, 0, gradient.Width, gradient.Height), ImageLockMode.WriteOnly, gradient.PixelFormat);
        try { Marshal.Copy(colors, 0, data.Scan0, colors.Length); }
        finally { gradient.UnlockBits(data); }

        var width = Math.Min(image.Width, image.Height * 16f / 9);
        var height = width * 9 / 16;
        using var photo = Draw(1440, 810, g => g.DrawImage(image, new Rectangle(0, 0, 1440, 810),
            (image.Width - width) / 2, (image.Height - height) / 2, width, height, GraphicsUnit.Pixel));
        FadeEdges(photo);
        return Draw(1920, 1080, g =>
        {
            g.DrawImage(gradient, 0, 0, 1920, 1080);
            g.DrawImageUnscaled(photo, 480, 0);
        });
    }

    // Билинейное растяжение маски 240 × 135 на область фотографии.
    private static void FadeEdges(Bitmap photo)
    {
        var data = photo.LockBits(new(0, 0, photo.Width, photo.Height), ImageLockMode.ReadWrite, photo.PixelFormat);
        try
        {
            var line = new int[photo.Width];
            for (var y = 0; y < photo.Height; y++)
            {
                var address = data.Scan0 + y * data.Stride;
                Marshal.Copy(address, line, 0, line.Length);
                var v = Math.Clamp((y + .5) / 6 - .5, 0, BackdropLight.PhotoHeight - 1);
                var top = (int)v * BackdropLight.PhotoWidth;
                var bottom = Math.Min((int)v + 1, BackdropLight.PhotoHeight - 1) * BackdropLight.PhotoWidth;
                var dy = v - (int)v;
                var mask = BackdropLight.Mask;
                for (var x = 0; x < line.Length; x++)
                {
                    var u = Math.Clamp((x + .5) / 6 - .5, 0, BackdropLight.PhotoWidth - 1);
                    var left = (int)u;
                    var right = Math.Min(left + 1, BackdropLight.PhotoWidth - 1);
                    var dx = u - left;
                    var a = mask[top + left] * (1 - dx) + mask[top + right] * dx;
                    var b = mask[bottom + left] * (1 - dx) + mask[bottom + right] * dx;
                    var alpha = (int)((a * (1 - dy) + b * dy) * (line[x] >>> 24) / 255 + .5);
                    line[x] = (line[x] & 0xffffff) | (alpha << 24);
                }
                Marshal.Copy(line, 0, address, line.Length);
            }
        }
        finally { photo.UnlockBits(data); }
    }

    internal static byte[] Backdrop(byte[] image)
    {
        using var scene = Scene(image);
        return Encode(scene, 800, 90);
    }

    internal static Rectangle LogoBounds(int width, int height)
    {
        var scale = Math.Min((width > 6 * height ? 844d : 712d) / width, 180d / height);
        var h = (int)(height * scale + .5);
        return new(104, 312 - h, (int)(width * scale + .5), h);
    }

    private static bool Dark(Bitmap image)
    {
        int opaque = 0, dark = 0;
        for (var y = 0; y < image.Height; y += Math.Max(1, image.Height / 40))
        for (var x = 0; x < image.Width; x += Math.Max(1, image.Width / 60))
        {
            var p = image.GetPixel(x, y);
            if (p.A < 100)
                continue;
            opaque++;
            var peak = Math.Max(p.R, Math.Max(p.G, p.B));
            if (peak < .35 * 255 && peak - Math.Min(p.R, Math.Min(p.G, p.B)) < .08 * 255)
                dark++;
        }
        return dark > opaque * .94f;
    }

    internal static byte[] Logo(Bitmap scene, byte[] original, int? year, bool series)
    {
        using var stream = Input(original);
        using var logo = new Bitmap(stream);
        var bounds = LogoBounds(logo.Width, logo.Height);
        using var attr = new ImageAttributes();
        if (Dark(logo))
            attr.SetColorMatrix(new ColorMatrix { Matrix40 = 1, Matrix41 = 1, Matrix42 = 1 });
        using var frame = Draw(1920, 1080, g =>
        {
            g.DrawImageUnscaled(scene, 0, 0);
            g.DrawImage(logo, bounds, 0, 0, logo.Width, logo.Height, GraphicsUnit.Pixel, attr);
            using var font = new Font("Segoe UI", 32, FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Color.FromArgb(222, Color.White));
            var label = (year.HasValue ? $"{year}   ·   " : "") + (series ? "Сериал" : "Фильм");
            g.DrawString(label, font, brush, 104, 332, StringFormat.GenericTypographic);
        });
        return Encode(frame, 1280, 95);
    }
}
