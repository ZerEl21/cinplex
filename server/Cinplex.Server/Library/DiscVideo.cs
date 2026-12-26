using System.Text.Json;
using Cinplex.Server.BluRay;
using Cinplex.Server.Probe;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

public sealed partial class LibraryStore
{
    // Собираем сведения из актуальных анализов клипов прямо в транзакции
    // чтения карточки. Смена MPLS не требует сбрасывать отдельный кеш диска.
    private static LibraryEntry WithDiscAnalysis(SqliteCommand command, LibraryEntry disc, Playlist main)
    {
        if (disc.VariantId == null || main.MultiAngle)
            return disc;
        var names = main.Items.Select(i => i.Clip).Distinct().ToArray();
        var duration = (main.Duration + 22) / 45;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$disc", disc.Id);
        command.Parameters.AddWithValue("$names", JsonSerializer.Serialize(names));
        command.CommandText = """
            SELECT a.video, a.tracks
            FROM media_entries d JOIN media_folders f ON f.id = d.source_id
            JOIN asset_locations l ON l.entry_id = d.id
            JOIN variant_sources s ON s.variant_id = l.variant_id
            JOIN json_each($names) n
            JOIN media_entries e ON e.source_id = d.source_id AND e.path_key = d.path_key ||
                CASE WHEN d.path_key = '' AND upper(substr(f.path, -5)) = '\BDMV'
                    THEN 'STREAM\' ELSE 'BDMV\STREAM\' END || n.value || '.M2TS'
            JOIN asset_locations c ON c.entry_id = e.id AND c.asset_id = json_extract(s.clip_ids, '$[' || n.key || ']')
            JOIN video_analysis a ON a.entry_id = e.id AND a.data_revision = e.data_revision
                AND a.size = e.size AND a.modified_utc = e.modified_utc
            WHERE d.id = $disc AND e.kind = 'Clip' AND e.present AND NOT e.unreadable AND a.video IS NOT NULL
            """;
        using var rows = command.ExecuteReader();
        VideoInfo? video = null;
        Tracks? tracks = null;
        var count = 0;
        while (rows.Read())
        {
            var part = JsonSerializer.Deserialize<VideoInfo>(rows.GetString(0))!;
            var sound = JsonSerializer.Deserialize<Tracks>(rows.GetString(1))!;
            // Суммарную скорость одного M2TS нельзя переносить на монтаж.
            if (names.Length > 1)
                part = part with { TotalBitRate = null, BitRate = null };
            part = part with { DurationMs = duration };
            if (video != null && video != part)
                return disc;
            video = part;
            tracks = tracks == null ? sound : new Tracks(
                tracks.Audio.SequenceEqual(sound.Audio) ? tracks.Audio : [],
                tracks.Subtitles.SequenceEqual(sound.Subtitles) ? tracks.Subtitles : []);
            count++;
        }
        return count == names.Length ? disc with { Video = video, Tracks = tracks } : disc;
    }
}
