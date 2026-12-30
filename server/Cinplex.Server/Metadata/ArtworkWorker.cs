using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Metadata;

// Разные произведения обрабатываются независимо. Для одного произведения
// сохраняем порядок поставщиков и проверяем варианты одной роли по очереди.
internal sealed class ArtworkWorker(FolderStore folders, MovieConnections movies, Action changed, Action? wake = null)
{
    private readonly MetadataStore store = new(folders, "", movies);
    private sealed record Work(ArtworkJob Job, CancellationTokenSource Cancellation, Task Task);
    private readonly List<Work> running = [];
    private DateTime cleanup;

    internal void Tick(DateTime now, long opened, CancellationToken token)
    {
        foreach (var item in running.ToArray())
        {
            if (item.Task.IsCompleted)
            {
                running.Remove(item);
                item.Cancellation.Dispose();
            }
            else if (!store.ArtworkCurrent(item.Job, now))
                item.Cancellation.Cancel();
        }
        if (folders.Artwork.TakePruneRequest() || cleanup <= now)
        {
            folders.Artwork.Prune(folders);
            cleanup = now.AddMinutes(5);
        }
        if (!movies.Providers.Any(p => p.Revision.HasValue))
            return;
        while (running.Count < TmdbImages.MaxDownloads && !token.IsCancellationRequested &&
            store.TakeArtwork(now, opened, busy: running.Select(w => w.Job.Title).ToArray()) is { } job)
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var task = Task.Run(() => RunAsync(job, cancellation.Token));
            running.Add(new(job, cancellation, task));
            if (wake != null)
                _ = task.ContinueWith(_ => wake(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    internal async Task StopAsync()
    {
        foreach (var item in running)
            item.Cancellation.Cancel();
        await Task.WhenAll(running.Select(item => item.Task));
        foreach (var item in running)
            item.Cancellation.Dispose();
        running.Clear();
    }

    private async Task RunAsync(ArtworkJob job, CancellationToken token)
    {
        var failed = false;
        var next = job.Until;
        var kp = job.KpId;
        var downloaded = new HashSet<string>();
        var fresh = job.Choices.Where(c => c.Refresh > DateTime.UtcNow &&
            (job.ManualUtc == null || c.Fetched >= job.ManualUtc)).ToList();
        var backdrops = new List<ArtworkGallery>();
        var refreshed = new List<ArtworkGallery>();
        var posterPending = job.ManualUtc == null && job.RecheckSeriesPoster;
        var recheckPoster = posterPending && job.Settings.ContainsKey(TmdbLookup.Source);
        try
        {
            foreach (var client in movies.Providers)
            {
                token.ThrowIfCancellationRequested();
                if (client.Revision is not long revision || job.Settings.GetValueOrDefault(client.Name) != revision ||
                    job.SeasonSource != null && job.SeasonSource != client.Name)
                    continue;
                var cached = job.Galleries.FirstOrDefault(g => g.Provider == client.Name);
                // При ручной проверке fresh уже исключает файлы прошлого прохода.
                // Резервный API нужен только для недостающей или лучшей картинки.
                var renew = job.DuePicks.Any(p => p.Provider == client.Name);
                if (!renew && cached == null && job.Season < 0 &&
                    !NeedsAnotherSource(client, fresh, job.Links[0].Kind == "Movie"))
                    continue;
                var refreshGallery = job.ManualUtc == null && job.Season < 0 && client == movies.Tmdb &&
                    (renew || recheckPoster || job.Choices.Any(c => c.Provider == client.Name && c.Refresh <= DateTime.UtcNow) ||
                     cached?.Candidates.Any(c => c.Primary == null) == true);
                var gallery = refreshGallery ? null : cached;
                if (gallery == null)
                {
                    MetadataResult result;
                    try
                    {
                        result = client.Availability == 2 ? await FetchGallery(job, client, revision, kp, token) : new RetryLater();
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        result = new RetryLater();
                    }
                    if (client == movies.Tmdb && result is not RetryLater)
                        posterPending = false;
                    if (result is ArtworkGallery found)
                    {
                        gallery = found;
                        if (!store.CacheGallery(job, gallery, DateTime.UtcNow))
                            return;
                    }
                    else
                    {
                        if (result is not RetryLater)
                            continue;
                        failed = true;
                        if (client == movies.Tmdb && recheckPoster)
                            continue;
                        // У старых карточек 5.2 есть проверенная ссылка на фон.
                        // Сбой API не препятствует работе с доступным CDN.
                        var fields = job.Links.FirstOrDefault(l => l.Provider == client.Name)?.Fields;
                        if (cached != null)
                            gallery = cached;
                        else if (job.Season < 0 && fields is { Backdrop: { } backdrop, ExpiresUtc: { } expires })
                            gallery = new(client.Name, fields.Id.Value, expires, [new(ArtworkRole.Backdrop, backdrop)]);
                        else
                            continue;
                    }
                }
                if (client != movies.Tmdb)
                    kp ??= new(MovieLookup.KpId, gallery.Id);
                next = Earlier(next, gallery.Until);
                if (renew)
                    refreshed.Add(gallery);
                if (client != movies.Backup && gallery.Candidates.Any(c => c.Role == ArtworkRole.Backdrop))
                    backdrops.Add(gallery);
                var independent = new List<(IEnumerable<ArtworkCandidate> Candidates, ArtworkChoice? Previous)>();
                foreach (var group in gallery.Candidates.Where(c => c.Role != ArtworkRole.Backdrop)
                    .GroupBy(c => (c.Role, c.Episode))
                    .OrderByDescending(g => g.Key.Role is ArtworkRole.Poster or ArtworkRole.Season))
                {
                    token.ThrowIfCancellationRequested();
                    var previous = fresh.SingleOrDefault(c => c.Role == group.Key.Role && c.Episode == group.Key.Episode);
                    if (recheckPoster && previous != null && group.Key.Role == ArtworkRole.Logo)
                        continue;
                    if (previous != null && previous.Provider != client.Name &&
                        !CanImprove(client, previous, group.First()))
                        continue;
                    independent.Add((group, previous));
                }
                // Сначала начинаем загрузку постера, чтобы мгновенный отказ
                // логотипа на том же хосте не успел поставить его на паузу.
                // Остальные запросы идут параллельно, без ожидания всего набора.
                var results = new Outcome[independent.Count];
                var nextRole = -1;
                async Task LoadRolesAsync()
                {
                    for (int i; (i = Interlocked.Increment(ref nextRole)) < independent.Count;)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = independent[i];
                        results[i] = await SelectAsync(job, gallery, item.Candidates, item.Previous, downloaded, token);
                        if (results[i].Stale)
                            return;
                    }
                }
                var count = Math.Min(independent.Count, TmdbImages.MaxDownloads);
                await Task.WhenAll(Enumerable.Range(0, count).Select(_ => LoadRolesAsync()));
                foreach (var outcome in results)
                    if (!Apply(outcome))
                        return;
            }

            // Сначала композиция ПоискКино. До отказа не загружаем конкурирующий
            // фон TMDB. Старый выбор остаётся доступен до публикации замены.
            foreach (var gallery in backdrops.OrderByDescending(g => g.Provider == MovieLookup.PK))
            {
                var previous = fresh.SingleOrDefault(c => c.Role == ArtworkRole.Backdrop);
                if (recheckPoster && previous != null && job.SelectionVersion >= MetadataStore.BackdropVersion)
                    break;
                if (gallery.Provider == TmdbLookup.Source && previous?.Provider == MovieLookup.PK)
                    break;
                if (job.ManualUtc != null && failed && gallery.Provider == TmdbLookup.Source &&
                    job.Choices.Any(c => c.Role == ArtworkRole.Backdrop && c.Provider == MovieLookup.PK))
                    break;
                var candidates = gallery.Candidates.Where(c => c.Role == ArtworkRole.Backdrop &&
                    (c.Width == 0 || c.Height == 0 || c.Estimate > 0));
                if (!Apply(await SelectAsync(job, gallery, candidates, previous, downloaded, token)))
                    return;
            }

            // Обновление срока по тому же оригиналу не требует платного выбора.
            foreach (var pick in job.DuePicks)
            {
                var gallery = refreshed.FirstOrDefault(g => g.Provider == pick.Provider && g.Id == pick.External);
                var candidate = gallery?.Candidates.FirstOrDefault(c => c.Role.ToString() == pick.Role &&
                    ArtworkLinks.Versions(c.Url, c.Role).Any(u => ArtworkChoice.HashUrl(u) == pick.Hash));
                if (gallery == null || candidate == null)
                    continue;
                var file = await ArtworkCandidates.ObtainAsync(new(gallery, candidate), job with { Choices = fresh },
                    folders.Artwork, movies, token, () => failed = true);
                if (file != null && !store.RenewPick(job, pick, file))
                    return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception)
        {
            // Адреса маршрутов и тексты исключений не пишем в журнал.
            failed = true;
        }

        if (token.IsCancellationRequested)
            return;
        foreach (var saved in fresh)
            next = Earlier(next, saved.Refresh);
        var finished = DateTime.UtcNow;
        if (failed)
            next = Earlier(next, finished.AddMinutes(Math.Min(1440, 5 << job.Failures) + Random.Shared.Next(5)));
        // Если TMDB отключён или временно недоступен, старая галерея
        // не закрывает проверку. После ответа повторяем только загрузку файла.
        var version = posterPending ? MetadataStore.BackdropVersion : MetadataStore.ArtworkVersion;
        try
        {
            // Повтор может изменить только срок в панели, не заменив ни одного файла.
            if (store.FinishArtwork(job, finished, next, failed, version) && job.ManualUtc != null)
                changed();
        }
        catch (SqliteException) { } // Срок не сдвинут, очередь повторит задание.

        bool Apply(Outcome outcome)
        {
            failed |= outcome.Retry;
            if (outcome.Choice is { } choice)
            {
                fresh.RemoveAll(c => c.Role == choice.Role && c.Episode == choice.Episode);
                fresh.Add(choice);
            }
            return !outcome.Stale;
        }
    }

    private readonly record struct Outcome(ArtworkChoice? Choice = null, bool Retry = false, bool Stale = false);

    private async Task<Outcome> SelectAsync(ArtworkJob job, ArtworkGallery gallery,
        IEnumerable<ArtworkCandidate> candidates, ArtworkChoice? previous, HashSet<string> downloaded, CancellationToken token)
    {
        if (previous?.Until == DateTime.MaxValue && previous.Provider == gallery.Provider)
            return default;

        var retry = false;
        // Если пришло время проверки файла, сначала пробуем ту же картинку
        // из актуальной галереи. Сохранённый хеш сам по себе не даёт URL.
        var options = candidates.Where(c => !movies.Tmdb.TmdbRemoved ||
            !c.Url.StartsWith(TmdbRoutes.Images, StringComparison.Ordinal)).Take(3).ToArray();
        if (job.ManualUtc == null && previous == null && options.Length > 1 &&
            !(job.RecheckSeriesPoster && options[0].Role == ArtworkRole.Poster))
        {
            var current = job.Choices.SingleOrDefault(c => c.Provider == gallery.Provider &&
                c.Role == options[0].Role && c.Episode == options[0].Episode);
            if (current != null)
                options = options.OrderByDescending(c => ArtworkChoice.HashUrl(c.Url) == current.Hash).ToArray();
        }
        foreach (var candidate in options)
        {
            var versions = ArtworkLinks.Versions(candidate.Url, candidate.Role);
            // Сохранённый 4K того же объекта уже прошёл проверку. Не качаем
            // огромный orig ещё раз при восстановлении другой роли.
            if (candidate.Role == ArtworkRole.Backdrop && previous?.Provider == gallery.Provider &&
                versions.Any(url => ArtworkChoice.HashUrl(url) == previous.Hash))
                return default;
            foreach (var url in versions)
            {
                var hash = ArtworkChoice.HashUrl(url);
                if (previous?.Hash == hash)
                    return default;
                lock (downloaded)
                    if (!downloaded.Add(hash) && candidate.Role != ArtworkRole.Still)
                        continue;
                var tooLarge = false;
                var file = await movies.Images.DownloadAsync(url, candidate,
                    job.Settings.GetValueOrDefault(TmdbImages.Source), token, () => retry = true, () => tooLarge = true);
                if (file == null)
                {
                    if (retry && job.Links[0].Kind == "Series" && candidate is { Role: ArtworkRole.Poster, Primary: true }
                        && job.Choices.Any(c => c.Role == ArtworkRole.Poster))
                        return new(Retry: true);
                    // Уменьшенный 4K нужен только для слишком большого оригинала.
                    if (candidate.Role == ArtworkRole.Backdrop && !tooLarge)
                        break;
                    continue;
                }
                var image = file.Image;
                var score = candidate.Score(image.Width, image.Height);
                // У logoUrl нет метки языка. Даём отдельному логотипу KU
                // приоритет между английским и проверенным русским TMDB.
                if (candidate.Role == ArtworkRole.Logo && gallery.Provider == MovieLookup.KU &&
                    candidate.Language == null && image.Width >= 500)
                    score += 2500;
                var now = DateTime.UtcNow;
                // Срок карточки ограничивает публикацию и доступ к картинке
                // через связь. У самой графики свой источник и свой срок.
                var until = Earlier(file.Until, gallery.Until);
                if (until <= now)
                    continue;
                if (previous != null && previous.Score >= score &&
                    (candidate.Role != ArtworkRole.Backdrop || previous.Provider == gallery.Provider))
                    return default;
                var refresh = gallery.Provider == TmdbLookup.Source || url.StartsWith(TmdbRoutes.Images, StringComparison.Ordinal)
                    ? Earlier(until, now.AddDays(150)) : until;
                var choice = new ArtworkChoice(candidate.Role, candidate.Episode, gallery.Provider, score,
                    image.Key, hash, refresh, until, candidate.Language);
                lock (folders.Artwork.Publication)
                {
                    token.ThrowIfCancellationRequested();
                    if (!folders.Artwork.Write(image, file.Bytes))
                        return new(Retry: true);
                    if (!store.PublishArtwork(job, choice, image, gallery, candidate, DateTime.UtcNow))
                        return new(Stale: true);
                }
                changed();
                return new(choice);
            }
        }
        return new(Retry: retry && (previous == null || gallery.Provider == MovieLookup.PK &&
            previous.Role == ArtworkRole.Backdrop && previous.Provider != MovieLookup.PK));
    }

    private static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;

    private bool NeedsAnotherSource(MovieProvider client, List<ArtworkChoice> choices, bool movie)
    {
        if (client == movies.Tmdb)
            return true;
        return !choices.Any(c => c.Role == ArtworkRole.Poster) ||
            !choices.Any(c => c.Role == ArtworkRole.Logo) ||
            movie && client == movies.Backup && choices.Any(c => c.Role == ArtworkRole.Logo && c.Language == "en") ||
            client == movies.Primary && !choices.Any(c => c.Role == ArtworkRole.Backdrop && c.Provider == MovieLookup.PK);
    }

    private bool CanImprove(MovieProvider client, ArtworkChoice previous, ArtworkCandidate candidate) =>
        client == movies.Tmdb ? candidate.Estimate > previous.Score :
        candidate.Role == ArtworkRole.Logo && client == movies.Backup && previous.Language == "en";

    internal async Task<MetadataResult> FetchGallery(ArtworkJob job, MovieProvider client, long revision,
        ExternalId? kp, CancellationToken token)
    {
        var tm = client == movies.Tmdb;
        var known = job.Links.FirstOrDefault(l => l.Provider == client.Name);
        var main = known ?? job.Links[0];
        var fields = main.Fields;
        var id = known?.Fields.Id ?? (tm ? null : kp);
        var imdb = fields.Imdb;
        var tmdb = fields.Tmdb ?? (fields.Id.Namespace == TmdbLookup.Source ? fields.Id.Value : null);
        if (id == null && imdb == null && (client == movies.Backup || tmdb == null) ||
            imdb != null && !TmdbLookup.IsImdb(imdb) || tmdb != null && !TmdbLookup.IsId(tmdb))
            return new NoMatch();
        // Если единственная связь между каталогами — TMDB ID,
        // требуем его и в деталях сериала ПоискКино.
        var requireTmdb = client == movies.Primary && id == null && imdb == null && tmdb != null;
        var query = new TitleQuery(main.Kind, fields.OriginalName ?? fields.Name ?? "", null, fields.Year,
            requireTmdb ? [new(TmdbLookup.Source, tmdb!)] : []);
        if (tm && id == null && tmdb != null)
            id = new(TmdbLookup.Source, tmdb);
        var request = new MetadataRequest(query, id, null, null, imdb, Configuration: revision, Tmdb: tmdb)
        {
            Gallery = !tm || known != null,
            Series = main.Kind != "Series" ? null : new(job.Files, job.Series, job.Season, Verify: true)
        };
        // Старый сезон 5.3 получаем один раз по тому же ID. Новые снимки
        // передают и постеры, и кадры непосредственно из ответа сезона.
        if (job.Season >= 0)
        {
            if (client == movies.Backup && id != null)
                return new ArtworkGallery(client.Name, id.Value, job.Until, []);
            var result = await client.FetchAsync(request, token);
            if (result is not SeasonResult batch)
                return result;
            var season = batch.Seasons.SingleOrDefault(s => s.Number == job.Season);
            return season == null ? new NoMatch() : new ArtworkGallery(client.Name, id!.Value,
                Earlier(job.Until, season.ExpiresUtc), MetadataStore.SeasonPictures(season, job.Bindings));
        }

        // Только известный ID, IMDb или проверенная ссылка между каталогами.
        // Адаптеры повторно сверяют тип, год, оригинал и внешние номера.
        var answer = await client.FetchAsync(request, token);
        var match = answer is MatchedSeries series ? series.Title : answer as MatchedTitle;
        if (match == null)
            return answer;
        if (tm)
            return await client.FetchAsync(request with { KnownId = match.Id, Gallery = true }, token);
        return new ArtworkGallery(client.Name, match.Id.Value, match.ExpiresUtc!.Value,
            match.Pictures ?? []);
    }
}
