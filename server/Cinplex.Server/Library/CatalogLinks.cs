using Cinplex.Server.Metadata;
using Cinplex.Server.Recognition;

namespace Cinplex.Server.Library;

internal sealed partial class CatalogWriter
{
    private void Save(List<TitleGroup> groups)
    {
        // Сначала резервируем точные совпадения, включая вернувшиеся карточки.
        // Если к существующим сериям добавился год или перевод, сохраняем ID
        // по прежней связи. При разделении один ID нельзя выдать двум группам.
        var assigned = new Dictionary<TitleGroup, long>();
        var taken = new HashSet<long>();
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            using var find = Query("SELECT id FROM titles WHERE signature = $key", ("$key", group.Signature));
            if (find.ExecuteScalar() is long known)
            {
                assigned.Add(group, known);
                taken.Add(known);
            }
        }

        foreach (var group in groups.OrderByDescending(g => g.Items.Length).ThenBy(g => g.Signature, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!assigned.TryGetValue(group, out long title))
            {
                var old = group.Items.Where(i => i.PreviousTitle.HasValue)
                    .GroupBy(i => i.PreviousTitle!.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
                    .Select(g => g.Key).FirstOrDefault(id => !taken.Contains(id) && CanReuse(id, group));
                using var write = Query(old == 0 ? """
                    INSERT INTO titles(kind, year, signature) VALUES ($kind, $year, $key) RETURNING id
                    """ : """
                    UPDATE titles SET year = $year, signature = $key WHERE id = $id RETURNING id
                    """, ("$kind", group.Series ? "Series" : "Movie"), ("$year", group.Year),
                    ("$key", group.Signature), ("$id", old));
                title = (long)write.ExecuteScalar()!;
                taken.Add(title);
            }

            Execute("DELETE FROM title_names WHERE title_id = $id", ("$id", title));
            foreach (var name in group.Names)
                Execute("""
                    INSERT INTO title_names(title_id, name_key, name, script, role, source)
                    VALUES ($id, $key, $text, $script, $role, $source)
                    """, ("$id", title), ("$key", name.Key), ("$text", name.Text),
                    ("$script", name.Script.ToString()), ("$role", name == group.Names[0] ? "Display" : "Alternate"),
                    ("$source", name.Source.ToString()));

            if (group.Series)
                SaveEpisodes(title, group.Items);
            foreach (var item in group.Items)
            {
                if (!group.Series)
                    Link(item, "Movie", title);
                Execute("""
                    UPDATE recognition_results SET recognized = $ok, reason = $reason, last_title_id = $id
                    WHERE entry_id = $entry AND (recognized <> $ok OR reason <> $reason OR last_title_id IS NOT $id)
                    """, ("$id", title), ("$entry", item.Entry), ("$ok", !group.Local), ("$reason", group.Reason));
            }
            foreach (var extra in group.Extras)
            {
                Link(extra, "Extra", title);
                Result(extra.Entry, true, "UniqueOwner");
            }
            if (!group.Series && group.Items is [var movie] &&
                movie.Name.Evidence.Any(p => p.Source == NameSource.Container))
            {
                using var command = transaction.Connection!.CreateCommand();
                command.Transaction = transaction;
                MetadataStore.KeepConfirmedMovie(command, title);
            }
        }
    }

    private bool CanReuse(long title, TitleGroup group)
    {
        // После уточнения правил пометка издания могла уйти из названия.
        // Проверяем прежнее написание только для уже связанного варианта.
        var previousNames = group.Names.Select(n => n.Key).Concat(
            group.Items.Where(i => i.Name.Edition != null).SelectMany(i =>
                i.Name.Titles.Select(t => $"{t.Key} {i.Name.Edition!.ToUpperInvariant()}")));
        using var compatible = Query("""
            SELECT 1 FROM titles t WHERE t.id = $id AND t.kind = $kind
              AND (t.year IS NULL OR $year IS NULL OR t.year = $year)
              AND (t.signature LIKE 'local:%' OR EXISTS (
                  SELECT 1 FROM title_names WHERE title_id = t.id AND name_key IN (SELECT value FROM json_each($names))))
            """, ("$id", title), ("$kind", group.Series ? "Series" : "Movie"), ("$year", group.Year),
            ("$names", System.Text.Json.JsonSerializer.Serialize(previousNames.Distinct())));
        if (compatible.ExecuteScalar() is null)
            return false;
        // Пока корень был отключён, могла исчезнуть пара названий, соединявшая
        // его с другой группой. Не отдаём ID, который по-прежнему занят вне
        // пересчитываемых ключей. Их связи уже сняты в этой транзакции.
        using var check = Query("""
            SELECT 1 FROM catalog_links c JOIN media_entries e ON e.id = c.entry_id
            JOIN media_folders f ON f.id = e.source_id
            WHERE f.enabled AND e.present AND (c.title_id = $id OR c.episode_id IN (
                SELECT id FROM episodes WHERE series_id = $id))
            LIMIT 1
            """, ("$id", title));
        return check.ExecuteScalar() is null;
    }

    private void SaveEpisodes(long title, CatalogItem[] items)
    {
        var links = items.SelectMany(item => item.Name.Episodes.Select((number, ordinal) =>
            (Item: item, Season: item.Name.Season!.Value, Number: number, Ordinal: ordinal)));
        foreach (var episode in links.GroupBy(e => (e.Season, e.Number)))
        {
            token.ThrowIfCancellationRequested();
            // Название общего файла нельзя приписать каждой серии.
            var names = episode.Where(e => e.Item.Name.Episodes.Length == 1)
                .Select(e => e.Item.Name.EpisodeTitle).OfType<string>().Order(StringComparer.Ordinal)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            using var command = Query("""
                INSERT INTO episodes(series_id, season_no, episode_no, name) VALUES ($title, $season, $number, $name)
                ON CONFLICT(series_id, season_no, episode_no) DO UPDATE SET name = excluded.name RETURNING id
                """, ("$title", title), ("$season", episode.Key.Season), ("$number", episode.Key.Number),
                ("$name", names.Length == 1 ? names[0] : null));
            var id = (long)command.ExecuteScalar()!;
            foreach (var link in episode)
                Link(link.Item, "Episode", null, id, link.Ordinal);
        }
    }

    private void Link(CatalogItem item, string role, long? title, long? episode = null, int ordinal = 0)
    {
        token.ThrowIfCancellationRequested();
        Execute("""
            INSERT INTO catalog_links(entry_id, variant_id, ordinal, role, title_id, episode_id, edition, disc_number)
            VALUES ($entry, $variant, $ordinal, $role, $title, $episode, $edition, $disc)
            """, ("$entry", item.Entry), ("$variant", item.Variant), ("$ordinal", ordinal), ("$role", role),
            ("$title", title), ("$episode", episode), ("$edition", item.Name.Edition),
            ("$disc", item.Name.Used.Select(p => p.DiscNumber).FirstOrDefault(n => n.HasValue)));
    }
}
