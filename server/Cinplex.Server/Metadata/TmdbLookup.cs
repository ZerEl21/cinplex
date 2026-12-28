using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Cinplex.Server.Metadata.MovieLookup;

namespace Cinplex.Server.Metadata;

internal static class TmdbLookup
{
    internal const string Source = "tmdb";
    internal static string DetailsPath(string id) =>
        $"3/movie/{id}?language=ru-RU&append_to_response=external_ids,alternative_titles,translations";
    internal static bool IsId(string? value) => value != null && Regex.IsMatch(value, @"\A[1-9][0-9]{0,11}\z");
    internal static bool IsImdb(string value) => Regex.IsMatch(value, @"\Att[0-9]{7,12}\z");

    internal static int? Year(JsonElement data) =>
        DateOnly.TryParseExact(Field(data, "release_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date.Year : null;

    internal static async Task<MetadataResult> FindAsync(MetadataRequest request, Func<string, Task<MovieResponse>> get)
    {
        var title = request.Title;
        if (title.FallbackNames != null)
            return await FindByNamesAsync(Source, request, get);
        if (title.Year == null)
            return await YearlessLookup.FindAsync(Source, request, get);
        if (title.Kind != "Movie" || string.IsNullOrWhiteSpace(title.Name) ||
            !SafeName(title.Name) || title.Alternate != null && !SafeName(title.Alternate))
            return new NoMatch(Rejection.Incomplete);
        var translation = request.Translation;
        string? Hint(string name) => title.Hints.FirstOrDefault(h => h.Provider == name)?.Value;
        var id = request.KnownId?.Value ?? request.Tmdb ?? Hint(Source) ?? translation?.Tmdb;
        var imdb = request.Imdb ?? Hint("imdb") ?? translation?.Imdb;
        if (translation != null && translation.Tmdb == null)
            return new NoMatch(Rejection.Incomplete);
        if (request.KnownId != null && request.KnownId.Namespace != Source || request.Tmdb != null && request.Tmdb != id ||
            id != null && !IsId(id) || imdb != null && !IsImdb(imdb) ||
            title.Hints.Any(h => h.Provider == Source && h.Value != id || h.Provider == "imdb" && h.Value != imdb) ||
            translation != null && (translation.Tmdb != id || translation.Imdb != imdb || !TranslationLookup.Eligible(title)))
            return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);

        if (id != null)
            return await Details(id, true);
        if (imdb != null)
        {
            var found = (await get($"3/find/{imdb}?external_source=imdb_id&language=ru-RU")).Data;
            var results = found.GetProperty("movie_results");
            if (results.GetArrayLength() == 0)
                return new NoMatch(Issue: MatchIssue.EmptySearch);
            if (results.GetArrayLength() != 1)
                return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
            return await Details(Field(results[0], "id"), true);
        }

        // КП ID из имени нельзя подтвердить текстовым поиском в другом каталоге.
        if (Hint(KpId) != null)
            return new NoMatch(Rejection.Incomplete);
        var issue = MatchIssue.EmptySearch;
        var checkedIds = new HashSet<string>();
        foreach (var name in new[] { title.Name, title.Alternate }.OfType<string>().Distinct())
        {
            var page = (await get($"3/search/movie?query={Uri.EscapeDataString(name)}&primary_release_year={title.Year}&language=ru-RU")).Data;
            var rows = page.GetProperty("results");
            if (page.GetProperty("total_pages").GetInt32() > 1 ||
                page.TryGetProperty("total_results", out var total) && total.GetInt32() != rows.GetArrayLength())
                return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.MultipleCandidates);

            var candidates = rows.EnumerateArray().Where(row => Year(row) is not int year || year == title.Year).ToArray();
            if (candidates.Length < rows.GetArrayLength())
                issue = MatchIssue.Year;
            // На полной странице могут быть десятки частичных совпадений.
            // Сужаем её только для группы точных оригиналов. Один оригинал
            // по-прежнему не имеет преимущества перед неизвестным переводом.
            var narrowed = false;
            if (candidates.Length > 3 && title.DurationMs > 0)
            {
                var keys = new[] { title.Name, title.Alternate }.OfType<string>().Select(Key).ToHashSet();
                bool Original(JsonElement row) => Field(row, "original_title") is { } original && keys.Contains(Key(original));
                if (candidates.Count(Original) >= 2)
                {
                    candidates = candidates.Where(row => Original(row) || Field(row, "original_title") == null ||
                        Field(row, "title") is { } local && keys.Contains(Key(local))).ToArray();
                    narrowed = true;
                }
            }
            var matches = new List<MatchedTitle>();
            foreach (var row in candidates)
            {
                var candidate = Field(row, "id");
                if (!IsId(candidate))
                    throw new JsonException();
                if (!checkedIds.Add(candidate!))
                    continue;
                if (checkedIds.Count > 3)
                    return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.MultipleCandidates);
                switch (await Details(candidate, false))
                {
                    case MatchedTitle when matches.Count != 0 && title.DurationMs is not > 0:
                        return new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
                    case MatchedTitle match:
                        if (narrowed && (Field(row, "original_title") is not { } expected ||
                            match.OriginalName == null || Key(expected) != Key(match.OriginalName)))
                            return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Name);
                        matches.Add(match);
                        break;
                    case NoMatch { Reason: Rejection.NoMatch, Issue: { } reason }:
                        if (narrowed)
                            return new NoMatch(Rejection.Conflict, Issue: reason);
                        issue = reason;
                        break;
                    case var other:
                        return other;
                }
            }
            if (matches.Count > 1)
                return ByDuration(title, matches) is { } winner ? winner
                    : new NoMatch(Rejection.Ambiguous, Issue: MatchIssue.MultipleCandidates);
            if (narrowed)
                return new NoMatch(Rejection.Incomplete, Issue: MatchIssue.MultipleCandidates);
            if (matches.Count == 1)
                return matches[0];
        }
        return new NoMatch(Issue: issue);

        async Task<MetadataResult> Details(string? number, bool byId)
        {
            if (!IsId(number))
                throw new JsonException();
            var response = await get(DetailsPath(number!));
            if (response.Unchanged != null)
                return response.Unchanged;
            var data = response.Data;
            if (Field(data, "id") != number || data.TryGetProperty("first_air_date", out _) ||
                !data.TryGetProperty("title", out _) || !data.TryGetProperty("release_date", out _))
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Type);
            data.TryGetProperty("external_ids", out var external);
            var externalImdb = Field(external, "imdb_id");
            var actualImdb = Field(data, "imdb_id") ?? externalImdb;
            if (actualImdb != null && !IsImdb(actualImdb) || externalImdb != null && actualImdb != externalImdb ||
                imdb != null && actualImdb != imdb)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
            if (Year(data) != title.Year)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.Year);

            var movie = Read(data, number!, actualImdb);
            var original = movie.Original;
            var local = movie.Name;
            var names = movie.Names.Select(Key).ToHashSet(StringComparer.Ordinal);
            if (translation != null)
            {
                if (original == null || Key(translation.Original) != Key(original))
                    return new NoMatch(Rejection.Conflict, Issue: MatchIssue.SecondName);
            }
            else
            {
                var first = Key(title.Name);
                var second = title.Alternate == null ? null : Key(title.Alternate);
                var confirmed = second == null && request.Imdb != null && request.VerifiedOriginal != null &&
                    original != null && Key(original) == Key(request.VerifiedOriginal);
                if (!confirmed && !names.Contains(first) && (second == null || !names.Contains(second)))
                    return new NoMatch(byId ? Rejection.Conflict : Rejection.NoMatch, Issue: MatchIssue.Name);
                if (second != null && !(names.Contains(first) && names.Contains(second)) && !PairedSubtitle(first, second, movie))
                    return new NoMatch(Rejection.Conflict, Issue: MatchIssue.SecondName);
            }

            return new MatchedTitle(new(Source, number!), Russian(local) || local?.All(char.IsDigit) == true ? local : null,
                original, title.Year, ExpiresUtc: response.ExpiresUtc,
                ETag: response.ETag, LastModifiedUtc: response.LastModified, Imdb: actualImdb, Tmdb: number)
            { Aliases = movie.SearchAliases, RuntimeMinutes = Runtime(data, "runtime") };
        }
    }

    internal static Candidate Read(JsonElement data, string number, string? actualImdb)
    {
        var original = Field(data, "original_title");
        var local = Field(data, "title");
        var aliases = new List<string>();
        if (data.TryGetProperty("alternative_titles", out var alt) && alt.TryGetProperty("titles", out var titles))
            foreach (var entry in titles.EnumerateArray())
                if (Field(entry, "title") is { } other)
                    aliases.Add(other);
        if (data.TryGetProperty("translations", out var texts) && texts.TryGetProperty("translations", out var translations))
            foreach (var item in translations.EnumerateArray())
            {
                var fields = item.GetProperty("data");
                var translated = Field(fields, "title");
                if (translated != null)
                    aliases.Add(translated);
                if (Field(item, "iso_639_1") != "ru")
                    continue;
                if (!Russian(local) && Russian(translated))
                    local = translated;
            }
        return new Candidate(long.Parse(number!, CultureInfo.InvariantCulture), true, Year(data), local,
            original, null, aliases.ToArray(), actualImdb, number);
    }
}
