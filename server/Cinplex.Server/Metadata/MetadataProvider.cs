using Cinplex.Server.Recognition;

namespace Cinplex.Server.Metadata;

// Контракт операции над одной карточкой. Ни пути, ни локальные ID, ни журнал
// распознавания не нужны поставщику. Подсказка ещё не является проверенной связью.
internal sealed record ExternalId(string Namespace, string Value);
internal sealed record MovieName(string Name, string? Alternate = null);
internal sealed record TitleQuery(string Kind, string Name, string? Alternate, int? Year, IdHint[] Hints,
    long? DurationMs = null, string[]? DiscNames = null)
{
    // В отличие от пары переводов внутри одного имени это независимые попытки.
    internal MovieName[]? FallbackNames { get; init; }
}
internal sealed record MetadataRequest(TitleQuery Title, ExternalId? KnownId, string? ETag, DateTime? LastModifiedUtc,
    string? Imdb = null, long[]? Candidates = null, bool Priority = false, long Configuration = 0,
    MovieTranslation? Translation = null, string? Tmdb = null, string? VerifiedOriginal = null,
    MatchedTitle? Previous = null)
{
    // Только внутри одной попытки проверки TMDB. В очередь и в URL не попадают.
    internal SeriesRequest? Series { get; init; }
    internal LlmAttempt? Assistance { get; init; }
    internal bool RefreshLlmMatch { get; init; }
    internal bool Gallery { get; init; }
    internal bool ConfirmFilm { get; init; }
    internal bool CanCheckTypes { get; init; }
    internal CheckFilmTypes? FilmTypes { get; init; }
}

internal abstract record MetadataResult;
internal sealed record MovieTranslation(string Id, string Imdb, string Original, string? Tmdb = null) : MetadataResult;
internal sealed record MatchedTitle(ExternalId Id, string? Name, string? OriginalName, int? Year,
    string Language = "ru", DateTime? RefreshUtc = null, DateTime? ExpiresUtc = null,
    string? ETag = null, DateTime? LastModifiedUtc = null, string? Imdb = null,
    string? Backdrop = null, string? Tmdb = null) : MetadataResult
{
    internal ArtworkCandidate[]? Pictures { get; init; }
    // Только для локального сравнения тёзок в одной попытке.
    internal int? RuntimeMinutes { get; init; }
    internal bool ByDuration { get; init; }
    // Дополнительные названия проверенного объекта живут ровно столько же,
    // сколько его снимок. Не участвуют в повторном сопоставлении.
    internal string? Aliases { get; init; }
}
internal enum Rejection { NoMatch, Ambiguous, Conflict, MissingId, Incomplete }
internal enum MatchIssue { EmptySearch, Name, SecondName, Type, Year, ExternalId, MultipleCandidates, IncompleteSearch, Duration, Confirmation, Season, Order }
internal sealed record NeedsConfirmation(MatchedTitle Movie, TitleQuery? CheckedTitle = null) : MetadataResult;
internal sealed record CheckFilmTypes(MovieLookup.Candidate[] Matches) : MetadataResult;
internal sealed record ConfirmedMovie(MatchedTitle Movie, string Verifier, long Revision,
    long? PrimaryRevision = null) : MetadataResult;
internal sealed record NoMatch(Rejection Reason = Rejection.NoMatch, long[]? Candidates = null,
    MatchIssue? Issue = null) : MetadataResult;
internal sealed record RetryLater(TimeSpan? RetryAfter = null, string Reason = "TemporaryFailure") : MetadataResult;

internal interface IMetadataProvider
{
    string Name { get; }
    // null — нет подключения. После смены настройки, в том числе выключения
    // и возврата, нужна новая ревизия даже при прежнем имени поставщика.
    long? Revision { get; }
    Task<MetadataResult> FetchAsync(MetadataRequest request, CancellationToken token);
}
