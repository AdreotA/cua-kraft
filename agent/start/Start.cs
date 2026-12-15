using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Kraft;

/// Starter for the elevated agent (scheduled task <instance>-agent), replaces start-agent.vbs (VBScript is being
/// removed from Windows). Compiled ahead of time (NativeAOT): no .NET runtime is loaded, so the variables it strips
/// cannot act on the starter itself. Removes runtime variables a non-elevated process could use via HKCU\Environment
/// to load code into the agent's .NET runtime, then starts kraftw.exe serve without a window and waits for it.
/// kraftw runs in a job object that ends it when the starter ends: Stop-ScheduledTask (and the task's time limit) stop
/// only the starter, kraftw used to keep running (13.12.2026). Programs kraftw starts (launch) leave the job silently
/// and keep running.
static class Start
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr attr, string name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref ExtLimit info, int size);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    struct ExtLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    /// Job that kills its processes when its last handle closes (the starter ends); children break away silently.
    static IntPtr KillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new ExtLimit { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ | 0x1000 /* SILENT_BREAKAWAY_OK */ };
        return SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ref info, Marshal.SizeOf<ExtLimit>()) ? job : IntPtr.Zero;
    }

    static int Main()
    {
        var dir = AppContext.BaseDirectory;
        var psi = new ProcessStartInfo(Path.Combine(dir, "kraftw.exe"))
        {
            UseShellExecute = false,
            // working directory NOT bin: programs started by launch inherit it and would otherwise block updating bin
            WorkingDirectory = Environment.SystemDirectory,
        };
        psi.ArgumentList.Add("serve");
        foreach (var name in psi.Environment.Keys.Where(Decide.StripRuntimeVar).ToList()) psi.Environment.Remove(name);
        psi.Environment["DOTNET_EnableDiagnostics"] = "0";
        var job = KillOnCloseJob();
        using var p = Process.Start(psi);
        if (p == null) return 1;
        // without the job kraftw still runs, only Stop-ScheduledTask does not end it (as before)
        if (job != IntPtr.Zero) AssignProcessToJobObject(job, p.Handle);
        p.WaitForExit();
        return p.ExitCode;
    }
}
