using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cinplex.Server.Recognition;
using static Cinplex.Server.Metadata.MovieLookup;

namespace Cinplex.Server.Metadata;

// Выбор произведения остаётся за моделью. Поля и связи публикуем только
// по проверенному ответу TMDB для конкретного типа и ID.
internal static class LlmLookup
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string Serialize(object value) => JsonSerializer.Serialize(value, Json);

    internal static bool Safe(string? text) => text is { Length: > 0 and <= 200 } && SafeName(text) &&
        !string.IsNullOrWhiteSpace(text) && text.IndexOfAny(['/', '@', '<', '>', '|', '%', '?', '#', '=']) < 0 &&
        !Regex.IsMatch(text, @"\d{7}|(?:^|\s)(?:https?|www|[a-z]):|(?:^|\s)www\.", RegexOptions.IgnoreCase);

    internal static string? Clean(string? text) => Safe(text) ? text : null;

    internal static async Task<MetadataResult> FindAsync(MetadataRequest request, LlmConnection llm,
        Func<string, Task<MovieResponse>> get, CancellationToken token)
    {
        var title = request.Title;
        var attempt = request.Assistance!;
        var tv = title.Kind == "Series";
        var files = request.Series?.Files ?? [];
        var skip = new LlmSkipped("Skipped");
        if (!tv && title.DurationMs == null)
            return new LlmSkipped("Waiting");
        if (request.KnownId != null || request.Previous != null || request.Translation != null ||
            request.Imdb != null || request.Tmdb != null || title.Hints.Length != 0 ||
            !Safe(title.Name) || title.Alternate != null && !Safe(title.Alternate) ||
            tv && (files.Length == 0 || files.Any(f => f.Conflict)) ||
            !tv && (title.Kind != "Movie" || title.DurationMs is not >= YearlessLookup.MinimumMs) ||
            !title.Name.Any(char.IsLetter) ||
            Regex.IsMatch(title.Name, @"^(?:IMG|VID|MOV|DSC|DCIM|PXL|GOPR|DJI|MVI|Screen Recording|Запись экрана)(?:[\s._-]|\d|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return skip;

        var cache = new Dictionary<string, MovieResponse>();
        async Task<MovieResponse> Read(string path)
        {
            token.ThrowIfCancellationRequested();
            if (!cache.TryGetValue(path, out var response))
                cache.Add(path, response = await get(path));
            return response;
        }
        // Вместо повторной отправки старого отказа собираем свежую выдачу.
        var initial = tv ? await SeriesLookup.FindAsync(TmdbLookup.Source, request, Read)
            : await TmdbLookup.FindAsync(request, Read);
        if (initial is MatchedTitle or MatchedSeries)
            return initial;
        if (initial is not (NoMatch
            {
                Reason: Rejection.NoMatch or Rejection.Ambiguous or Rejection.Incomplete,
                Issue: MatchIssue.Name or MatchIssue.EmptySearch or MatchIssue.MultipleCandidates or
                    MatchIssue.Confirmation or MatchIssue.IncompleteSearch or MatchIssue.Duration
            } or NoMatch { Reason: Rejection.Conflict, Issue: MatchIssue.Duration }
            or NeedsConfirmation or NeedsSeriesConfirmation))
            return skip;

        var tools = new LlmTools(Read);
        var candidates = new Dictionary<string, LlmCandidate>();
        var partial = false;
        foreach (var (_, response) in cache.Where(pair => pair.Key.StartsWith("3/search/", StringComparison.Ordinal)))
        {
            var page = response.Data;
            var rows = page.GetProperty("results");
            partial |= SeasonLookup.Number(page, "total_pages") is < 0 or > 1 ||
                SeasonLookup.Number(page, "total_results") != rows.GetArrayLength();
            foreach (var row in rows.EnumerateArray())
            {
                var id = Field(row, "id");
                if (!TmdbLookup.IsId(id) || candidates.Count >= 10)
                {
                    partial = true;
                    continue;
                }
                var prefix = $"3/{(tv ? "tv" : "movie")}/{id}?";
                var data = cache.FirstOrDefault(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)).Value?.Data ?? row;
                if (tools.Register(tv, data) is { } item)
                    candidates.TryAdd(item.Id, item);
                else
                    partial = true;
            }
        }

        var names = new[] { title.Name, title.Alternate }
            .Concat((title.FallbackNames ?? []).SelectMany(p => new[] { p.Name, p.Alternate }))
            .Concat(title.DiscNames ?? []).OfType<string>().Where(Safe).DistinctBy(Key).Take(10).ToArray();
        var input = Serialize(new
        {
            title.Kind,
            names,
            title.Year,
            minutes = (title.DurationMs + 30_000) / 60_000,
            attempt.Evidence,
            attempt.Issue,
            seasons = files.GroupBy(f => f.Season).OrderBy(g => g.Key).Take(64).Select(g => new
            {
                season = g.Key,
                numbers = g.SelectMany(f => f.Numbers).Distinct().Order().Take(100).ToArray()
            }),
            examples = files.Where(f => f.Label != null || f.Year != null || f.Date != null || f.TmdbEpisode != null)
                .Select(f => new { f.Season, f.Numbers, name = Clean(f.Label), f.Year, f.Date, id = f.TmdbEpisode })
                .Take(24),
            candidates = candidates.Values,
            partial
        });
        if (Encoding.UTF8.GetByteCount(input) > 24_576)
            return skip;

        var answer = await llm.AskAsync(attempt, input, tools, token);
        if (answer.Problem != null)
            return new LlmSkipped("Error");
        if (answer.Action is "other" or "unknown")
            return new LlmSkipped(answer.Action == "other" ? "Other" : "Unknown");
        if (answer.Kind != title.Kind || answer.Id == null || tools.Find(tv, answer.Id) is not { } choice)
            return new LlmSkipped("Rejected");
        return await VerifyAsync(request, choice, Read);
    }

    private static async Task<MetadataResult> VerifyAsync(MetadataRequest request, LlmCandidate choice,
        Func<string, Task<MovieResponse>> read)
    {
        var title = request.Title;
        var tv = title.Kind == "Series";
        var reject = new LlmSkipped("Rejected");
        var path = tv ? SeriesLookup.DetailsPath(choice.Id) : TmdbLookup.DetailsPath(choice.Id);
        var data = (await read(path)).Data;
        var original = Field(data, tv ? "original_name" : "original_title");
        var year = SeasonLookup.Date(Field(data, tv ? "first_air_date" : "release_date"))?.Year;
        if (Field(data, "id") != choice.Id || original == null || !SafeName(original) ||
            year is null or < 1888 || year > DateTime.UtcNow.Year + 1 ||
            title.Year != null && title.Year != year || choice.Year != null && choice.Year != year ||
            choice.Original != null && Key(choice.Original) != Key(original))
            return reject;
        var localPart = ReleaseName.PartNumber(Key(title.Name));
        var remotePart = ReleaseName.PartNumber(Key(original));
        if (localPart.Length > 0 && remotePart.Length > 0 && localPart != remotePart)
            return reject;

        // Адаптер читает ровно выбранный объект, включая его внешние ID,
        // переводы и сроки хранения. Год карточки не меняет местный год.
        var selected = request with
        {
            KnownId = new(TmdbLookup.Source, choice.Id),
            Title = title with { Name = original, Alternate = null, FallbackNames = null, Year = year }
        };
        if (tv)
        {
            if (await SeriesLookup.FindAsync(TmdbLookup.Source, selected, read) is not MatchedSeries show)
                return reject;
            return show with { Info = show.Info with { Basis = "Llm" } };
        }
        // Хронометраж мог помочь различить издания. Изменение длительности
        // снимает старое решение, но разница с кинотеатральной версией допустима.
        return await TmdbLookup.FindAsync(selected, read) is MatchedTitle movie
            ? movie with { ByDuration = true } : reject;
    }
}
