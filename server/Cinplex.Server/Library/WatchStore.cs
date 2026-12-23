using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

internal sealed record WatchProgress(long PositionMs, bool Watched, DateTime LastPlayedUtc);
internal sealed record WatchSession(Guid SessionId, long PositionMs);
internal enum WatchEvent { Save, Exit, Stop, Ended, Unwatched }
internal enum WatchResult { Stale, Unchanged, Saved }

internal sealed record WatchUpdate(Guid SessionId, long Sequence, long PositionMs, long DurationMs, WatchEvent Event)
{
    internal bool Valid => SessionId != Guid.Empty && Sequence > 0 &&
        PositionMs is >= 0 and <= (long.MaxValue / TimeSpan.TicksPerMillisecond) &&
        DurationMs is >= 0 and <= (long.MaxValue / TimeSpan.TicksPerMillisecond) &&
        (DurationMs == 0 || PositionMs <= DurationMs) &&
        (Event != WatchEvent.Unwatched || PositionMs == 0 && DurationMs == 0);

    // Пауза, фон, ошибка или переход без воспроизведения сохраняют только точку.
    internal bool Completed(long duration) => Event == WatchEvent.Ended ||
        Event == WatchEvent.Exit && PositionMs >= 30_000 && duration > 0 &&
        PositionMs * 100 >= duration * (duration < 3_600_000 ? 85 : 90);
}

public sealed partial class LibraryStore
{
    // В дереве и карточке уже стоят конечные ID. При совпадении шкал MPLS и
    // клипа читаем более свежую запись целиком. Обе исходные строки остаются.
    private static void ReadProgress(SqliteCommand command, IEnumerable<LibraryEntry> entries)
    {
        var groups = entries.Where(e => e.VariantId.HasValue).ToLookup(e => e.VariantId!.Value);
        if (groups.Count == 0)
            return;
        foreach (var (id, progress) in LatestProgress(command, groups.Select(g => g.Key)))
            foreach (var entry in groups[id])
                entry.Progress = progress;
    }

    private static Dictionary<long, WatchProgress> LatestProgress(SqliteCommand command, IEnumerable<long> ids)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        command.CommandText = """
            WITH variants(id, original) AS (
                SELECT value, value FROM json_each($ids)
                UNION ALL
                SELECT redirect_id, id FROM video_variants WHERE redirect_id IN (SELECT value FROM json_each($ids))
            )
            SELECT v.id, w.position_ms, w.watched, w.last_played_utc
            FROM variants v JOIN watch_progress w ON w.variant_id = v.original
            WHERE w.last_played_utc IS NOT NULL
            ORDER BY w.last_played_utc DESC, w.variant_id DESC
            """;
        using var rows = command.ExecuteReader();
        var result = new Dictionary<long, WatchProgress>();
        var seen = new HashSet<long>();
        while (rows.Read())
        {
            var id = rows.GetInt64(0);
            // Снятие отметки (0, false) перекрывает и более старую запись
            // связанного клипа. При разделении шкал его история сохранится.
            if (!seen.Add(id) || rows.GetInt64(1) == 0 && !rows.GetBoolean(2))
                continue;
            result.Add(id, new WatchProgress(rows.GetInt64(1), rows.GetBoolean(2),
                new DateTime(rows.GetInt64(3), DateTimeKind.Utc)));
        }
        return result;
    }

    internal WatchSession? StartWatching(long variant, VideoVersion version, long device)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        if (CurrentRevision(db, transaction, variant, version) == null)
            return null;

        var session = Guid.NewGuid();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", variant);
        command.Parameters.AddWithValue("$session", session.ToString("N"));
        command.Parameters.AddWithValue("$device", device);
        command.Parameters.AddWithValue("$version", JsonSerializer.Serialize(version));
        // Открытие не меняет ни отметку, ни дату просмотра. Оно только передаёт
        // право на следующие записи и возвращает точку из той же транзакции.
        command.CommandText = """
            INSERT INTO watch_progress(variant_id, session_id, device_id, video_version)
            SELECT $id, $session, $device, $version WHERE EXISTS (SELECT 1 FROM home_devices WHERE id = $device)
            ON CONFLICT(variant_id) DO UPDATE SET session_id = $session, device_id = $device,
                video_version = $version, sequence = 0
            """;
        if (command.ExecuteNonQuery() != 1)
            return null;
        var position = LatestProgress(command, [variant]).GetValueOrDefault(variant)?.PositionMs ?? 0;
        transaction.Commit();
        return new(session, position);
    }

    private static long? CurrentRevision(SqliteConnection db, SqliteTransaction transaction, long variant, VideoVersion version)
    {
        if (version.Montage != null)
            return ReadPlayback(db, transaction, variant)?.Version == version ? version.Revision : null;
        return VideoLocations(db, variant, transaction).Find(item => item.Matches(version))?.Version.Revision;
    }

    internal WatchResult ReportWatching(long variant, long device, WatchUpdate update)
    {
        if (!update.Valid)
            return WatchResult.Stale;

        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", variant);
        command.Parameters.AddWithValue("$device", device);
        command.Parameters.AddWithValue("$session", update.SessionId.ToString("N"));
        command.Parameters.AddWithValue("$sequence", update.Sequence);
        command.CommandText = """
            SELECT video_version FROM watch_progress
            WHERE variant_id = $id AND device_id = $device AND session_id = $session AND sequence < $sequence
              AND EXISTS (SELECT 1 FROM home_devices WHERE id = $device)
            """;
        if (command.ExecuteScalar() is not string json)
            return WatchResult.Stale;
        var version = JsonSerializer.Deserialize<VideoVersion>(json);
        if (CurrentRevision(db, transaction, variant, version) is not long revision)
            return WatchResult.Stale;

        var unwatch = update.Event == WatchEvent.Unwatched;
        // Устаревшая карточка не должна стереть уже начатый повторный просмотр.
        if (unwatch && LatestProgress(command, [variant]).GetValueOrDefault(variant)?.Watched != true)
            return WatchResult.Stale;

        var duration = update.DurationMs;
        if (duration == 0 && update.Event == WatchEvent.Exit)
        {
            command.Parameters.AddWithValue("$entry", version.Entry);
            command.Parameters.AddWithValue("$revision", revision);
            command.CommandText = """
                SELECT json_extract(video, '$.DurationMs') FROM video_analysis
                WHERE entry_id = $entry AND data_revision = $revision
                """;
            duration = command.ExecuteScalar() as long? ?? 0;
        }
        var watched = update.Completed(duration);
        var save = watched || unwatch || update.PositionMs >= 30_000;
        // LatestProgress использует тот же объект команды и сбрасывает параметры.
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", variant);
        command.Parameters.AddWithValue("$sequence", update.Sequence);
        // Даже пропущенная точка продвигает номер. После выхода ни один пакет
        // этого сеанса больше не может перезаписать итоговую отметку.
        command.Parameters.AddWithValue("$close", update.Event != WatchEvent.Save);
        command.Parameters.AddWithValue("$save", save);
        command.Parameters.AddWithValue("$watched", watched);
        command.Parameters.AddWithValue("$position", watched ? 0 : update.PositionMs);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        command.CommandText = """
            UPDATE watch_progress SET sequence = $sequence,
                session_id = CASE WHEN NOT $close THEN session_id END,
                device_id = CASE WHEN NOT $close THEN device_id END,
                video_version = CASE WHEN NOT $close THEN video_version END,
                position_ms = CASE WHEN $save THEN $position ELSE position_ms END,
                watched = CASE WHEN $save THEN $watched ELSE watched END,
                last_played_utc = CASE WHEN $save THEN $now ELSE last_played_utc END
            WHERE variant_id = $id
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return save ? WatchResult.Saved : WatchResult.Unchanged;
    }
}
