using Cinplex.Server.Metadata;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

internal sealed record CardPicture(string Url, string Provider, int Width, int Height);

public sealed partial class LibraryStore
{
    private static readonly string SelectedArtwork = $"""
        FROM (
            SELECT f.title_id, f.season, f.role, f.episode_id, f.file_key, f.provider, f.width, f.height, f.mime, f.expires_utc
            FROM artwork_files f WHERE f.season <> -1 OR f.role NOT IN ('Backdrop','Logo') OR NOT EXISTS (
                SELECT 1 FROM artwork_picks p JOIN artwork_picks b ON b.title_id = p.title_id AND b.role = 'Backdrop'
                WHERE p.title_id = f.title_id AND p.role = f.role AND p.expires_utc > $now AND b.expires_utc > $now)
            UNION ALL
            SELECT p.title_id, -1, p.role, 0, p.file_key, p.provider, p.width, p.height, p.mime, p.expires_utc
            FROM artwork_picks p JOIN artwork_picks b ON b.title_id = p.title_id AND b.role = 'Backdrop'
            WHERE p.role <> 'Draft' AND b.expires_utc > $now
        ) a JOIN metadata_inputs i ON i.title_id = a.title_id
        WHERE i.active AND i.dirty = 0 AND i.rules_version = {MetadataStore.RulesVersion}
          AND (a.role <> 'Backdrop' OR (a.width >= {ArtworkCandidate.BackdropWidth} AND a.height >= {ArtworkCandidate.BackdropHeight}))
          AND a.expires_utc > $now AND EXISTS (
            SELECT 1 FROM metadata_links l JOIN metadata_snapshots s
              ON s.provider = l.provider AND s.external_id = l.external_id AND s.id_namespace = l.id_namespace
              AND s.object_type = l.object_type AND s.role = 'Title' AND s.language = l.language
            WHERE l.title_id = a.title_id AND s.expires_utc > $now AND
                (a.season = -1 OR (l.provider = a.provider AND EXISTS (
                    SELECT 1 FROM metadata_episode_links b JOIN metadata_seasons m USING(title_id, provider, season)
                    WHERE b.title_id = a.title_id AND b.provider = a.provider AND b.season = a.season
                      AND m.expires_utc > $now))))

        """;

    private static Dictionary<(long, int, string, long), CardPicture> ReadArtwork(SqliteCommand parent, long? id, bool seasons)
    {
        using var command = parent.Connection!.CreateCommand();
        command.Transaction = parent.Transaction;
        command.CommandText = "SELECT a.title_id, a.season, a.role, a.episode_id, a.file_key, a.provider, a.width, a.height " + SelectedArtwork +
            (seasons ? " AND a.season >= 0" : " AND a.season = -1") + (id == null ? "" : " AND a.title_id = $id");
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        if (id.HasValue)
            command.Parameters.AddWithValue("$id", id.Value);
        var pictures = new Dictionary<(long, int, string, long), CardPicture>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var title = rows.GetInt64(0);
            var season = rows.GetInt32(1);
            var role = rows.GetString(2);
            var episode = rows.GetInt64(3);
            var key = rows.GetString(4);
            if (!ArtworkCache.ValidKey(key))
                continue;
            var url = $"/artwork/{title}/{role}/{season}/{episode}/{key}";
            pictures[(title, season, role, episode)] = new(url, rows.GetString(5), rows.GetInt32(6), rows.GetInt32(7));
        }
        return pictures;
    }

    internal (byte[] Bytes, string Mime)? Artwork(long id, string role, int season, long episode,
        string key, Action changed)
    {
        if (!ArtworkCache.ValidKey(key))
            return null;
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT a.mime " + SelectedArtwork + """
            AND a.title_id = $id AND a.role = $role AND a.season = $season AND a.episode_id = $episode AND a.file_key = $key
            AND EXISTS (SELECT 1

            """ + ActiveLinks + """
            WHERE t.id = $id AND c.role <> 'Extra' AND ($season = -1 OR ep.season_no = $season)
              AND ($episode = 0 OR ep.id = $episode))
            """;
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$role", role);
        command.Parameters.AddWithValue("$season", season);
        command.Parameters.AddWithValue("$episode", episode);
        command.Parameters.AddWithValue("$key", key);
        if (command.ExecuteScalar() is not string mime || mime is not ("image/jpeg" or "image/png"))
            return null;
        if (folders.Artwork.Read(key) is { } bytes)
            return (bytes, mime);
        ArtworkCache.Invalidate(folders, key);
        changed();
        return null;
    }
}
