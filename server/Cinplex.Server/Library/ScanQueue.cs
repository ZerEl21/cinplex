using System.Threading.Channels;
using Cinplex.Server.Metadata;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Library;

public sealed record LibrarySource(MediaFolder Folder, ScanStatus? Status)
{
    public string Name => Path.GetFileName(Folder.Path);
}

public sealed class ScanQueue : BackgroundService
{
    private readonly FolderStore folders;
    private readonly LibraryStore library;
    private readonly IVideoProbe probe;
    private readonly ScanTiming timing;
    private readonly Dictionary<long, SourceWatch> watches = [];
    private DateTime lastControl = DateTime.UtcNow;
    private int intervalHours;
    private long revision;
    private bool stopped;

    internal ScanQueue(FolderStore folders, LibraryStore library, IVideoProbe probe, ScanTiming? timing = null)
    {
        this.folders = folders;
        this.library = library;
        this.probe = probe;
        this.timing = timing ?? new ScanTiming();
        intervalHours = folders.ScanIntervalHours;
    }

    internal long Revision => Interlocked.Read(ref revision);
    internal (int Scans, int Analyses) Work
    {
        get { lock (gate) return (scheduled.Count, analyzers.Values.Count(a => a.Progress.Busy)); }
    }
    internal void Changed() => Interlocked.Increment(ref revision);

    internal int IntervalHours
    {
        get { lock (gate) return intervalHours; }
        set
        {
            lock (gate)
            {
                folders.ScanIntervalHours = value;
                intervalHours = value;
            }
        }
    }

    private sealed class Job(SourceWatch watch, ScanChanges changes, DateTime? refresh)
    {
        public SourceWatch Watch { get; } = watch;
        public MediaFolder Folder => Watch.Folder;
        public ScanChanges Changes { get; } = changes;
        public DateTime? Refresh { get; } = refresh;
        public CancellationTokenSource Cancellation { get; } = new();
        public volatile ScanStatus Status = new(ScanState.Pending);
    }

    private readonly Channel<Job> queue = Channel.CreateUnbounded<Job>(new() { SingleReader = true });
    private readonly Channel<(VideoAnalyzer Analyzer, long Id)> videos =
        Channel.CreateUnbounded<(VideoAnalyzer, long)>(new() { SingleReader = true });
    private readonly Dictionary<long, Job> scheduled = [];
    private readonly Dictionary<long, DateTime> refreshes = [];
    private readonly Dictionary<long, ScanStatus> finished = [];
    private readonly Dictionary<long, VideoAnalyzer> analyzers = [];
    private readonly Lock gate = new();

    public IReadOnlyList<LibrarySource> Sources()
    {
        var sources = folders.List();
        var results = library.Results();
        Dictionary<long, ScanStatus> active;
        lock (gate)
        {
            active = new(finished);
            foreach (var (id, analyzer) in analyzers)
                if (active.TryGetValue(id, out var status))
                    active[id] = status with { Analysis = analyzer.Progress };
            foreach (var (id, job) in scheduled)
            {
                var status = job.Status;
                // Точечный обход не знает итоговых счётчиков до завершения.
                active[id] = !job.Changes.Full && status.Busy && results.TryGetValue(id, out var previous)
                    ? previous with { State = status.State } : status;
            }
        }

        return sources.Select(folder => new LibrarySource(folder, !folder.Enabled ? null :
            active.GetValueOrDefault(folder.Id) ?? results.GetValueOrDefault(folder.Id))).ToList();
    }

    public void Schedule(long? id = null, string? discPath = null, bool refreshUnmatched = false)
    {
        lock (gate)
        {
            if (stopped)
                return;
            var started = DateTime.UtcNow;
            foreach (var folder in folders.List())
            {
                if (!folder.Enabled || (id.HasValue && folder.Id != id))
                    continue;

                if (!watches.TryGetValue(folder.Id, out var watch))
                    watches.Add(folder.Id, watch = new SourceWatch(folder, timing));
                if (refreshUnmatched)
                    refreshes[folder.Id] = started;
                if (!string.IsNullOrEmpty(discPath) && id != null)
                    watch.Changed(Path.Combine(discPath, "BDMV"), DateTime.MinValue);
                else
                    watch.RequestFull(DateTime.MinValue);
                Enqueue(watch, DateTime.UtcNow);
            }
        }
    }

    private void Enqueue(SourceWatch watch, DateTime now)
    {
        var id = watch.Folder.Id;
        if (scheduled.ContainsKey(id))
            return;
        var changes = watch.Take(now);
        if (!changes.Full && changes.Paths.Length == 0)
            return;
        finished.Remove(id);
        var job = new Job(watch, changes, changes.Full && refreshes.Remove(id, out var started) ? started : null);
        scheduled.Add(id, job);
        queue.Writer.TryWrite(job);
        Changed();
    }

    public void Cancel(long id)
    {
        SourceWatch? watch;
        lock (gate)
        {
            watches.Remove(id, out watch);
            refreshes.Remove(id);
            finished.Remove(id);
            if (scheduled.Remove(id, out var job))
                job.Cancellation.Cancel();
            CancelAnalysis(id);
            Changed();
        }
        watch?.Dispose();
    }

    private void CancelAnalysis(long id)
    {
        if (analyzers.Remove(id, out var analyzer))
            analyzer.Cancel();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            Schedule();
            await Task.WhenAll(WatchAsync(stoppingToken), AnalyzeAsync(stoppingToken), ScanAsync(stoppingToken));
        }
        finally
        {
            lock (gate)
            {
                stopped = true;
                foreach (var watch in watches.Values)
                    watch.Dispose();
                watches.Clear();
                foreach (var job in scheduled.Values)
                    job.Cancellation.Dispose();
                scheduled.Clear();
                analyzers.Clear();
            }
        }
    }

    private async Task WatchAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(timing.Tick);
        while (await timer.WaitForNextTickAsync(token))
            CheckSchedule(DateTime.UtcNow, token);
    }

    internal void CheckSchedule(DateTime now, CancellationToken token = default)
    {
        SourceWatch[] snapshot;
        lock (gate)
        {
            snapshot = watches.Values.ToArray();
            if (now - lastControl >= TimeSpan.FromHours(intervalHours))
            {
                lastControl = now;
                foreach (var watch in snapshot)
                {
                    refreshes[watch.Folder.Id] = now;
                    watch.RequestFull(now);
                }
            }
        }
        foreach (var watch in snapshot)
        {
            var change = watch.CheckRoot(now);
            if (change == RootChange.None)
            {
                try
                {
                    watch.ResolveChanges(library, now);
                }
                catch (SqliteException)
                {
                    // События остаются в наблюдателе до следующего такта.
                    continue;
                }
                watch.CheckWriters(now, token);
            }
            lock (gate)
            {
                var id = watch.Folder.Id;
                if (watches.GetValueOrDefault(id) != watch)
                    continue;
                // Запрос сверки и отмена старой работы неделимы для Complete.
                if (change != RootChange.None)
                    watch.RequestFull(now);
                if (change == RootChange.Lost)
                {
                    folders.StopTransfers(id);
                    if (scheduled.TryGetValue(id, out var job))
                        job.Cancellation.Cancel();
                    CancelAnalysis(id);
                }
                Enqueue(watch, now);
            }
        }
    }

    private async Task ScanAsync(CancellationToken stoppingToken)
    {
        var scanner = new MediaScanner(library);
        // Сначала обходим доступные корни. В паузах заполняем оставшиеся
        // старые записи, уступая очередь новым файлам после каждой порции.
        using var backfill = library.Backfill(stoppingToken).Concat(library.BackfillCatalog(stoppingToken)).GetEnumerator();
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!queue.Reader.TryRead(out var job))
            {
                if (backfill.MoveNext())
                {
                    Changed();
                    continue;
                }
                job = await queue.Reader.ReadAsync(stoppingToken);
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancellation.Token);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                var changes = job.Changes;
                if (job.Watch.CheckRoot(DateTime.UtcNow) != RootChange.None)
                    changes = changes with { Full = true };
                job.Status = new ScanStatus(ScanState.Scanning);
                var (scan, status) = scanner.Scan(job.Folder, progress =>
                {
                    if (changes.Full)
                        job.Status = progress;
                    Changed();
                }, linked.Token, changes, path => job.Watch.RetryScan(path, DateTime.UtcNow));
                if (job.Refresh is { } started && status.State == ScanState.Ready)
                    new MetadataStore(folders, "").RetryUnmatched(job.Folder.Id, started);
                if (status.State is ScanState.Ready or ScanState.Partial && (status.Videos > 0 || status.Discs > 0))
                {
                    var analyzer = AnalyzerFor(job, linked.Token);
                    analyzer.Update(scan, status.Videos, linked.Token, status.CheckedUtc!.Value + timing.Stable, changes);
                }
                job.Status = status;
            }
            catch (OperationCanceledException)
            {
                // Источник отключён, удалён или сервер завершает работу.
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
            {
                // Если сама запись в SQLite не удалась, не зависим от второй записи в ту же БД.
                job.Status = new ScanStatus(ScanState.Failed, CheckedUtc: DateTime.UtcNow);
                job.Watch.RequestFull(DateTime.UtcNow + timing.Retry);
            }
            finally
            {
                Complete(job);
            }
        }
    }

    private VideoAnalyzer AnalyzerFor(Job job, CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (!analyzers.TryGetValue(job.Folder.Id, out var analyzer))
            {
                analyzer = new VideoAnalyzer(library, probe, job.Folder,
                    (owner, id) => videos.Writer.TryWrite((owner, id)), job.Watch);
                analyzers.Add(job.Folder.Id, analyzer);
            }
            return analyzer;
        }
    }

    private async Task AnalyzeAsync(CancellationToken stoppingToken)
    {
        await foreach (var (analyzer, id) in videos.Reader.ReadAllAsync(stoppingToken))
        {
            await analyzer.AnalyzeAsync(id, stoppingToken);
            Changed();
        }
    }

    private void Complete(Job job)
    {
        lock (gate)
        {
            var id = job.Folder.Id;
            if (scheduled.GetValueOrDefault(id) == job)
            {
                scheduled.Remove(id);
                // Обход может заметить потерю корня раньше наблюдателя.
                if (job.Status.State == ScanState.Unavailable)
                    folders.StopTransfers(id);
                if (job.Status.State is ScanState.Unavailable or ScanState.Failed ||
                    job.Status.Videos == 0 && job.Status.Discs == 0)
                    CancelAnalysis(id);
                if (!job.Status.Busy)
                    finished[id] = job.Status;
                Changed();
                Enqueue(job.Watch, DateTime.UtcNow);
            }
            job.Cancellation.Dispose();
        }
    }
}
