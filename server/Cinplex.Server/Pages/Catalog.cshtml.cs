using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Microsoft.AspNetCore.Mvc;

namespace Cinplex.Server.Pages;

public sealed class CatalogModel(ScanQueue scans, LibraryStore library) : LibraryPage
{
    internal long Revision { get; private set; }
    internal bool Series { get; private set; }
    internal string Section => Series ? "Сериалы" : "Фильмы";
    internal string Category => Series ? "series" : "movies";
    internal List<CatalogTitle> Titles { get; private set; } = [];
    internal CatalogCard? Card { get; private set; }
    internal long? Selected { get; private set; }
    internal long? Episode { get; private set; }
    internal override string? ResultAnchor => Episode is long episode ? $"episode-{episode}" :
        Card != null ? $"title-{Card.Title.Id}" : null;
    internal int[] Seasons { get; private set; } = [];
    internal Dictionary<long, string> SharedEpisodes { get; private set; } = [];
    internal int? Season { get; private set; }
    private Dictionary<long, long> BlockStarts { get; set; } = [];

    internal long? Block(CatalogSource source) =>
        source.EpisodeId is long episode ? BlockStarts.GetValueOrDefault(episode, episode) : null;
    internal Dictionary<long, ScanStatus?> Status { get; private set; } = [];
    internal bool Busy => Status.Values.Any(s => s?.Busy == true);

    public IActionResult OnGet(string category, long? id, int? season, long? variant, long? episode)
    {
        if (!ModelState.IsValid)
            return NotFound();
        Revision = scans.Revision;
        Series = category.Equals("series", StringComparison.OrdinalIgnoreCase);
        Status = scans.Sources().Where(s => s.Folder.Enabled).ToDictionary(s => s.Folder.Id, s => s.Status);
        if (!id.HasValue)
        {
            Titles = library.Titles(Series);
            return Page();
        }

        if (variant.HasValue)
            variant = library.ResolveVariant(variant.Value);
        Card = library.Card(Series, id.Value, variant);
        // После уточнения названия две карточки могут стать одной.
        // Открытый вариант остаётся тем же, даже если изменился адрес карточки.
        if (!Series && variant is long selected && Card?.Sources.Any(s => s.Variant == selected) != true
            && library.MovieForVariant(selected) is long current && current != id)
            return RedirectToPage("/Catalog", null,
                new { category = "movies", id = current, variant = selected, q = SearchTerm }, $"variant-{selected}-0");
        if (Card == null)
            return NotFound();

        Seasons = Card.SeasonNumbers();
        var chosen = Card.Sources.Where(s => s.Variant == variant)
            .OrderByDescending(s => s.EpisodeId == episode).ThenBy(s => s.Ordinal).FirstOrDefault();
        Selected = chosen?.Variant;
        if (Series)
        {
            // Ссылка из поиска при нескольких копиях выбирает серию без выбора файла.
            if (variant == null && episode.HasValue)
                chosen = Card.Sources.FirstOrDefault(s => s.EpisodeId == episode);
            Episode = chosen?.EpisodeId;
            Season = chosen?.Season
                ?? (season.HasValue && Seasons.Contains(season.Value) ? season : Seasons.First());
            var rows = Card.Sources.Where(s => s.Episode.HasValue && s.Season == Season).ToArray();
            BlockStarts = Card.BlockStarts(Season.Value);
            SharedEpisodes = rows
                .GroupBy(s => s.Variant).Where(g => g.Any(s => s.Ordinal > 0))
                .ToDictionary(g => g.Key, g => string.Join(", ", g.OrderBy(s => s.Ordinal)
                    .Select(s => s.Episode!.Value).Distinct()));
        }
        return Page();
    }

    internal static string Provider(string source) => source switch
    {
        TmdbLookup.Source => "TMDB",
        MovieLookup.PK => "ПоискКино",
        MovieLookup.KU => "Kinopoisk API Unofficial",
        _ => ""
    };

    internal static string Count(int n, string one, string few, string many)
    {
        var word = n % 100 is >= 11 and <= 14 ? many : (n % 10) switch
        {
            1 => one,
            2 or 3 or 4 => few,
            _ => many
        };
        return $"{n} {word}";
    }
}
