using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenSmash.Core;

/// <summary>Everything a process starts on Windows, ended together. Kill(entireProcessTree) goes from parent to child, so it misses what
/// a process that has already ended had started: a stopped build went on compiling for two minutes. A job object holds them all.
/// It only acts when asked to: what is still running when the launcher closes goes on, as before.</summary>
sealed class WholeJob : IDisposable
{
    readonly object _gate = new();
    IntPtr _handle;
    WholeJob(IntPtr handle) => _handle = handle;

    /// <summary>null off Windows, or where Windows refuses: the process tree is then all there is to go by</summary>
    /// <param name="endsWithUs">...and Windows ends them when this launcher goes, however it goes</param>
    public static WholeJob? Of(Process process, bool endsWithUs = false)
    {
        if (!OperatingSystem.IsWindows()) return null;
        IntPtr handle = CreateJobObjectW(IntPtr.Zero, null); if (handle == IntPtr.Zero) return null;
        if (endsWithUs)
        {   // (JOBOBJECT_EXTENDED_LIMIT_INFORMATION: its flags, 16 bytes in; 0x2000 is KILL_ON_JOB_CLOSE)
            var limits = new byte[IntPtr.Size == 8 ? 144 : 112]; BitConverter.GetBytes(0x2000).CopyTo(limits, 16);
            SetInformationJobObject(handle, 9, limits, limits.Length);
        }
        try { if (AssignProcessToJobObject(handle, process.Handle)) return new(handle); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }   // (it has ended already)
        CloseHandle(handle); return null;
    }
    public void End() { lock (_gate) if (_handle != IntPtr.Zero) TerminateJobObject(_handle, 1); }
    public void Dispose() { lock (_gate) { if (_handle != IntPtr.Zero) CloseHandle(_handle); _handle = IntPtr.Zero; } }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObjectW(IntPtr security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] static extern bool SetInformationJobObject(IntPtr job, int kind, byte[] limits, int size);
    [DllImport("kernel32.dll")][return: MarshalAs(UnmanagedType.Bool)] static extern bool CloseHandle(IntPtr handle);
}
