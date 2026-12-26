using System.Text.Json;
using Cinplex.Server.BluRay;

namespace Cinplex.Server.Library;

internal sealed partial class AssetWriter
{
    internal void SaveDisc(long place, long asset, AssetMatch match, DiscAnalysis analysis, string json, long scan)
    {
        // Смена одного только XML не меняет номер или временную шкалу MPLS.
        // Для дисков с годом повторим локальный разбор в той же транзакции.
        using var reparse = Query("""
            UPDATE recognition_results SET rules_version = 0
            WHERE entry_id = $place AND decision = 'MainPlaylist' AND EXISTS (
                SELECT 1 FROM bluray_discs d WHERE d.entry_id = $place
                  AND json_extract(d.analysis, '$.DiscNames') IS NOT json_extract($json, '$.DiscNames'))
            """, ("$place", place), ("$json", json));
        reparse.ExecuteNonQuery();
        using var names = Query("""
            UPDATE metadata_inputs SET dirty = 1, generation = generation + 1
            WHERE dirty = 0 AND title_id IN (
                SELECT c.title_id FROM catalog_links c JOIN bluray_discs d ON d.entry_id = c.entry_id
                JOIN recognition_results r ON r.entry_id = c.entry_id
                WHERE c.entry_id = $place AND r.reason = 'LocalDisc'
                  AND json_extract(d.analysis, '$.DiscNames') IS NOT json_extract($json, '$.DiscNames'))
            """, ("$place", place), ("$json", json));
        names.ExecuteNonQuery();
        // При переезде переносим закрепление вместе с BDMV. Проверку номера
        // и ключа по новому снимку выполняет DiscDetails.Main.
        using var save = Query("""
            INSERT INTO bluray_discs(entry_id, analysis, manual_number, manual_key)
            SELECT $place, $analysis, d.manual_number, d.manual_key
            FROM (SELECT 1) LEFT JOIN bluray_discs d ON d.entry_id = (
                SELECT l.entry_id FROM asset_locations l JOIN bluray_discs b ON b.entry_id = l.entry_id
                WHERE l.asset_id = $asset AND (l.entry_id <> $place OR NOT $replaced)
                ORDER BY l.entry_id = $place DESC, l.entry_id DESC LIMIT 1
            )
            WHERE true
            ON CONFLICT(entry_id) DO UPDATE SET analysis = excluded.analysis,
                manual_number = excluded.manual_number, manual_key = excluded.manual_key
            RETURNING manual_number, manual_key
            """, ("$place", place), ("$analysis", json), ("$asset", asset), ("$replaced", match.Replaced));
        DiscDetails disc;
        using (var row = save.ExecuteReader())
        {
            row.Read();
            disc = new(analysis, row.IsDBNull(0) ? null : row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1));
        }
        SelectVariant(place, asset, disc, scan);
    }

    internal void SelectVariant(long place, long asset, DiscDetails disc, long? scan = null)
    {
        // CLPI мог измениться и для закреплённой версии, которая перестала
        // быть доступной, или для другого ранее выбранного монтажа.
        var whole = disc.Analysis.Playlists.Where(p => p.Issue is null && p.Items is [{ Extent: ClipExtent.Whole }])
            .Select(p => p.TimelineKey()).Distinct();
        using var revoke = Query("""
            UPDATE video_variants SET redirect_id = NULL WHERE redirect_id IS NOT NULL AND id IN (
                SELECT variant_id FROM variant_sources WHERE asset_id = $asset
                    AND timeline_key NOT IN (SELECT value FROM json_each($whole))
            )
            """, ("$asset", asset), ("$whole", JsonSerializer.Serialize(whole)));
        revoke.ExecuteNonQuery();
        var main = disc.Main;
        var variant = main is null ? null : PlaylistVariant(place, asset, main, scan);
        using var update = Query("UPDATE asset_locations SET variant_id = $variant WHERE entry_id = $place",
            ("$place", place), ("$variant", variant));
        update.ExecuteNonQuery();
    }

    private long? PlaylistVariant(long place, long asset, Playlist playlist, long? scan)
    {
        using var query = Query("""
            SELECT e.path_key, l.asset_id, l.variant_id
            FROM media_entries d JOIN media_folders f ON f.id = d.source_id
            JOIN media_entries e ON e.source_id = d.source_id AND e.parent_key = d.path_key ||
                CASE WHEN d.path_key = '' AND upper(substr(f.path, -5)) = '\BDMV'
                    THEN 'STREAM\' ELSE 'BDMV\STREAM\' END
            JOIN asset_locations l ON l.entry_id = e.id
            WHERE d.id = $place AND e.kind = 'Clip' AND e.present AND ($scan IS NULL OR e.seen = $scan)
            """, ("$place", place), ("$scan", scan));
        var streams = new Dictionary<string, (long Asset, long Variant)>();
        using (var rows = query.ExecuteReader())
        {
            while (rows.Read())
            {
                var name = Path.GetFileName(rows.GetString(0));
                if (name.EndsWith(".M2TS", StringComparison.Ordinal))
                    streams[name[..^5]] = (rows.GetInt64(1), rows.GetInt64(2));
            }
        }

        // TimelineKey описывает номера и границы, но по тем же именам могли
        // заменить один или несколько M2TS. Фиксируем и состав физических клипов.
        var ids = new List<long>();
        foreach (var clip in playlist.Items.Select(i => i.Clip).Distinct())
        {
            if (!streams.TryGetValue(clip, out var stream))
                return null;
            ids.Add(stream.Asset);
        }
        var variant = Variant(asset, playlist.TimelineKey(), JsonSerializer.Serialize(ids));

        // У монтажа остаётся собственный ID. Пока CLPI подтверждает точное
        // равенство, старые ссылки и новое открытие ведут к ID прямого клипа.
        // При опровержении возвращаем отдельную историю, ничего не копируя.
        long? direct = playlist.Items is [{ Extent: ClipExtent.Whole } item] ? streams[item.Clip].Variant : null;
        using var redirect = Query("UPDATE video_variants SET redirect_id = $direct WHERE id = $variant",
            ("$direct", direct), ("$variant", variant));
        redirect.ExecuteNonQuery();
        return variant;
    }
}
