using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClipDeck.Core;

/// <summary>
/// A Windows job object configured to kill its members when the job handle closes.
///
/// ClipDeck spawns a long-lived ffmpeg that writes segments continuously. If ClipDeck is
/// killed outright — Task Manager, a crash, an abrupt sign-out — its graceful teardown never
/// runs and ffmpeg is left orphaned, quietly filling the drive forever. Putting ffmpeg in
/// this job makes the operating system clean it up no matter how ClipDeck dies.
/// </summary>
public sealed class ProcessJob : IDisposable
{
    private const int ExtendedLimitInfoClass = 9;
    private const uint LimitKillOnJobClose = 0x00002000;

    private IntPtr _handle;
    private bool _disposed;

    /// <summary>
    /// The job every ffmpeg ClipDeck launches belongs to — capture, saves and exports
    /// alike. A save that outlives a crashed ClipDeck would keep writing a file nothing
    /// is tracking.
    /// </summary>
    public static ProcessJob Shared { get; } = new();

    public ProcessJob()
    {
        _handle = CreateJobObject(IntPtr.Zero, null);
        if (_handle == IntPtr.Zero)
        {
            Log.Warn($"Could not create a job object (win32 {Marshal.GetLastWin32Error()}); " +
                     "a crash could leave ffmpeg running.");
            return;
        }

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = LimitKillOnJobClose,
            },
        };

        int length = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        IntPtr ptr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(_handle, ExtendedLimitInfoClass, ptr, (uint)length))
            {
                Log.Warn($"Could not configure the job object (win32 {Marshal.GetLastWin32Error()}).");
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public bool IsValid => _handle != IntPtr.Zero;

    public void Assign(Process process)
    {
        if (!IsValid) return;
        try
        {
            if (!AssignProcessToJobObject(_handle, process.Handle))
                Log.Warn($"Could not assign ffmpeg to the job object (win32 {Marshal.GetLastWin32Error()}).");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not assign ffmpeg to the job object: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);   // closing the last handle kills everything inside
            _handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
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
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass,
                                                       IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
