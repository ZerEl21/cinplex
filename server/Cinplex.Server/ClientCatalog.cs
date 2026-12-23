using System.Globalization;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;

namespace Cinplex.Server;

internal static partial class ClientApi
{
    internal sealed class ListQuery;

    private static void MapCatalog(RouteGroupBuilder api)
    {
        api.MapGet("/movies", (HttpRequest request, LibraryStore library) =>
            Page(request, () => library.Titles(false).Select(Title))).WithMetadata(new ListQuery());
        api.MapGet("/series", (HttpRequest request, LibraryStore library) =>
            Page(request, () => library.Titles(true).Select(Title))).WithMetadata(new ListQuery());
        api.MapGet("/movies/{id:long}", Movie);
        api.MapGet("/series/{id:long}", Series);
        api.MapGet("/series/{id:long}/seasons/{season:int}", Season);
        api.MapGet("/variants/{id:long}", Variant);
        api.MapGet("/continue", (HttpRequest request, LibraryStore library) =>
            Page(request, () => library.ContinueWatching().Select(item => item with
            {
                Name = Name(item.Name),
                Poster = Image(item.Poster)
            }))).WithMetadata(new ListQuery());
        api.MapGet("/search", Search).WithMetadata(new ListQuery());
        MapImages(api.MapGroup("/images"));
    }

    internal static void MapImages(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/posters/{id:long}/{key}", (long id, string key, LibraryStore library) =>
            library.MoviePoster(id, key) is { } bytes ? Results.Bytes(bytes, "image/jpeg") : Results.NotFound());
        endpoints.MapGet("/artwork/{id:long}/{role}/{season:int}/{episode:long}/{key}",
            (long id, string role, int season, long episode, string key, LibraryStore library, ScanQueue scans) =>
                library.Artwork(id, role, season, episode, key, scans.Changed) is { } image ?
                    Results.Bytes(image.Bytes, image.Mime) : Results.NotFound());
    }

    // Параметры разрешены только на четырёх списках. До разбора каталога
    // отклоняем неизвестные, повторные или выходящие за диапазон значения.
    private static IResult Page(HttpRequest request, Func<IEnumerable<object>> read, bool search = false)
    {
        var offset = 0;
        var limit = 50;
        foreach (var (key, values) in request.Query)
        {
            if (values.Count != 1)
                return Results.BadRequest();
            if (search && key == "q")
                continue;
            if (!int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return Results.BadRequest();
            if (key == "offset")
                offset = number;
            else if (key == "limit" && number is >= 1 and <= 100)
                limit = number;
            else
                return Results.BadRequest();
        }
        var items = read().Skip(offset).Take(limit + 1).ToList();
        var more = items.Count > limit;
        if (more)
            items.RemoveAt(limit);
        return Results.Ok(new { items, more });
    }

    private static string? Image(string? url) => string.IsNullOrEmpty(url) ? null : "/api/v1/images" + url;

    // Имена могут прийти из тегов контейнера, тексты — из внешних снимков.
    private static string? Text(string? value) =>
        value != null && !value.Contains('\\') && !value.Contains(":/") && !value.Contains("//") ? value : null;

    private static string Name(string value) => Text(value) ?? "Без названия";

    private static object Title(CatalogTitle title) => new
    {
        title.Id,
        name = Name(title.Name),
        alternate = Text(title.Alternate),
        title.Year,
        poster = Image(title.PosterUrl),
        variantCount = title.Variants,
        seasonCount = title.Seasons,
        episodeCount = title.Episodes
    };

    private static object Card(CatalogTitle title) => new
    {
        title = Title(title),
        backdrop = Image(title.Backdrop),
        logo = Image(title.Logo)
    };

    private static IEnumerable<object> Variants(IEnumerable<CatalogSource> sources) =>
        sources.DistinctBy(s => s.Variant).Select(s => new
        {
            variantId = s.Variant,
            s.SourceId,
            directoryId = s.Directory,
            entryId = s.Entry.Id,
            name = s.Entry.RelativePath.Length == 0 ? s.Root : s.Entry.Name,
            kind = Kind(s.Entry.Kind),
            edition = Text(s.Edition),
            s.DiscNumber,
            s.Playlist,
            sizeBytes = s.Entry.Size,
            durationMs = (s.Duration + 22) / 45 ?? s.Entry.Video?.DurationMs,
            quality = s.Entry.Video?.Quality,
            preliminary = s.Entry.Issue == ProbeIssue.Waiting,
            s.Entry.Progress
        });

    private static IResult Movie(long id, LibraryStore library)
    {
        if (library.Card(false, id) is not { } card)
            return Results.NotFound();
        return Results.Ok(new
        {
            card = Card(card.Title),
            variants = Variants(card.Sources.Where(s => !s.Extra)),
            extras = Variants(card.Sources.Where(s => s.Extra))
        });
    }

    private static object SeasonInfo(CatalogCard card, int number)
    {
        var text = card.Seasons.GetValueOrDefault(number);
        return new
        {
            number,
            name = Text(text?.Name),
            year = text?.StartYear,
            poster = Image(text?.Poster),
            episodeCount = card.Sources.Where(s => s.Season == number).Select(s => s.EpisodeId).Distinct().Count()
        };
    }

    private static IResult Series(long id, LibraryStore library)
    {
        if (library.Card(true, id) is not { } card)
            return Results.NotFound();
        return Results.Ok(new
        {
            card = Card(card.Title),
            seasons = card.SeasonNumbers().Select(n => SeasonInfo(card, n)),
            extras = Variants(card.Sources.Where(s => s.Extra))
        });
    }

    private static IResult Season(long id, int season, LibraryStore library)
    {
        if (library.Card(true, id) is not { } card || !card.SeasonNumbers().Contains(season))
            return Results.NotFound();
        var sources = card.Sources.Where(s => s.Season == season).ToArray();
        var blocks = card.BlockStarts(season);
        long Block(long episode) => blocks.GetValueOrDefault(episode, episode);
        var progress = SeasonProgress.From(sources.Select(s =>
            new EpisodePoint(s.EpisodeId!.Value, s.Episode!.Value, s.Entry.Progress)));
        return Results.Ok(new
        {
            seriesId = id,
            season = SeasonInfo(card, season),
            focusEpisodeId = Block(progress.FocusEpisodeId),
            episodes = sources.GroupBy(s => Block(s.EpisodeId!.Value)).Select(group =>
            {
                var item = group.First(s => s.EpisodeId == group.Key);
                return new
                {
                    id = group.Key,
                    members = group.DistinctBy(s => s.EpisodeId).Select(s => new { id = s.EpisodeId, number = s.Episode }),
                    name = Text(item.EpisodeName),
                    still = Image(item.Still),
                    variants = Variants(group)
                };
            })
        });
    }

    private static IResult Variant(long id, LibraryStore library)
    {
        if (library.ClientVariant(id) is not { } file)
            return Results.NotFound();
        var entry = file.Entry;
        return Results.Ok(new
        {
            file.SourceId,
            file.DirectoryId,
            entry.Id,
            file.Name,
            kind = Kind(entry.Kind),
            entry.VariantId,
            sizeBytes = entry.Size,
            file.DurationMs,
            file.Playlist,
            entry.Progress,
            analysis = Analysis(entry),
            titleId = file.Target?.TitleId,
            category = file.Target?.Category,
            season = file.Target?.Season,
            episodeId = file.Target?.EpisodeId
        });
    }

    private static IResult Search(HttpRequest request, LibraryStore library)
    {
        if (request.Query["q"] is not [string query] || query.Length is > 512 || string.IsNullOrWhiteSpace(query))
            return Results.BadRequest();
        return Page(request, () => Hits(library.Search(query)), search: true);
    }

    private static IEnumerable<object> Hits(LibraryMatches matches)
    {
        foreach (var hit in matches.Titles)
            yield return new
            {
                kind = hit.Series ? "series" : "movie",
                titleId = hit.Title.Id,
                name = Name(hit.Title.Name),
                hit.Title.Year,
                matchedName = Text(hit.MatchedName)
            };
        foreach (var hit in matches.Episodes)
            yield return new
            {
                kind = "episode",
                titleId = hit.Show.Id,
                name = Name(hit.Show.Name),
                hit.Season,
                hit.SeasonYear,
                hit.Number,
                hit.EpisodeId,
                episodeName = Text(hit.Name),
                variantId = hit.Variant
            };
        foreach (var hit in matches.Files)
            yield return new
            {
                kind = Kind(hit.Kind),
                hit.Name,
                sourceId = hit.Source,
                directoryId = hit.Directory,
                entryId = hit.Entry,
                variantId = hit.Variant
            };
    }
}
