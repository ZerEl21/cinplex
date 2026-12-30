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
    private readonly SemaphoreSlim images = new(4); // Пятое место оставляем штатной загрузке.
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
        images.Dispose();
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

            var limit = logo ? 6 : 14;
            var options = new List<(ArtworkOption File, byte[] Preview)>();
            var originals = new HashSet<string>();
            var layouts = new HashSet<string>();
            var selected = job.Choices.FirstOrDefault(c => c.Role == (logo ? ArtworkRole.Logo : ArtworkRole.Backdrop));
            var queue = new Queue<ArtworkSource>(ArtworkCandidates.Order(galleries, logo, selected).Take(limit * 2));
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
                while (queue.Count > 0 && options.Count < limit)
                {
                    token.ThrowIfCancellationRequested();
                    if (!movies.Llm.ArtworkAvailable)
                        return;
                    var count = Math.Min(4, Math.Min(queue.Count, limit - options.Count));
                    var batch = Enumerable.Range(0, count).Select(_ => Download(queue.Dequeue())).ToArray();
                    foreach (var file in (await Task.WhenAll(batch)).OfType<ArtworkOption>())
                    {
                        if (!originals.Add(file.Image.Key))
                            continue;
                        await render.WaitAsync(token);
                        byte[] preview;
                        try
                        {
                            preview = scene == null ? ArtworkPreviewRenderer.Backdrop(file.Bytes) :
                                ArtworkPreviewRenderer.Logo(scene, file.Bytes, year, series);
                        }
                        finally { render.Release(); }
                        if (layouts.Add(ArtworkCandidates.Hash(preview)))
                            options.Add((file, preview));
                    }
                }
            }
            finally { scene?.Dispose(); }

            token.ThrowIfCancellationRequested();
            if (options.Count == 0)
            {
                if (store.SaveSelection(job, [], false, unavailable))
                    changed();
                return;
            }
            var random = new Random(unchecked((int)job.Title));
            var ordered = options.OrderBy(_ => random.Next()).ToArray();
            var protocol = new LlmArtworkProtocol(title, series, year, logo, ordered.Select(x => x.Preview).ToArray());
            await requests.WaitAsync(token);
            ArtworkAnswer result;
            try
            {
                result = await movies.Llm.ChooseAsync(job.LlmRevision!.Value, protocol, c =>
                {
                    if (ordered.Any(x => x.File.Until <= DateTime.UtcNow))
                        return false;
                    sent = store.MarkSelectionSent(c, job);
                    work.Sent = sent;
                    return sent;
                }, token);
            }
            finally { requests.Release(); }
            token.ThrowIfCancellationRequested();
            if (result.Problem == Problem.Changed)
                return;
            var ranked = result.Ranking?.Select(index => ordered[index].File).ToArray() ?? [];
            if (store.SaveSelection(job, ranked, sent, result.Problem != null))
            {
                sent = false;
                changed();
            }

            async Task<ArtworkOption?> Download(ArtworkSource source)
            {
                await images.WaitAsync(token);
                try
                {
                    return await ArtworkCandidates.ObtainAsync(source, job, folders.Artwork, movies,
                        token, () => unavailable = true);
                }
                finally { images.Release(); }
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
