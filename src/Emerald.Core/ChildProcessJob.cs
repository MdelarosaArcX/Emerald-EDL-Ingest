using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Emerald.Core;

/// <summary>
/// Ties a child process's life to Emerald's: put in a Windows job object that kills everything in
/// it when the last handle to it closes - which is when Emerald's process ends, however it ends,
/// a crash or End Task included.
///
/// <b>Why.</b> A long-running ffmpeg - the IP stream's encoder, an IP input reader - waits on pipes
/// to Emerald. When Emerald went away without stopping it, it did not always notice: an encoder
/// was found still running, holding its MediaMTX path, after the application had closed.
/// </summary>
public static class ChildProcessJob
{
    private static readonly IntPtr Job = Create();

    /// <summary>Puts <paramref name="process"/> in the job. Never throws: without it the process simply outlives a crash, as before.</summary>
    public static void Adopt(Process process)
    {
        if (Job == IntPtr.Zero) return;

        try { AssignProcessToJobObject(Job, process.Handle); }
        catch { /* already exited, or not allowed: nothing to tie */ }
    }

    private static IntPtr Create()
    {
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE },
            };

            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr block = Marshal.AllocHGlobal(size);

            try
            {
                Marshal.StructureToPtr(info, block, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, block, (uint)size)) return IntPtr.Zero;
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }

            // Held for the life of the process, on purpose: closing it is what kills the children.
            return job;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
