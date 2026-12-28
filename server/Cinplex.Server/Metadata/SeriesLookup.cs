using System.Globalization;
using System.Text.Json;
using static Cinplex.Server.Metadata.MovieLookup;
using static Cinplex.Server.Metadata.SeasonLookup;

namespace Cinplex.Server.Metadata;

internal sealed record SeriesRivals(Candidate[] Matches) : MetadataResult;
internal sealed record NeedsSeriesConfirmation(MatchedSeries Candidate) : MetadataResult;

internal static class SeriesLookup
{
    internal static string DetailsPath(string id) =>
        $"3/tv/{id}?language=ru-RU&append_to_response=external_ids,alternative_titles,translations,episode_groups";

    private sealed record Show(Candidate Fields, bool? Series, string? Tvdb = null)
    {
        internal string Id => Fields.Id.ToString(CultureInfo.InvariantCulture);
        internal bool Has(string name) => Fields.Names.Any(n => Key(n) == Key(name));
    }

    private static Show ReadShow(JsonElement data, string source)
    {
        if (source == TmdbLookup.Source)
        {
            var id = Field(data, "id");
            if (!TmdbLookup.IsId(id))
                throw new JsonException();
            data.TryGetProperty("external_ids", out var ids);
            var aliases = new List<string>();
            if (data.TryGetProperty("alternative_titles", out var alt) && alt.TryGetProperty("results", out var titles))
                aliases.AddRange(titles.EnumerateArray().Select(t => Field(t, "title")).OfType<string>());
            var name = Field(data, "name");
            if (data.TryGetProperty("translations", out var text) && text.TryGetProperty("translations", out var rows))
                foreach (var item in rows.EnumerateArray())
                {
                    var fields = item.GetProperty("data");
                    var translated = Field(fields, "name");
                    if (translated != null)
                        aliases.Add(translated);
                    if (Field(item, "iso_639_1") != "ru")
                        continue;
                    name = Ru(name) ?? Ru(translated) ?? name;
                }
            var tv = data.TryGetProperty("first_air_date", out _) && !data.TryGetProperty("release_date", out _);
            return new(new(long.Parse(id!, CultureInfo.InvariantCulture), false, Date(Field(data, "first_air_date"))?.Year,
                name, Field(data, "original_name"), null, aliases.ToArray(), Field(ids, "imdb_id"), id),
                tv, Field(ids, "tvdb_id"));
        }
        var pk = source == PK;
        var candidate = Read(data, pk);
        var type = Field(data, "type");
        bool? serial = data.TryGetProperty(pk ? "isSeries" : "serial", out var flag) &&
            flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : null;
        bool? series = type switch
        {
            "tv-series" or "animated-series" when pk => serial != false,
            "TV_SERIES" when !pk => serial != false,
            // KU возвращает serial=false и у мини-сериала с настоящим
            // списком серий. Подтверждаем этот тип только через /seasons.
            "MINI_SERIES" when !pk => true,
            "anime" when pk => serial,
            "movie" or "cartoon" or "FILM" or "VIDEO" => false,
            _ => null
        };
        if (!pk && Number(data, "startYear") is >= 1888 and var start)
            candidate = candidate with { Year = start };
        return new(candidate, series);
    }

    internal static async Task<MetadataResult> FindAsync(string source, MetadataRequest request,
        Func<string, Task<MovieResponse>> get)
    {
        var title = request.Title;
        var series = request.Series!;
        var tm = source == TmdbLookup.Source;
        var pk = source == PK;
        var space = tm ? TmdbLookup.Source : KpId;
        if (title.Kind != "Series" || series.Files.Length == 0 || !SafeName(title.Name) ||
            title.Alternate != null && !SafeName(title.Alternate))
            return new NoMatch(Rejection.Incomplete);
        if (request.KnownId is { } known && (known.Namespace != space || !TmdbLookup.IsId(known.Value)))
            return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
        if (series.Season >= 0)
            return request.KnownId == null || series.Info == null ? new NoMatch(Rejection.Conflict) :
                await FetchAsync(source, request.KnownId.Value, series, get);

        string? Hint(string key) => title.Hints.FirstOrDefault(h => h.Provider == key)?.Value;
        var explicitId = request.KnownId?.Value ?? Hint(space);
        var imdb = Hint("imdb") ?? request.Imdb;
        var tvdb = Hint("tvdb");
        var tmdb = Hint("tmdb") ?? request.Tmdb;
        if (title.Hints.Any(h => h.Provider == "imdb" ? !TmdbLookup.IsImdb(h.Value) : !TmdbLookup.IsId(h.Value)) ||
            Hint(space) != null && Hint(space) != explicitId || request.Imdb != null && request.Imdb != imdb ||
            request.Tmdb != null && request.Tmdb != tmdb)
            return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
        if (tm && Hint(KpId) != null || !tm && (tvdb != null || !pk && Hint("tmdb") != null))
            return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.ExternalId);

        if (explicitId != null)
            return await Details(explicitId, null);
        if (tm && (imdb != null || tvdb != null))
        {
            var path = imdb != null ? $"{imdb}?external_source=imdb_id" : $"{tvdb}?external_source=tvdb_id";
            var found = (await get($"3/find/{path}&language=ru-RU")).Data.GetProperty("tv_results");
            return found.GetArrayLength() == 1 ? await Details(Field(found[0], "id")!, null) :
                new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
        }

        foreach (var name in new[] { title.Name, title.Alternate }.OfType<string>().Distinct())
        {
            var query = Uri.EscapeDataString(name);
            var path = source switch
            {
                TmdbLookup.Source => $"3/search/tv?query={query}&language=ru-RU" +
                    (title.Year == null ? "" : $"&first_air_date_year={title.Year}"),
                PK when imdb != null => "movie?externalId.imdb=" + imdb,
                PK when tmdb != null => $"movie?externalId.tmdb={tmdb}&isSeries=true",
                PK => $"movie/search?query={query}&limit=250",
                _ when imdb != null => "films?imdbId=" + imdb,
                _ => $"films?keyword={query}" + (title.Year == null ? "" : $"&yearFrom={title.Year}&yearTo={title.Year}")
            };
            var page = (await get(path)).Data;
            var rows = page.GetProperty(tm ? "results" : pk ? "docs" : "items");
            var count = rows.GetArrayLength();
            var incomplete = new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.IncompleteSearch);
            Show[]? candidates;
            if (pk && path.StartsWith("movie/search", StringComparison.Ordinal))
                candidates = await YearlessLookup.ReadPrimaryAsync(path, page, get, row => ReadShow(row, source), s => s.Fields.Id);
            else
            {
                if (tm ? Number(page, "total_pages") is < 0 or > 1 || Number(page, "total_results") > count ||
                    title.Year == null && (Number(page, "total_results") != count || count > 0 && Number(page, "total_pages") != 1) :
                    HasMore(page, count) || !pk && (count >= 20 || series.Verify) && Number(page, "total") != count)
                    return incomplete;
                candidates = rows.EnumerateArray().Select(row => ReadShow(row, source)).ToArray();
            }
            if (candidates == null)
            {
                if (!series.Verify || !pk || Number(page, "total") <= 500 || count != 250 ||
                    Field(page, "page") is not (null or "1"))
                    return incomplete;
                var partial = rows.EnumerateArray().Select(row => ReadShow(row, source)).ToArray();
                if (partial.DistinctBy(s => s.Id).Count() != count)
                    return incomplete;
                return new SeriesRivals(partial.Where(s => s.Series != false && s.Has(title.Name))
                    .Select(s => s.Fields).ToArray());
            }
            var byId = imdb != null || !tm && tmdb != null;
            var matches = candidates.Where(s => s.Series != false &&
                (title.Year == null || s.Fields.Year == null || s.Fields.Year == title.Year) &&
                (byId || s.Has(title.Name) || title.Alternate != null && s.Has(title.Alternate))).ToArray();
            if (matches.Length > 1)
                return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
            if (matches.Length == 1)
                return await Details(matches[0].Id, matches[0]);
            if (byId)
                return candidates.Length == 0 ? new NoMatch() : new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
        }
        return new NoMatch(Issue: MatchIssue.EmptySearch);

        async Task<MetadataResult> Details(string id, Show? selected)
        {
            if (!TmdbLookup.IsId(id))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
            var path = tm ? DetailsPath(id)
                : (pk ? "movie/" : "films/") + id;
            var response = await get(path);
            var data = response.Data;
            var show = ReadShow(data, source);
            var hit = show.Fields;
            var summary = selected?.Fields;
            if (show.Series != true)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Type);
            if (show.Id != id || hit.Imdb != null && !TmdbLookup.IsImdb(hit.Imdb) ||
                imdb != null && hit.Imdb != imdb || tvdb != null && show.Tvdb != tvdb ||
                tmdb != null && (hit.Tmdb != null || Hint("tmdb") != null) && hit.Tmdb != tmdb ||
                summary?.Imdb != null && summary.Imdb != hit.Imdb ||
                summary?.Tmdb != null && summary.Tmdb != hit.Tmdb ||
                summary?.Original != null && Key(summary.Original) != Key(hit.Original ?? ""))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
            if (hit.Year is null or < 1888 || hit.Year > DateTime.UtcNow.Year + 1 || title.Year != null && title.Year != hit.Year ||
                summary?.Year != null && summary.Year != hit.Year)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Year);
            if (!show.Has(title.Name) || title.Alternate != null && !show.Has(title.Alternate))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Name);

            var basis = request.RefreshLlmMatch ? "Llm" : title.Year.HasValue ? "Year" : title.Hints.Length > 0 ? "Id" :
                title.Alternate != null && Key(title.Alternate) != Key(title.Name) ? "Names" :
                series.Info?.Basis ?? "Confirm";
            var seasons = new List<SeasonSnapshot>();
            var numbers = series.Files.Select(f => f.Season).Distinct().Order().ToArray();
            var available = data.TryGetProperty(tm ? "seasons" : "seasonsInfo", out var list) &&
                list.ValueKind == JsonValueKind.Array ? list.EnumerateArray()
                    .Select(row => Number(row, tm ? "season_number" : "number")).Where(n => n >= 0).Distinct().ToArray() : [];
            var groups = tm ? Groups(data) : [];
            var info = new SeriesInfo(available, groups, basis);
            // У KU есть один ответ на весь сериал. При отсутствии сводки
            // используем его и для проверки наличия сезона, и для всех серий.
            if (!tm && (!pk || available.Length == 0))
            {
                var responseSeasons = await FetchAsync(source, id, series with { Season = numbers[0] }, get);
                if (responseSeasons is not SeasonResult batch)
                    return responseSeasons;
                seasons.AddRange(batch.Seasons);
                available = seasons.Where(s => s.Orders[0].Episodes.Length > 0).Select(s => s.Number).ToArray();
                info = info with { Seasons = available };
            }
            if (numbers.Any(n => !available.Contains(n) && (n == 0 || groups.Length == 0 ||
                !EpisodeMatcher.NeedsOrders(series.Files.Where(f => f.Season == n).ToArray()))))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Season);

            if (basis == "Confirm" && !series.Verify)
            {
                // Достаточно одного подтверждающего сезона. Приоритет у
                // проверяемых подписей. Остальные сезоны из сводки очередь
                // получает отдельно, без длинной цепочки запросов на карточку.
                var named = series.Files.GroupBy(f => f.Season).FirstOrDefault(EpisodeMatcher.HasNames);
                var original = tm && selected != null && hit.Original != null && Key(title.Name) == Key(hit.Original)
                    && hit.Imdb != null && numbers.All(available.Contains);
                var number = named?.Key ?? numbers.FirstOrDefault(n => n > 0);
                if (named != null || original && number > 0)
                {
                    var files = series.Files.Where(f => f.Season == number).ToArray();
                    var snapshot = seasons.SingleOrDefault(s => s.Number == number);
                    if (snapshot == null)
                    {
                        var details = await FetchAsync(source, id, series with { Info = info, Season = number }, get);
                        if (details is not SeasonResult batch)
                            return details;
                        seasons.AddRange(batch.Seasons);
                        snapshot = batch.Seasons.SingleOrDefault(s => s.Number == number);
                    }
                    if (snapshot != null && named != null && EpisodeMatcher.ProvesSeries(files, snapshot))
                        info = info with { Basis = "Episodes" };
                    else if (snapshot != null && original && number > 0 && EpisodeMatcher.SupportsSeries(files, snapshot))
                        info = info with { Basis = "OriginalSeason" };
                }
                if (info.Basis == "Confirm" && (!tm || hit.Original == null || hit.Imdb == null ||
                    numbers.Any(n => !available.Contains(n))))
                    return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.Confirmation);
            }
            var fields = new MatchedTitle(new(space, id), Ru(hit.Name) ?? (hit.Name?.All(char.IsDigit) == true ? hit.Name : null),
                hit.Original, hit.Year, ExpiresUtc: response.ExpiresUtc, Imdb: hit.Imdb,
                Tmdb: TmdbLookup.IsId(hit.Tmdb) ? hit.Tmdb : null)
            { Pictures = tm ? null : ArtworkLinks.Kinopoisk(data, pk), Aliases = hit.SearchAliases };
            var match = new MatchedSeries(fields, info, seasons.ToArray());
            return info.Basis == "Confirm" && !series.Verify ? new NeedsSeriesConfirmation(match) : match;
        }
    }
}
