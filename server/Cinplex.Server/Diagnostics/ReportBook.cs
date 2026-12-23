using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Cinplex.Server.Home;
using Cinplex.Server.Library;

namespace Cinplex.Server;

// Видеопоток только пополняет очередь. Запись пачками выполняет фоновый
// таймер, без удержания блокировки очереди во время дискового ввода-вывода.
internal sealed class ReportWindow(string path, TimeProvider clock)
{
    internal const int Limit = 2 * 1024 * 1024;
    private readonly Lock gate = new();
    private readonly Lock disk = new();
    private readonly Queue<(long At, string Line)> recent = new();
    private readonly List<string> pending = [];
    private int size;
    private long? started;
    internal bool Recording { get { lock (gate) return started != null; } }
    internal bool Exists => File.Exists(path);

    private void Trim(long now)
    {
        while (recent.TryPeek(out var item) &&
               (recent.Count > 2400 || clock.GetElapsedTime(item.At, now) > TimeSpan.FromMinutes(5)))
            recent.Dequeue();
    }

    internal void Event(string kind, object? data = null) =>
        Add(JsonSerializer.Serialize(new { ms = clock.GetUtcNow().ToUnixTimeMilliseconds(), kind, data }));

    internal void Add(string line)
    {
        lock (gate)
        {
            var now = clock.GetTimestamp();
            recent.Enqueue((now, line));
            Trim(now);
            if (started is not { } since) return;
            size += Encoding.UTF8.GetByteCount(line) + 2;
            if (clock.GetElapsedTime(since, now) >= TimeSpan.FromMinutes(30) || size > Limit)
            {
                started = null;
                return;
            }
            pending.Add(line);
        }
    }

    internal void Start()
    {
        lock (disk)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
            lock (gate)
            {
                pending.Clear();
                size = 0;
                started = clock.GetTimestamp();
                Event("start");
            }
            Flush();
        }
    }

    internal void Flush(bool stop = false)
    {
        lock (disk)
        {
            string[] lines;
            lock (gate)
            {
                if (stop && started != null)
                {
                    Event("stop");
                    started = null;
                }
                Trim(clock.GetTimestamp());
                if (pending.Count == 0) return;
                lines = pending.ToArray();
                pending.Clear();
            }
            File.AppendAllLines(path, lines);
        }
    }

    internal string[] Snapshot(bool full)
    {
        if (full)
        {
            lock (disk)
            {
                Flush(true);
                if (File.Exists(path) && new FileInfo(path).Length <= Limit)
                    return File.ReadAllLines(path);
                return [];
            }
        }
        lock (gate)
        {
            Trim(clock.GetTimestamp());
            return recent.Select(item => item.Line).ToArray();
        }
    }

    internal void Discard()
    {
        lock (disk)
        {
            lock (gate)
            {
                started = null;
                pending.Clear();
            }
            File.Delete(path);
        }
    }
}

internal sealed class ReportBook(string directory, ScanQueue scans) : BackgroundService
{
    private readonly ConcurrentDictionary<long, ReportWindow> devices = new();
    private readonly ConcurrentDictionary<TransferMeter, ReportWindow> transfers = new();
    internal ReportWindow Local { get; } = new(Path.Combine(directory, "pc.jsonl"), TimeProvider.System);
    internal ReportArchive Archive { get; } = new(directory);
    internal SemaphoreSlim ProbeSlot { get; } = new(1, 1);
    internal SemaphoreSlim UploadSlot { get; } = new(1, 1);
    internal Func<object>? NetworkStatus { get; set; }
    private long linkMbps;
    private string network = "Unknown";

    internal void Bind(HomeBinding binding)
    {
        network = "Unknown";
        linkMbps = 0;
        if (binding.Adapter == Guid.Empty) return;
        try
        {
            var adapter = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => Guid.TryParse(n.Id, out var id) && id == binding.Adapter);
            if (adapter != null)
            {
                network = adapter.NetworkInterfaceType.ToString();
                linkMbps = adapter.Speed / 1_000_000;
            }
        }
        catch (Exception e) when (e is NetworkInformationException or NotSupportedException) { }
    }

    internal object Machine => new
    {
        build = typeof(ReportBook).Assembly.ManifestModule.ModuleVersionId,
        version = typeof(ReportBook).Assembly.GetName().Version?.ToString(),
        os = Environment.OSVersion.Version.ToString(), network, linkMbps
    };

    internal ReportWindow For(HttpContext context)
    {
        var device = (Device)context.Items[typeof(Device)]!;
        return devices.GetOrAdd(device.Id,
            id => new(Path.Combine(directory, $"tv-{id}.jsonl"), TimeProvider.System));
    }

    internal TransferMeter Begin(HttpContext context)
    {
        var window = For(context);
        var meter = new TransferMeter(context, window, Local, m => transfers.TryRemove(m, out _));
        transfers.TryAdd(meter, window);
        return meter;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var process = Process.GetCurrentProcess();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var last = Stopwatch.GetTimestamp();
        var cpu = process.TotalProcessorTime;
        var cleanup = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (cleanup-- <= 0)
                {
                    cleanup = 3600;
                    TryIo(Archive.Trim);
                }
                var active = transfers.ToArray();
                foreach (var (meter, _) in active) meter.Sample();
                var targets = devices.Values.Append(Local).ToArray();
                process.Refresh();
                var now = Stopwatch.GetTimestamp();
                var current = process.TotalProcessorTime;
                if (active.Length > 0 || targets.Any(w => w.Recording))
                {
                    var percent = (current - cpu).TotalMilliseconds * 100 /
                        Stopwatch.GetElapsedTime(last, now).TotalMilliseconds / Environment.ProcessorCount;
                    var work = scans.Work;
                    var info = new
                    {
                        cpuPercent = Math.Round(percent, 1), memoryMiB = process.WorkingSet64 >> 20,
                        transfers = active.Length, scans = work.Scans, analyses = work.Analyses
                    };
                    foreach (var target in targets)
                        if (target == Local || target.Recording || active.Any(pair => pair.Value == target))
                            target.Event("process", info);
                    if (Local.Recording) Local.Event("home", NetworkStatus?.Invoke());
                }
                (last, cpu) = (now, current);
                foreach (var window in targets) TryIo(() => window.Flush());
            }
        }
        finally
        {
            foreach (var window in devices.Values.Append(Local)) TryIo(() => window.Flush(true));
        }
    }

    private static void TryIo(Action write)
    {
        try { write(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
