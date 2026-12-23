using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;

namespace Cinplex.PlaybackCheck;

// Считаем завершённые записи тела в Kestrel. У прерванного диапазона
// Content-Length может быть на много гигабайт больше реально записанного.
internal sealed class TransferMeter
{
    internal record Read(long Start, int Status, long Bytes);
    private readonly ConcurrentQueue<Read> readings = new();
    private int active;

    internal async Task Observe(HttpContext context, RequestDelegate next)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await next(context);
            return;
        }
        Interlocked.Increment(ref active);
        var original = context.Response.Body;
        var counter = new Counter(original);
        context.Response.Body = counter;
        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = original;
            var start = context.Response.GetTypedHeaders().ContentRange?.From ?? 0;
            readings.Enqueue(new Read(start, context.Response.StatusCode, counter.Bytes));
            Interlocked.Decrement(ref active);
        }
    }

    internal async Task<List<Read>> Drain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Volatile.Read(ref active) != 0)
            await Task.Delay(10, timeout.Token);
        List<Read> result = [];
        while (readings.TryDequeue(out var read))
            result.Add(read);
        return result;
    }

    private sealed class Counter(Stream inner) : Stream
    {
        internal long Bytes { get; private set; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await inner.WriteAsync(buffer, token);
            Bytes += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
