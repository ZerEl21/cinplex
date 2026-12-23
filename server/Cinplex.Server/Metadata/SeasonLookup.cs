using System.Globalization;
using System.Text.Json;
using static Cinplex.Server.Metadata.MovieLookup;

namespace Cinplex.Server.Metadata;

internal sealed record SeriesInfo(int[] Seasons, string[] Groups, string Basis);
internal sealed record SeriesRequest(EpisodeFile[] Files, SeriesInfo? Info = null,
    int Season = -1, SeasonSnapshot? Cached = null, bool Verify = false, bool NamesOnly = false,
    ExternalId? KpId = null);
internal sealed record SeasonTranslation(string Source, long Revision, ExternalId Id,
    SeasonSnapshot[] Seasons, DateTime Until, long? PrimaryRevision = null) : MetadataResult;
internal sealed record MatchedSeries(MatchedTitle Title, SeriesInfo Info, SeasonSnapshot[] Seasons,
    string? Verifier = null, long? Revision = null, long? PrimaryRevision = null,
    MatchedSeries? Confirmation = null) : MetadataResult;
internal sealed record SeasonResult(SeasonSnapshot[] Seasons) : MetadataResult;

internal static class SeasonLookup
{
    internal static DateOnly? Date(string? value) =>
        value?.Length >= 10 && (value.Length == 10 || value[10] == 'T') &&
        DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

    internal static int Number(JsonElement row, string key) =>
        int.TryParse(Field(row, key), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;

    internal static string? Ru(string? value) => Russian(value) ? value : null;

    internal static string[] Groups(JsonElement data)
    {
        if (!data.TryGetProperty("episode_groups", out var groups) || !groups.TryGetProperty("results", out var rows))
            return [];
        return rows.EnumerateArray().Select(row => Field(row, "id"))
            .Select(id => id is { Length: > 0 and <= 64 } && id.All(char.IsAsciiHexDigit) ? id : throw new JsonException())
            .Distinct().Order().ToArray();
    }

    internal static async Task<MetadataResult> FetchAsync(string source, string id, SeriesRequest request,
        Func<string, Task<MovieResponse>> get)
    {
        if (!TmdbLookup.IsId(id) || request.Season < 0)
            return new NoMatch(Rejection.Conflict);
        if (source == TmdbLookup.Source)
            return await TmdbAsync(id, request, get);
        var pk = source == PK;
        var response = await get(pk ? $"season?movieId={id}&number={request.Season}&limit=1" : $"films/{id}/seasons");
        var data = response.Data;
        var rows = data.GetProperty(pk ? "docs" : "items");
        if (HasMore(data, rows.GetArrayLength()) || pk && Field(data, "next") != null)
            return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.Season);
        var snapshots = new List<SeasonSnapshot>();
        foreach (var row in rows.EnumerateArray())
        {
            var number = Number(row, "number");
            if (number < 0 || pk && (number != request.Season || Field(row, "movieId") != id) ||
                snapshots.Any(s => s.Number == number))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Season);
            var episodes = new List<RemoteEpisode>();
            foreach (var item in row.GetProperty("episodes").EnumerateArray())
            {
                var n = Number(item, pk ? "number" : "episodeNumber");
                if (n <= 0)
                    continue;
                if (!pk && Number(item, "seasonNumber") != number)
                    return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Season);
                var name = Field(item, pk ? "name" : "nameRu");
                var original = Field(item, pk ? "enName" : "nameEn");
                episodes.Add(new(n, number, n, null, EpisodeMatcher.Meaningful(name),
                    Date(Field(item, pk ? "airDate" : "releaseDate")), EpisodeMatcher.Meaningful(original),
                    EpisodeMatcher.Block(name, n) ?? EpisodeMatcher.Block(original, n),
                    pk ? ArtworkLinks.Nested(item, "still") : null));
            }
            snapshots.Add(new(number, Ru(Field(row, "name")),
                [new(EpisodeMatcher.Standard, episodes.ToArray())], response.ExpiresUtc,
                PremiereYear: Date(Field(row, pk ? "airDate" : "releaseDate"))?.Year,
                Posters: pk && ArtworkLinks.Nested(row, "poster") is { } poster ? [new(ArtworkRole.Season, poster)] : []));
        }
        return new SeasonResult(snapshots.ToArray());
    }

    private static async Task<MetadataResult> TmdbAsync(string id, SeriesRequest request,
        Func<string, Task<MovieResponse>> get)
    {
        var number = request.Season;
        var files = request.Files.Where(f => f.Season == number).ToArray();
        var groups = request.Info!.Groups;
        var orders = new List<EpisodeOrder>();
        SeasonSnapshot snapshot;
        if (request.Cached is { } cached)
            snapshot = cached;
        else if (request.Info.Seasons.Contains(number) || groups.Length == 0)
        {
            var response = await get($"3/tv/{id}/season/{number}?language=ru-RU&append_to_response=images&include_image_language=ru,null,en");
            var data = response.Data;
            if (Number(data, "season_number") != number)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Season);
            var episodes = ReadEpisodes(data, id, number, false);
            data.TryGetProperty("images", out var pictures);
            var posters = ArtworkLinks.Gallery(pictures, null, season: true);
            if (posters.Length == 0 && ArtworkLinks.Tmdb(Field(data, "poster_path")) is { } poster)
                posters = [new(ArtworkRole.Season, poster)];
            snapshot = new(number, Ru(Field(data, "name")),
                [new(EpisodeMatcher.Standard, episodes)], response.ExpiresUtc,
                PremiereYear: Date(Field(data, "air_date"))?.Year, Posters: posters);
        }
        else
            snapshot = new(number, null, [new(EpisodeMatcher.Standard, [])], DateTime.MaxValue, Posters: []);
        orders.Add(snapshot.Orders[0]);
        if (groups.Length == 0)
            return new SeasonResult([snapshot]);
        // Даже при одинаковых подписях можно доказать, что у всех порядков
        // один и тот же ID в данной позиции. Для этого нужны сами группы.
        if (groups.Length > 4)
            return snapshot.ExpiresUtc == DateTime.MaxValue ? new NoMatch(Issue: MatchIssue.Order) :
                new SeasonResult([snapshot with { IncompleteOrders = true }]);

        var english = EpisodeMatcher.HasNames(files) && files.Any(f => f.Label != null && !Russian(f.Label));
        var language = english ? "en-US" : "ru-RU";
        var until = snapshot.ExpiresUtc;
        foreach (var group in groups)
        {
            var response = await get($"3/tv/episode_group/{group}?language={language}");
            var data = response.Data;
            if (Field(data, "id") != group)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Order);
            if (response.ExpiresUtc < until)
                until = response.ExpiresUtc;
            var matching = data.GetProperty("groups").EnumerateArray().Where(g => Number(g, "order") == number).ToArray();
            if (matching.Length > 1)
                return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.Order);
            if (matching.Length == 1)
                orders.Add(new(group, ReadEpisodes(matching[0], id, number, true)));
        }
        // Позиция внутри группы и номера в исходном сезоне независимы.
        // Перевод переносится только по одному ID того же сериала.
        var episodesById = orders.SelectMany(o => o.Episodes).GroupBy(e => e.Id!).ToArray();
        if (episodesById.Any(g => g.Select(e => (e.Season, e.Number)).Distinct().Count() != 1))
            return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Order);
        var translations = episodesById.ToDictionary(g => g.Key, g => new
        {
            Name = g.Select(e => e.Name).FirstOrDefault(Russian),
            Alias = g.Select(e => e.Name).FirstOrDefault(n => n != null && !Russian(n)),
            Still = g.Select(e => e.Still).FirstOrDefault(t => t != null)
        });
        var localized = orders.Select(o => new EpisodeOrder(o.Id, o.Episodes.Select(e =>
        {
            var text = translations[e.Id!];
            return e with { Name = text.Name ?? e.Name, Alias = text.Alias, Still = text.Still };
        }).ToArray())).ToArray();
        return new SeasonResult([snapshot with { Orders = localized, ExpiresUtc = until, IncompleteOrders = false }]);
    }

    private static RemoteEpisode[] ReadEpisodes(JsonElement data, string id, int season, bool group)
    {
        var episodes = new List<RemoteEpisode>();
        var seen = new HashSet<string>();
        foreach (var row in data.GetProperty("episodes").EnumerateArray())
        {
            var episode = Field(row, "id");
            var original = Number(row, "season_number");
            var n = Number(row, "episode_number");
            var position = group ? Number(row, "order") + 1 : n;
            if (n <= 0 || position <= 0)
                continue;
            if (Field(row, "show_id") is { } show && show != id || original < 0 || !group && original != season ||
                !TmdbLookup.IsId(episode) || !seen.Add(episode!))
                throw new JsonException();
            var name = Field(row, "name");
            episodes.Add(new(position, original, n, episode, EpisodeMatcher.Meaningful(name),
                Date(Field(row, "air_date")),
                Block: group ? null : EpisodeMatcher.Block(name, position),
                Still: ArtworkLinks.Tmdb(Field(row, "still_path"))));
        }
        return episodes.ToArray();
    }
}
