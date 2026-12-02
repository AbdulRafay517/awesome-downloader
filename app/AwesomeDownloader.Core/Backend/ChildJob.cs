using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AwesomeDownloader.Core.Backend;

// A kill-on-close Windows job: when its handle closes (this process exits or crashes), every process in it dies,
// so yt-dlp/ffmpeg never outlive the app. Grandchildren join automatically if spawned after Assign.
// ponytail: assigned right after Process.Start, so a child that spawns before that escapes; yt-dlp's PyInstaller
// bootloader unpacks first, so in practice it is assigned in time. CREATE_SUSPENDED would close the gap.
internal sealed class ChildJob : IDisposable
{
    public static readonly ChildJob Shared = new();

    private readonly nint _handle;

    public ChildJob()
    {
        _handle = CreateJobObject(0, null);
        if (_handle == 0) return;
        var info = new ExtendedLimitInformation { BasicLimitInformation = new BasicLimitInformation { LimitFlags = KillOnJobClose } };
        if (!SetInformationJobObject(_handle, ExtendedLimitInformationClass, ref info, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            CloseHandle(_handle);
            _handle = 0;
        }
    }

    // Best-effort: the process may already have exited, and a failure only loses the cleanup.
    public void Assign(Process process)
    {
        if (_handle == 0) return;
        try { AssignProcessToJobObject(_handle, process.Handle); }
        catch (InvalidOperationException) { /* Already exited. */ }
    }

    public void Dispose()
    {
        if (_handle != 0) CloseHandle(_handle);
    }

    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(nint job, int infoClass, ref ExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
