using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace OpenSmash;

/// <summary>
/// Who had the front while a game ran. As the game's window closes, Windows gives the front to whatever lay under it; that window
/// must not keep the launcher from coming back over it. One the player went to is left where it is.
/// </summary>
sealed class FrontWatch(Func<IntPtr, bool> shown)
{
    IntPtr _last; bool _chosen;

    /// <summary>the window in front now; true: the player went to it from another one that is still there</summary>
    public bool Look(IntPtr front)
    {
        if (front == IntPtr.Zero || front == _last) return _chosen;
        _chosen = _last != IntPtr.Zero && shown(_last); _last = front;
        return _chosen;
    }
}

public sealed partial class MainWindow
{
    FrontWatch? _front; DispatcherTimer? _frontTimer;

    void WatchFront()
    {
        if (!OperatingSystem.IsWindows() || _frontTimer != null) return;
        _front = new FrontWatch(IsWindowVisible);
        _frontTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => { if (_closed) _frontTimer?.Stop(); else _front?.Look(GetForegroundWindow()); });
        _frontTimer.Start(); _front.Look(GetForegroundWindow());
    }

    /// <summary>the game is over: may the launcher take the front? (before it is shown again)</summary>
    bool FrontIsFree()
    {
        bool free = _front != null && !_front.Look(GetForegroundWindow());
        _frontTimer?.Stop(); _frontTimer = null; _front = null;
        return free;
    }

    // Windows lets only the program with the last input come to the front. After a game that was not the launcher, which then came
    // back behind another window; an input of no movement counts as one.
    void ComeToFront(bool take)
    {
        if (take && OperatingSystem.IsWindows()) { var nothing = new InputEvent(); SendInput(1, ref nothing, Marshal.SizeOf<InputEvent>()); }
        Activate();
    }

    [StructLayout(LayoutKind.Sequential)] struct InputEvent { public uint Type; public MouseEvent Mouse; }   // (type 0: the mouse)
    [StructLayout(LayoutKind.Sequential)] struct MouseEvent { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [DllImport("user32.dll", ExactSpelling = true)] static extern uint SendInput(uint count, ref InputEvent input, int size);
    [DllImport("user32.dll", ExactSpelling = true)] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool IsWindowVisible(IntPtr window);
}
