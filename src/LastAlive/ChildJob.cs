using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LastAlive;

/// <summary>Ties ffmpeg to Last Alive's lifetime so a crash can never leave a recorder running and filling the disk.</summary>
static class ChildJob
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObjectW(IntPtr attrs, string? name);
    [DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll")]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    struct BASIC_LIMITS
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS { public ulong a, b, c, d, e, f; }

    [StructLayout(LayoutKind.Sequential)]
    struct EXTENDED_LIMITS
    {
        public BASIC_LIMITS Basic;
        public IO_COUNTERS Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    static readonly IntPtr Job = Create();

    static IntPtr Create()
    {
        try
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return job;
            var info = new EXTENDED_LIMITS();
            info.Basic.LimitFlags = 0x2000; // kill on job close
            int size = Marshal.SizeOf<EXTENDED_LIMITS>();
            var mem = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, mem, false);
                SetInformationJobObject(job, 9 /* extended limit information */, mem, (uint)size);
            }
            finally { Marshal.FreeHGlobal(mem); }
            return job;
        }
        catch { return IntPtr.Zero; }
    }

    public static void Adopt(Process p)
    {
        try { if (Job != IntPtr.Zero) AssignProcessToJobObject(Job, p.Handle); } catch { }
    }
}
