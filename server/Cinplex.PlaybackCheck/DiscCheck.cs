using Cinplex.Server.Tests;

namespace Cinplex.PlaybackCheck;

internal static class DiscCheck
{
    internal static async Task Create(DirectoryInfo work, DirectoryInfo source, bool emulator)
    {
        const uint tick = 45_000;
        const uint start = 600 * tick;
        // Ускоренный тест контракта читает только заголовки и диапазоны.
        // На эмуляторе вся шкала заполнена настоящими пакетами.
        var duration = emulator ? 1802 : 4;
        var folder = work.CreateSubdirectory("Диски");
        var whole = new TestDisc(Path.Combine(folder.FullName, "Полёт (2026)"));
        var path = Path.Combine(whole.Streams, "00002.m2ts");
        var ts = Path.Combine(folder.FullName, "Контроль.ts");
        await Tools.Ffmpeg("-f", "lavfi", "-i", $"testsrc=s=320x180:r=8:d={duration}",
            "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=16000:duration={duration}",
            "-f", "lavfi", "-i", $"sine=frequency=660:sample_rate=16000:duration={duration}",
            "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-threads", "3",
            "-pix_fmt", "yuv420p", "-g", "8", "-bf", "0", "-c:a", "aac", "-b:a", "24k",
            "-metadata:s:a:0", "language=rus", "-metadata:s:a:1", "language=eng",
            "-muxdelay", "0", "-output_ts_offset", "600", "-streamid", "0:4113", ts);
        // AAC для декодера эмулятора. Те же пакеты TS с 4-байтовым префиксом.
        var keys = new List<(uint Time, uint Packet)>();
        uint packets = 0;
        using (var input = File.OpenRead(ts))
        using (var output = File.Create(path))
        {
            var packet = new byte[192];
            while (input.Position < input.Length)
            {
                input.ReadExactly(packet, 4, 188);
                // Первый пакет PES ключевого кадра. Заданы ровно один GOP в секунду и PID 0x1011.
                if ((packet[5] & 0x5f) == 0x50 && packet[6] == 0x11 &&
                    (packet[7] & 32) != 0 && packet[8] > 0 && (packet[9] & 64) != 0)
                    keys.Add((start + (uint)keys.Count * tick, packets));
                output.Write(packet);
                packets++;
            }
        }
        if (keys.Count != duration)
            throw new InvalidDataException("Неверное число точек входа у тестового M2TS.");
        var index = TestDisc.IndexedClip(start, start + 1802 * tick, packets, keys.ToArray());
        File.WriteAllBytes(Path.Combine(whole.Info, "00002.clpi"), index);
        whole.Write("00000", ("00002", start, start + 1802 * tick));
        File.Copy(path, Path.Combine(folder.FullName, "Пакеты.m2ts"));

        var montage = new TestDisc(Path.Combine(folder.FullName, "Монтаж (2025)"));
        File.Copy(path, Path.Combine(montage.Streams, "00091.m2ts"));
        File.Copy(path, Path.Combine(montage.Streams, "00010.m2ts"));
        File.WriteAllBytes(Path.Combine(montage.Info, "00091.clpi"), index);
        montage.ClipInfo("00010", start, start + 1802 * tick);
        montage.Write("00801", ("00091", start, start + 12 * tick),
            ("00010", start + 40 * tick, start + 60 * tick),
            ("00091", start + 20 * tick, start + 1802 * tick));
        if (emulator)
        {
            var ac3 = Path.Combine(folder.FullName, "AC3.m2ts");
            await Tools.Ffmpeg("-i", ts, "-t", "20", "-map", "0:v", "-map", "0:a:0",
                "-c:v", "copy", "-c:a", "ac3", "-ar", "48000", "-mpegts_m2ts_mode", "1", ac3);
            await Tools.Ffmpeg("-i", ac3, "-map", "0:v", "-map", "0:a", "-c", "copy",
                Path.Combine(folder.FullName, "AC3.mkv"));
            await Tools.Ffmpeg("-i", ac3, "-map", "0:v", "-map", "0:a", "-c:v", "libx265",
                "-pix_fmt", "yuv420p10le", "-x265-params", "pools=2", "-c:a", "copy", "-mpegts_m2ts_mode", "1",
                Path.Combine(folder.FullName, "HEVC.m2ts"));
        }
        Directory.Move(folder.FullName, Path.Combine(source.FullName, folder.Name));
    }
}
