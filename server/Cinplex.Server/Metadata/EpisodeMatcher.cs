using System.Text.RegularExpressions;
using static Cinplex.Server.Metadata.MovieLookup;

namespace Cinplex.Server.Metadata;

// Внутри запроса позиции файлов и группы из одного источника обозначены
// порядковыми номерами. Пути и локальные ID остаются в хранилище.
internal sealed record EpisodeFile(int Season, int[] Numbers, int Group, string? Label = null,
    DateOnly? Date = null, int? Year = null, string? TmdbEpisode = null, bool Dvd = false, bool Conflict = false);

internal sealed record RemoteEpisode(int Position, int Season, int Number, string? Id,
    string? Name, DateOnly? Date, string? Alias = null, int[]? Block = null,
    string? Still = null);
internal sealed record EpisodeOrder(string Id, RemoteEpisode[] Episodes);
internal sealed record SeasonSnapshot(int Number, string? Name, EpisodeOrder[] Orders,
    DateTime ExpiresUtc, DateTime? RefreshUtc = null, bool IncompleteOrders = false, int? PremiereYear = null,
    ArtworkCandidate[]? Posters = null)
{
    // У старых снимков нет отдельного года сезона. Не считаем первым
    // выпуском произвольную серию из неполной коллекции.
    internal int? StartYear
    {
        get
        {
            if (Number == 0)
                return null;
            if (PremiereYear is >= 1888)
                return PremiereYear;
            var first = Orders.Where(o => o.Id == EpisodeMatcher.Standard).SelectMany(o => o.Episodes)
                .Where(e => e.Season == Number && e.Number == 1).Take(2).ToArray();
            return first.Length == 1 ? first[0].Date?.Year : null;
        }
    }
}
internal sealed record EpisodeDecision(int File, int Ordinal, string Reason,
    string? Order = null, RemoteEpisode? Episode = null);

internal static class EpisodeMatcher
{
    internal const string Standard = "standard";
    private static readonly Regex Numbered = new(
        @"^(?:(?:серия|эпизод|часть|глава|episode|part|chapter|ep|e)\s*#?\s*)?\d{1,4}$|^\d{1,4}\s*(?:серия|эпизод)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Combined = new(
        @"^(?:серии|эпизоды|episodes)\s+([0-9]{1,3}(?:\s*(?:[-–—,+&]|и|and)\s*[0-9]{1,3})+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string? Meaningful(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !Numbered.IsMatch(Key(name)) ? name : null;

    // Только явный список либо диапазон в заголовке поставщика. Пропущенный
    // номер, двойная длительность и совпадение числа файлов ничего не доказывают.
    internal static int[]? Block(string? name, int first)
    {
        if (name == null || Combined.Match(name) is not { Success: true } match)
            return null;
        var list = match.Groups[1].Value;
        var numbers = Regex.Matches(list, "[0-9]+").Select(m => int.Parse(m.Value)).ToArray();
        if (numbers[0] != first || numbers.Contains(0) || numbers.Distinct().Count() != numbers.Length)
            return null;
        if (list.IndexOfAny(['-', '–', '—']) >= 0)
            return numbers.Length == 2 && numbers[1] > first && numbers[1] - first < 100
                ? Enumerable.Range(first, numbers[1] - first + 1).ToArray() : null;
        return numbers;
    }

    internal static bool HasNames(IEnumerable<EpisodeFile> files) => files
        .Where(f => !f.Conflict && f.Numbers.Length == 1 && Meaningful(f.Label) != null)
        .GroupBy(f => (f.Group, Label: Key(f.Label!))).Where(g => g.Select(f => f.Numbers[0]).Distinct().Count() == 1)
        .Select(g => g.Key.Label).Distinct().Count() >= 2;

    internal static bool NeedsOrders(EpisodeFile[] files) =>
        files.Any(f => f.TmdbEpisode != null || f.Date.HasValue || f.Dvd) || HasNames(files);

    internal static bool ProvesSeries(EpisodeFile[] files, SeasonSnapshot snapshot)
    {
        var decisions = Bind(files, snapshot);
        return decisions.Where(d => d.Episode != null && files[d.File].Numbers.Length == 1 &&
                Meaningful(files[d.File].Label) is { } label && Named(d.Episode, label))
            .DistinctBy(d => files[d.File].Numbers[0]).Select(d => Key(files[d.File].Label!)).Distinct().Count() >= 2;
    }

    // У разных порядков могут расходиться ID на одной позиции. Для
    // идентификации сериала достаточно совместимой нумерации каждой копии.
    // Публикация имён и кадров ниже всё равно требует однозначного ID.
    internal static bool SupportsSeries(EpisodeFile[] files, SeasonSnapshot snapshot)
    {
        if (snapshot.IncompleteOrders || files.Length == 0 || files.Any(f => f.Conflict))
            return false;
        foreach (var group in files.GroupBy(f => f.Group))
        {
            var copy = group.Select(f => f with { Dvd = false }).ToArray();
            if (!snapshot.Orders.Any(order =>
                Bind(copy, snapshot with { Orders = [order] }).All(d => d.Episode != null)))
                return false;
        }
        return true;
    }

    private static bool Named(RemoteEpisode episode, string label) =>
        new[] { episode.Name, episode.Alias }.OfType<string>().Any(name => Key(name) == Key(label));

    // Подпись файла тоже подходит, если это русское название, а не номер.
    internal static bool NeedsName(EpisodeDecision decision, EpisodeFile[] files) =>
        decision.Episode is { Block: null } episode && SeasonLookup.Ru(Meaningful(episode.Name)) == null &&
        SeasonLookup.Ru(Meaningful(files[decision.File].Label)) == null;

    // Сериал и локальная привязка уже проверены. У разных поставщиков
    // даты премьер могут отличаться. Сверяем нумерацию и явные имена.
    internal static SeasonSnapshot Supplement(SeasonSnapshot season, SeasonSnapshot other)
    {
        if (season.Number != other.Number || season.Orders is not [{ Id: Standard } original] ||
            other.Orders is not [{ Id: Standard } translated] || season.IncompleteOrders || other.IncompleteOrders)
            return season;

        var primary = original.Episodes.ToLookup(e => e.Number);
        var backup = translated.Episodes.ToLookup(e => e.Number);
        // У одинаково пронумерованных обычных сезонов достаточно структуры.
        // При разном составе и для S00 дополнительно требуется точное имя.
        var aligned = season.Number > 0 && primary.Count == backup.Count &&
            original.Episodes.All(e => Ordinary(e) && primary[e.Number].Count() == 1 &&
                backup[e.Number].Count() == 1 && Ordinary(backup[e.Number].Single()) &&
                Compatible(e, backup[e.Number].Single()));
        bool Ordinary(RemoteEpisode e) => e.Season == season.Number && e.Position == e.Number && e.Block == null;
        static bool Compatible(RemoteEpisode row, RemoteEpisode text) =>
            row.Name == null || text.Name == null || Named(text, row.Name);

        RemoteEpisode Fill(RemoteEpisode row)
        {
            if (!Ordinary(row) || primary[row.Number].Count() != 1 || backup[row.Number].Count() != 1)
                return row;
            var text = backup[row.Number].Single();
            if (!Ordinary(text) || !aligned && (row.Name == null || !Named(text, row.Name)))
                return row;
            return row with
            {
                Name = SeasonLookup.Ru(row.Name) ?? SeasonLookup.Ru(text.Name) ?? row.Name,
                Alias = row.Alias ?? (SeasonLookup.Ru(row.Name) == null ? row.Name : null) ?? text.Alias
            };
        }
        return season with
        {
            Orders = [new(Standard, original.Episodes.Select(Fill).ToArray())],
            PremiereYear = season.StartYear ?? (aligned ? other.StartYear : null)
        };
    }

    internal static EpisodeDecision[] Bind(EpisodeFile[] files, SeasonSnapshot season)
    {
        var results = new List<EpisodeDecision>();
        var startYear = season.StartYear;
        var indexed = files.Select((file, i) => (file, i)).ToArray();
        var labels = indexed.Where(x => x.file.Numbers.Length == 1 && Meaningful(x.file.Label) != null)
            .GroupBy(x => (x.file.Group, Key(x.file.Label!))).Where(g => g.Select(x => x.file.Numbers[0]).Distinct().Count() == 1)
            .SelectMany(g => g.Select(x => x.i)).ToHashSet();
        foreach (var group in indexed.GroupBy(x => x.file.Group))
        {
            // Две копии одного номера в одной папке могут принадлежать разным
            // порядкам. Не распространяем свидетельства одной копии на другую.
            var repeated = group.SelectMany(x => x.file.Numbers).GroupBy(n => n).Any(g => g.Count() > 1);
            foreach (var batch in group.GroupBy(x => repeated ? x.i : -1))
                Resolve(batch.Select(x => x.i).ToArray());
        }
        return results.ToArray();

        void Resolve(int[] indices)
        {
            var parts = indices.SelectMany(i => files[i].Numbers.Select((n, ordinal) => (i, ordinal, n))).ToArray();
            var orders = season.Orders.Select(o =>
            {
                var byNumber = o.Episodes.SelectMany(e => (e.Block ?? [e.Position]).Select(number => (number, e)))
                    .ToLookup(x => x.number, x => x.e);
                return (o.Id, Map: parts.Select(p =>
                {
                    var file = files[p.i];
                    var rows = byNumber[p.n].Take(2).ToArray();
                    if (rows.Length != 1 || file.Conflict)
                        return null;
                    var row = rows[0];
                    if (row.Block != null && !row.Block.SequenceEqual(file.Numbers))
                        return null;
                    if (file.Numbers.Length > 1 && file.TmdbEpisode != null ||
                        file.Numbers.Length == 1 && (file.TmdbEpisode != null && file.TmdbEpisode != row.Id ||
                        labels.Contains(p.i) && !Named(row, file.Label!) ||
                        file.TmdbEpisode == null && file.Date.HasValue && file.Date != row.Date ||
                        file.TmdbEpisode == null && file.Year.HasValue && row.Date.HasValue &&
                            file.Year != startYear && file.Year != row.Date.Value.Year))
                        return null;
                    return row;
                }).ToArray());
            }).ToArray();
            var viable = orders.Where(o => o.Map.All(e => e != null)).ToArray();
            // При конфликте даже с последней схемой не переносим согласие
            // на соседние номера. Сравниваем только один и тот же внешний ID.
            // Пропуск одного номера в группе не подтверждает порядок всех
            // остальных. Без различающих признаков сверяем каждую позицию.
            var compareAll = orders.Length > 1 && !NeedsOrders(indices.Select(i => files[i]).ToArray());
            var candidates = viable.Length == 0 || compareAll ? orders : viable;
            var standard = orders.FirstOrDefault(o => o.Id == Standard);
            var alternative = viable.Length > 0 && !viable.Any(o => o.Id == Standard);
            var proven = !alternative || orders.Except(viable).All(other =>
            {
                var distinct = Enumerable.Range(0, parts.Length).Where(k => other.Map[k] == null &&
                    parts[k].ordinal == 0 && files[parts[k].i].Numbers.Length == 1).Select(k => parts[k].i).ToArray();
                return distinct.Any(i => files[i].TmdbEpisode != null) ||
                    distinct.Count(labels.Contains) >= 2 ||
                    distinct.Select(i => files[i].Date).OfType<DateOnly>().Distinct().Count() >= 2;
            });
            for (var k = 0; k < parts.Length; k++)
            {
                var (i, ordinal, _) = parts[k];
                var chosen = candidates.FirstOrDefault();
                var row = chosen.Map?[k];
                var reason = row == null ? "Mismatch" : "Matched";
                if (season.IncompleteOrders || files[i].Dvd && orders.Length == 1 ||
                    candidates.Skip(1).Any(o => row?.Id == null || o.Map[k]?.Id != row.Id) ||
                    !proven && standard.Map?[k]?.Id != row?.Id)
                    reason = "AmbiguousOrder";
                if (reason != "Matched")
                    results.Add(new(i, ordinal, reason));
                else
                    results.Add(new(i, ordinal, candidates.Length > 1 ? "Common" : reason, chosen.Id, row));
            }
        }
    }
}
