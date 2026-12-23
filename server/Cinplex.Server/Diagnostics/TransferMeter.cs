using System.Diagnostics;
using System.Text.Json;
using Cinplex.Server.Library;

namespace Cinplex.Server;

internal sealed class TransferMeter(HttpContext context, ReportWindow device, ReportWindow local,
    Action<TransferMeter> finished) : IDisposable
{
    private static long localRequest;
    private readonly long request = long.TryParse(context.Request.Headers["X-Cinplex-Request"], out var id) && id > 0
        ? id : -Interlocked.Increment(ref localRequest);
    private readonly long start = Stopwatch.GetTimestamp();
    private readonly Stream original = context.Response.Body;
    private readonly Lock gate = new();
    private long last = Stopwatch.GetTimestamp();
    private long readTicks, writeTicks, readMax, writeMax, readBytes, sentBytes, reading, writing;
    private int gaps;
    private bool closed;
    private bool failed;
    private bool first = true;

    private void Emit(string kind, object data)
    {
        var line = JsonSerializer.Serialize(new { ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), kind, request, data });
        device.Add(line);
        local.Add(line);
    }

    internal void Opened(OpenedVideo? video)
    {
        var from = context.Request.GetTypedHeaders().Range?.Ranges.FirstOrDefault()?.From;
        Emit("open", new { elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, from,
            head = HttpMethods.IsHead(context.Request.Method), available = video != null,
            downloading = video?.Version.Download != null });
    }

    internal async ValueTask<int> Read(Stream file, Memory<byte> data, CancellationToken token)
    {
        var begin = Stopwatch.GetTimestamp();
        lock (gate) reading = begin;
        var count = 0;
        try { return count = await file.ReadAsync(data, token); }
        finally
        {
            var took = Stopwatch.GetTimestamp() - begin;
            lock (gate)
            {
                reading = 0;
                readTicks += took;
                readMax = Math.Max(readMax, took);
                readBytes += count;
            }
        }
    }

    internal async ValueTask Write(Stream output, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        var begin = Stopwatch.GetTimestamp();
        lock (gate) writing = begin;
        var count = 0;
        try
        {
            await output.WriteAsync(data, token);
            count = data.Length;
        }
        finally
        {
            var took = Stopwatch.GetTimestamp() - begin;
            lock (gate)
            {
                writing = 0;
                writeTicks += took;
                writeMax = Math.Max(writeMax, took);
                sentBytes += count;
                // Один WriteAsync может занимать несколько тактов, а за один
                // такт могут завершиться две разные медленные записи.
                if (took >= Stopwatch.Frequency / 2)
                    Emit("writeWait", new { elapsedMs = Ms(took), completed = count > 0 });
                if (first && count > 0)
                {
                    first = false;
                    Emit("firstWrite", new { elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds });
                }
            }
        }
    }

    internal void Gap() => Interlocked.Increment(ref gaps);
    internal void Failed() => failed = true;

    private static double Ms(long ticks) => Math.Round(ticks * 1000d / Stopwatch.Frequency, 2);

    internal void Sample()
    {
        lock (gate)
        {
            if (closed) return;
            var now = Stopwatch.GetTimestamp();
            var span = now - last;
            if (readTicks + writeTicks + reading + writing + gaps > 0)
                Emit("transfer", new
                {
                    intervalMs = Ms(span), readBytes, sentBytes, readMs = Ms(readTicks), writeMs = Ms(writeTicks),
                    readMaxMs = Ms(readMax), writeMaxMs = Ms(writeMax), gapRetries = Interlocked.Exchange(ref gaps, 0),
                    readingMs = reading == 0 ? 0 : Ms(now - reading), writingMs = writing == 0 ? 0 : Ms(now - writing),
                    exactWaits = true,
                    sentMbps = Math.Round(sentBytes * 8d * Stopwatch.Frequency / Math.Max(1, span) / 1e6, 2)
                });
            last = now;
            readTicks = writeTicks = readMax = writeMax = readBytes = sentBytes = 0;
        }
    }

    public void Dispose()
    {
        finished(this);
        context.Response.Body = original;
        lock (gate)
        {
            Sample();
            closed = true;
            Emit("end", new { status = context.Response.StatusCode, failed, cancelled = context.RequestAborted.IsCancellationRequested });
        }
    }
}

// Дескриптор остаётся у OpenedVideo, выход принадлежит Kestrel. Не меняем
// расчёт Range, Content-Length, отмену и размер буфера TypedResults.Stream.
internal sealed class MeasuredStream(Stream inner, TransferMeter meter) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default) =>
        meter.Read(inner, data, token);
    public override Task<int> ReadAsync(byte[] data, int offset, int count, CancellationToken token) =>
        ReadAsync(data.AsMemory(offset, count), token).AsTask();
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default) =>
        meter.Write(inner, data, token);
    public override Task WriteAsync(byte[] data, int offset, int count, CancellationToken token) =>
        WriteAsync(data.AsMemory(offset, count), token).AsTask();
    public override int Read(byte[] data, int offset, int count) => inner.Read(data, offset, count);
    public override void Write(byte[] data, int offset, int count) => inner.Write(data, offset, count);
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
    public override void SetLength(long value) => inner.SetLength(value);
}
