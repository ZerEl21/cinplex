namespace Cinplex.Server;

// Только для HTTP-ответов при дозагрузке MKV. Дескриптором владеет OpenedVideo.
// Нули в выделенной середине могут заставить демультиплексор искать следующий
// кластер вплоть до скачанного конца. Не выдаём такой блок и не имитируем EOF.
internal sealed class DownloadStream(FileStream file, long length, TransferMeter? meter = null) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => file.Position; set => file.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        var start = Position;
        if (start >= length || buffer.IsEmpty)
            return 0;
        buffer = buffer[..(int)Math.Min(buffer.Length, length - start)];
        for (var attempt = 0; ; attempt++)
        {
            var count = meter == null ? await file.ReadAsync(buffer, token) :
                await meter.Read(file, buffer, token);
            if (count == 0)
                throw new EndOfStreamException();
            var data = buffer.Span[..count];
            if (!InsideGap(data, start))
            {
                if (count >= 4096 && data[^1] == 0 && start + count < length)
                {
                    // Дозагрузка может остановиться за несколько байт до конца
                    // блока. Вернём нули со следующим блоком, когда увидим данные.
                    var ready = data.LastIndexOfAnyExcept((byte)0) + 1;
                    Position = start + ready;
                    return ready;
                }
                return count;
            }
            if (attempt == 10)
                throw new EndOfStreamException();
            meter?.Gap();
            await Task.Delay(200, token);
            Position = start;
        }
    }

    private bool InsideGap(ReadOnlySpan<byte> data, long start)
    {
        if (data.Length >= 4096)
            return !data[..4096].ContainsAnyExcept((byte)0);
        // У короткого Range сами запрошенные нули могут быть частью заголовка.
        if (data.ContainsAnyExcept((byte)0) || length < 4096)
            return false;
        Span<byte> sample = stackalloc byte[4096];
        var offset = Math.Clamp(start - 2048, 0, length - sample.Length);
        return RandomAccess.Read(file.SafeFileHandle, sample, offset) == sample.Length &&
            !sample.ContainsAnyExcept((byte)0);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
