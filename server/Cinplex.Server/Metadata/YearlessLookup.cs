using System.Globalization;
using System.Text.Json;
using static Cinplex.Server.Metadata.MovieLookup;

namespace Cinplex.Server.Metadata;

// Сначала устанавливаем единственность по полным именам. Хронометраж
// проверяем только после этого: другая версия ремейка может быть длиннее.
internal static class YearlessLookup
{
    internal const long MinimumMs = 30 * 60_000L;

    internal static async Task<MetadataResult> FindAsync(string provider, MetadataRequest request,
        Func<string, Task<MovieResponse>> get)
    {
        var title = request.Title;
        var tm = provider == TmdbLookup.Source;
        var pk = provider == PK;
        var space = tm ? TmdbLookup.Source : KpId;
        if (title.Kind != "Movie" || title.Year != null || title.DurationMs is not >= MinimumMs ||
            request.Translation != null || !SafeName(title.Name) || !title.Name.Any(char.IsLetter) ||
            title.Alternate != null && !SafeName(title.Alternate))
            return new NoMatch(Rejection.Incomplete);
        var names = new[] { title.Name, title.Alternate }.OfType<string>().DistinctBy(Key).ToArray();
        var nameKeys = names.Select(Key).ToHashSet();
        var hints = title.Hints;
        string? Hint(string key) => hints.FirstOrDefault(h => h.Provider == key)?.Value;
        var id = request.KnownId?.Value ?? Hint(space) ?? (tm ? request.Tmdb : null);
        var imdb = request.Imdb ?? Hint("imdb");
        var expectedTm = request.Tmdb ?? Hint(TmdbLookup.Source);
        var conflict = new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
        var incomplete = new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.IncompleteSearch);
        var ambiguous = new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
        if (request.KnownId != null && request.KnownId.Namespace != space ||
            id != null && !TmdbLookup.IsId(id) || imdb != null && !TmdbLookup.IsImdb(imdb) ||
            expectedTm != null && !TmdbLookup.IsId(expectedTm) ||
            hints.Any(h => h.Provider == space && h.Value != id || h.Provider == "imdb" && h.Value != imdb ||
                h.Provider == TmdbLookup.Source && h.Value != expectedTm))
            return conflict;
        // Не игнорируем подсказку, если этот каталог не может её проверить.
        if (provider == KU && expectedTm != null && id == null && imdb == null ||
            hints.Any(h => h.Provider != "imdb" && h.Provider != space && !(pk && h.Provider == TmdbLookup.Source)))
            return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.ExternalId);

        var ids = new HashSet<string>();
        var byId = id != null || imdb != null || pk && expectedTm != null;
        var wide = pk && !byId && (request.ConfirmFilm || request.CanCheckTypes);
        var exact = new List<Candidate>();
        var filtered = new List<Candidate>();
        var paged = false;
        if (id != null)
            ids.Add(id);
        else if (tm && imdb != null)
        {
            var found = (await get($"3/find/{imdb}?external_source=imdb_id&language=ru-RU")).Data;
            foreach (var row in found.GetProperty("movie_results").EnumerateArray())
                ids.Add(Field(row, "id") ?? throw new JsonException());
        }
        else
        {
            foreach (var name in names)
            {
                var query = Uri.EscapeDataString(name);
                var path = (provider, imdb, expectedTm) switch
                {
                    (TmdbLookup.Source, _, _) => $"3/search/movie?query={query}&language=ru-RU",
                    (PK, not null, _) => $"movie?externalId.imdb={imdb}",
                    (PK, _, not null) => $"movie?externalId.tmdb={expectedTm}&isSeries=false",
                    (PK, _, _) => $"movie/search?query={query}&limit={(wide ? 250 : 50)}",
                    (KU, not null, _) => $"films?imdbId={imdb}",
                    _ => $"films?keyword={query}&type=FILM"
                };
                var page = (await get(path)).Data;
                var rows = page.GetProperty(tm ? "results" : pk ? "docs" : "items");
                var count = rows.GetArrayLength();
                if (wide)
                {
                    // При широком поиске PK сохраняем всех точных тёзок, в том
                    // числе со второй страницы. Не подсказываем KU выбранный ID.
                    var candidates = await ReadPrimaryAsync(path, page, get, ReadCompetitor, c => c.Id);
                    if (candidates == null)
                        return incomplete;
                    paged |= candidates.Length > count;
                    foreach (var candidate in candidates)
                    {
                        if (candidate.Movie == false)
                            continue;
                        ids.Add(candidate.Id.ToString(CultureInfo.InvariantCulture));
                        if (candidate.Names.Any(n => nameKeys.Contains(Key(n))))
                            exact.Add(candidate);
                    }
                    continue;
                }
                if (request.FilmTypes != null && (!int.TryParse(Field(page, "total"), out var size) || size != count))
                    return incomplete;
                if (tm ? page.GetProperty("total_pages").GetInt32() > 1 ||
                    int.TryParse(Field(page, "total_results"), out var total) && total > count :
                    HasMore(page, count) || count >= (pk ? 50 : 20) && Field(page, "total") == null)
                    return incomplete;
                foreach (var row in rows.EnumerateArray())
                {
                    if (!tm)
                    {
                        var candidate = Read(row, pk);
                        if (request.FilmTypes != null && candidate.Movie != true)
                            return incomplete;
                        if (request.FilmTypes != null)
                            filtered.Add(candidate);
                        if (candidate.Movie == false)
                            continue;
                    }
                    ids.Add(Field(row, tm || pk ? "id" : "kinopoiskId") ?? throw new JsonException());
                }
                if (byId)
                    break;
            }
        }

        var exactIds = exact.Select(c => c.Id).Distinct().ToArray();
        if (wide && (paged || ids.Count > 3 || !request.CanCheckTypes && exactIds.Length > 1))
        {
            if (exactIds.Length > 3)
                return ambiguous;
            if (request.CanCheckTypes)
                return new CheckFilmTypes(exact.ToArray());
            // Без проверки типа в KU нельзя отбрасывать тёзку по году,
            // нулевым минутам или отсутствию IMDb. Проверяем детали
            // единственного точного кандидата из полной выдачи PK.
            if (exact.Count == 0)
                return incomplete;
            if (exactIds.Length != 1)
                return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.Confirmation);
            ids.Clear();
            ids.Add(exact[0].Id.ToString(CultureInfo.InvariantCulture));
        }
        if (ids.Count == 0)
            return new NoMatch(Issue: MatchIssue.EmptySearch);
        if (byId && ids.Count != 1)
            return ambiguous;
        if (ids.Count > 3)
            return incomplete;

        Candidate? winner = null;
        MovieResponse? details = null;
        var originalMatched = false;
        foreach (var number in ids)
        {
            if (!TmdbLookup.IsId(number))
                throw new JsonException();
            var response = await get(tm
                ? $"3/movie/{number}?language=ru-RU&append_to_response=external_ids,alternative_titles,translations"
                : (pk ? "movie/" : "films/") + number);
            if (response.Unchanged != null)
                return response.Unchanged;
            var data = response.Data;
            Candidate film;
            if (tm)
            {
                if (Field(data, "id") != number || data.TryGetProperty("first_air_date", out _) ||
                    !data.TryGetProperty("title", out _) || !data.TryGetProperty("release_date", out _))
                    return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Type);
                data.TryGetProperty("external_ids", out var external);
                var other = Field(external, "imdb_id");
                var actual = Field(data, "imdb_id") ?? other;
                if (other != null && actual != other)
                    return conflict;
                film = TmdbLookup.Read(data, number, actual);
            }
            else
                film = Read(data, pk);
            if (film.Id.ToString(CultureInfo.InvariantCulture) != number)
                return conflict;
            if (film.Movie != true)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Type);
            if (filtered.Concat(exact).Any(c => c.Id == film.Id &&
                (Disagrees(c, film) || c.Tmdb != null && c.Tmdb != film.Tmdb)))
                return conflict;

            var keys = film.Names.Select(Key).ToHashSet();
            if (!nameKeys.Overlaps(keys))
            {
                if (byId || film.Original == null)
                    return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Name);
                continue;
            }
            if (!nameKeys.IsSubsetOf(keys))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.SecondName);
            if (winner != null)
                return ambiguous;
            if (film.Year is not >= 1888 || film.Year > DateTime.UtcNow.Year + 1 || film.Original == null)
                return incomplete;
            if (film.Imdb != null && !TmdbLookup.IsImdb(film.Imdb) ||
                imdb != null && film.Imdb != imdb ||
                (tm || pk) && expectedTm != null && film.Tmdb != expectedTm ||
                request.Previous is { } previous && (previous.Year != film.Year ||
                    previous.OriginalName != null && Key(previous.OriginalName) != Key(film.Original)))
                return conflict;
            originalMatched = nameKeys.Contains(Key(film.Original));
            winner = film;
            details = response;
        }
        if (winner == null || details == null)
            return new NoMatch(Issue: MatchIssue.Name);

        if (request.FilmTypes is { } check)
        {
            var failure = await CheckPrimaryAsync(check.Matches, winner, ids, get);
            if (failure != null)
                return failure;
            // У KU нет TMDB ID. Сверяем доступный ID из той же записи PK
            // с TMDB в ConfirmAsync, как при обычном подтверждении через PK.
            winner = winner with { Tmdb = check.Matches.FirstOrDefault(c => c.Id == winner.Id && c.Tmdb != null)?.Tmdb };
        }

        // Содержимое XML проверяем локально. Оно не попадает в URL и не
        // устраняет конкурента, обнаруженного при поиске по имени папки.
        if (title.DiscNames is { Length: > 0 } labels)
        {
            var aliases = winner.Names.Select(Key).ToHashSet();
            if (!labels.Any(label => aliases.Contains(Key(label))))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.SecondName);
            originalMatched |= labels.Any(label => Key(label) == Key(winner.Original!));
        }

        var minutes = Field(details.Data, tm ? "runtime" : pk ? "movieLength" : "filmLength");
        if (!int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length <= 0)
            return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.Duration);
        var delta = Math.Abs(title.DurationMs.Value - length * 60_000L);
        if (delta > 120_000 && (delta > 360_000 || delta > title.DurationMs.Value / 20))
            return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Duration);
        var backdrop = pk && details.Data.TryGetProperty("backdrop", out var image)
            ? Backdrops(Field(image, "url")).LastOrDefault() : null;
        var match = new MatchedTitle(new(space, winner.Id.ToString(CultureInfo.InvariantCulture)),
            Russian(winner.Name) ? winner.Name : null, winner.Original, winner.Year,
            ExpiresUtc: details.ExpiresUtc,
            ETag: details.ETag, LastModifiedUtc: details.LastModified, Imdb: winner.Imdb, Backdrop: backdrop,
            Tmdb: TmdbLookup.IsId(winner.Tmdb) ? winner.Tmdb : null)
        {
            Pictures = space == TmdbLookup.Source ? null : ArtworkLinks.Kinopoisk(details.Data, pk),
            Aliases = winner.SearchAliases
        };
        // Полная выдача уже проверена на тёзок, а длительность — на пределы
        // 6 минут и 5%. Для точного оригинала TMDB с IMDb этого достаточно.
        if (byId || originalMatched && (delta <= 120_000 || tm && match.Imdb != null))
            return match;
        return match.Imdb == null ? new NoMatch(Rejection.Incomplete, Issue: MatchIssue.Confirmation)
            : new NeedsConfirmation(match);
    }

    // У неизвестного типа может оказаться одноимённый фильм. Исключаем
    // из проверки только явно сериальные записи.
    private static Candidate ReadCompetitor(JsonElement row)
    {
        var hit = Read(row, true);
        return hit.Movie != false || Field(row, "type") is "tv-series" or "animated-series" ||
            row.TryGetProperty("isSeries", out var flag) && flag.ValueKind == JsonValueKind.True
            ? hit : hit with { Movie = null };
    }

    // Следующая страница допустима только при известном размере выдачи. Если
    // между запросами список изменился, одной первой страницы недостаточно.
    internal static async Task<T[]?> ReadPrimaryAsync<T>(string path, JsonElement first,
        Func<string, Task<MovieResponse>> get, Func<JsonElement, T> read, Func<T, long> id, int maxPages = 2)
    {
        var rows = first.GetProperty("docs").EnumerateArray().Select(read).ToList();
        var count = rows.Count;
        var hasTotal = int.TryParse(Field(first, "total"), out var total);
        if (Field(first, "page") is not (null or "1") || count > 250 ||
            !hasTotal && (count > 3 || Field(first, "total") != null))
            return null;
        if (HasMore(first, count))
        {
            if (!hasTotal || total <= count || total > maxPages * 250 || count == 0)
                return null;
            var pages = Field(first, "pages") ?? "2";
            if (!int.TryParse(pages, out var last) || last < 2 || last > maxPages)
                return null;
            for (var i = 2; i <= last; i++)
            {
                var number = i.ToString(CultureInfo.InvariantCulture);
                var page = (await get(path + "&page=" + number)).Data;
                if (Field(page, "total") != Field(first, "total") || (Field(page, "page") ?? number) != number ||
                    (Field(page, "pages") ?? pages) != pages ||
                    page.TryGetProperty("hasNext", out var next) && next.ValueKind == JsonValueKind.True && i == last)
                    return null;
                var more = page.GetProperty("docs");
                if (more.GetArrayLength() is 0 or > 250)
                    return null;
                rows.AddRange(more.EnumerateArray().Select(read));
            }
        }
        if (hasTotal && total != rows.Count)
            return null;
        return rows.DistinctBy(id).Count() == rows.Count ? rows.ToArray() : null;
    }

    private static bool Disagrees(Candidate row, Candidate details) =>
        row.Year != null && row.Year != details.Year ||
        row.Original != null && (details.Original == null || Key(row.Original) != Key(details.Original)) ||
        row.Imdb != null && row.Imdb != details.Imdb;

    private static async Task<NoMatch?> CheckPrimaryAsync(Candidate[] matches, Candidate winner,
        HashSet<string> searched, Func<string, Task<MovieResponse>> get)
    {
        var conflict = new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
        if (matches.Length > 0 && !matches.Any(c => c.Id == winner.Id))
            return conflict;
        foreach (var group in matches.GroupBy(c => c.Id))
        {
            var number = group.Key.ToString(CultureInfo.InvariantCulture);
            var other = winner;
            if (group.Key != winner.Id)
            {
                if (!TmdbLookup.IsId(number) || searched.Contains(number))
                    return conflict;
                var data = (await get("films/" + number)).Data;
                other = Read(data, false);
                if (other.Id != group.Key)
                    return conflict;
                // Пропуск в поиске FILM, нулевая длительность и чужой год
                // не исключают ремейк. Нужен явный отдельный объект VIDEO.
                if (Field(data, "type") != "VIDEO" || other.Imdb == null || !TmdbLookup.IsImdb(other.Imdb) ||
                    data.TryGetProperty("serial", out var serial) && serial.ValueKind == JsonValueKind.True ||
                    other.Imdb == winner.Imdb || other.Year == null || other.Original == null ||
                    group.Any(c => c.Tmdb != null || c.Year == null || c.Original == null))
                    return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
            }
            if (group.Any(c => Disagrees(c, other) || c.Tmdb != null && !TmdbLookup.IsId(c.Tmdb)) ||
                group.Select(c => c.Tmdb).OfType<string>().Distinct().Count() > 1)
                return conflict;
        }
        return null;
    }
}
