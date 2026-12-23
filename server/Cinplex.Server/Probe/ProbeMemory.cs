using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cinplex.Server.Probe;

// max_alloc ограничивает один блок. Демультиплексор может держать в памяти
// сразу несколько вложений, поэтому отдельно ограничиваем весь процесс.
internal static class ProbeMemory
{
    internal static SafeFileHandle? Limit(Process process)
    {
        const uint limitProcessMemory = 0x100;
        const int extendedLimitInformation = 9;
        var job = CreateJobObjectW(IntPtr.Zero, null);
        var limits = new ExtendedLimits { Flags = limitProcessMemory, ProcessMemory = 512 * 1024 * 1024 };
        if (!job.IsInvalid && SetInformationJobObject(job, extendedLimitInformation, in limits,
            Marshal.SizeOf<ExtendedLimits>()) && AssignProcessToJobObject(job, process.SafeHandle))
            return job;

        job.Dispose();
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, in ExtendedLimits limits, int length);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
