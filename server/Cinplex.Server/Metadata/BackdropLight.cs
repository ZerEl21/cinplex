using static System.Math;

namespace Cinplex.Server.Metadata;

// Алгоритм Android TV из BackdropLight.kt. Сетка и маска независимы от размера JPEG.
internal static class BackdropLight
{
    internal const int Width = 320, Height = 180, PhotoWidth = 240, PhotoHeight = 135;
    private const int Samples = 54, Lines = 30, Cols = 65, Rows = 37;
    private const double Step = 7.5;
    private static double Smooth(double t)
    {
        var u = Clamp(t, 0, 1);
        return u * u * (3 - 2 * u);
    }
    private static double Mix(double a, double b, double t) => a + (b - a) * t;
    private static double Visible(double x, double y) =>
        Smooth((x - .257 - .08 * y) / .402) * Smooth((.744 - y - .145 * (1 - x)) / .406);

    internal static readonly byte[] Mask = Enumerable.Range(0, PhotoWidth * PhotoHeight)
        .Select(i => (byte)(Visible((Width - PhotoWidth + i % PhotoWidth + .5) / Width,
            (i / PhotoWidth + .5) / Height) * 255 + .5)).ToArray();

    private sealed record Peak(double Hue, double X, double Y, double Score)
    {
        internal double[] Color(double saturation)
        {
            double Channel(int n)
            {
                var k = (n + Hue / 60) % 6;
                return 255 * (1 - saturation * Clamp(Min(k, 4 - k), 0, 1));
            }
            return [Channel(5), Channel(3), Channel(1)];
        }
    }

    private sealed class Bin
    {
        internal double Score, X, Y, Offset;
        internal Peak Center(int index)
        {
            var d = Score == 0 ? 1 : Score;
            return new((360 + index * Step + Offset / d) % 360, X / d, Y / d, Score);
        }
    }

    private static void Sample(Bin[] bins, double x, double y, double r, double g, double b)
    {
        var peak = Max(r, Max(g, b));
        var delta = peak - Min(r, Min(g, b));
        if (delta == 0 || peak <= 255 * .07)
            return;
        var hue = (360 + 60 * (peak == r ? (g - b) / delta : peak == g ?
            (b - r) / delta + 2 : (r - g) / delta + 4)) % 360;
        var s = delta / peak;
        var v = peak / 255;
        var skin = Smooth((hue - 3) / 10) * Smooth((40 - hue) / 18) * (1 - Smooth((s - .68) / .25));
        var weight = (.055 + .945 * Pow(Visible(x, y), 1.25)) * s * s * s * Pow(v, .75) *
            Smooth((v - .07) / .2) * (1 - .8 * skin);
        if (weight <= 1e-5)
            return;
        var center = (int)(hue / Step + .5);
        for (var i = center - 5; i <= center + 5; i++)
        {
            var distance = hue - i * Step;
            if (Abs(distance) > 36)
                continue;
            var q = weight * Exp(-.5 * distance * distance / (13 * 13));
            var bin = bins[(i + bins.Length) % bins.Length];
            bin.Score += q;
            bin.X += q * x;
            bin.Y += q * y;
            bin.Offset += q * distance;
        }
    }

    private static void ApplyPalette(Peak[] peaks, double[] grid)
    {
        var a = peaks.MaxBy(p => p.Score)!;
        var b = peaks.Where(p =>
        {
            var distance = Abs(p.Hue - a.Hue);
            return Min(distance, 360 - distance) > 64 && p.Score > .05 * a.Score;
        }).MaxBy(p => p.Score) ?? a;
        var confidence = Smooth(a.Score / 18);
        var main = a.Color(.81 * confidence);
        var accent = b.Color(.80 * confidence);
        var length = Max(.01, double.Hypot(b.X - a.X, b.Y - a.Y));
        var spatial = Smooth((length - .10) / .32);
        static double Warmth(double hue) => Cos((hue - 32) * PI / 180);
        var cooler = (Warmth(a.Hue) - Warmth(b.Hue)) / 2;
        var warmAccent = Max(0, -cooler);
        var ax = Mix(.66 * cooler, .66 * (b.X - a.X) / length, spatial);
        var ay = Mix(.86 * cooler, (b.Y - a.Y) / length * .40 + .90 * cooler, spatial);
        var cx = Mix(.51, (a.X + b.X) / 2, spatial);
        var cy = Mix(.48, (a.Y + b.Y) / 2, spatial);
        var strength = a == b ? 0 : (.97 - .17 * warmAccent) * Smooth((b.Score / a.Score - .05) / .20);

        for (var i = 0; i < grid.Length; i += 3)
        {
            var x = (double)(i / 3 % Cols) / (Cols - 1);
            var y = (double)(i / 3 / Cols) / (Rows - 1);
            double Luma() => .22 * grid[i] + .69 * grid[i + 1] + .09 * grid[i + 2];
            var light = Luma();
            var peak = Max(grid[i], Max(grid[i + 1], grid[i + 2]));
            var colorScale = .95 / (peak - Min(grid[i], Min(grid[i + 1], grid[i + 2])) + .105 * peak + 1);
            var project = (x - cx) * ax + (y - cy) * ay;
            var second = strength * Smooth(.5 + (project - .28 * warmAccent) / .94);
            var visibility = Visible(x, y);
            var ratio = .50 * (1 - .36 * visibility);
            for (var k = 0; k < 3; k++)
            {
                var local = 1 - colorScale * (peak - grid[i + k]);
                grid[i + k] = Mix(local, Mix(main[k], accent[k], second), ratio);
            }
            var center = Luma();
            var high = .6;
            for (var k = i; k < i + 3; k++)
            {
                grid[k] = Max(.035, center + 1.39 * (grid[k] - center));
                high = Max(high, grid[k]);
            }
            var level = light / (light + 58);
            var fade = Smooth((y - .5) / .5);
            var amplitude = .95 - .36 * Smooth(y / .59) + fade * (.22 + .25 * x) - .13 * visibility;
            var intensity = amplitude * Mix(24 + 119 * level, 73 + 38 * level, ratio);
            var power = 1.22 * (1 - 2.95 * second * (1 - second) * ratio);
            var gain = Min(intensity * power / high, (58 + 29 * fade) / (Luma() + .001));
            for (var k = 0; k < 3; k++)
                grid[i + k] = grid[i + k] * gain + (k == 2 ? 13 : 7);
        }
    }

    private static double[] Kernel(int n, double center, double sigma)
    {
        var values = Enumerable.Range(0, n).Select(i =>
        {
            var t = ((i + .5) / n - center) / sigma;
            return Exp(-.5 * t * t);
        }).ToArray();
        var sum = values.Sum();
        return values.Select(v => v / sum).ToArray();
    }
    private static readonly double[][] Horizontal = Enumerable.Range(0, Cols).Select(i =>
    {
        var u = ((double)i / (Cols - 1) - .25) / .75;
        return Kernel(Samples, u, .172 + .19 * Max(0, -u));
    }).ToArray();
    private static readonly double[][] Vertical = Enumerable.Range(0, Rows).Select(j =>
    {
        var v = (double)j / (Rows - 1) / .75;
        return Kernel(Lines, v, .224 + .22 * Max(0, v - 1));
    }).ToArray();

    internal static int[] Render(Bitmap source)
    {
        var w = Min(source.Width, source.Height * 16.0 / 9);
        var h = w * 9 / 16;
        var bins = Enumerable.Range(0, 48).Select(_ => new Bin()).ToArray();
        var pass = new double[Cols * Lines * 3];
        for (var j = 0; j < Lines; j++)
        for (var i = 0; i < Samples; i++)
        {
            double r = 0, g = 0, b = 0;
            for (var dy = 0; dy <= 1; dy++)
            for (var dx = 0; dx <= 1; dx++)
            {
                var u = (i + .25 + dx * .5) / Samples;
                var v = (j + .25 + dy * .5) / Lines;
                var p = source.GetPixel((int)((source.Width - w) / 2 + w * u), (int)((source.Height - h) / 2 + h * v));
                Sample(bins, .25 + .75 * u, .75 * v, p.R, p.G, p.B);
                r += p.R * .25;
                g += p.G * .25;
                b += p.B * .25;
            }
            for (var col = 0; col < Cols; col++)
            {
                var weight = Horizontal[col][i];
                var k = 3 * (j * Cols + col);
                pass[k] += weight * r;
                pass[k + 1] += weight * g;
                pass[k + 2] += weight * b;
            }
        }
        var grid = new double[Cols * Rows * 3];
        for (var row = 0; row < Rows; row++)
        for (var j = 0; j < Lines; j++)
        for (var i = 0; i < Cols * 3; i++)
            grid[row * Cols * 3 + i] += Vertical[row][j] * pass[j * Cols * 3 + i];
        ApplyPalette(bins.Select((bin, i) => bin.Center(i)).ToArray(), grid);

        var pixels = new int[Width * Height];
        uint seed = 731;
        for (var j = 0; j < Height; j++)
        for (var i = 0; i < Width; i++)
        {
            var u = (i + .5) / Width * (Cols - 1);
            var v = (j + .5) / Height * (Rows - 1);
            var dx = u - (int)u;
            var dy = v - (int)v;
            var top = ((int)v * Cols + (int)u) * 3;
            var bottom = top + Cols * 3;
            seed = unchecked(seed * 1664525 + 1013904223);
            var noise = ((seed >> 8) / 16777216.0 - .5) * 1.25;
            var pixel = 255;
            for (var k = 0; k < 3; k++)
            {
                var a = Mix(grid[top + k], grid[top + k + 3], dx);
                var b = Mix(grid[bottom + k], grid[bottom + k + 3], dx);
                pixel = (pixel << 8) | Clamp((int)(Mix(a, b, dy) + noise + .5), 0, 255);
            }
            pixels[j * Width + i] = pixel;
        }
        return pixels;
    }
}
