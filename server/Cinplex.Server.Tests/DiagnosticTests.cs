using System.Text.Json;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class DiagnosticTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ms;
        public override long GetTimestamp() => Ms;
        public override long TimestampFrequency => 1000;
    }

    [TestMethod]
    public void RollingHistoryAndBoundedRecording()
    {
        using var temp = new TestFolders();
        var clock = new Clock();
        var log = new ReportWindow(Path.Combine(temp.Data, "tv-9.jsonl"), clock);
        log.Event("early");
        clock.Ms = 300001;
        Assert.IsEmpty(log.Snapshot(false));
        Assert.IsFalse(log.Exists);
        log.Start();
        log.Event("one");
        clock.Ms += 1800000;
        log.Event("two");
        Assert.IsFalse(log.Recording);
        var lines = log.Snapshot(true);
        Assert.IsTrue(lines.Any(l => l.Contains("one")));
        Assert.IsFalse(lines.Any(l => l.Contains("two")));
        log.Discard();
        Assert.IsFalse(log.Exists);
    }

    [TestMethod]
    [DataRow(1800, 0, true)]
    [DataRow(0, 1800, false)]
    public void SummaryAlignsClocksAndSeparatesReadFromBackpressure(int readMs, int writeMs, bool correlated)
    {
        using var temp = new TestFolders();
        var archive = new ReportArchive(temp.Data);
        var sample = JsonSerializer.Serialize(new
        {
            ms = 100000L, kind = "transfer",
            data = new { readMaxMs = readMs, writeMaxMs = writeMs, readingMs = 0, writingMs = 0,
                sentBytes = 12_000_000, intervalMs = 1000, gapRetries = 0 }
        });
        var stall = JsonSerializer.SerializeToElement(new { ms = 12000L, kind = "stall", positionMs = 88000, bufferMs = 0 });
        var file = archive.Save(new { os = "test" }, [sample], [stall], 90000);
        using var zip = System.IO.Compression.ZipFile.OpenRead(Path.Combine(temp.Data, file));
        using var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open());
        var summary = reader.ReadToEnd();
        Assert.Contains("00:01:28", summary);
        Assert.AreEqual(correlated, summary.Contains("нагрузку на накопитель"));
    }

    [TestMethod]
    public void ReportRejectsSecretsAndKeepsOnlyTenZips()
    {
        using var temp = new TestFolders();
        var archive = new ReportArchive(temp.Data);
        foreach (var json in new[]
        {
            """{"kind":"device","ms":1,"model":"192.168.10.11"}""",
            """{"kind":"error","ms":2,"code":"C:\\Private\\secret"}""",
            """{"kind":"open","ms":3,"url":"https://example.test"}""",
            """{"kind":"play","ms":1,"ms":2}""",
            """{"kind":"mark","ms":3,"positionMs":"secret"}"""
        })
        {
            using var doc = JsonDocument.Parse(json);
            Assert.IsFalse(ReportArchive.Valid(doc.RootElement));
        }
        for (var i = 0; i < 12; i++) archive.Save(new { os = "test" }, []);
        Assert.AreEqual(10, archive.List().Count());
        foreach (var item in archive.List().ToArray()) item.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-8);
        archive.Trim();
        Assert.IsEmpty(archive.List().ToList());
    }
}
