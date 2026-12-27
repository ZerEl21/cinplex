using System.Text.Json;
using Cinplex.Server.Metadata;
using Cinplex.Server.Recognition;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

internal sealed record CardTarget(long TitleId, string Category, string Name, int? Season, long? EpisodeId);
internal sealed record MovieCredits(string? Name, string? Original);
internal sealed record CatalogTitle(long Id, string Name, string? Alternate, int? Year,
    int Variants, int Seasons, int Episodes, string? Poster, MovieCredits? Credits = null)
{
    internal CardPicture? CoverImage { get; init; }
    internal CardPicture? BackgroundImage { get; init; }
    internal CardPicture? LogoImage { get; init; }
    internal string? NetworkPoster => CoverImage?.Url;
    internal string? Backdrop => BackgroundImage?.Url;
    internal string? Logo => LogoImage?.Url;
    internal string PosterUrl => NetworkPoster ?? (Poster == null ? "" : $"/posters/{Id}/{Poster}");
}
internal sealed record CatalogSource(long SourceId, string Root, long? Directory, LibraryEntry Entry,
    string? Edition, int? DiscNumber, string? Playlist, long? Duration, bool Extra,
    long? EpisodeId, int? Season, int? Episode, string? EpisodeName, int Ordinal)
{
    internal RemoteEpisode? ExternalEpisode { get; init; }
    internal string? Still { get; init; }
    internal long Variant => Entry.VariantId!.Value;
    internal string Location => Path.Combine(Root, Entry.RelativePath);
}

internal sealed record SeasonText(string? Name, int? StartYear, string? Poster = null);
internal sealed record CatalogCard(CatalogTitle Title, IReadOnlyList<CatalogSource> Sources)
{
    internal Dictionary<int, SeasonText> Seasons { get; init; } = [];
    internal int[] SeasonNumbers() => Sources.Select(s => s.Season).OfType<int>().Distinct()
        .OrderBy(s => s == 0).ThenBy(s => s).ToArray();

    // У блока остаются все местные ID. Общее название поставщика само по себе
    // не позволяет объединить серии, особенно если на диске есть вторая копия.
    internal Dictionary<long, long> BlockStarts(int season)
    {
        var result = new Dictionary<long, long>();
        var rows = Sources.Where(s => s.Episode.HasValue && s.Season == season).ToArray();
        foreach (var first in rows.Where(s => s.Ordinal == 0 && s.ExternalEpisode?.Block != null))
        {
            var block = first.ExternalEpisode!.Block!;
            var members = rows.Where(s => block.Contains(s.Episode!.Value)).ToArray();
            if (members.All(s => s.ExternalEpisode?.Block?.SequenceEqual(block) == true) &&
                members.Select(s => s.Episode).Distinct().Count() == block.Length)
                foreach (var member in members)
                    result[member.EpisodeId!.Value] = first.EpisodeId!.Value;
        }
        return result;
    }
}

public sealed partial class LibraryStore
{
    // Только текущие места и те же конечные ID, что у Browse. Переход
    // полного клипа позволяет открыть карточку из BDMV/STREAM.
    internal static readonly string ActiveLinks = $"""
        FROM catalog_links c
        JOIN recognition_results r ON r.entry_id = c.entry_id AND r.rules_version = {VideoName.RulesVersion}
        JOIN media_entries e ON e.id = c.entry_id AND e.present
        JOIN media_folders f ON f.id = e.source_id AND f.enabled
        JOIN asset_locations l ON l.entry_id = e.id
        JOIN video_variants v ON v.id = l.variant_id AND COALESCE(v.redirect_id, v.id) = c.variant_id
        LEFT JOIN episodes ep ON ep.id = c.episode_id
        JOIN titles t ON t.id = COALESCE(c.title_id, ep.series_id)
        JOIN title_names n ON n.title_id = t.id AND n.role = 'Display'

        """;

    // У обычного файла без года и постера связь нужна очереди ещё до
    // подтверждения. Во всех переходах панели показываем её только со снимком.
    private static readonly string VisibleLinks = ActiveLinks + $"""
            AND (r.reason <> 'MissingYear' OR EXISTS (
                SELECT 1 FROM metadata_inputs i JOIN metadata_links ml ON ml.title_id = i.title_id
                JOIN metadata_snapshots ms ON ms.provider = ml.provider AND ms.external_id = ml.external_id
                  AND ms.id_namespace = ml.id_namespace AND ms.object_type = ml.object_type
                  AND ms.role = 'Title' AND ms.language = ml.language
                WHERE i.title_id = t.id AND i.active AND i.dirty = 0 AND i.rules_version = {MetadataStore.RulesVersion}
                  AND ms.year IS NOT NULL AND ms.expires_utc > $now))

        """;

    private static Dictionary<long, CardTarget> ReadTargets(SqliteCommand command, IEnumerable<LibraryEntry> entries,
        long? video, long? episode)
    {
        var variants = entries.Select(e => e.VariantId).OfType<long>().Distinct().ToArray();
        var cards = new Dictionary<long, CardTarget>();
        if (variants.Length == 0)
            return cards;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$variants", JsonSerializer.Serialize(variants));
        command.Parameters.AddWithValue("$video", (object?)video ?? DBNull.Value);
        command.Parameters.AddWithValue("$episode", (object?)episode ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        command.CommandText = """
            SELECT c.variant_id, t.id, t.kind, n.name, ep.season_no, ep.id

            """ + VisibleLinks + """
            WHERE c.variant_id IN (SELECT value FROM json_each($variants))
              AND (c.ordinal = 0 OR (e.id = $video AND ep.id = $episode))
            ORDER BY c.ordinal DESC
            """;
        using var rows = command.ExecuteReader();
        while (rows.Read())
            cards.TryAdd(rows.GetInt64(0), new(rows.GetInt64(1), rows.GetString(2) == "Movie" ? "movies" : "series",
                rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetInt32(4), rows.IsDBNull(5) ? null : rows.GetInt64(5)));
        return cards;
    }

    internal List<CatalogTitle> Titles(bool series)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        return ReadTitles(command, series, null, DateTime.UtcNow.Ticks);
    }

    internal long? MovieForVariant(long variant)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT c.title_id " + VisibleLinks +
            "WHERE c.variant_id = $variant AND c.role = 'Movie' LIMIT 1";
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("$variant", variant);
        return command.ExecuteScalar() as long?;
    }

    private static void CatalogParameters(SqliteCommand command, long? id, long now)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$title", (object?)id ?? DBNull.Value);
        command.Parameters.AddWithValue("$rules", MetadataStore.RulesVersion);
        command.Parameters.AddWithValue("$now", now);
    }

    private static List<CatalogTitle> ReadTitles(SqliteCommand command, bool series, long? id, long now,
        Dictionary<long, string[]>? searchNames = null)
    {
        // Сначала считаем варианты, затем выбираем каждое поле по приоритету поставщиков.
        // Внешний перевод не участвует в локальном распознавании.
        command.CommandText = """
            WITH local AS (
            SELECT t.id, n.name, alt.name, t.year, COUNT(DISTINCT c.variant_id),
                   COUNT(DISTINCT NULLIF(ep.season_no, 0)), COUNT(DISTINCT ep.id),
                   MIN(CASE WHEN NOT $search THEN json_extract(a.embedded, '$.Poster') END)

            """ + VisibleLinks + """
            LEFT JOIN title_names alt ON alt.title_id = t.id AND alt.role = 'Alternate'
            LEFT JOIN video_analysis a ON c.role = 'Movie' AND e.kind = 'Video' AND e.id = a.entry_id
              AND a.data_revision = e.data_revision AND e.size = a.size AND e.modified_utc = a.modified_utc
            WHERE t.kind = $kind AND c.role <> 'Extra' AND ($title IS NULL OR t.id = $title)
            GROUP BY t.id
            ), external AS (
                SELECT l.title_id, l.provider, s.name, s.original_name, s.year,
                       CASE WHEN $search THEN s.aliases END AS aliases
                FROM metadata_inputs i JOIN metadata_links l ON l.title_id = i.title_id
                JOIN metadata_snapshots s ON s.provider = l.provider AND s.external_id = l.external_id
                  AND s.id_namespace = l.id_namespace AND s.object_type = l.object_type
                  AND s.role = 'Title' AND s.language = l.language
                WHERE i.active AND i.dirty = 0 AND i.rules_version = $rules
                  AND ((l.provider = $tmdb AND l.id_namespace = 'tmdb') OR
                       (l.provider IN ($pk, $ku) AND l.id_namespace = 'kinopoisk'))
                  AND l.object_type = $kind AND l.language = 'ru'
                  AND ($title IS NULL OR l.title_id = $title) AND (s.expires_utc IS NULL OR s.expires_utc > $now)
            )
            SELECT local.*, m.name, p.name, b.name, m.original_name, p.original_name, b.original_name,
                   COALESCE(m.year, p.year, b.year),
                   m.aliases, p.aliases, b.aliases
            FROM local LEFT JOIN external m ON m.title_id = local.id AND m.provider = $tmdb
                       LEFT JOIN external p ON p.title_id = local.id AND p.provider = $pk
                       LEFT JOIN external b ON b.title_id = local.id AND b.provider = $ku
            """;
        CatalogParameters(command, id, now);
        command.Parameters.AddWithValue("$search", searchNames != null);
        command.Parameters.AddWithValue("$kind", series ? "Series" : "Movie");
        command.Parameters.AddWithValue("$tmdb", TmdbLookup.Source);
        command.Parameters.AddWithValue("$pk", MovieLookup.PK);
        command.Parameters.AddWithValue("$ku", MovieLookup.KU);
        using var rows = command.ExecuteReader();
        var list = new List<CatalogTitle>();
        while (rows.Read())
        {
            string? Text(int column) => rows.IsDBNull(column) ? null : rows.GetString(column);
            string? Credit(int column) => !rows.IsDBNull(column) ? TmdbLookup.Source :
                !rows.IsDBNull(column + 1) ? MovieLookup.PK : !rows.IsDBNull(column + 2) ? MovieLookup.KU : null;
            string? Preferred(int column) => Text(column) ?? Text(column + 1) ?? Text(column + 2);
            var name = Preferred(8) ?? rows.GetString(1);
            var alternate = Preferred(11) ?? Text(2) ?? rows.GetString(1);
            if (string.Equals(ReleaseName.Clean(name), ReleaseName.Clean(alternate), StringComparison.OrdinalIgnoreCase))
                alternate = null;
            var credits = new MovieCredits(Credit(8), alternate != null ? Credit(11) : null);
            var year = rows.IsDBNull(3) ? 14 : 3;
            if (searchNames != null)
            {
                var names = new List<string?> { Text(1), Text(2) };
                for (int i = 8; i <= 13; i++)
                    names.Add(Text(i));
                for (int i = 15; i <= 17; i++)
                    if (Text(i) is { } json)
                        names.AddRange(JsonSerializer.Deserialize<string[]>(json)!);
                searchNames.Add(rows.GetInt64(0), names.OfType<string>().Distinct().ToArray());
            }
            list.Add(new(rows.GetInt64(0), name, alternate,
                rows.IsDBNull(year) ? null : rows.GetInt32(year), rows.GetInt32(4), rows.GetInt32(5), rows.GetInt32(6),
                Text(7), credits is (null, null) ? null : credits));
        }
        rows.Close();
        if (searchNames != null)
            return list;
        var artwork = ReadArtwork(command, id, seasons: false);
        for (var i = 0; i < list.Count; i++)
        {
            var title = list[i];
            list[i] = title with
            {
                CoverImage = artwork.GetValueOrDefault((title.Id, -1, "Poster", 0)),
                BackgroundImage = artwork.GetValueOrDefault((title.Id, -1, "Backdrop", 0)),
                LogoImage = artwork.GetValueOrDefault((title.Id, -1, "Logo", 0))
            };
        }
        return list.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(t => t.Year)
            .ThenBy(t => t.Alternate, StringComparer.CurrentCultureIgnoreCase).ThenBy(t => t.Id).ToList();
    }

    internal byte[]? MoviePoster(long id, string key)
    {
        if (key.Length != 64 || !key.All(char.IsAsciiHexDigitUpper))
            return null;
        using var db = folders.Open();
        using var command = db.CreateCommand();
        if (ReadArtwork(command, id, seasons: false).ContainsKey((id, -1, "Poster", 0)))
            return null;
        // Запрос каждой плитки ограничен индексом links_by_title.
        command.CommandText = """
            SELECT MIN(json_extract(a.embedded, '$.Poster'))

            """ + ActiveLinks + """
            JOIN video_analysis a ON e.kind = 'Video' AND e.id = a.entry_id
              AND a.data_revision = e.data_revision AND e.size = a.size AND e.modified_utc = a.modified_utc
            WHERE c.title_id = $id AND c.role = 'Movie'
            """;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() as string == key ? Posters.Read(key) : null;
    }

    internal CatalogCard? Card(bool series, long title, long? variant = null)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var now = DateTime.UtcNow.Ticks;
        if (ReadTitles(command, series, title, now).SingleOrDefault() is not { } header)
            return null;

        command.Parameters.AddWithValue("$variant", (object?)variant ?? DBNull.Value);
        command.CommandText = """
            SELECT e.id, e.relative_path, e.kind, e.size, e.modified_utc, e.unreadable,
                   l.asset_id, c.variant_id, COALESCE(a.video, json_extract(a.preview, '$.Video')), a.issue,
                   CASE WHEN c.variant_id = $variant THEN COALESCE(a.tracks, json_extract(a.preview, '$.Tracks')) END,
                   f.id, f.path, p.id, c.edition, c.disc_number, c.role, ep.id, ep.season_no, ep.episode_no,
                   ep.name, c.ordinal

            """ + ActiveLinks + """
            LEFT JOIN media_entries p ON p.source_id = f.id AND p.path_key = e.parent_key
            LEFT JOIN video_analysis a ON e.kind = 'Video' AND e.id = a.entry_id
              AND e.data_revision = a.data_revision AND e.size = a.size AND e.modified_utc = a.modified_utc
            WHERE t.id = $title ORDER BY ep.season_no, ep.episode_no, f.path, e.path_key
            """;
        var sources = new List<CatalogSource>();
        var discs = new Dictionary<long, BluRay.DiscDetails?>();
        using var disc = db.CreateCommand();
        disc.Transaction = transaction;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var entry = ReadEntry(rows, true);
            if (entry.Kind == EntryKind.BluRay && !discs.ContainsKey(entry.Id))
                discs[entry.Id] = ReadDisc(disc, entry.Id);
            var details = discs.GetValueOrDefault(entry.Id);
            var main = details?.Main;
            if (details != null)
                entry = WithDiscAnalysis(disc, entry, details);
            sources.Add(new(rows.GetInt64(11), Path.GetFileName(rows.GetString(12)),
                rows.IsDBNull(13) ? null : rows.GetInt64(13), entry, rows.IsDBNull(14) ? null : rows.GetString(14),
                rows.IsDBNull(15) ? null : rows.GetInt32(15), main?.Number, main?.Duration,
                rows.GetString(16) == "Extra", rows.IsDBNull(17) ? null : rows.GetInt64(17),
                rows.IsDBNull(18) ? null : rows.GetInt32(18), rows.IsDBNull(19) ? null : rows.GetInt32(19),
                rows.IsDBNull(20) ? null : rows.GetString(20), rows.GetInt32(21)));
        }
        rows.Close();
        ReadProgress(command, sources.Select(s => s.Entry));
        var card = new CatalogCard(header, sources);
        if (series)
            ReadEpisodeFields(command, card, sources, now);
        folders.NotifyCatalog(title);
        return card;
    }

    private readonly record struct EpisodeKey(long Entry, long Episode, long Variant, int Ordinal);

    // Карточка и поиск читают одни и те же подтверждённые привязки.
    // Без ограничения по карточке получаем все сезоны одним запросом.
    private static Dictionary<EpisodeKey, RemoteEpisode> ReadBoundEpisodes(SqliteCommand command, long? id, long now,
        Action<long, SeasonSnapshot> readSeason)
    {
        CatalogParameters(command, id, now);
        command.CommandText = """
            SELECT c.snapshot, b.bindings, translated.snapshot, i.title_id
            FROM metadata_inputs i JOIN metadata_links l ON l.title_id = i.title_id
            JOIN metadata_snapshots m ON m.provider = l.provider AND m.id_namespace = l.id_namespace
                AND m.external_id = l.external_id AND m.object_type = l.object_type
                AND m.language = l.language AND m.role = 'Title'
            JOIN metadata_seasons c ON c.title_id = i.title_id AND c.provider = l.provider
            JOIN metadata_episode_links b ON b.title_id = c.title_id AND b.provider = c.provider AND b.season = c.season
            LEFT JOIN metadata_season_translations translated ON translated.title_id = c.title_id
                AND translated.provider = c.provider AND translated.season = c.season AND translated.expires_utc > $now
            WHERE ($title IS NULL OR i.title_id = $title) AND i.rules_version = $rules AND i.active AND i.dirty = 0
                AND m.expires_utc > $now AND c.expires_utc > $now
            """;
        using var rows = command.ExecuteReader();
        var matched = new Dictionary<EpisodeKey, RemoteEpisode>();
        while (rows.Read())
        {
            var season = JsonSerializer.Deserialize<SeasonSnapshot>(rows.GetString(0))!;
            if (!rows.IsDBNull(2))
                season = EpisodeMatcher.Supplement(season, JsonSerializer.Deserialize<SeasonSnapshot>(rows.GetString(2))!);
            readSeason(rows.GetInt64(3), season);
            var episodes = season.Orders.SelectMany(o => o.Episodes.Select(e => (o.Id, Episode: e)))
                .ToLookup(x => (x.Id, x.Episode.Id, x.Episode.Season, x.Episode.Number), x => x.Episode);
            foreach (var b in JsonSerializer.Deserialize<EpisodeBinding[]>(rows.GetString(1))!)
                if (b.Order != null && b.Season is int s && b.Number is int n &&
                    episodes[(b.Order, b.ExternalId, s, n)].FirstOrDefault() is { } episode)
                    matched[new(b.Entry, b.Episode, b.Variant, b.Ordinal)] = episode;
        }
        return matched;
    }

    // Общий заголовок разрешён только при согласии всех активных копий.
    private static RemoteEpisode? CommonEpisode(IEnumerable<EpisodeKey> keys, Dictionary<EpisodeKey, RemoteEpisode> matched)
    {
        var hits = keys.Select(k => matched.GetValueOrDefault(k)).DistinctBy(e => (e?.Id, e?.Season, e?.Number)).Take(2).ToArray();
        return hits is [RemoteEpisode hit] ? hit : null;
    }

    private static string? EpisodeTitle(string? local, RemoteEpisode? hit) => hit == null ? local :
        SeasonLookup.Ru(hit.Name) ?? EpisodeMatcher.Meaningful(local) ?? hit.Name ?? hit.Alias;

    private static void ReadEpisodeFields(SqliteCommand command, CatalogCard card, List<CatalogSource> sources, long now)
    {
        var artwork = ReadArtwork(command, card.Title.Id, seasons: true);
        var matched = ReadBoundEpisodes(command, card.Title.Id, now, (id, season) =>
            card.Seasons[season.Number] = new(season.Name, season.StartYear,
                artwork.GetValueOrDefault((id, season.Number, "Season", 0))?.Url));
        foreach (var group in sources.Select((s, i) => (s, i)).Where(x => x.s.EpisodeId != null).GroupBy(x => x.s.EpisodeId))
        {
            var keys = group.Select(x => new EpisodeKey(x.s.Entry.Id, group.Key!.Value, x.s.Variant, x.s.Ordinal));
            if (CommonEpisode(keys, matched) is not { } hit)
                continue;
            foreach (var (source, i) in group)
                sources[i] = source with
                {
                    ExternalEpisode = hit with { Still = null },
                    Still = artwork.GetValueOrDefault((card.Title.Id, source.Season!.Value, "Still", source.EpisodeId!.Value))?.Url,
                    EpisodeName = EpisodeTitle(source.EpisodeName, hit)
                };
        }
    }
}
