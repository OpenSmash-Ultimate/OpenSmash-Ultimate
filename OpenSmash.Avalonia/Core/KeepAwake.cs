using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenSmash.Core;

/// <summary>The PC does not go to sleep by itself while the game is built or its shaders are made: that takes up to hours, mostly
/// with nobody at the PC. The screen may still turn off. Ends with Dispose, and with the launcher. Windows ties it to the thread
/// that asked, so both ends belong on the window's thread. Several may be held at once: the PC may sleep when the last one has ended. Where the
/// system has no such means, nothing happens.</summary>
public sealed class KeepAwake : IDisposable
{
    const uint Continuous = 0x80000000, SystemRequired = 0x00000001;   // (ES_CONTINUOUS, ES_SYSTEM_REQUIRED)
    readonly Process? _holder;
    Shared? _shared;

    /// <summary>for a system that keeps one state for the launcher and not one for each who asks (Windows): told with the first
    /// that begins and with the last that ends</summary>
    internal sealed class Shared(Action<bool> tell)
    {
        int _held;
        public void Begin() { lock (this) if (_held++ == 0) tell(true); }
        public void End() { lock (this) if (--_held == 0) tell(false); }
    }
    static readonly Shared Windows = new(awake => SetThreadExecutionState(awake ? Continuous | SystemRequired : Continuous));

    internal KeepAwake(Shared shared) { _shared = shared; shared.Begin(); }

    public KeepAwake()
    {
        if (OperatingSystem.IsWindows()) { _shared = Windows; Windows.Begin(); return; }
        // (each holds the system awake for as long as the launcher's process lives)
        string id = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _holder = OperatingSystem.IsMacOS() ? Start("caffeinate", "-i", "-w", id)
            : Start("systemd-inhibit", "--what=idle:sleep", "--who=OpenSmash", "--why=Building the game", "tail", "--pid=" + id, "-f", "/dev/null");
    }

    static Process? Start(string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        try { return Process.Start(info); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { Trace.WriteLine(e); return null; }   // (not on this system)
    }

    public void Dispose()
    {
        _shared?.End(); _shared = null;
        if (_holder == null) return;
        try { if (!_holder.HasExited) _holder.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { Trace.WriteLine(e); }
        _holder.Dispose();
    }

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
}
