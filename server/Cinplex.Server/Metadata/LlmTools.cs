using System.Text.Json;
using static Cinplex.Server.Metadata.MovieLookup;

namespace Cinplex.Server.Metadata;

internal sealed record LlmCandidate(string Id, string? Name, string? Original, int? Year, int? Minutes,
    int[]? Seasons, string? Language);

// Единственная точка доступа модели к TMDB. Маршрут, авторизацию, срок
// хранения и квоту контролирует тот же клиент, что и при обычном поиске.
internal sealed class LlmTools(Func<string, Task<MovieResponse>> read)
{
    private readonly Dictionary<(bool Tv, string Id), LlmCandidate> known = [];
    internal LlmCandidate? Find(bool tv, string id) => known.GetValueOrDefault((tv, id));

    internal static List<object> Definitions(bool chat)
    {
        var tools = new List<object>();
        var id = new { type = "string", description = "Положительный числовой ID TMDB в виде строки." };
        var search = new
        {
            query = new { type = "string", description = "Только название произведения." },
            year = new { type = new[] { "integer", "null" }, description = "Год премьеры или null для всех лет." },
            page = new { type = "integer", description = "Номер страницы от 1 до 5. Начни с 1." }
        };
        Add("search_movies", "Найти фильмы в TMDB по названию.", search);
        Add("search_series", "Найти сериалы в TMDB по названию и при необходимости году старта.", search);
        Add("get_movie", "Проверить фильм в TMDB по ID, получить длительность, переводы, страны, режиссёров и актёров.", new { id });
        Add("get_series", "Проверить сериал в TMDB по ID, получить сезоны, переводы, страны, создателей и актёров.", new { id });
        Add("get_season", "Сверить названия и даты серий сезона известного сериала TMDB.",
            new { id, season = new { type = "integer", description = "Номер сезона, 0 для спецвыпусков." } });
        return tools;

        void Add(string name, string description, object properties)
        {
            var required = JsonSerializer.SerializeToElement(properties).EnumerateObject().Select(p => p.Name).ToArray();
            var parameters = new { type = "object", properties, required, additionalProperties = false };
            tools.Add(chat ? new { type = "function", function = new { name, description, parameters } }
                : new { type = "function", name, description, parameters, strict = true });
        }
    }

    private static string? Text(JsonElement data, string key) =>
        Field(data, key, 200) is { } text && LlmLookup.Safe(text) ? text : null;

    private static IEnumerable<JsonElement> Rows(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray() : [];

    internal LlmCandidate? Register(bool tv, JsonElement data)
    {
        var id = Field(data, "id");
        var name = Text(data, tv ? "name" : "title");
        var original = Text(data, tv ? "original_name" : "original_title");
        if (!TmdbLookup.IsId(id) || name == null && original == null ||
            data.TryGetProperty(tv ? "release_date" : "first_air_date", out _))
            return null;
        var year = SeasonLookup.Date(Field(data, tv ? "first_air_date" : "release_date"))?.Year;
        var seasons = tv ? Rows(data, "seasons").Select(s => SeasonLookup.Number(s, "season_number"))
            .Where(n => n >= 0).Take(64).ToArray() : null;
        var item = new LlmCandidate(id!, name, original, year, Runtime(data, "runtime"),
            seasons is { Length: > 0 } ? seasons : null, Text(data, "original_language"));
        known.TryAdd((tv, id!), item);
        return item;
    }

    private sealed record Arguments(string? Id = null, string? Query = null, int? Year = null, int Page = 1, int Season = 0);
    private static Arguments? Parse(LlmCall call)
    {
        try
        {
            using var json = JsonDocument.Parse(call.Arguments, LlmProtocol.Options);
            var obj = json.RootElement;
            var count = obj.EnumerateObject().Count();
            if (call.Name is "search_movies" or "search_series")
            {
                var query = obj.GetProperty("query").GetString();
                int? year = obj.TryGetProperty("year", out var y) && y.ValueKind != JsonValueKind.Null ? y.GetInt32() : null;
                var page = obj.TryGetProperty("page", out var p) ? p.GetInt32() : 1;
                if (obj.EnumerateObject().Any(f => f.Name is not ("query" or "year" or "page")) ||
                    !LlmLookup.Safe(query) || page is < 1 or > 5 || year is < 1888 || year > DateTime.UtcNow.Year + 1)
                    return null;
                return new(Query: query, Year: year, Page: page);
            }
            var id = obj.GetProperty("id").GetString();
            if (!TmdbLookup.IsId(id))
                return null;
            if (call.Name is "get_movie" or "get_series" && count == 1)
                return new(id);
            if (call.Name == "get_season" && count == 2 && obj.GetProperty("season").GetInt32() is >= 0 and <= 9999 and var season)
                return new(id, Season: season);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { }
        return null;
    }

    internal async Task<string> ExecuteAsync(LlmCall call)
    {
        const string invalid = """{"error":"invalid_arguments"}""";
        const string missing = """{"error":"not_found"}""";
        var args = Parse(call);
        if (args == null)
            return invalid;
        var tv = call.Name is "search_series" or "get_series" or "get_season";
        var kind = tv ? "tv" : "movie";
        if (args.Query != null)
        {
            var filter = tv ? "first_air_date_year" : "primary_release_year";
            var path = $"3/search/{kind}?query={Uri.EscapeDataString(args.Query)}" +
                (args.Year == null ? "" : $"&{filter}={args.Year}") + "&language=ru-RU" +
                (args.Page == 1 ? "" : $"&page={args.Page}");
            var result = (await read(path)).Data;
            if (result.ValueKind != JsonValueKind.Object)
                return missing;
            return LlmLookup.Serialize(new
            {
                args.Page,
                totalPages = SeasonLookup.Number(result, "total_pages"),
                results = Rows(result, "results").Take(20).Select(row => Register(tv, row)).OfType<LlmCandidate>().ToArray()
            });
        }

        if (call.Name == "get_season")
        {
            if (Find(true, args.Id!) == null)
                return invalid;
            var season = (await read($"3/tv/{args.Id}/season/{args.Season}?language=ru-RU")).Data;
            if (SeasonLookup.Number(season, "season_number") != args.Season)
                return missing;
            var episodes = Rows(season, "episodes").Where(e => Field(e, "show_id") is not { } show || show == args.Id)
                .Take(100).Select(e => new
                {
                    number = SeasonLookup.Number(e, "episode_number"),
                    name = Text(e, "name"),
                    date = SeasonLookup.Date(Field(e, "air_date"))
                });
            return LlmLookup.Serialize(new { args.Id, args.Season, episodes });
        }

        var fields = tv ? "external_ids,alternative_titles,credits" : "external_ids,alternative_titles,credits,release_dates";
        var data = (await read($"3/{kind}/{args.Id}?language=ru-RU&append_to_response={fields}")).Data;
        if (Field(data, "id") != args.Id || Register(tv, data) is not { } details)
            return missing;
        data.TryGetProperty("external_ids", out var external);
        data.TryGetProperty("credits", out var credits);
        data.TryGetProperty("alternative_titles", out var alt);
        data.TryGetProperty("release_dates", out var dates);
        var creators = tv ? Rows(data, "created_by") : Rows(credits, "crew").Where(p => Field(p, "job") == "Director");
        return LlmLookup.Serialize(new
        {
            details,
            imdb = Field(external, "imdb_id") ?? Field(data, "imdb_id"),
            countries = Rows(data, "production_countries").Select(p => Text(p, "iso_3166_1")).Take(10),
            genres = Rows(data, "genres").Select(p => Text(p, "name")).Take(10),
            creators = creators.Select(p => Text(p, "name")).Take(5),
            cast = Rows(credits, "cast").Select(p => Text(p, "name")).Take(8),
            aliases = Rows(alt, tv ? "results" : "titles").Select(p => Text(p, "title")).OfType<string>().Distinct().Take(15),
            versions = Rows(dates, "results").SelectMany(c => Rows(c, "release_dates")
                .Where(r => Text(r, "note") != null).Select(r => new { country = Text(c, "iso_3166_1"), note = Text(r, "note") })).Take(12)
        });
    }
}
