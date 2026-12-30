using System.Threading.Channels;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Metadata;

internal sealed class MetadataQueue(FolderStore folders, Action changed, IMetadataProvider? provider,
    MovieConnections? movies = null, bool loadArtwork = true)
    : BackgroundService
{
    // Сигнал не несёт саму работу. После потери сигнала или остановки
    // незавершённые карточки остаются в SQLite.
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);
    private long opened;

    private void Notify(long? title)
    {
        if (title.HasValue)
            Interlocked.Exchange(ref opened, title.Value);
        wake.Writer.TryWrite(true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var stores = movies == null ? new[] { new Source(folders, provider, null) } :
            [.. movies.Providers.Select(client => new Source(folders, client, movies)),
                new Source(folders, movies.Translations, movies)];
        folders.CatalogChanged += Notify;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunAsync(stores, stoppingToken);
                }
                catch (SqliteException)
                {
                    // Сбой записи результата не должен останавливать локальный сервер.
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                }
            }
        }
        finally
        {
            folders.CatalogChanged -= Notify;
        }
    }

    private sealed class Source(FolderStore folders, IMetadataProvider? client, MovieConnections? movies)
    {
        internal readonly MetadataStore Store = new(folders, client?.Name ?? "", movies);
        internal readonly IMetadataProvider? Client = client;
        internal long? Configuration;
        internal long After;
        internal bool Fill;
    }

    private async Task RunAsync(Source[] stores, CancellationToken token)
    {
        foreach (var source in stores)
            source.Configuration = null;
        var current = stores[0];
        var checkExpiry = DateTime.MinValue;
        var nextRequest = DateTime.MinValue;
        var attempts = 0;
        MetadataJob? job = null;
        CancellationTokenSource? cancellation = null;
        Task<MetadataResult>? response = null;
        Task<Problem?>? quota = null;
        var artwork = movies == null || !loadArtwork ? null : new ArtworkWorker(folders, movies, changed, () => Notify(null));
        var improvements = artwork == null ? null :
            new ArtworkSelectionWorker(folders, movies!, artwork, changed, () => Notify(null));
        if (improvements != null)
            stores[0].Store.RecoverSelection();

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                // После локального сохранения нового ключа ПоискКино его лимит
                // ещё неизвестен. Остальные сервисы продолжают работать независимо.
                if (quota?.IsCompleted == true)
                {
                    await quota;
                    quota = null;
                }
                if (quota == null && movies?.Primary.Info is { Enabled: true, Allowance: 0, Problem: null })
                    quota = movies.Primary.CheckAsync(null, token);
                var now = DateTime.UtcNow;
                if (now >= checkExpiry)
                {
                    if (stores[0].Store.Expire(now))
                        changed();
                    checkExpiry = now.AddMinutes(1);
                }

                if (job != null && (current.Client?.Revision != job.Configuration || !current.Store.IsCurrent(job)))
                {
                    cancellation!.Cancel();
                    current.Store.Recover(job.Run);
                    job = null;
                }
                if (job != null && response!.IsCompleted)
                {
                    var result = await response;
                    if (!current.Store.Complete(job, result, now, current.Client!, token, changed))
                        current.Store.Recover(job.Run);
                    job = null;
                }
                if (job == null)
                {
                    cancellation?.Dispose();
                    cancellation = null;
                    response = null;
                }

                foreach (var source in stores)
                {
                    var revision = source.Client?.Revision;
                    if (revision == source.Configuration)
                        continue;
                    source.Configuration = revision;
                    source.After = 0;
                    source.Fill = revision.HasValue;
                    if (source.Fill)
                        source.Store.Recover();
                }

                if (movies != null || stores[0].Configuration.HasValue)
                {
                    var reconciled = stores[0].Store.Reconcile(token);
                    if (reconciled > 0 && movies != null)
                        changed();
                    var more = reconciled == MetadataStore.BatchSize;
                    foreach (var source in stores)
                        if (source.Fill && !more)
                            source.Fill = source.Store.Backfill(ref source.After, token) == MetadataStore.BatchSize;

                    // Один запрос за раз, не чаще раза в секунду. Каждая
                    // четвёртая попытка отдаёт очередь старым карточкам.
                    if (job == null && now >= nextRequest)
                    {
                        // Чередуем сервисы между карточками. Внутри одной
                        // карточки MovieDue пропускает основной источник первым.
                        for (var i = 0; i < stores.Length && job == null; i++)
                        {
                            current = stores[(i + attempts) % stores.Length];
                            if (current.Configuration is long version)
                                job = current.Store.Take(now, version, Interlocked.Read(ref opened), attempts % 4 == 3);
                        }
                        // Сначала исчерпываем обычный поиск, включая резервные подключения.
                        if (job == null && !more && !stores.Any(s => s.Fill) && movies?.Llm.Available == true &&
                            movies.Tmdb.Revision is long tmdb && movies.Tmdb.Availability > 0)
                        {
                            current = stores.Single(s => s.Client == movies.Tmdb);
                            job = current.Store.Take(now, tmdb, Interlocked.Read(ref opened), assistance: true);
                        }
                        if (job != null)
                        {
                            Interlocked.CompareExchange(ref opened, 0, job.Title);
                            attempts++;
                            cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                            cancellation.CancelAfter(TimeSpan.FromSeconds(job.Request.Assistance == null ? 30 : 120));
                            response = FetchAsync(current.Client!, job.Request, cancellation.Token);
                            if (movies == null)
                                nextRequest = DateTime.UtcNow.AddSeconds(1);
                        }
                    }
                    if (more || stores.Any(s => s.Fill))
                    {
                        await Task.Yield();
                        continue;
                    }
                }
                artwork?.Tick(now, Interlocked.Read(ref opened), token);
                improvements?.Tick(now, Interlocked.Read(ref opened), token);
                await WaitAsync(response, token);
            }
        }
        finally
        {
            cancellation?.Cancel();
            if (improvements != null)
                await improvements.StopAsync();
            if (artwork != null)
                await artwork.StopAsync();
            cancellation?.Dispose();
            // При аварийном завершении ту же работу вернёт Recover при запуске.
            if (job != null)
                current.Store.Recover(job.Run);
            if (quota != null)
                await quota;
        }
    }

    private async Task WaitAsync(Task<MetadataResult>? response, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(provider == null &&
            movies?.Providers.Any(p => p.Revision.HasValue) != true ? 60 : 1));
        var signal = wake.Reader.ReadAsync(timeout.Token).AsTask();
        if (response != null && await Task.WhenAny(signal, response) == response)
            timeout.Cancel();
        try
        {
            await signal;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
    }

    private async Task<MetadataResult> FetchAsync(IMetadataProvider client, MetadataRequest request,
        CancellationToken token)
    {
        try
        {
            if (movies != null && request.Assistance != null && client == movies.Tmdb)
                return await movies.Tmdb.AssistAsync(request, movies.Llm, token).WaitAsync(token);
            if (movies != null && request.Series is { NamesOnly: true })
                return await movies.SeasonNamesAsync(client.Name, request, token);
            var result = await client.FetchAsync(request, token).WaitAsync(token);
            if (movies != null && result is NeedsSeriesConfirmation series && client == movies.Tmdb)
                return await movies.ConfirmSeriesAsync(request, series.Candidate, token);
            if (movies != null && result is NeedsConfirmation check && client == movies.Tmdb)
                return await movies.ConfirmAsync(request with { Title = check.CheckedTitle ?? request.Title }, check.Movie, token);
            return result;
        }
        catch (Exception)
        {
            // Отменённую попытку обработчик отбросит. Текст исключения
            // поставщика может содержать URL и не попадает в базу или журнал.
            return new RetryLater();
        }
    }
}
