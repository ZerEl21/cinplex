using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinplex.Server.Recognition;

namespace Cinplex.Server.Metadata;

internal sealed record MovieResponse(JsonElement Data, DateTime ExpiresUtc, string? ETag = null,
    DateTime? LastModified = null, MatchedTitle? Unchanged = null);

internal static class MovieLookup
{
    internal const string PK = "poiskkino";
    internal const string KU = "unofficial";
    internal const string KpId = "kinopoisk";
    internal const int LookupVersion = 5;

    // Сохраняем только проверенную форму публичного URL из ответа PK.
    // Сначала проверяем orig, затем исходную ссылку.
    internal static string[] Backdrops(string? url)
    {
        if (url == null || !Regex.IsMatch(url,
            @"\Ahttps://(?:avatars\.mds\.yandex\.net|cdnrrviubnyuntopbez5\.svc\.cdn\.yandex\.net)" +
            @"/get-ott/[0-9]{1,16}/[A-Za-z0-9_-]{1,160}/(?:orig|[0-9]{1,5}x[0-9]{1,5})\z",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            return [];
        const string size = "/1344x756";
        return url.EndsWith(size, StringComparison.Ordinal) ? [url[..^size.Length] + "/orig", url] : [url];
    }

    internal sealed record Candidate(long Id, bool? Movie, int? Year, string? Name, string? Original,
        string? English, string[] Aliases, string? Imdb, string? Tmdb)
    {
        internal IEnumerable<string> Names => new[] { Name, Original, English }.OfType<string>().Concat(Aliases);
        internal string? SearchAliases
        {
            get
            {
                var other = Names.Where(n => n != Original && (n != Name || !Russian(n)))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return other.Length == 0 ? null : JsonSerializer.Serialize(other);
            }
        }
    }

    internal static string? Field(JsonElement obj, string key, int limit = 512)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var value))
            return null;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        return text is { Length: > 0 } && text.Length <= limit && text != "null" ? text : null;
    }

    internal static bool Russian(string? text) => text?.Any(c => c is >= 'А' and <= 'я' or 'ё' or 'Ё') == true;

    internal static Candidate Read(JsonElement data, bool pk)
    {
        if (!long.TryParse(Field(data, pk ? "id" : "kinopoiskId"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new JsonException();
        var type = Field(data, "type");
        var series = data.TryGetProperty(pk ? "isSeries" : "serial", out var flag)
            && flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : (bool?)null;
        bool? movie = series == true ? false : type switch
        {
            "movie" or "cartoon" when pk => true,
            "anime" when pk => series == false,
            "FILM" when !pk => true,
            null => null,
            _ => false
        };
        data.TryGetProperty("externalId", out var external);
        var aliases = pk && data.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array
            ? names.EnumerateArray().Select(n => Field(n, "name")).OfType<string>().ToArray() : [];
        return new(id, movie, int.TryParse(Field(data, "year"), out var year) ? year : null,
            Field(data, pk ? "name" : "nameRu"), Field(data, pk ? "alternativeName" : "nameOriginal"),
            Field(data, pk ? "enName" : "nameEn"), aliases,
            pk ? Field(external, "imdb") : Field(data, "imdbId"), pk ? Field(external, "tmdb") : null);
    }

    internal static string Key(string value) => ReleaseName.Clean(value).ToUpperInvariant().Normalize();

    // У файла может быть только подзаголовок на одном языке. Второе
    // локальное имя должно целиком совпасть с другим названием той же
    // карточки. Совпадения одной части без этого подтверждения недостаточно.
    internal static bool PairedSubtitle(string first, string second, Candidate movie)
    {
        if (movie.Name == null || movie.Original == null)
            return false;
        var translated = Key(movie.Name);
        var original = Key(movie.Original);
        if (translated == original)
            return false;
        return first == original && Subtitle(second, translated) ||
            second == original && Subtitle(first, translated) ||
            first == translated && Subtitle(second, original) ||
            second == translated && Subtitle(first, original);

        static bool Subtitle(string local, string full)
        {
            var split = full.IndexOf(':');
            return split > 0 && full[(split + 1)..].Trim() == local &&
                local.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(word => word.Any(char.IsLetter)) >= 2;
        }
    }

    internal static bool SafeName(string name) => name.Length is > 0 and <= 512 &&
        !name.Any(char.IsControl) && !name.Contains('\\') && !name.Contains("://") &&
        !name.StartsWith('/') && !name.Contains(":/");

    private static MatchIssue? Mismatch(TitleQuery title, Candidate movie, string? imdb, bool details, bool pk)
    {
        var names = movie.Names.Select(Key).ToHashSet(StringComparer.Ordinal);
        var first = Key(title.Name);
        var second = title.Alternate == null ? null : Key(title.Alternate);
        var hasFirst = names.Contains(first);
        var hasSecond = second != null && names.Contains(second);
        if (!hasFirst && !hasSecond)
            return MatchIssue.Name;
        if (movie.Movie == false || details && movie.Movie == null)
            return MatchIssue.Type;
        if ((movie.Year.HasValue || details) && movie.Year != title.Year)
            return MatchIssue.Year;
        if (imdb != null && movie.Imdb != null && imdb != movie.Imdb)
            return MatchIssue.ExternalId;
        foreach (var hint in title.Hints)
        {
            var id = hint.Provider switch
            {
                KpId => movie.Id.ToString(CultureInfo.InvariantCulture),
                "imdb" => movie.Imdb,
                "tmdb" when pk => movie.Tmdb,
                _ => null
            };
            if ((id != null || details && (hint.Provider is "imdb" or KpId || pk && hint.Provider == "tmdb"))
                && id != hint.Value)
                return MatchIssue.ExternalId;
        }
        // Краткая выдача может не содержать перевода. В деталях требуем все
        // известные локальные имена, включая номер части и страну в названии.
        if (details && second != null && !(hasFirst && hasSecond) && !PairedSubtitle(first, second, movie))
            return MatchIssue.SecondName;
        return null;
    }

    internal static async Task<MetadataResult> FindAsync(string provider, MetadataRequest request,
        Func<string, Task<MovieResponse>> get)
    {
        var title = request.Title;
        if (title.Year == null)
            return await YearlessLookup.FindAsync(provider, request, get);
        if (title.Kind != "Movie" || string.IsNullOrWhiteSpace(title.Name) ||
            !SafeName(title.Name) || title.Alternate != null && !SafeName(title.Alternate))
            return new NoMatch(Rejection.Incomplete);
        if (request.KnownId != null && request.KnownId.Namespace != KpId)
            return new NoMatch(Rejection.Conflict);

        var pk = provider == PK;
        string? Hint(string name) => title.Hints.FirstOrDefault(h => h.Provider == name)?.Value;
        var translation = request.Translation;
        var explicitId = request.KnownId?.Value ?? Hint(KpId) ?? translation?.Id;
        if (translation != null && (translation.Id != explicitId || title.Alternate != null || title.Hints.Length > 0))
            return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
        var imdb = Hint("imdb") ?? request.Imdb;
        var tmdb = pk ? Hint("tmdb") ?? request.Tmdb : null;
        if (request.Tmdb != null && !pk && imdb == null && explicitId == null)
            return new NoMatch(Rejection.Incomplete);
        // При разных переводах второму каталогу достаточно подтверждённых
        // IMDb и оригинала первого. Локальную пару имён не сокращаем.
        var crossName = request.Imdb != null && title.Alternate == null && translation == null
            ? request.VerifiedOriginal : null;
        var expected = translation == null ? title : title with { Name = translation.Original };
        TitleQuery Names(Candidate movie) => crossName != null && movie.Original != null &&
            Key(movie.Original) == Key(crossName) ? title with { Name = crossName } : expected;
        var ids = request.Candidates;
        Candidate? selected = null;
        var issue = MatchIssue.EmptySearch;
        if (explicitId != null)
        {
            if (!long.TryParse(explicitId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 1)
                return new NoMatch(Rejection.Conflict);
            ids = [id];
        }
        if (ids == null)
        {
            foreach (var name in new[] { title.Name, title.Alternate }.OfType<string>().Distinct())
            {
                var query = Uri.EscapeDataString(name);
                var path = (pk, imdb, tmdb) switch
                {
                    (true, not null, _) => "movie?externalId.imdb=" + Uri.EscapeDataString(imdb),
                    (true, _, not null) => "movie?externalId.tmdb=" + Uri.EscapeDataString(tmdb) + "&isSeries=false",
                    (true, _, _) => $"movie/search?query={query}&limit=50",
                    (false, not null, _) => "films?imdbId=" + Uri.EscapeDataString(imdb),
                    _ => $"films?keyword={query}&type=FILM&yearFrom={title.Year}&yearTo={title.Year}"
                };
                var page = (await get(path)).Data;
                if (!page.TryGetProperty(pk ? "docs" : "items", out var items) || items.ValueKind != JsonValueKind.Array)
                    throw new JsonException();
                var accepted = new List<Candidate>();
                foreach (var item in items.EnumerateArray())
                {
                    var candidate = Read(item, pk);
                    if (Mismatch(Names(candidate), candidate, request.Imdb, false, pk) is { } mismatch)
                    {
                        // Записываем, до какой проверки дошёл ближайший кандидат.
                        if (mismatch > issue)
                            issue = mismatch;
                    }
                    else
                        accepted.Add(candidate);
                }
                var matches = accepted.DistinctBy(m => m.Id).ToArray();
                var byId = imdb != null || tmdb != null;
                if (matches.Length == 0)
                {
                    if (byId)
                        return new NoMatch(items.GetArrayLength() > 0 ? Rejection.Conflict : Rejection.NoMatch, Issue: issue);
                    continue;
                }
                // Не разрешаем конкуренцию по месту в выдаче или по популярности.
                if (matches.Length > 1)
                    return new NoMatch(Rejection.Ambiguous, matches.Length <= 3 &&
                        !HasMore(page, items.GetArrayLength()) ? matches.Select(m => m.Id).ToArray() : null,
                        MatchIssue.MultipleCandidates);
                selected = matches[0];
                ids = [selected.Id];
                break;
            }
        }
        if (ids == null)
            return new NoMatch(Issue: issue);

        MatchedTitle? result = null;
        foreach (var id in ids)
        {
            var response = await get((pk ? "movie/" : "films/") + id.ToString(CultureInfo.InvariantCulture));
            var movie = Read(response.Data, pk);
            if (movie.Id != id || selected?.Imdb != null && movie.Imdb != null && selected.Imdb != movie.Imdb)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
            // Справочник дал только подсказку. КП ID, IMDb, буквальное
            // оригинальное название, тип и год подтверждает подключённый API.
            if (translation != null)
            {
                if (movie.Imdb != translation.Imdb)
                    return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
                if (movie.Original == null || Key(movie.Original) != Key(translation.Original))
                    return new NoMatch(Rejection.Conflict, Issue: MatchIssue.SecondName);
            }
            if (request.Imdb != null && request.Imdb != movie.Imdb ||
                pk && request.Tmdb != null && (movie.Tmdb != null || request.Imdb == null) && movie.Tmdb != request.Tmdb)
                return new NoMatch(Rejection.Conflict, Issue: MatchIssue.ExternalId);
            if (Mismatch(Names(movie), movie, request.Imdb, true, pk) is { } mismatch)
            {
                // На втором сервисе можно исключить конкурента только по явному
                // расхождению. Отсутствие поля не доказывает тождество другого.
                if (ids.Length > 1 && (movie.Movie == false || movie.Year != null && movie.Year != title.Year ||
                    imdb != null && movie.Imdb != null && imdb != movie.Imdb))
                    continue;
                return new NoMatch(Rejection.Conflict, Issue: mismatch);
            }
            if (result != null)
                return new NoMatch(Rejection.Ambiguous);
            var backdrop = pk && response.Data.TryGetProperty("backdrop", out var image) ?
                Backdrops(Field(image, "url")).LastOrDefault() : null;
            result = new(new(KpId, id.ToString(CultureInfo.InvariantCulture)),
                Russian(movie.Name) || movie.Name?.All(char.IsDigit) == true ? movie.Name : null,
                movie.Original, movie.Year, ExpiresUtc: response.ExpiresUtc, ETag: response.ETag,
                LastModifiedUtc: response.LastModified, Imdb: movie.Imdb, Backdrop: backdrop,
                Tmdb: TmdbLookup.IsId(movie.Tmdb) ? movie.Tmdb : null)
            { Pictures = ArtworkLinks.Kinopoisk(response.Data, pk), Aliases = movie.SearchAliases };
        }
        return result is null ? new NoMatch(Rejection.Conflict) : result;
    }

    internal static bool HasMore(JsonElement page, int count) =>
        page.TryGetProperty("hasNext", out var flag) && flag.ValueKind == JsonValueKind.True ||
        int.TryParse(Field(page, "total"), out var total) && total > count ||
        int.TryParse(Field(page, "pages"), out var pageCount) && pageCount > 1 ||
        int.TryParse(Field(page, "totalPages"), out var pages) && pages > 1;
}
