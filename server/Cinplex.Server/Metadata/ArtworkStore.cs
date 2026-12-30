using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Metadata;

internal sealed record ArtworkGallery(string Provider, string Id, DateTime Until, ArtworkCandidate[] Candidates) : MetadataResult;
internal sealed record DuePick(string Provider, string External, string Hash, string Key, string Role);
internal sealed record ArtworkChoice(ArtworkRole Role, long Episode, string Provider, int Score,
    string Key, string Hash, DateTime Refresh, DateTime Until, string? Language, long Fetched = 0)
{
    internal static string HashUrl(string url) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
}

internal sealed record ArtworkJob(long Title, int Season, long Generation, long Revision, int Failures, int SelectionVersion,
    MetadataSnapshot[] Links, ArtworkGallery[] Galleries, List<ArtworkChoice> Choices,
    Dictionary<string, long> Settings, EpisodeFile[] Files, EpisodeBinding[] Bindings, SeriesInfo? Series,
    DateTime Until, string? SeasonSource, ExternalId? KpId, long? ManualUtc = null)
{
    internal string? ImproveStage { get; init; }
    internal int ImproveFailures { get; init; }
    internal long? LlmRevision { get; init; }
    internal string? Draft { get; init; }
    internal DuePick[] DuePicks { get; init; } = [];
    // У старой галереи сериала Primary = false даже для основной афиши.
    // Среди трёх сохранённых кандидатов её может вообще не быть.
    internal bool RecheckSeriesPoster => Season < 0 && Links[0].Kind == "Series" &&
        SelectionVersion < MetadataStore.ArtworkVersion &&
        (Galleries.Any(g => g.Provider == TmdbLookup.Source) || Choices.Any(c => c.Role == ArtworkRole.Poster));
}

internal sealed partial class MetadataStore
{
    internal const int BackdropVersion = 2;
    internal const int ArtworkVersion = 3;

    private static void ScheduleArtwork(SqliteCommand command, long title, int season) =>
        Execute(command, """
            INSERT INTO artwork_jobs(title_id, season, next_utc, improve_stage)
            VALUES ($id, $season, $next, CASE WHEN $season = -1 AND EXISTS (
                SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND llm_artwork)
                THEN 'Waiting' END)
            ON CONFLICT DO UPDATE SET revision = revision + 1, next_utc = $next, failures = 0
            """, ("$id", title), ("$season", season), ("$next", DateTime.UtcNow.AddSeconds(1).Ticks));

    private static void ScheduleTitleArtwork(SqliteCommand command, long title, string source, MatchedTitle match)
    {
        ScheduleArtwork(command, title, -1);
        if (match.Pictures != null && match.ExpiresUtc is { } until)
            SaveGallery(command, title, -1, new(source, match.Id.Value, until, match.Pictures));
    }

    private static void SaveGallery(SqliteCommand command, long title, int season, ArtworkGallery gallery) =>
        Execute(command, """
            INSERT INTO artwork_galleries(title_id, season, provider, external_id, candidates, expires_utc)
            VALUES ($id, $season, $provider, $external, $data, $expires)
            ON CONFLICT DO UPDATE SET external_id = excluded.external_id, candidates = excluded.candidates,
                expires_utc = excluded.expires_utc
            """, ("$id", title), ("$season", season), ("$provider", gallery.Provider), ("$external", gallery.Id),
            ("$data", JsonSerializer.Serialize(gallery.Candidates)), ("$expires", gallery.Until.Ticks));

    // Общий кадр только при согласии всех активных вариантов. Проверяем
    // исходный номер и ID в конкретном порядке, а не позицию в списке.
    internal static ArtworkCandidate[] SeasonPictures(SeasonSnapshot snapshot, EpisodeBinding[] bindings)
    {
        var pictures = new List<ArtworkCandidate>(snapshot.Posters ?? []);
        var episodes = snapshot.Orders.SelectMany(o => o.Episodes.Select(e => (o.Id, Episode: e)))
            .ToLookup(x => (x.Id, x.Episode.Id, x.Episode.Season, x.Episode.Number), x => x.Episode);
        foreach (var group in bindings.GroupBy(b => b.Episode))
        {
            var hits = group.Select(b => b.Order != null && b.Season is int s && b.Number is int n ?
                episodes[(b.Order, b.ExternalId, s, n)].FirstOrDefault() : null)
                .DistinctBy(e => (e?.Id, e?.Season, e?.Number)).ToArray();
            if (hits is [RemoteEpisode { Still: { } url }])
                pictures.Add(new(ArtworkRole.Still, url, Episode: group.Key));
        }
        return pictures.ToArray();
    }

    private static void ScheduleSeasonArtwork(SqliteCommand command, long title, string source, int season,
        SeasonSnapshot snapshot, EpisodeBinding[] bindings, bool rebound)
    {
        ScheduleArtwork(command, title, season);
        Execute(command, "DELETE FROM artwork_galleries WHERE title_id = $id AND season = $season",
            ("$id", title), ("$season", season));
        var pictures = SeasonPictures(snapshot, bindings);
        // Старый кадр недоступен сразу после изменения порядка, даже офлайн.
        var valid = pictures.Where(p => p.Role == ArtworkRole.Still).ToDictionary(p => p.Episode, p => ArtworkChoice.HashUrl(p.Url));
        Execute(command, """
            DELETE FROM artwork_files WHERE title_id = $id AND season = $season
                AND (provider <> $source OR ($rebound AND role = 'Still' AND NOT EXISTS (
                    SELECT 1 FROM json_each($valid) WHERE key = CAST(episode_id AS TEXT) AND value = url_hash)))
            """, ("$id", title), ("$season", season), ("$source", source), ("$valid", JsonSerializer.Serialize(valid)),
            ("$rebound", rebound));
        if (snapshot.Posters == null)
            return; // Снимок 5.3 без графики.
        Prepare(command, "SELECT external_id FROM metadata_links WHERE title_id = $id AND provider = $source",
            ("$id", title), ("$source", source));
        if (command.ExecuteScalar() is string external)
            SaveGallery(command, title, season, new(source, external, snapshot.ExpiresUtc, pictures));
    }

    private static Dictionary<string, long> ArtworkSettings(SqliteCommand command)
    {
        Prepare(command, """
            SELECT provider, revision FROM metadata_connections WHERE (enabled AND provider <> 'llm') OR provider = 'tmdb-images'
            """);
        using var rows = command.ExecuteReader();
        var result = new Dictionary<string, long>();
        while (rows.Read())
            result[rows.GetString(0)] = rows.GetInt64(1);
        return result;
    }

    internal ArtworkJob? TakeArtwork(DateTime now, long opened = 0, long? llm = null, long[]? busy = null)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var due = llm == null ? "j.next_utc <= $now" :
            "j.season = -1 AND j.improve_stage IN ('Backdrop', 'Logo') AND j.next_utc > $now AND COALESCE(j.improve_retry_utc, 0) <= $now";
        if (busy is { Length: > 0 })
            due += " AND j.title_id NOT IN (SELECT value FROM json_each($busy))";
        Prepare(command, $$"""
            SELECT j.title_id, j.season, i.generation, j.revision, j.failures, j.selection_version, j.manual_utc,
                j.improve_stage, (SELECT file_key FROM artwork_picks WHERE title_id = j.title_id AND role = 'Draft' AND expires_utc > $now),
                j.improve_failures
            FROM artwork_jobs j JOIN metadata_inputs i ON i.title_id = j.title_id
            WHERE i.active AND i.dirty = 0 AND i.rules_version = $rules AND {{due}}
              AND NOT EXISTS (SELECT 1 FROM metadata_refresh r WHERE r.title_id = j.title_id AND r.state = 'Queued')
              AND NOT EXISTS (SELECT 1 FROM metadata_jobs p WHERE p.title_id = j.title_id AND p.manual
                  AND (p.kind = 'Title' OR (p.kind = 'Season' AND p.season = j.season)))
              AND EXISTS (SELECT 1 FROM metadata_links l JOIN metadata_snapshots s
                  ON s.provider = l.provider AND s.external_id = l.external_id AND s.id_namespace = l.id_namespace
                  AND s.object_type = l.object_type AND s.role = 'Title' AND s.language = l.language
                  WHERE l.title_id = j.title_id AND l.provider IN ('tmdb','poiskkino','unofficial')
                  AND s.expires_utc > $now AND
                  (j.season = -1 OR EXISTS (SELECT 1 FROM metadata_episode_links e
                      WHERE e.title_id = j.title_id AND e.provider = l.provider AND e.season = j.season)))
            ORDER BY {{(llm == null ? "" : "(j.improve_stage = 'Logo') DESC,")}}
                (j.title_id = $opened) DESC, j.next_utc, j.season, j.title_id LIMIT 1
            """, ("$opened", opened), ("$rules", RulesVersion), ("$now", now.Ticks));
        if (busy is { Length: > 0 })
            command.Parameters.AddWithValue("$busy", JsonSerializer.Serialize(busy));
        using var row = command.ExecuteReader();
        if (!row.Read())
            return null;
        var title = row.GetInt64(0);
        var season = row.GetInt32(1);
        var generation = row.GetInt64(2);
        var revision = row.GetInt64(3);
        var failures = row.GetInt32(4);
        var selectionVersion = row.GetInt32(5);
        long? manual = row.IsDBNull(6) ? null : row.GetInt64(6);
        var stage = row.IsDBNull(7) ? null : row.GetString(7);
        var draft = row.IsDBNull(8) ? null : row.GetString(8);
        var improveFailures = row.GetInt32(9);
        row.Close();
        var links = movies!.Providers.Select(p => ReadLink(command, title, now, p.Name).Snapshot)
            .OfType<MetadataSnapshot>().ToArray();
        if (links.Length == 0)
            return null;
        var until = links.Max(l => l.Fields.ExpiresUtc ?? DateTime.MaxValue);
        ExternalId? kp = links.Select(l => l.Fields.Id).FirstOrDefault(i => i.Namespace == MovieLookup.KpId);
        if (kp == null)
        {
            Prepare(command, """
                SELECT external_id FROM metadata_season_translations WHERE title_id = $id AND expires_utc > $now
                GROUP BY title_id HAVING COUNT(DISTINCT external_id) = 1
                """, ("$id", title), ("$now", now.Ticks));
            if (command.ExecuteScalar() is string id && TmdbLookup.IsId(id))
                kp = new(MovieLookup.KpId, id);
        }

        string? source = null;
        EpisodeBinding[] bindings = [];
        if (season >= 0)
        {
            Prepare(command, """
                SELECT b.provider, b.bindings, s.expires_utc FROM metadata_episode_links b
                JOIN metadata_seasons s USING(title_id, provider, season)
                WHERE b.title_id = $id AND b.season = $season AND s.expires_utc > $now
                """, ("$id", title), ("$season", season), ("$now", now.Ticks));
            using var seasonRow = command.ExecuteReader();
            if (!seasonRow.Read())
                return null;
            source = seasonRow.GetString(0);
            bindings = JsonSerializer.Deserialize<EpisodeBinding[]>(seasonRow.GetString(1))!;
            until = new(seasonRow.GetInt64(2), DateTimeKind.Utc);
        }
        var galleries = new List<ArtworkGallery>();
        Prepare(command, """
            SELECT provider, external_id, expires_utc, candidates FROM artwork_galleries
            WHERE title_id = $id AND season = $season AND expires_utc > $now
            """, ("$id", title), ("$season", season), ("$now", now.Ticks));
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                galleries.Add(new(rows.GetString(0), rows.GetString(1), new(rows.GetInt64(2), DateTimeKind.Utc),
                    JsonSerializer.Deserialize<ArtworkCandidate[]>(rows.GetString(3))!));
        // В 5.6.1 при готовом фоне TMDB КП ID мог остаться только в галерее логотипа.
        if (kp == null && galleries.Where(g => g.Provider is MovieLookup.PK or MovieLookup.KU)
            .Select(g => g.Id).Distinct().ToArray() is [var galleryId] && TmdbLookup.IsId(galleryId))
            kp = new(MovieLookup.KpId, galleryId);
        var choices = new List<ArtworkChoice>();
        Prepare(command, """
            SELECT role, episode_id, provider, score, file_key, url_hash, refresh_utc, expires_utc, language, fetched_utc
            FROM artwork_files WHERE title_id = $id AND season = $season AND expires_utc > $now
            """, ("$id", title), ("$season", season), ("$now", now.Ticks));
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                choices.Add(new(Enum.Parse<ArtworkRole>(rows.GetString(0)), rows.GetInt64(1), rows.GetString(2),
                    rows.GetInt32(3), rows.GetString(4), rows.GetString(5), new(rows.GetInt64(6), DateTimeKind.Utc),
                    new(rows.GetInt64(7), DateTimeKind.Utc), rows.IsDBNull(8) ? null : rows.GetString(8), rows.GetInt64(9)));
        var duePicks = new List<DuePick>();
        if (season < 0 && llm == null && manual == null)
        {
            Prepare(command, """
                SELECT provider, external_id, url_hash, file_key, role FROM artwork_picks
                WHERE title_id = $id AND refresh_utc <= $now AND expires_utc > $now AND role <> 'Draft'
                """, ("$id", title), ("$now", now.Ticks));
            using var rows = command.ExecuteReader();
            while (rows.Read())
                duePicks.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4)));
        }
        var files = links[0].Kind == "Series" ? ReadFiles(command, title).Select(f => f.File).ToArray() : [];
        return new(title, season, generation, revision, failures, selectionVersion, links, galleries.ToArray(), choices,
            ArtworkSettings(command), files, bindings, source == null ? null : ReadSeries(command, title, source),
            until, source, kp, manual) { ImproveStage = stage, ImproveFailures = improveFailures,
                LlmRevision = llm, Draft = draft, DuePicks = [.. duePicks] };
    }

    internal bool ArtworkCurrent(ArtworkJob job, DateTime now, Action<SqliteCommand>? write = null)
    {
        if (now >= job.Until)
            return false;
        using var db = folders.Open();
        using var transaction = db.BeginTransaction(deferred: write == null);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (!CheckArtwork(command, job, now, write != null))
            return false;
        write?.Invoke(command);
        transaction.Commit();
        return true;
    }

    private bool CheckArtwork(SqliteCommand command, ArtworkJob job, DateTime now, bool verifyLinks)
    {
        if (job.Until <= now || job.LlmRevision != null && movies?.Llm.ArtworkRevision != job.LlmRevision)
            return false;
        Prepare(command, """
            SELECT i.fingerprint FROM artwork_jobs j JOIN metadata_inputs i USING(title_id)
            WHERE j.title_id = $id AND j.season = $season AND j.revision = $revision
            AND i.active AND i.dirty = 0 AND i.generation = $generation AND i.rules_version = $rules
            """, ("$id", job.Title), ("$season", job.Season), ("$revision", job.Revision),
            ("$generation", job.Generation), ("$rules", RulesVersion));
        if (command.ExecuteScalar() is not string fingerprint ||
            !ArtworkSettings(command).OrderBy(p => p.Key).SequenceEqual(job.Settings.OrderBy(p => p.Key)))
            return false;
        return !verifyLinks || ReadInput(command, job.Title)?.Fingerprint == fingerprint && job.Links.All(l =>
            ReadLink(command, job.Title, now, l.Provider).Snapshot == l);
    }

    internal bool CacheGallery(ArtworkJob job, ArtworkGallery gallery, DateTime now) =>
        ArtworkCurrent(job, now, c => SaveGallery(c, job.Title, job.Season, gallery));

    internal bool PublishArtwork(ArtworkJob job, ArtworkChoice choice, ArtworkImage image,
        ArtworkGallery gallery, ArtworkCandidate candidate, DateTime now) => choice.Until > now &&
        ArtworkCurrent(job, now, command => Execute(command, """
            INSERT OR REPLACE INTO artwork_files(title_id, season, role, episode_id, provider, external_id, tmdb_image,
                language, score, file_key, url_hash, mime, width, height, size, fetched_utc, refresh_utc, expires_utc)
            VALUES ($id, $season, $role, $episode, $provider, $external, $tmdbImage, $language, $score, $key, $hash,
                $mime, $width, $height, $size, $now, $refresh, $expires)
            """, ("$id", job.Title), ("$season", job.Season), ("$role", choice.Role.ToString()),
            ("$tmdbImage", candidate.Url.StartsWith(TmdbRoutes.Images, StringComparison.Ordinal)),
            ("$episode", choice.Episode), ("$provider", choice.Provider), ("$external", gallery.Id),
            ("$language", candidate.Language), ("$score", choice.Score), ("$key", image.Key), ("$hash", choice.Hash),
            ("$mime", image.Mime), ("$width", image.Width), ("$height", image.Height), ("$size", image.Size),
            ("$now", now.Ticks), ("$refresh", choice.Refresh.Ticks), ("$expires", choice.Until.Ticks)));

    internal bool FinishArtwork(ArtworkJob job, DateTime now, DateTime next, bool failed, int version = ArtworkVersion) =>
        ArtworkCurrent(job, now, command => Execute(command, """
            UPDATE artwork_jobs SET next_utc = MIN($next, COALESCE((
                SELECT MIN(refresh_utc) FROM artwork_picks WHERE title_id = $id AND season = $season AND refresh_utc > $now
            ), $next)), failures = $failures, revision = revision + 1,
                selection_version = $version, manual_utc = CASE WHEN $failures > 0 THEN manual_utc END,
                improve_stage = CASE WHEN improve_stage = 'Waiting' AND ($failures = 0 OR EXISTS (
                    SELECT 1 FROM artwork_files WHERE title_id = $id AND role = 'Backdrop' AND expires_utc > $now))
                    THEN 'Backdrop' ELSE improve_stage END
            WHERE title_id = $id AND season = $season
            """, ("$id", job.Title), ("$season", job.Season), ("$next", next.Ticks),
            ("$failures", failed ? Math.Min(job.Failures + 1, 10) : 0), ("$version", version), ("$now", now.Ticks)));
}
