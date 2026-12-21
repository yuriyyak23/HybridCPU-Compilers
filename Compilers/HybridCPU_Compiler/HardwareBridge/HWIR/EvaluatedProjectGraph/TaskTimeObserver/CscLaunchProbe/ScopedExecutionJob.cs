using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace HardwareBridge.CscLaunchProbe;

internal sealed partial class ScopedExecutionHost
{
    private string JobBinding(byte[] reservation, int parent, long parentCreated) =>
        Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = "hardwarebridge/hc-job/v1", issuedPin, governancePin, compilerWitnessKey,
            workerBinding = WorkerBinding(reservation), parent, parentCreated
        }, Wire));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenJobObjectW(uint access, bool inherit, string name);

    [DllImport("kernel32.dll", EntryPoint = "IsProcessInJob", SetLastError = true)]
    private static extern bool InCompilerJob(SafeProcessHandle child, SafeFileHandle job, out bool member);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint Faults, Total, Active, Terminated;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    private static extern bool ReadLimits(SafeFileHandle job, int kind, out JobLimits limits, int length, out int used);
    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    private static extern bool ReadAccounting(SafeFileHandle job, int kind, out JobAccounting info, int length, out int used);

    // Never retain an extra job handle while the child runs. KILL_ON_JOB_CLOSE
    // must continue to apply if the worker exits immediately after key delivery.
    private static void RequireCompilerJob(string binding, Sample sample)
    {
        const uint queryJob = 0x0004;
        using var job = OpenJobObjectW(queryJob, false, @"Global\CircuitWeave.HC." + binding);
        using var child = OpenProcess(0x101000, false, sample.ChildPid);
        int limitSize = Marshal.SizeOf<JobLimits>(), accountSize = Marshal.SizeOf<JobAccounting>();
        if (job.IsInvalid || child.IsInvalid ||
            !GetProcessTimes(child, out long created, out _, out _, out _) || created != sample.ChildCreated ||
            !InCompilerJob(child, job, out bool member) || !member ||
            !ReadLimits(job, 9, out var limits, limitSize, out int limitBytes) || limitBytes != limitSize ||
            limits.Flags != 0x2208 || limits.ActiveProcesses != 32 ||
            limits.JobMemory != (nuint)(Environment.Is64BitProcess ? 4L << 30 : 2L << 30) ||
            !ReadAccounting(job, 1, out var info, accountSize, out int accountBytes) || accountBytes != accountSize ||
            info.Total != 1 || info.Active != 1 || info.Terminated != 0 || WaitForSingleObject(child, 0) != 258)
            throw Denied("Unverified compiler job identity, containment limits or process accounting.");
    }
}
