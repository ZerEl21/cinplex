using Cinplex.Server.Recognition;

namespace Cinplex.Server.Library;

public sealed partial class LibraryStore
{
    // Используем тот же переход, что и при чтении дерева. Точка назначения
    // всегда самостоятельный вход файла, у него нет дальнейших переходов.
    internal long? ResolveVariant(long id)
    {
        using var db = folders.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT COALESCE(redirect_id, id) FROM video_variants WHERE id = $id";
        query.Parameters.AddWithValue("$id", id);
        return (long?)query.ExecuteScalar();
    }

    // До 4.3 File ID не сохранялся. Из старой базы не выводим переезды.
    // Сначала выдаём ID всем файлам, затем используем их при разборе сохранённых
    // снимков дисков. Сама привязка служит отметкой завершённой работы.
    internal IEnumerable<int> Backfill(CancellationToken token)
    {
        using var db = folders.Open();
        foreach (var discs in new[] { false, true })
        {
            long after = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var transaction = db.BeginTransaction();
                using var read = db.CreateCommand();
                read.Transaction = transaction;
                read.CommandText = """
                    SELECT e.id, e.relative_path, e.kind, e.size, e.modified_utc
                    FROM media_entries e LEFT JOIN asset_locations l ON l.entry_id = e.id
                    WHERE e.id > $after AND l.entry_id IS NULL AND e.kind <> 'Folder'
                      AND (e.kind = 'BluRay') = $discs
                    ORDER BY e.id LIMIT 256
                    """;
                read.Parameters.AddWithValue("$after", after);
                read.Parameters.AddWithValue("$discs", discs);
                var entries = new List<LibraryEntry>();
                using (var rows = read.ExecuteReader())
                {
                    while (rows.Read())
                        entries.Add(new LibraryEntry(rows.GetString(1), Enum.Parse<EntryKind>(rows.GetString(2)),
                            rows.IsDBNull(3) ? null : rows.GetInt64(3), rows.IsDBNull(4) ? null : rows.GetInt64(4),
                            rows.GetInt64(0)));
                }
                if (entries.Count == 0)
                    break;

                var writer = new AssetWriter(transaction);
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    var asset = writer.Bind(entry.Id, entry, default);
                    if (discs && ReadDisc(read, entry.Id) is { } disc)
                        writer.SelectVariant(entry.Id, asset, disc);
                    after = entry.Id;
                }
                token.ThrowIfCancellationRequested();
                transaction.Commit();
                yield return entries.Count;
            }
        }
    }

    // В отличие от технического анализа здесь хватает индекса, в том числе
    // для временно недоступных корней. Версия результата служит отметкой готовности.
    internal IEnumerable<int> BackfillCatalog(CancellationToken token)
    {
        using var db = folders.Open();
        long after = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var transaction = db.BeginTransaction();
            using var read = db.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = """
                SELECT e.id FROM media_entries e JOIN asset_locations l ON l.entry_id = e.id
                LEFT JOIN recognition_results r ON r.entry_id = e.id
                WHERE e.id > $after AND e.kind <> 'Folder' AND r.rules_version IS NOT $version
                ORDER BY e.id LIMIT 256
                """;
            read.Parameters.AddWithValue("$version", VideoName.RulesVersion);
            read.Parameters.AddWithValue("$after", after);
            var entries = new List<long>();
            using (var rows = read.ExecuteReader())
                while (rows.Read())
                    entries.Add(rows.GetInt64(0));
            if (entries.Count == 0)
                yield break;
            new CatalogWriter(transaction, token).Refresh(entries);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            folders.NotifyCatalog();
            after = entries[^1];
            yield return entries.Count;
        }
    }
}
