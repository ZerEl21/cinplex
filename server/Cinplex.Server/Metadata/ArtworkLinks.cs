using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Cinplex.Server.Metadata.MovieLookup;

namespace Cinplex.Server.Metadata;

internal enum ArtworkRole { Poster, Backdrop, Logo, Season, Still }

internal sealed record ArtworkCandidate(ArtworkRole Role, string Url, string? Language = null,
    int Width = 0, int Height = 0, double Rating = 0, bool Original = false, long Episode = 0)
{
    // У старых галерей не было проверки основной афиши и основного фона.
    public bool? Primary { get; init; }

    internal const int BackdropWidth = 1920;
    internal const int BackdropHeight = 1080;

    internal static bool TooLarge(int width, int height) =>
        width > 6000 || height > 6000 || (long)width * height > 12_000_000;

    internal int Score(int width, int height)
    {
        if (width <= 0 || height <= 0 || TooLarge(width, height))
            return 0;
        var ratio = (double)width / height;
        var language = Language == "ru" ? 4 : Original ? 3 : Language == "en" ? 2 : 1;
        // Язык неизвестен у одиночных ссылок КП. Не выводим его из адреса.
        var score = Role switch
        {
            ArtworkRole.Poster or ArtworkRole.Season when ratio is >= .55 and <= .8 && width >= 300 && height >= 450 =>
                (width >= 500 ? 5000 : 0) + language * 1000 + Math.Min(width, 2000) / 5 - (int)(Math.Abs(ratio - 2d / 3) * 800)
                + (Role == ArtworkRole.Poster && Primary == true && Language == "ru" && width >= 800 ? 500 : 0),
            ArtworkRole.Logo when width >= 300 && height >= 48 && ratio is >= .75 and <= 16 =>
                (width >= 500 ? 5000 : 0) + language * 1000 + Math.Min(width, 2000) / 5,
            ArtworkRole.Backdrop when ratio is >= 1.72 and <= 1.84 && width >= BackdropWidth && height >= BackdropHeight =>
                (Primary == true ? 12000 : 0) + 5000 + (Language == null ? 3000 : 0) +
                (width >= 3840 && height >= 2160 ? 1000 : 0) + Math.Min(width, 3840) / 2 -
                (int)(Math.Abs(ratio - 16d / 9) * 3000),
            ArtworkRole.Still when ratio is >= 1.2 and <= 2.5 && width >= 320 && height >= 180 => width,
            _ => 0
        };
        return score > 0 ? score + (int)(Rating * 10) : 0;
    }

    internal int Estimate => Score(Width, Height);
}

internal static class ArtworkLinks
{
    private const string Yandex = @"https://(?:avatars\.mds\.yandex\.net|cdnrrviubnyuntopbez5\.svc\.cdn\.yandex\.net)";
    private const string Asset = @"/[0-9]{1,16}/[A-Za-z0-9_-]{1,160}/(?:orig|[0-9]{0,5}x[0-9]{1,5})";
    private static readonly Regex Allowed = new(@"\A(?:" + Yandex + @"/(?:get-ott|get-kinopoisk-image)" + Asset +
        @"|https://kinopoiskapiunofficial\.tech/images/posters/kp/[0-9]{1,16}\.jpg)\z", RegexOptions.CultureInvariant);

    internal static string? Public(string? url) => url is { Length: <= 512 } &&
        (Allowed.IsMatch(url) || TmdbRoutes.Image(new(TmdbRoutes.Images), url) != null) ? url : null;

    internal static string? Tmdb(string? path) => path != null ? Public(TmdbRoutes.Images + "t/p/original" + path) : null;

    internal static string? Nested(JsonElement row, string name) =>
        row.TryGetProperty(name, out var item) ? Public(Field(item, "url")) : null;

    internal static IEnumerable<string> Versions(string url, ArtworkRole? role = null)
    {
        if (Public(url) == null)
            yield break;
        if (url.StartsWith(TmdbRoutes.Images, StringComparison.Ordinal))
        {
            var full = Tmdb(url[url.LastIndexOf('/')..]);
            if (full != null && full != url)
                yield return full;
        }
        else if (Backdrops(url) is [var first, _])
        {
            yield return first;
            if (role == ArtworkRole.Backdrop)
            {
                // Только проверенный get-ott/…/1344x756. Само превью меньше Full HD.
                yield return url[..^"1344x756".Length] + "3840x2160";
                yield break;
            }
        }
        else if (url.Contains("/get-kinopoisk-image/", StringComparison.Ordinal) &&
            (url.EndsWith("/600x900", StringComparison.Ordinal) || url.EndsWith("/x1000", StringComparison.Ordinal)))
            yield return url[..(url.LastIndexOf('/') + 1)] + "orig";
        yield return url;
    }

    internal static ArtworkCandidate[] Kinopoisk(JsonElement row, bool pk)
    {
        var result = new List<ArtworkCandidate>();
        Add(ArtworkRole.Poster, "poster", "posterUrl");
        if (pk && Nested(row, "backdrop") is { } backdrop)
            result.Add(new(ArtworkRole.Backdrop, backdrop));
        Add(ArtworkRole.Logo, "logo", "logoUrl");
        return result.ToArray();

        void Add(ArtworkRole role, string field, string other)
        {
            if ((pk ? Nested(row, field) : Public(Field(row, other))) is { } url)
                result.Add(new(role, url));
        }
    }

    internal static ArtworkCandidate[] Gallery(JsonElement images, string? original, bool season = false,
        string? primaryPoster = null, string? primaryBackdrop = null, bool extended = false)
    {
        var result = new List<ArtworkCandidate>();
        Add("posters", season ? ArtworkRole.Season : ArtworkRole.Poster);
        if (!season)
        {
            Add("backdrops", ArtworkRole.Backdrop);
            Add("logos", ArtworkRole.Logo);
        }
        return result.ToArray();

        void Add(string name, ArtworkRole role)
        {
            var primary = role == ArtworkRole.Backdrop ? primaryBackdrop : null;
            var primarySizeKnown = false;
            var options = new List<ArtworkCandidate>();
            var rows = images.ValueKind == JsonValueKind.Object && images.TryGetProperty(name, out var array) &&
                array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : Enumerable.Empty<JsonElement>();
            foreach (var row in rows)
            {
                var language = Field(row, "iso_639_1");
                if (Tmdb(Field(row, "file_path")) is not { } url ||
                    url != primary && language is not (null or "ru" or "en") && language != original ||
                    role == ArtworkRole.Logo && !url.EndsWith(".png", StringComparison.Ordinal))
                    continue;
                var count = Math.Clamp(SeasonLookup.Number(row, "vote_count"), 0, 100000);
                var rating = double.TryParse(Field(row, "vote_average"), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var vote) && vote is >= 0 and <= 10 ? (vote * count + 25) / (count + 5) : 5;
                var item = new ArtworkCandidate(role, url, language, SeasonLookup.Number(row, "width"),
                    SeasonLookup.Number(row, "height"), rating, language != null && language == original)
                {
                    Primary = role == ArtworkRole.Poster && language == "ru" && url == primaryPoster ||
                        role == ArtworkRole.Backdrop && url == primaryBackdrop
                };
                if (url == primary && item.Width > 0 && item.Height > 0)
                    primarySizeKnown = true;
                if (item.Estimate > 0)
                    options.Add(item);
            }
            // backdrop_path бывает вне отфильтрованной галереи. Размер проверит декодер.
            if (primary != null && !primarySizeKnown)
                options.Add(new(ArtworkRole.Backdrop, primary) { Primary = true });
            result.AddRange(options.OrderByDescending(c => c.Role == ArtworkRole.Backdrop && c.Primary == true)
                .ThenByDescending(c => c.Estimate).ThenBy(c => c.Url, StringComparer.Ordinal)
                .DistinctBy(c => c.Url).Take(extended && (role is ArtworkRole.Logo or ArtworkRole.Backdrop) ? 512 : 3));
        }
    }
}
