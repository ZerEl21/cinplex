using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class ReportSummaryTests
{
    private static string Summary(string[] server, params object[] client)
    {
        var rows = client.Select(value => JsonSerializer.SerializeToElement(value)).ToList();
        Assert.IsTrue(rows.All(ReportArchive.Valid));
        return ReportSummary.Create(new { os = "test" }, server, rows, 1000).Replace(',', '.');
    }

    private static string Transfer(long ms, int request, int writingMs, int writeMaxMs = 0) =>
        JsonSerializer.Serialize(new { ms, request, kind = "transfer", data = new { writingMs, writeMaxMs } });

    private sealed class DelayedOutput : MemoryStream
    {
        internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            await Continue.Task.WaitAsync(token);
            await base.WriteAsync(data, token);
        }
    }

    [TestMethod]
    public async Task SinglePendingWriteIsStillOneWhenItCompletes()
    {
        using var temp = new TestFolders();
        var tv = new ReportWindow(Path.Combine(temp.Data, "tv.jsonl"), TimeProvider.System);
        var pc = new ReportWindow(Path.Combine(temp.Data, "pc.jsonl"), TimeProvider.System);
        using var output = new DelayedOutput();
        using (var meter = new TransferMeter(new DefaultHttpContext(), tv, pc, _ => { }))
        {
            var pending = meter.Write(output, new byte[128], CancellationToken.None);
            await Task.Delay(600);
            meter.Sample();
            meter.Sample();
            var partial = Summary(tv.Snapshot(false));
            output.Continue.SetResult();
            await pending;
            Assert.Contains("от 500 мс) — 1", partial);
            Assert.Contains("не менее", partial);
        }
        Assert.AreEqual(128L, output.Length);
        var lines = tv.Snapshot(false);
        CollectionAssert.AreEqual(lines, pc.Snapshot(false));
        Assert.AreEqual(1, lines.Count(line => line.Contains("\"kind\":\"writeWait\"")));
        var final = Summary(lines);
        Assert.Contains("от 500 мс) — 1", final);
        Assert.DoesNotContain("не менее", final);
    }

    [TestMethod]
    public void OneSlowWriteOnPauseAcrossFiveLegacySamples()
    {
        var text = Summary([
            Transfer(3200, 9, 1200), Transfer(4200, 9, 2200), Transfer(5200, 9, 3200),
            Transfer(6200, 9, 4200), Transfer(7200, 9, 24, 4486)
        ],
            new { ms = 0, kind = "start" },
            new { ms = 950, kind = "play", playing = 0, positionMs = 852824 },
            new { ms = 1500, kind = "sample", paused = 1, loading = 0, bufferMs = 9511 },
            new { ms = 5300, kind = "sample", paused = 1, loading = 0, bufferMs = 9511 },
            new { ms = 5390, kind = "play", playing = 1 },
            new { ms = 5630, kind = "audio", elapsedMs = 17947, seek = 7 });
        Assert.Contains("от 500 мс) — 1", text);
        Assert.Contains("00:00:01  4.486 с · на паузе", text);
        Assert.Contains("9.51 с", text);
        Assert.Contains("Пауза на 4.44 с", text);
        Assert.Contains("запуск звука через 240 мс", text);
        Assert.DoesNotContain("17947", text);
    }

    [TestMethod]
    public void ExactWritesRemainSeparateWithinTheSameTickAndAcrossRequests()
    {
        var text = Summary([
            """{"kind":"transfer","ms":2500,"request":7,"data":{"exactWaits":true,"writingMs":750}}""",
            Transfer(2600, 8, 850),
            """{"kind":"writeWait","ms":2600,"request":7,"data":{"elapsedMs":850,"completed":true}}""",
            """{"kind":"writeWait","ms":3200,"request":7,"data":{"elapsedMs":550,"completed":true}}""",
            """{"kind":"transfer","ms":3500,"request":7,"data":{"exactWaits":true,"writeMaxMs":850}}""",
            Transfer(3600, 8, 1850)
        ], new { kind = "sample", ms = 1450, paused = 0, loading = 1, bufferMs = 110 });
        Assert.Contains("от 500 мс) — 3", text);
        Assert.Contains("0.850 с · ТВ загружал данные", text);
        Assert.Contains("0.550 с", text);
        Assert.Contains("не менее 1.850 с", text);
        Assert.DoesNotContain("на паузе", text);
    }

    [TestMethod]
    public void LegacyAudioSwitchAndHdrRestartAreNotSeeksOrPauses()
    {
        var text = Summary([],
            new { ms = 0, kind = "video", positionMs = 598650 },
            new { ms = 900, kind = "hdr", mode = "DV" },
            new { ms = 1200, kind = "sample", codec = "ac3", playing = 1 },
            new { ms = 1400, kind = "track", type = "HDR", selected = 2 },
            new { ms = 1410, kind = "play", playing = 0 },
            new { ms = 3100, kind = "seek", positionMs = 857139, targetMs = 857129 },
            new { ms = 3800, kind = "hdr", mode = "HDR10" },
            new { ms = 4893, kind = "play", playing = 1 },
            new { ms = 10000, kind = "track", type = "AUDIO", selected = 1 },
            new { ms = 10232, kind = "play", playing = 0 },
            new { ms = 10334, kind = "play", playing = 1 },
            new { ms = 10412, kind = "sample", codec = "vnd.dts.hd" },
            new { ms = 10712, kind = "audio", elapsedMs = 10200, seek = 8 },
            new { ms = 14000, kind = "exit", positionMs = 885692 });
        Assert.Contains("Открытие видео · 00:09:58", text);
        Assert.Contains("Dolby Vision → HDR10 · воспроизведение через 3.49 с", text);
        Assert.Contains("Озвучка №2 · AC-3 → DTS-HD · запуск звука через 712 мс", text);
        Assert.Contains("Выход из плеера · 00:14:45", text);
        Assert.DoesNotContain("10200", text);
        Assert.DoesNotContain("Перемотка", text);
        Assert.DoesNotContain("Пауза", text);
    }

    [TestMethod]
    public void CommandsIncludeShortPausesAndOnlyCombineUnfinishedSeeks()
    {
        var text = Summary([],
            new { ms = 0, kind = "start" },
            new { ms = 100, kind = "seek", type = "seek", positionMs = 10000, targetMs = 20000 },
            new { ms = 300, kind = "seek", type = "seek", positionMs = 20000, targetMs = 30000 },
            new { ms = 650, kind = "play", playing = 1 },
            new { ms = 800, kind = "seek", type = "seek", positionMs = 30000, targetMs = 40000 },
            new { ms = 1700, kind = "play", type = "command", paused = 1, positionMs = 40100 },
            new { ms = 1750, kind = "track", type = "SUBTITLES", selected = 0 },
            new { ms = 1900, kind = "play", type = "command", paused = 0 },
            new { ms = 1940, kind = "audio", type = "unassigned" },
            new { ms = 2199, kind = "audio", type = "resume", elapsedMs = 280 },
            new { ms = 2200, kind = "mark", positionMs = 40500 });
        Assert.Contains("Перемотка ×2 · 00:00:10 → 00:00:30", text);
        Assert.Contains("Перемотка · 00:00:30 → 00:00:40", text);
        Assert.Contains("Пауза на 0.20 с", text);
        Assert.Contains("Субтитры выключены", text);
        Assert.Contains("Продолжение · запуск звука через 280 мс", text);
        Assert.Contains("Отметка зрителя", text);
    }

    [TestMethod]
    public void StuckReadyDuringSeekIsCountedOnceAndRetryIsNotAnotherCommand()
    {
        var text = Summary([],
            new { ms = 0, kind = "video", dv = 7, layer = "MEL" },
            new { ms = 25, kind = "decoder", type = "dvStarted", mode = "DV", decoder = "dv.test", output = "ORIGINAL" },
            new { ms = 90, kind = "seek", type = "seek", seek = 1, positionMs = 80000, targetMs = 90000 },
            new { ms = 810, kind = "stall", type = "seekReady", code = "noAudioEvent", seek = 1,
                positionMs = 91000, bufferMs = 6000, elapsedMs = 500, playing = 1, audioReady = 1, videoReady = 1 },
            new { ms = 2310, kind = "recover", type = "seekReady", seek = 1, positionMs = 91000, targetMs = 90000, elapsedMs = 2000 },
            new { ms = 2410, kind = "audioOutput", type = "ac3Restart", elapsedMs = 100, pending = 0 },
            new { ms = 2810, kind = "audio", type = "recover", seek = 1, elapsedMs = 500 },
            new { ms = 3110, kind = "resumed", type = "recover", seek = 1, positionMs = 90500, elapsedMs = 2800 });
        Assert.Contains("Исходник · Dolby Vision 7 MEL", text);
        Assert.Contains("Декодер Dolby Vision · dv.test · оригинал", text);
        Assert.Contains("Остановок после начала просмотра — 1", text);
        Assert.Contains("позиция стоит в READY уже 500 мс. запас 6000 мс. нет события движения звука", text);
        Assert.Contains("Автоповтор перемотки через 2000 мс без движения · 00:01:31 → 00:01:30 · запуск звука через 500 мс", text);
        Assert.Contains("подтверждено движение через 2800 мс", text);
        Assert.DoesNotContain("×2", text);
    }

    [TestMethod]
    public void FailedRetryAndPauseDoNotClaimMotion()
    {
        var text = Summary([],
            new { ms = 10, kind = "stall", type = "seekAudio", seek = 5, positionMs = 90000, elapsedMs = 510 },
            new { ms = 1510, kind = "recover", positionMs = 90000, targetMs = 90001 },
            new { ms = 3800, kind = "state", type = "seekStalled", positionMs = 90000, bufferMs = 4000 },
            new { ms = 4300, kind = "ready", type = "recover", paused = 1, positionMs = 90000 });
        Assert.Contains("аудио потеряло готовность", text);
        Assert.Contains("После автоповтора позиция стоит", text);
        Assert.Contains("Автоповтор завершён на паузе", text);
        Assert.DoesNotContain("подтверждено движение", text);
    }

    [TestMethod]
    public void FillingRateIsWeightedAndKeepsZeroThroughput()
    {
        var text = Summary([],
            new { ms = 1000, kind = "sample", type = "mixed", elapsedMs = 1000, bytes = 10000000, playing = 1, loading = 1 },
            new { ms = 2000, kind = "sample", type = "filling", elapsedMs = 1000, bytes = 20000000, playing = 1, loading = 1 },
            new { ms = 5000, kind = "sample", type = "filling", elapsedMs = 3000, bytes = 0, playing = 1, loading = 1 },
            new { ms = 6000, kind = "sample", elapsedMs = 1000, bytes = 10000000, paused = 1, loading = 1 },
            new { ms = 7000, kind = "sample", elapsedMs = 1000, bytes = 2000000, playing = 1, loading = 0 });
        Assert.Contains("включая паузы — 48.0 Мбит/с", text);
        Assert.Contains("40.0 Мбит/с за 4.0 с", text);
    }

    [TestMethod]
    public void LegacyFillingRequiresConsecutiveSamplesAndNoInterveningCommand()
    {
        object Sample(int ms) => new { ms, kind = "sample", elapsedMs = 1000, bytes = 10000000, playing = 1, loading = 1 };
        var interrupted = new { ms = 1500, kind = "seek", targetMs = 20000 };
        Assert.Contains("нет полных интервалов", Summary([], Sample(1000), interrupted, Sample(2000)));
        Assert.Contains("80.0 Мбит/с за 1.0 с", Summary([], Sample(1000), interrupted, Sample(2000), Sample(3000)));
    }
}
