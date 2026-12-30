using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Cinplex.Server.Probe;
using Cinplex.Server.Sources;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Cinplex.Server.Metadata;

internal sealed record ArtworkImage(string Key, string Mime, int Width, int Height, int Size);

internal sealed class ArtworkCache(string dataDirectory)
{
    // У заглушки Кинопоиска со знаком «К» полноценные размеры и контраст.
    // Сверяем содержимое, поскольку по тому же адресу может появиться настоящий фон.
    internal const string KinopoiskBackdropPlaceholder = "556FE656E0F8B8AE58C9535E40969F9ECD959CEB995971334898FD77145C3A57";

    private int pruneRequested;
    internal void RequestPrune() => Interlocked.Exchange(ref pruneRequested, 1);
    internal bool TakePruneRequest() => Interlocked.Exchange(ref pruneRequested, 0) != 0;

    internal string DirectoryPath { get; } = Path.Combine(dataDirectory, "cache", "artwork");
    internal static bool ValidKey(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigitUpper);

    internal static ArtworkImage? Inspect(ArtworkCandidate candidate, string? mime, byte[] bytes,
        Action? tooLarge = null)
    {
        if (bytes.Length > PosterExtractor.MaxBytes)
        {
            tooLarge?.Invoke();
            return null;
        }
        if (bytes.Length < 24)
            return null;
        var png = bytes[0] == 0x89;
        if (mime != (png ? "image/png" : "image/jpeg") || !png && candidate.Role == ArtworkRole.Logo)
            return null;
        // Текстовые блоки не нужны декодеру. Не разжимаем их и не меняем
        // оригинальные байты. Фильтр вложений остаётся прежним.
        var input = png ? WithoutText(bytes) : bytes;
        if (input == null || !PosterExtractor.Dimensions(input, out var w, out var h))
            return null;
        if (ArtworkCandidate.TooLarge(w, h))
        {
            tooLarge?.Invoke();
            return null;
        }
        if (candidate.Score(w, h) <= 0)
            return null;
        var key = Convert.ToHexString(SHA256.HashData(bytes));
        if (candidate.Role == ArtworkRole.Backdrop && key == KinopoiskBackdropPlaceholder)
            return null;
        try
        {
            using var stream = new MemoryStream(input, writable: false);
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            if (image is not Bitmap bitmap || image.Width != w || image.Height != h ||
                image.RawFormat.Guid != (png ? ImageFormat.Png : ImageFormat.Jpeg).Guid ||
                !Visible(bitmap, candidate.Role == ArtworkRole.Logo))
                return null;
            return new(key, mime, w, h, bytes.Length);
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or OutOfMemoryException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static byte[]? WithoutText(byte[] data)
    {
        if (!data.AsSpan(1).StartsWith("PNG\r\n\x1a\n"u8))
            return null;
        using var output = new MemoryStream();
        output.Write(data, 0, 8);
        for (int i = 8; i <= data.Length - 12;)
        {
            var size = ReadInt32BigEndian(data.AsSpan(i));
            if (size < 0 || size > data.Length - i - 12)
                return null;
            var type = data.AsSpan(i + 4, 4);
            if (type.SequenceEqual("iTXt"u8) || type.SequenceEqual("tEXt"u8))
            {
                if (size > 65536 || i == 8)
                    return null;
                if (type.SequenceEqual("iTXt"u8))
                {
                    var end = data.AsSpan(i + 8, size).IndexOf((byte)0);
                    if (end is < 1 or > 79 || end + 5 > size || data[i + 9 + end] != 0)
                        return null;
                }
            }
            else
                output.Write(data, i, 12 + size);
            i += 12 + size;
            if (type.SequenceEqual("IEND"u8))
                return i == data.Length ? output.ToArray() : null;
        }
        return null;
    }

    private static bool Visible(Bitmap image, bool logo)
    {
        // Читаем пиксели после полного декодирования, а не только флаг альфы в PNG.
        var area = new Rectangle(0, 0, image.Width, image.Height);
        var data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var pixels = new int[area.Width];
            int total = 0, opaque = 0, clear = 0, min = 765, max = 0;
            for (int y = 0; y < area.Height; y += Math.Max(1, area.Height / 160))
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, pixels, 0, area.Width);
                for (int x = 0; x < area.Width; x += Math.Max(1, area.Width / 240))
                {
                    total++;
                    var p = pixels[x];
                    if (p >>> 24 < 16)
                        clear++;
                    if (p >>> 24 < 128)
                        continue;
                    opaque++;
                    var light = (p & 255) + (p >> 8 & 255) + (p >> 16 & 255);
                    min = Math.Min(light, min);
                    max = Math.Max(light, max);
                }
            }
            return logo ? clear * 20 >= total && opaque * 100 >= total :
                opaque * 2 >= total && max - min >= 24;
        }
        finally { image.UnlockBits(data); }
    }

    internal byte[]? Read(string key)
    {
        if (!ValidKey(key) || !MediaFolder.CanUse(DirectoryPath))
            return null;
        try
        {
            var path = Path.Combine(DirectoryPath, key);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > PosterExtractor.MaxBytes)
                return null;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return Convert.ToHexString(SHA256.HashData(bytes)) == key ? bytes : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal bool Write(ArtworkImage image, byte[] bytes)
    {
        if (!ValidKey(image.Key))
            return false;
        var temporary = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DirectoryPath)!);
            if (!MediaFolder.CanUse(Path.GetDirectoryName(DirectoryPath)!))
                return false;
            Directory.CreateDirectory(DirectoryPath);
            if (!MediaFolder.CanUse(DirectoryPath))
                return false;
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, Path.Combine(DirectoryPath, image.Key), overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return false;
        }
    }

    // Удаление не должно попасть между записью файла победителя и публикацией в SQLite.
    internal readonly object Publication = new();
    internal void Prune(FolderStore folders)
    {
        lock (Publication)
            PruneUnused(folders);
    }

    private void PruneUnused(FolderStore folders)
    {
        var keep = new HashSet<string>();
        using (var db = folders.Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT file_key FROM artwork_files UNION SELECT file_key FROM artwork_picks";
            using var rows = command.ExecuteReader();
            while (rows.Read())
                keep.Add(rows.GetString(0));
        }
        foreach (var key in keep)
            if (ValidKey(key) && !File.Exists(Path.Combine(DirectoryPath, key)))
                Invalidate(folders, key);
        if (!MediaFolder.CanUse(DirectoryPath))
            return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(DirectoryPath))
            {
                var name = Path.GetFileName(path);
                if (ValidKey(name) && !keep.Contains(name) ||
                    Path.GetExtension(name) == ".tmp" && Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _))
                    TryDelete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static void Invalidate(FolderStore folders, string key)
    {
        using var db = folders.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE artwork_jobs SET next_utc = 0, revision = revision + 1
            WHERE (title_id, season) IN (SELECT title_id, season FROM artwork_files WHERE file_key = $key);
            DELETE FROM artwork_files WHERE file_key = $key;
            DELETE FROM artwork_picks WHERE file_key = $key;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
        transaction.Commit();
        folders.NotifyCatalog();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
