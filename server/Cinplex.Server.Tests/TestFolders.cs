using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cinplex.Server.Tests;

internal sealed class TestFolders : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Cinplex-");

    public string Data => Path.Combine(root.FullName, "data");
    public string Create(string name) => root.CreateSubdirectory(name).FullName;

    [DllImport("kernel32.dll")]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    internal static void SetSparseLength(FileStream stream, long length)
    {
        const uint setSparse = 0x900C4;
        Assert.IsTrue(DeviceIoControl(stream.SafeFileHandle, setSparse, IntPtr.Zero, 0,
            IntPtr.Zero, 0, out _, IntPtr.Zero));
        stream.SetLength(length);
    }

    public void Dispose() => root.Delete(recursive: true);
}
