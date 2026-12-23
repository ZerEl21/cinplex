using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cinplex.Server.Library;

internal readonly record struct FileStamp(long CreatedUtc, long? Volume, string? FileId, uint Links = 1);

// Один экземпляр на обход. После смены диска под той же буквой формат проверяем заново.
internal sealed class FileIdentity
{
    private readonly Dictionary<string, bool> stableIds = new(StringComparer.OrdinalIgnoreCase);

    internal FileStamp Read(FileSystemInfo item)
    {
        var path = item.FullName;
        var created = item.CreationTimeUtc.Ticks;
        var root = Path.GetPathRoot(path)!;
        if (!stableIds.TryGetValue(root, out var stable))
        {
            try
            {
                stable = new DriveInfo(root).DriveFormat is "NTFS" or "ReFS";
                stableIds[root] = stable;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                stable = false;
            }
        }

        // Нулевой доступ к данным, в том числе для занятого MKV. Не следуем за ссылкой,
        // не запрашиваем чтение потока, не ждём снятия блокировки и не делаем повторов.
        using var handle = CreateFileW(@"\\?\" + path, 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return new(created, null, null);

        if (!GetFileInformationByHandleEx(handle, FileIdInfo, out var id, Marshal.SizeOf<IdInfo>()))
            return new(created, info.Volume, null);

        // Не связываем имя из перечисления с ID подменённого между вызовами файла.
        var sameCreation = info.Created > 0 && created - DateTime.FromFileTimeUtc(0).Ticks == info.Created;
        var fileId = stable && sameCreation ? id.FileId : null;
        return new(created, id.Volume, fileId, info.Links);
    }

    // Проверяем тот дескриптор, из которого пойдут байты. Повторное открытие
    // по имени после проверки могло бы вернуть уже другой файл.
    internal static FileStream? OpenOriginal(string path, FileStamp expected, long size, long modified,
        out bool current, bool shareWrite = false)
    {
        current = false;
        var name = @"\\?\" + path;
        var share = shareWrite ? FileShare.ReadWrite : FileShare.Read;
        var handle = CreateFileW(name, GenericRead, share | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, OpenReparsePoint | Overlapped, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                info.Created != expected.CreatedUtc - FileTimeEpoch ||
                !GetFileInformationByHandleEx(handle, FileIdInfo, out var id, Marshal.SizeOf<IdInfo>()) ||
                expected.FileId is null || id.Volume != expected.Volume || id.FileId != expected.FileId)
                return null;

            var length = (long)info.SizeHigh << 32 | info.SizeLow;
            current = length == size && info.Modified == modified - FileTimeEpoch;
            if (length < size || !shareWrite && !current)
                return null;

            // OPEN_REPARSE_POINT относится только к последнему компоненту.
            // Сверяем также конечный путь на случай подмены родителя после проверки.
            var actual = new char[name.Length + 1];
            if (GetFinalPathNameByHandleW(handle, actual, (uint)actual.Length, 0) != name.Length ||
                !actual.AsSpan(0, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase))
                return null;

            var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: true);
            handle = null; // Дескриптор теперь принадлежит потоку.
            return stream;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private static readonly long FileTimeEpoch = DateTime.FromFileTimeUtc(0).Ticks;
    private const uint GenericRead = 0x80000000;
    private const uint Overlapped = 0x40000000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileIdInfo = 18;

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo
    {
        public long Volume;
        public ulong Low, High;
        public readonly string? FileId => High == 0 && Low == 0 ? null : $"{High:X16}{Low:X16}";
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct HandleInfo
    {
        public FileAttributes Attributes;
        public long Created, Accessed, Modified;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out IdInfo info, int size);
}
