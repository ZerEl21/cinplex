using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Metadata;

// До двух карточек могут готовить входы, пока четыре запроса уже в сети.
// Штатный обработчик не ждёт их завершения. В SQLite остаётся этап каждой карточки.
internal sealed class ArtworkSelectionWorker(FolderStore folders, MovieConnections movies, ArtworkWorker artwork,
    Action changed, Action wake)
{
    private readonly MetadataStore store = new(folders, "", movies);
    private sealed record Work(ArtworkJob Job, CancellationTokenSource Cancellation)
    {
        internal Task Task = Task.CompletedTask;
        internal volatile bool Sent;
    }
    private readonly List<Work> running = [];
    private readonly SemaphoreSlim requests = new(4);
    private readonly SemaphoreSlim render = new(2);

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
        if (!movies.Providers.Any(p => p.Revision.HasValue))
            return;
        // Не готовим шесть комплектов оригиналов ради последнего запроса.
        // Отправленные запросы уже вычтены из остатка.
        while (running.Count < 6 && running.Count(w => !w.Sent) < movies.Llm.ArtworkRemaining &&
            movies.Llm.ArtworkRevision is long revision &&
            store.TakeArtwork(now, opened, revision, running.Select(w => w.Job.Title).ToArray()) is { } job)
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var item = new Work(job, cancellation);
            var task = Task.Run(() => RunAsync(item, cancellation.Token));
            item.Task = task;
            running.Add(item);
            _ = task.ContinueWith(_ => wake(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    internal async Task StopAsync()
    {
        foreach (var work in running)
            work.Cancellation.Cancel();
        await Task.WhenAll(running.Select(w => w.Task));
        foreach (var work in running)
            work.Cancellation.Dispose();
        requests.Dispose();
        render.Dispose();
    }

    private async Task RunAsync(Work work, CancellationToken token)
    {
        var job = work.Job;
        var sent = false;
        try
        {
            var logo = job.ImproveStage == "Logo";
            var title = job.Links.Select(l => l.Fields.Name).Concat(job.Links.Select(l => l.Fields.OriginalName))
                .FirstOrDefault(LlmLookup.Safe);
            var series = job.Links[0].Kind == "Series";
            var year = job.Links.Select(l => l.Fields.Year).FirstOrDefault(y => y.HasValue);
            if (title == null || logo && job.Draft == null)
            {
                store.SaveSelection(job, [], false, true);
                return;
            }

            var galleries = job.Galleries.Where(g => job.Settings.ContainsKey(g.Provider)).ToList();
            var unavailable = false;
            // Штатный выбор мог обойтись без резервного источника. Дополняем
            // галереи только по проверенным ID, без нового поиска по названию.
            foreach (var client in movies.Providers)
            {
                if (!job.Settings.TryGetValue(client.Name, out var version) ||
                    galleries.Any(g => g.Provider == client.Name) || !logo && client == movies.Backup)
                    continue;
                if (client.Availability != 2)
                {
                    unavailable = true;
                    continue;
                }
                var answer = await artwork.FetchGallery(job, client, version, job.KpId, token);
                if (answer is ArtworkGallery gallery)
                {
                    if (!store.CacheGallery(job, gallery, DateTime.UtcNow))
                        return;
                    galleries.Add(gallery);
                }
                else if (answer is RetryLater)
                    unavailable = true;
            }

            if (unavailable)
            {
                if (store.DeferSelection(job))
                    changed();
                return;
            }

            var limit = logo ? 6 : 14;
            var selected = job.Choices.FirstOrDefault(c => c.Role == (logo ? ArtworkRole.Logo : ArtworkRole.Backdrop));
            var maxChecks = limit * 2;
            var sources = ArtworkCandidates.Order(galleries, logo, selected).Take(maxChecks + 1).ToArray();
            var options = new Dictionary<string, (int Rank, ArtworkOption File, byte[] Preview)>();
            var layouts = new Dictionary<string, string>();
            var pending = new List<Task<(int Rank, ArtworkOption? File, bool Failed)>>();
            using var loading = CancellationTokenSource.CreateLinkedTokenSource(token);
            var next = 0;
            Bitmap? scene = null;
            try
            {
                if (logo)
                {
                    var bytes = folders.Artwork.Read(job.Draft!) ?? throw new InvalidDataException();
                    await render.WaitAsync(token);
                    try { scene = ArtworkPreviewRenderer.Scene(bytes); }
                    finally { render.Release(); }
                }
                // Освободившееся место сразу занимает следующий кандидат.
                // Для готовой подборки не докачиваем лишние оригиналы.
                Fill();
                while (pending.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (!movies.Llm.ArtworkAvailable)
                        return;
                    var completed = await Task.WhenAny(pending);
                    pending.Remove(completed);
                    var (rank, file, failed) = await completed;
                    // Дубль или заведомо непригодный файл можно заменить.
                    // При обрыве неизвестно, вошёл бы кандидат в подборку.
                    unavailable |= failed && file == null;
                    if (file != null)
                    {
                        if (!layouts.TryGetValue(file.Image.Key, out var layout))
                        {
                            Fill(reserved: 1);
                            await render.WaitAsync(token);
                            byte[] preview;
                            try
                            {
                                preview = scene == null ? ArtworkPreviewRenderer.Backdrop(file.Bytes) :
                                    ArtworkPreviewRenderer.Logo(scene, file.Bytes, year, series);
                            }
                            finally { render.Release(); }
                            layout = ArtworkCandidates.Hash(preview);
                            layouts.Add(file.Image.Key, layout);
                            options.TryAdd(layout, (rank, file, preview));
                        }
                        // Если одинаковые макеты пришли из разных источников,
                        // оставляем приоритетный оригинал независимо от скорости сети.
                        var previous = options[layout];
                        if (rank < previous.Rank)
                            options[layout] = (rank, file, previous.Preview);
                    }
                    Fill();
                }
            }
            finally
            {
                scene?.Dispose();
                if (pending.Count != 0)
                {
                    loading.Cancel();
                    Task drain = Task.WhenAll(pending);
                    await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }

            token.ThrowIfCancellationRequested();
            if (unavailable)
            {
                if (store.DeferSelection(job))
                    changed();
                return;
            }
            // Если достигли предела проверок, остаток галереи ещё неизвестен.
            // Нельзя выдать такой результат за исчерпанную небольшую галерею.
            var truncated = options.Count < limit && sources.Length > maxChecks;
            if (truncated || options.Count == 0)
            {
                if (store.SaveSelection(job, [], false, truncated))
                    changed();
                return;
            }
            var random = new Random(unchecked((int)job.Title));
            var originalOrder = options.Values.OrderBy(x => x.Rank);
            var ordered = originalOrder.OrderBy(_ => random.Next()).ToArray();
            // Сверяем оригинал после удаления дублей и перемешивания. У прежнего
            // победителя модели и у новой картинки по старому URL нет льготы.
            var standard = logo || selected == null ? -1 : Array.FindIndex(ordered, x => x.File.Image.Key == selected.Key);
            var protocol = new LlmArtworkProtocol(title, series, year, logo, ordered.Select(x => x.Preview).ToArray(), standard);
            var inputs = ordered.Select((item, i) => new SelectionInput((logo ? "L" : "B") + (i + 1),
                item.File.Gallery.Provider, item.File.Image.Width, item.File.Image.Height,
                item.File.Image.Key, layouts[item.File.Image.Key], i == standard)).ToArray();
            var until = ordered.Min(x => x.File.Until);
            await requests.WaitAsync(token);
            ArtworkAnswer result;
            try
            {
                result = await movies.Llm.ChooseAsync(job.LlmRevision!.Value, protocol, (c, request) =>
                {
                    if (until <= DateTime.UtcNow)
                        return false;
                    sent = store.MarkSelectionSent(c, job, request, inputs, until);
                    work.Sent = sent;
                    return sent;
                }, token);
            }
            finally { requests.Release(); }
            token.ThrowIfCancellationRequested();
            if (result.Problem == Problem.Changed)
                return;
            var ranked = result.Ranking?.Select(index => ordered[index].File).ToArray() ?? [];
            if (store.SaveSelection(job, ranked, sent, result.Problem != null, result.Evaluation))
            {
                sent = false;
                changed();
            }

            void Fill(int reserved = 0)
            {
                while (!unavailable && next < sources.Length && next < maxChecks && pending.Count < TmdbImages.MaxDownloads &&
                    options.Count + pending.Count + reserved < limit)
                    pending.Add(Download(next++));
            }

            async Task<(int, ArtworkOption?, bool)> Download(int rank)
            {
                var failed = false;
                var file = await ArtworkCandidates.ObtainAsync(sources[rank], job, folders.Artwork, movies,
                    loading.Token, () => failed = true);
                return (rank, file, failed);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // Исключения могут содержать адреса, данные картинок и ключи.
            try { store.SaveSelection(job, [], sent, true); }
            catch (SqliteException) { }
        }
        finally
        {
            if (sent)
            {
                try { store.RecoverSelection(job.Title); }
                catch (SqliteException) { }
            }
        }
    }
}
