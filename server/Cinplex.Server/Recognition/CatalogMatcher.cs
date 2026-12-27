using System.Text.Json;

namespace Cinplex.Server.Recognition;

internal sealed record CatalogItem(long Entry, long Variant, VideoName Name, long? PreviousTitle);

internal sealed class TitleGroup(CatalogItem[] items, string signature, string reason, bool local = false)
{
    internal CatalogItem[] Items => items;
    internal string Signature => signature;
    internal string Reason => reason;
    internal bool Series => items[0].Name.Kind == NameKind.Episode;
    internal bool Local => local;
    internal int? Year { get; } = local ? null : items.Select(i => i.Name.Year).FirstOrDefault(y => y.HasValue);
    internal NameTitle[] Names { get; } = items.SelectMany(i => local ? i.Name.Titles.Take(1) : i.Name.Titles)
        .OrderBy(t => t.Script).ThenBy(t => t.Source).ThenBy(t => t.Text, StringComparer.Ordinal)
        .DistinctBy(t => t.Key).Take(local ? 1 : 2).ToArray();
    internal List<CatalogItem> Extras { get; } = [];
}

// На входе только текущие наблюдения. Ранее выбранная карточка не является
// доказательством и нужна лишь при сохранении уже принятого решения.
internal sealed class CatalogMatcher
{
    internal Dictionary<long, string> Rejected { get; } = [];

    // У парсера максимум одно название каждой письменности. Неизвестный год,
    // второе имя или ID могут дополнить сведения, но не разрешить противоречие.
    private sealed class Candidate(CatalogItem[] items)
    {
        internal CatalogItem[] Items => items;
        internal VideoName Name => items[0].Name;
        internal List<Candidate> Neighbors { get; } = [];
        internal Dictionary<string, string> Fields { get; } = Facts(items[0].Name)
            .ToDictionary(p => p.Key, p => p.Value);
    }

    private static IEnumerable<KeyValuePair<string, string>> Facts(VideoName name)
    {
        yield return new("kind", name.Kind.ToString());
        if (name.Year is { } year)
            yield return new("year", year.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var title in name.Titles)
            yield return new("name:" + title.Script, title.Key);
        foreach (var hint in name.Used.SelectMany(p => p.Ids).Distinct())
            yield return new("hint:" + hint.Provider, hint.Value);
    }

    private static string Signature(IEnumerable<KeyValuePair<string, string>> fields) =>
        JsonSerializer.Serialize(fields.Distinct().OrderBy(p => p.Key, StringComparer.Ordinal));

    internal static string Signature(VideoName name) => Signature(Facts(name));

    // В сигнатуре распознанной группы уже есть объединение Facts из Used.
    // Не приходится вновь разбирать журнал каждой серии ради тех же ID.
    internal static IdHint[] Hints(string signature) =>
        JsonSerializer.Deserialize<KeyValuePair<string, string>[]>(signature)!
            .Where(p => p.Key.StartsWith("hint:", StringComparison.Ordinal))
            .Select(p => new IdHint(p.Key[5..], p.Value)).ToArray();

    private static bool Agree(IEnumerable<Candidate> candidates) =>
        candidates.SelectMany(c => c.Fields).GroupBy(p => p.Key).All(g => g.Select(p => p.Value).Distinct().Count() == 1);

    internal List<TitleGroup> Match(List<CatalogItem> items, CancellationToken token)
    {
        while (true)
        {
            var groups = Group(items, token);
            AttachExtras(items, groups, token);
            // Локальные карточки не кандидаты на склейку и не владельцы бонусов.
            // Одно и то же изображение у двух файлов ничего не говорит о фильме.
            var linked = groups.SelectMany(g => g.Items.Concat(g.Extras)).Select(i => i.Variant).ToHashSet();
            foreach (var local in items.Where(i => !linked.Contains(i.Variant) && (i.Name.CanShowLocal || i.Name.YearlessFile))
                .GroupBy(i => i.Variant))
            {
                var reason = local.Any(i => i.Name.LocalDisc) ? "LocalDisc" :
                    local.Any(i => i.Name.CanShowLocal) ? "LocalPoster" : "MissingYear";
                groups.Add(new(local.ToArray(), $"local:{local.Key}", reason, local: true));
                foreach (var item in local)
                    Rejected.Remove(item.Entry);
            }

            // Разные жёсткие ссылки могут давать взаимоисключающие имена.
            // Один и тот же вариант не может быть двумя фильмами или разными наборами серий.
            var conflicting = groups.SelectMany(g => g.Items.Concat(g.Extras).Select(i => new
            {
                i.Variant,
                Target = (g, i.Name.Kind, i.Name.Season, Episodes: string.Join(',', i.Name.Episodes))
            })).GroupBy(p => p.Variant).Where(g => g.Select(p => p.Target).Distinct().Skip(1).Any())
                .Select(g => g.Key).ToHashSet();
            if (conflicting.Count == 0)
                return groups;

            // Исключаем противоречивые свидетельства и проверяем оставшихся
            // кандидатов заново. Среди них мог быть владелец дополнения.
            foreach (var item in items)
            {
                if (conflicting.Contains(item.Variant))
                    Rejected[item.Entry] = "ConflictingVariant";
                else
                    Rejected.Remove(item.Entry);
            }
            items = items.Where(i => !conflicting.Contains(i.Variant)).ToList();
        }
    }

    private void AttachExtras(List<CatalogItem> items, List<TitleGroup> groups, CancellationToken token)
    {
        var owners = groups.SelectMany(group => group.Names.Select(n => (n.Key, Group: group)))
            .ToLookup(p => p.Key, p => p.Group);
        foreach (var extra in items.Where(i => i.Name.Decision == NameDecision.ExtraNeedsOwner))
        {
            token.ThrowIfCancellationRequested();
            var matches = FindOwners(extra.Name, owners).Take(2).ToArray();
            if (matches.Length == 1)
                matches[0].Extras.Add(extra);
            else
                Rejected[extra.Entry] = matches.Length > 1 ? "AmbiguousOwner" : "NoOwner";
        }

    }

    private List<TitleGroup> Group(List<CatalogItem> items, CancellationToken token)
    {
        // Сотни серий с одинаковыми признаками участвуют в сравнении один раз.
        var candidates = items.Where(i => i.Name.Kind != NameKind.Unknown)
            .GroupBy(i => Signature(i.Name)).Select(g => new Candidate(g.ToArray())).ToArray();
        var index = candidates.SelectMany(c => c.Name.Titles.Select(n => (n.Key, Candidate: c)))
            .ToLookup(p => p.Key, p => p.Candidate);
        var remaining = new HashSet<Candidate>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            foreach (var other in candidate.Name.Titles.SelectMany(t => index[t.Key]).Distinct())
            {
                if (candidate.Fields.All(p => !other.Fields.TryGetValue(p.Key, out var value) || value == p.Value))
                    candidate.Neighbors.Add(other);
            }

            // Проверяем всех конкурентов сразу, до первой склейки. Например,
            // серия без года подходит двум разным сериалам с одним названием.
            if (Agree(candidate.Neighbors))
                remaining.Add(candidate);
            else
                foreach (var item in candidate.Items)
                    Rejected[item.Entry] = "AmbiguousMatch";
        }

        var groups = new List<TitleGroup>();
        foreach (var seed in candidates)
        {
            if (!remaining.Remove(seed))
                continue;
            var component = new List<Candidate> { seed };
            for (int i = 0; i < component.Count; i++)
                foreach (var neighbor in component[i].Neighbors)
                    if (remaining.Remove(neighbor))
                        component.Add(neighbor);

            if (!Agree(component))
            {
                // Косвенная цепочка через несколько разных подсказок. Безопасны
                // только точные совпадения полного набора признаков.
                foreach (var candidate in component)
                    groups.Add(new(candidate.Items, Signature(candidate.Fields), "SeparateConflict"));
                continue;
            }

            var members = component.SelectMany(c => c.Items).ToArray();
            var reason = component.SelectMany(c => c.Name.Titles).DistinctBy(t => t.Key).Count() > 1
                ? "PairedNames" : seed.Name.Kind == NameKind.Movie ? "ExactMovieYear" : "NumberedSeries";
            groups.Add(new(members, Signature(component.SelectMany(c => c.Fields)), reason));
        }
        return groups;
    }

    private static IEnumerable<TitleGroup> FindOwners(VideoName name, ILookup<string, TitleGroup> index)
    {
        // В Extras название ролика и год его производства не описывают фильм.
        // У суффикса -trailer базовое имя, напротив, явно указывает владельца.
        var file = name.Evidence[0];
        var folder = name.Used.Skip(1).FirstOrDefault(p => p.Extra == null && p.Titles.Length > 0);
        var owner = file.Extra != null && file.Titles.Length > 0 ? file : folder;
        if (owner == null || name.Used.SelectMany(p => p.Ids).GroupBy(h => h.Provider)
            .Any(g => g.Distinct().Count() > 1))
            yield break;
        foreach (var group in index[owner.Titles[0].Key])
        {
            if (!owner.Titles.All(t => group.Names.Any(n => n.Key == t.Key)) ||
                owner.Year.HasValue && owner.Year != group.Year || owner.HasNumbers && !group.Series)
                continue;
            if (owner == file && folder != null && (folder.Year.HasValue && folder.Year != group.Year ||
                !folder.Titles.Any(t => group.Names.Any(n => n.Key == t.Key))))
                continue;
            var hints = group.Items.SelectMany(i => i.Name.Used).SelectMany(p => p.Ids);
            if (hints.Concat(name.Evidence.SelectMany(p => p.Ids)).GroupBy(h => h.Provider)
                .All(g => g.Distinct().Count() == 1))
                yield return group;
        }
    }
}
