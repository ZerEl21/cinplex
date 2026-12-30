using System.Security.Cryptography;

namespace Cinplex.Server.Metadata;

internal sealed record ArtworkOption(ArtworkGallery Gallery, ArtworkImage Image, byte[] Bytes,
    string Hash, bool TmdbImage, DateTime Until, DateTime Refresh);

internal sealed record ArtworkSource(ArtworkGallery Gallery, ArtworkCandidate Candidate);

internal static class ArtworkCandidates
{
    // Десять основных композиций и ещё четыре из других частей галереи.
    // Близкие по цвету или кадрированию работы сравнит модель.
    internal static IEnumerable<ArtworkSource> Order(IEnumerable<ArtworkGallery> galleries, bool logo,
        ArtworkChoice? selected = null)
    {
        var role = logo ? ArtworkRole.Logo : ArtworkRole.Backdrop;
        var all = galleries.SelectMany(g => g.Candidates.Where(c => c.Role == role)
            .Select(c => new ArtworkSource(g, c))).ToArray();
        var standard = selected == null ? [] : all.Where(x => x.Gallery.Provider == selected.Provider &&
            ArtworkLinks.Versions(x.Candidate.Url, role).Any(url => ArtworkChoice.HashUrl(url) == selected.Hash)).Take(1).ToArray();
        var tm = all.Where(x => x.Gallery.Provider == TmdbLookup.Source).ToArray();
        var kp = all.Where(x => x.Gallery.Provider == MovieLookup.PK || logo && x.Gallery.Provider == MovieLookup.KU);
        if (logo)
        {
            return standard.Concat(kp).Concat(tm.Take(1)).Concat(tm.Where(x => x.Candidate.Language == "ru").Take(2))
                .Concat(tm.Where(x => x.Candidate.Original).Take(1))
                .Concat(tm.Where(x => x.Candidate.Language == "en").Take(2))
                .Concat(tm).DistinctBy(x => x.Candidate.Url);
        }

        var pool = standard.Concat(kp).Concat(tm).DistinctBy(x => x.Candidate.Url).ToArray();
        var other = pool.Skip(10).Where(x => x.Candidate.Language == null).ToArray();
        var uhd = other.Where(x => x.Candidate is { Width: >= 3840, Height: >= 2160 }).ToArray();
        var rest = other.Except(uhd).OrderByDescending(x => x.Candidate.Rating).ToArray();
        return pool.Take(10).Concat(uhd.Skip(uhd.Length / 3).Take(1))
            .Concat(uhd.Skip(uhd.Length * 5 / 6).Take(1)).Concat(rest.Take(1))
            .Concat(rest.Where(x => x.Candidate is { Width: 1920, Height: 1080 }))
            .Concat(rest).Concat(uhd).Concat(pool).DistinctBy(x => x.Candidate.Url);
    }

    internal static async Task<ArtworkOption?> ObtainAsync(ArtworkSource source, ArtworkJob job,
        ArtworkCache cache, MovieConnections movies, CancellationToken token, Action unavailable)
    {
        var (gallery, candidate) = source;
        var tmdb = candidate.Url.StartsWith(TmdbRoutes.Images, StringComparison.Ordinal);
        if (gallery.Until <= DateTime.UtcNow || tmdb && movies.Tmdb.TmdbRemoved)
            return null;
        var versions = ArtworkLinks.Versions(candidate.Url, candidate.Role).ToArray();
        var choice = job.Choices.FirstOrDefault(x => x.Role == candidate.Role && x.Provider == gallery.Provider &&
            x.Until > DateTime.UtcNow && versions.Any(url => x.Hash == ArtworkChoice.HashUrl(url)));
        if (choice != null && cache.Read(choice.Key) is { } bytes &&
            ArtworkCache.Inspect(candidate, bytes[0] == 137 ? "image/png" : "image/jpeg", bytes) is { } image)
        {
            var until = choice.Until < gallery.Until ? choice.Until : gallery.Until;
            return new(gallery, image, bytes, choice.Hash, tmdb, until, choice.Refresh < until ? choice.Refresh : until);
        }
        foreach (var url in versions)
        {
            var large = false;
            var file = await movies.Images.DownloadAsync(url, candidate, job.Settings.GetValueOrDefault(TmdbImages.Source),
                token, unavailable, () => large = true, selection: job.LlmRevision != null);
            if (file != null)
            {
                var until = file.Until < gallery.Until ? file.Until : gallery.Until;
                var refresh = (tmdb || gallery.Provider == TmdbLookup.Source) && until > DateTime.UtcNow.AddDays(150)
                    ? DateTime.UtcNow.AddDays(150) : until;
                return new(gallery, file.Image, file.Bytes, ArtworkChoice.HashUrl(url), tmdb, until, refresh);
            }
            if (!large && candidate.Role == ArtworkRole.Backdrop)
                break;
        }
        return null;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
