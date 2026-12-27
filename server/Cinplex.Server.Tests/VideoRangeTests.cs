using System.Net;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class VideoRangeTests
{
    private const long Size = 180_000_000_000;
    private const long Middle = 120_000_000_000;
    private const long Beyond4GiB = (4L << 30) + 11;
    private readonly TestFolders temp = new();
    private readonly HttpClient client = new(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };
    private readonly WebApplication app;
    private readonly FolderStore folders;
    private readonly LibraryStore library;
    private readonly string root;
    private readonly string file;
    private long Variant => library.Browse(1)!.Children.Single().VariantId!.Value;

    public VideoRangeTests()
    {
        root = temp.Create("Видео");
        file = Path.Combine(root, "Неизвестный фильм.MKV");
        // Сканируем при старте. Дальше управляем пересканированием из теста.
        var timing = new ScanTiming { Tick = TimeSpan.FromHours(1), Stable = TimeSpan.FromHours(1) };
        app = LocalServer.Build(temp.Data, _ => Task.FromResult<string?>(null),
            new Ffprobe(null, TimeSpan.Zero), timing);
        folders = app.Services.GetRequiredService<FolderStore>();
        library = app.Services.GetRequiredService<LibraryStore>();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        temp.Dispose();
    }

    private async Task<string> Start()
    {
        Assert.IsNull(folders.Add(root));
        await app.StartAsync();
        client.BaseAddress = new Uri(app.Urls.Single());
        Assert.IsTrue(IPAddress.IsLoopback(IPAddress.Parse(client.BaseAddress.Host)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (library.Results().GetValueOrDefault(1)?.State != ScanState.Ready)
            await Task.Delay(20, timeout.Token);
        return $"/media/{Variant}";
    }

    private async Task<HttpResponseMessage> Send(string url, string? range = null, bool head = false,
        string? ifRange = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, url);
        request.Headers.Add("Accept-Encoding", "gzip, br");
        if (range != null)
            request.Headers.TryAddWithoutValidation("Range", range);
        if (ifRange != null)
            request.Headers.Add("If-Range", ifRange);
        if (ifMatch != null)
            request.Headers.Add("If-Match", ifMatch);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private async Task<string> Locate(string id)
    {
        using var response = await Send(id, head: true);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var location = response.Content.Headers.ContentLocation;
        Assert.IsNotNull(location);
        Assert.IsFalse(location.IsAbsoluteUri);
        StringAssert.StartsWith(location.OriginalString, id + "/");
        return location.OriginalString;
    }

    private static async Task CheckRange(HttpResponseMessage response, long start, long length, byte[] bytes)
    {
        Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.AreEqual($"bytes {start}-{start + bytes.Length - 1}/{length}", response.Content.Headers.ContentRange?.ToString());
        Assert.AreEqual(bytes.LongLength, response.Content.Headers.ContentLength);
        Assert.IsEmpty(response.Content.Headers.ContentEncoding);
        CollectionAssert.AreEqual(bytes, await response.Content.ReadAsByteArrayAsync());
    }

    [TestMethod]
    public async Task IndexRequiresCurrentClipAndBadCpiDoesNotBreakRange()
    {
        var disc = new TestDisc(Path.Combine(root, "Диск"));
        var clip = disc.Stream("00001", 100 * 192);
        File.WriteAllBytes(clip, Enumerable.Repeat((byte)0x47, 100 * 192).ToArray());
        var info = Path.Combine(disc.Info, "00001.clpi");
        var data = TestDisc.IndexedClip(0, 90 * 60 * 45000, 100, [(0, 3), (45000, 90)]);
        File.WriteAllBytes(info, data);
        disc.Write("00000", ("00001", 0, 90 * 60 * 45000));
        var id = await Start();
        var url = await Locate(id);
        using var index = await Send(url + "/index");
        Assert.AreEqual(HttpStatusCode.OK, index.StatusCode);
        Assert.AreEqual("application/octet-stream", index.Content.Headers.ContentType?.MediaType);
        var bytes = await index.Content.ReadAsByteArrayAsync();
        Assert.AreEqual(40, bytes.Length);
        Assert.IsTrue(bytes.AsSpan().StartsWith("CPI1"u8));
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(id + "/bad/index")).StatusCode);
        File.WriteAllBytes(info, data[..226]);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(url + "/index")).StatusCode);
        using var range = await Send(url, "bytes=576-577");
        Assert.AreEqual("CPI1", range.Headers.GetValues("X-Cinplex-Index").Single());
        await CheckRange(range, 576, 100 * 192, [0x47, 0x47]);
        File.WriteAllBytes(info, data);
        File.SetLastWriteTimeUtc(clip, DateTime.UtcNow.AddSeconds(-30));
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(url + "/index")).StatusCode);
    }

    [TestMethod]
    public async Task GeneratedMkvHeadAndGetUseOriginalBytesWithoutCompressionOrPaths()
    {
        await new EmbeddedTests.Tools().Make(file, "Тест");
        var bytes = File.ReadAllBytes(file);
        var id = await Start();
        var url = await Locate(id);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(url + "/index")).StatusCode);
        using var response = await Send(url);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsNull(response.Content.Headers.ContentRange);
        Assert.IsEmpty(response.Content.Headers.ContentEncoding);
        Assert.IsNull(response.Content.Headers.ContentDisposition);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        Assert.IsNotNull(response.Headers.ETag);
        Assert.IsFalse(response.Headers.ETag.IsWeak);
        Assert.AreEqual(bytes.LongLength, response.Content.Headers.ContentLength);
        Assert.AreEqual("video/x-matroska", response.Content.Headers.ContentType?.MediaType);
        CollectionAssert.AreEqual(bytes, await response.Content.ReadAsByteArrayAsync());

        foreach (var address in new[] { id, url })
        {
            using var head = await Send(address, "bytes=10-19", head: true);
            Assert.AreEqual(HttpStatusCode.OK, head.StatusCode);
            Assert.AreEqual("bytes", head.Headers.AcceptRanges.Single());
            Assert.AreEqual(bytes.LongLength, head.Content.Headers.ContentLength);
            Assert.AreEqual(response.Headers.ETag, head.Headers.ETag);
            Assert.IsNull(head.Content.Headers.ContentRange);
            Assert.IsEmpty(await head.Content.ReadAsByteArrayAsync());
            Assert.DoesNotContain(root, head.ToString());
            Assert.DoesNotContain(Path.GetFileName(file), head.ToString());
        }
        using var part = await Send(url, "bytes=10-19", ifRange: response.Headers.ETag.Tag);
        await CheckRange(part, 10, bytes.LongLength, bytes[10..20]);
        Assert.AreEqual(response.Headers.ETag, part.Headers.ETag);
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(file));
    }

    [TestMethod]
    public async Task ClosedOpenSuffixAndClippedRangesMatchTheOriginal()
    {
        var bytes = new byte[150_007];
        new Random(42).NextBytes(bytes);
        File.WriteAllBytes(file, bytes);
        var url = await Locate(await Start());
        foreach (var (header, start, end) in new[]
        {
            ("bytes=0-0", 0, 1), ("bytes=0-", 0, bytes.Length),
            ("bytes=65532-131076", 65532, 131077), ("bytes=78901-", 78901, bytes.Length),
            ("bytes=-19", bytes.Length - 19, bytes.Length), ("bytes=-200000", 0, bytes.Length),
            ("bytes=150006-9223372036854775807", 150006, bytes.Length)
        })
        {
            using var response = await Send(url, header);
            await CheckRange(response, start, bytes.LongLength, bytes[start..end]);
        }
    }

    [TestMethod]
    public async Task InvalidOrUnsupportedRangesAndConditionsDoNotReturnMisleadingPartialData()
    {
        var bytes = "synthetic"u8.ToArray();
        File.WriteAllBytes(file, bytes);
        var url = await Locate(await Start());
        foreach (var header in new[] { "bytes=broken", "items=0-1", "bytes=0-1,4-5", "bytes=4-1" })
        {
            using var response = await Send(url, header);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, header);
            Assert.IsNull(response.Content.Headers.ContentRange);
            CollectionAssert.AreEqual(bytes, await response.Content.ReadAsByteArrayAsync());
        }
        using var stale = await Send(url, "bytes=0-1", ifMatch: "\"other\"");
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.IsEmpty(await stale.Content.ReadAsByteArrayAsync());
        foreach (var condition in new[] { "\"other\"", "Wed, 21 Oct 2015 07:28:00 GMT" })
        {
            using var full = await Send(url, "bytes=0-1", ifRange: condition);
            Assert.AreEqual(HttpStatusCode.OK, full.StatusCode);
            CollectionAssert.AreEqual(bytes, await full.Content.ReadAsByteArrayAsync());
        }
    }

    private static void Sparse(string path, byte marker = 1, long length = Size)
    {
        using var output = File.Create(path);
        TestFolders.SetSparseLength(output, length);
        foreach (var offset in new[] { 0, Beyond4GiB, 60_000_000_000, Middle, length - 1 })
        {
            if (offset >= length)
                continue;
            output.Position = offset;
            output.WriteByte(marker++);
        }
    }

    [TestMethod]
    public async Task SparseFileSupports64BitOffsetsAndUnsatisfiableRanges()
    {
        Sparse(file);
        var url = await Locate(await Start());
        using var head = await Send(url, head: true);
        Assert.AreEqual(Size, head.Content.Headers.ContentLength);
        using var original = File.OpenRead(file);
        foreach (var start in new[] { Size - 4096, Middle, 60_000_000_000, Beyond4GiB, 0 })
        {
            var bytes = new byte[4096];
            original.Position = start;
            original.ReadExactly(bytes);
            Assert.IsTrue(bytes.Any(b => b != 0));
            using var response = await Send(url, start == Size - 4096 ? "bytes=-4096" : $"bytes={start}-{start + 4095}");
            await CheckRange(response, start, Size, bytes);
        }
        using var tail = await Send(url, $"bytes={Size - 1}-");
        await CheckRange(tail, Size - 1, Size, [5]);
        foreach (var header in new[] { $"bytes={Size}-", $"bytes={long.MaxValue}-", "bytes=-0" })
        {
            using var response = await Send(url, header);
            Assert.AreEqual(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode, header);
            Assert.AreEqual($"bytes */{Size}", response.Content.Headers.ContentRange?.ToString());
            Assert.AreEqual(0L, response.Content.Headers.ContentLength);
            Assert.IsEmpty(await response.Content.ReadAsByteArrayAsync());
        }
    }

    [TestMethod]
    public async Task RequestsRequireAVersionIssuedForTheVariantAndTheLocalHost()
    {
        File.WriteAllText(file, "synthetic");
        var id = await Start();
        var url = await Locate(id);
        using var unversioned = await Send(id, "bytes=0-");
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, unversioned.StatusCode);
        using var unknown = await Send("/media/0", head: true);
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        foreach (var address in new[] { id + "/invalid", url + "x", url.Replace(id + "/", "/media/2/") })
        {
            using var invalid = await Send(address, "bytes=0-1");
            Assert.AreEqual(HttpStatusCode.NotFound, invalid.StatusCode);
            Assert.IsEmpty(await invalid.Content.ReadAsByteArrayAsync());
        }
        client.DefaultRequestHeaders.Host = "outside.invalid";
        using var host = await Send(url);
        Assert.AreEqual(HttpStatusCode.BadRequest, host.StatusCode);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DownloadCanResumeDuringAResponseAndKeepTheSameAddress(bool writerAtStart)
    {
        var bytes = new byte[512 * 1024];
        new Random(68).NextBytes(bytes);
        new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }.CopyTo(bytes, 0);
        const int boundary = 100_000;
        const int tail = 480_000;
        using (var output = File.Create(file))
        {
            output.SetLength(bytes.Length);
            output.Write(bytes.AsSpan(..boundary));
            output.Position = tail;
            output.Write(bytes.AsSpan(tail));
        }
        var id = await Start();
        FileStream Writer() => File.Open(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        using var first = writerAtStart ? Writer() : null;
        var url = await Locate(id);
        using var head = await Send(url, head: true);
        Assert.IsNull(head.Headers.ETag);
        Assert.AreEqual(bytes.LongLength, head.Content.Headers.ContentLength);
        using var active = await Send(url);
        var input = await active.Content.ReadAsStreamAsync();
        var result = new byte[bytes.Length];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await input.ReadExactlyAsync(result.AsMemory(0, 90000), timeout.Token);
        using var end = await Send(url, "bytes=-512");
        await CheckRange(end, bytes.Length - 512, bytes.Length, bytes[^512..]);
        first?.Dispose();
        // Писатель заново открывается при уже начатом GET, в том числе
        // когда на момент первого HEAD загрузка стояла на паузе.
        using (var writer = Writer())
        {
            writer.Position = boundary;
            writer.Write(bytes.AsSpan(boundary..tail));
        }
        await input.ReadExactlyAsync(result.AsMemory(90000), timeout.Token);
        CollectionAssert.AreEqual(bytes, result);
        var name = Path.GetFileName(file);
        var changes = new ScanChanges([name], []);
        changes.Writes[name] = DateTime.UtcNow;
        new MediaScanner(library).Scan(folders.List().Single(), _ => { }, default, changes);
        Assert.AreEqual(id, $"/media/{Variant}");
        using var after = await Send(url, "bytes=150000-150099");
        await CheckRange(after, 150000, bytes.Length, bytes[150000..150100]);
        using var complete = await Send(id, head: true);
        Assert.IsNotNull(complete.Headers.ETag);
    }

    [TestMethod]
    public async Task GapTimesOutWithoutReturningZerosOrBlockingAnotherRange()
    {
        using var writer = File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
        writer.SetLength(1024 * 1024);
        writer.Write([0x1a, 0x45, 0xdf, 0xa3]);
        writer.Position = writer.Length - 1;
        writer.WriteByte(9);
        writer.Flush();
        var url = await Locate(await Start());
        var gap = Send(url, "bytes=500000-");
        var small = Send(url, "bytes=500000-500099");
        using var end = await Send(url, "bytes=-1");
        await CheckRange(end, writer.Length - 1, writer.Length, [9]);
        using var missing = await gap.WaitAsync(TimeSpan.FromSeconds(5));
        using var shortRange = await small.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, missing.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, shortRange.StatusCode);
        Assert.IsEmpty(await missing.Content.ReadAsByteArrayAsync());
        writer.Position = 500000;
        writer.WriteByte(7);
        writer.Flush();
        using var available = await Send(url, "bytes=500000-500000");
        await CheckRange(available, 500000, writer.Length, [7]);
    }

    [TestMethod]
    public async Task RewritingTheSameVariantInvalidatesTheEntireOldUrl()
    {
        File.WriteAllText(file, "original");
        var id = await Start();
        var url = await Locate(id);
        using var head = await Send(url, head: true);
        var scanner = new MediaScanner(library);
        var source = folders.List().Single();
        scanner.Scan(source, _ => { }, default);
        using var same = await Send(url, "bytes=0-2");
        await CheckRange(same, 0, 8, "ori"u8.ToArray());
        var stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "modified");
        File.SetLastWriteTimeUtc(file, stamp);
        var name = Path.GetFileName(file);
        var changes = new ScanChanges([name], []);
        changes.Writes[name] = DateTime.UtcNow;
        scanner.Scan(source, _ => { }, default, changes);
        Assert.AreEqual(id, $"/media/{Variant}");

        using var stale = await Send(url, "bytes=3-");
        Assert.AreEqual(HttpStatusCode.NotFound, stale.StatusCode);
        Assert.IsEmpty(await stale.Content.ReadAsByteArrayAsync());
        using var full = await Send(url);
        Assert.AreEqual(HttpStatusCode.NotFound, full.StatusCode);
        using var current = await Send(await Locate(id), "bytes=3-");
        Assert.AreNotEqual(head.Headers.ETag, current.Headers.ETag);
        await CheckRange(current, 3, 8, "ified"u8.ToArray());
    }

    [TestMethod]
    public async Task ReplacementCannotChangeAnOpenStreamOrSupplyTheNextRange()
    {
        const int length = 32 * 1024 * 1024;
        Sparse(file, length: length);
        var id = await Start();
        var url = await Locate(id);
        using var active = await Send(url);
        Assert.AreEqual(HttpStatusCode.OK, active.StatusCode);
        var replacement = Path.Combine(temp.Create("Замена"), "другой.mkv");
        Sparse(replacement, marker: 8, length: length);
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(file));
        File.SetCreationTimeUtc(replacement, File.GetCreationTimeUtc(file));
        File.Move(file, file + ".old");
        File.Move(replacement, file);
        using var stale = await Send(url, "bytes=-1");
        Assert.AreEqual(HttpStatusCode.NotFound, stale.StatusCode);
        new MediaScanner(library).Scan(folders.List().Single(), _ => { }, default);
        Assert.AreNotEqual(id, $"/media/{Variant}");
        using var old = await Send(url, "bytes=-1");
        Assert.AreEqual(HttpStatusCode.NotFound, old.StatusCode);
        using var current = await Send(await Locate($"/media/{Variant}"), "bytes=-1");
        await CheckRange(current, length - 1, length, [9]);

        var body = await active.Content.ReadAsStreamAsync();
        var buffer = new byte[65536];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        for (var i = 0; i < length; i += buffer.Length)
            await body.ReadExactlyAsync(buffer, timeout.Token);
        Assert.AreEqual(2, buffer[^1]);
    }

    private static async Task WaitForClose(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                using var exclusive = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return;
            }
            catch (IOException)
            {
                await Task.Delay(20, timeout.Token);
            }
        }
    }

    [TestMethod]
    public async Task SeeksDoNotWaitForStalledReadersAndDisconnectReleasesAllHandles()
    {
        Sparse(file);
        var url = await Locate(await Start());
        using (var stalled = await Send(url))
        {
            Assert.AreEqual(Size, stalled.Content.Headers.ContentLength);
            for (var i = 0; i < 12; i++)
            {
                using var seek = await Send(url, $"bytes={Middle}-");
                Assert.AreEqual(HttpStatusCode.PartialContent, seek.StatusCode);
                Assert.AreEqual(Size - Middle, seek.Content.Headers.ContentLength);
                var first = new byte[1];
                await (await seek.Content.ReadAsStreamAsync()).ReadExactlyAsync(first);
                Assert.AreEqual(4, first[0]);
            }
            using var tail = await Send(url, "bytes=-1");
            await CheckRange(tail, Size - 1, Size, [5]);
            Assert.ThrowsExactly<IOException>(() => File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None));
        }
        await WaitForClose(file);
        using var next = await Send(url, "bytes=0-0");
        await CheckRange(next, 0, Size, [1]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisableOrRemoveAbortsInFlightAndRejectsTheOldVersion(bool remove)
    {
        Sparse(file);
        var id = await Start();
        var url = await Locate(id);
        using var active = await Send(url, $"bytes={Middle}-");
        Assert.AreEqual(HttpStatusCode.PartialContent, active.StatusCode);
        if (remove)
            folders.Remove(1);
        else
            folders.SetEnabled(1, false);
        using var missing = await Send(id, head: true);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        if (!remove)
            folders.SetEnabled(1, true);
        using var denied = await Send(url, "bytes=-1");
        Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
        await WaitForClose(file);
        var body = await active.Content.ReadAsStreamAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(() => body.CopyToAsync(Stream.Null, timeout.Token));
        if (!remove)
        {
            using var current = await Send(await Locate(id), "bytes=-1");
            await CheckRange(current, Size - 1, Size, [5]);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LosingARootStopsOnlyItsOwnResponse(bool detectedByWatcher)
    {
        Sparse(file);
        var url = await Locate(await Start());
        var other = temp.Create("Другой");
        var second = Path.Combine(other, "копия.mp4");
        Sparse(second, marker: 8);
        Assert.IsNull(folders.Add(other, out var source));
        new MediaScanner(library).Scan(folders.List().Single(f => f.Id == source), _ => { }, default);
        var otherUrl = await Locate($"/media/{library.Browse(source)!.Children.Single().VariantId}");
        using var active = await Send(url);
        using var independent = await Send(otherUrl);
        Assert.AreEqual(Size, active.Content.Headers.ContentLength);
        Assert.AreEqual("video/mp4", independent.Content.Headers.ContentType?.MediaType);

        // Перемещаем только синтетический файл. Windows может запрещать
        // переименование родителя, пока внутри остаётся открытый файл.
        var offline = Path.Combine(temp.Create("Вне"), "offline.mkv");
        File.Move(file, offline);
        Directory.Move(root, root + "-offline");
        var scans = app.Services.GetRequiredService<ScanQueue>();
        if (detectedByWatcher)
            scans.CheckSchedule(DateTime.UtcNow.AddMinutes(1));
        else
            scans.Schedule(1);
        await WaitForClose(offline);
        using var missing = await Send(url, "bytes=0-1");
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.ThrowsExactly<IOException>(() => File.Open(second, FileMode.Open, FileAccess.Read, FileShare.None));
        using var tail = await Send(otherUrl, "bytes=-1");
        await CheckRange(tail, Size - 1, Size, [12]);
    }

    [TestMethod]
    public async Task LongTransferDoesNotAllocateInProportionToTheRequestedLength()
    {
        Sparse(file);
        var url = await Locate(await Start());
        using var warmup = await Send(url, "bytes=0-1048575");
        await warmup.Content.CopyToAsync(Stream.Null);
        const int count = 128 * 1024 * 1024;
        var block = new byte[65536];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var before = GC.GetTotalAllocatedBytes();
        using var response = await Send(url, $"bytes={Middle}-{Middle + count - 1}");
        Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.AreEqual((long)count, response.Content.Headers.ContentLength);
        var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        for (var i = 0; i < count; i += block.Length)
            await stream.ReadExactlyAsync(block, timeout.Token);
        var allocated = GC.GetTotalAllocatedBytes() - before;
        Console.WriteLine($"Выделено в процессе теста с Kestrel и клиентом за {count} байт передачи: {allocated} байт.");
        Assert.IsLessThan(count / 4L, allocated);
    }
}
