using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenSmash.Core;

// A game whose window closed and which runs on unseen: nothing of it is on the screen, and nothing else can be started. Told only
// where it is certain: this launcher saw a window of the game, and since then there is none, not a minimized one either, nor one on
// another desktop. Windows: by the window's class and process. Linux: by the process that a window names (_NET_WM_PID), asked of the
// X server; a game that draws straight to Wayland shows its window to nobody, so nothing is ever told of it. macOS: the game is not
// this launcher's own process (`open` starts it), and is not looked at.
public static partial class GameLaunch
{
    /// <param name="gone">told with every look once it has been unseen for long enough; what it is given ends the game</param>
    /// <param name="back">a window is there again after all</param>
    public sealed class Unseen(Action<Action> gone, Action back)
    {
        /// <summary>a look costs a moment only, but it wakes the processor under a game</summary>
        internal static TimeSpan Every = TimeSpan.FromSeconds(5);
        // (counted in looks, not by a clock: a PC that slept in between has not waited. From the first of seven to the last: 30 seconds)
        internal const int Looks = 7;
        // (its window closed, the game writes the shaders it made: up to a minute and a half on a slow drive, runtime/gpu_vk.c. Ended in
        // that time they would be lost)
        internal const int Saves = 19;
        internal void Gone(Action end) => gone(end);
        internal void Back() => back();
    }

    static async Task WatchUnseen(Child child, LogWatch log, Unseen unseen)
    {
        int owner = 0, missed = 0, saves = 0; var over = child.Exited();
        while (await Task.WhenAny(over, Task.Delay(Unseen.Every)) != over)
        {
            int now = await Task.Run(() => WindowOwner(child.Id));
            if (child.HasExited) break;
            if (now > 0) { if (missed >= Unseen.Looks) unseen.Back(); (owner, missed) = (now, 0); continue; }
            if (now < 0 || owner == 0) { missed = 0; continue; }   // (cannot be told, or none was seen yet)
            log.Read();
            // (it starts itself again from its settings: a new start, with its own time without a window. On Windows as another process, which is looked for once this one is over)
            if (log.Restarted) { owner = missed = 0; if (!OperatingSystem.IsWindows()) log.Restarted = false; continue; }
            if (!Within(owner, child.Id)) { missed = 0; continue; }   // (the game is over, and only its script is not)
            if (log.Saving && ++saves <= Unseen.Saves) continue;
            if (++missed >= Unseen.Looks) { int game = owner; unseen.Gone(() => End(game, child.Id, over)); }
        }
        await over;
    }

    /// <summary>the game alone, not what it opened (a browser, a folder). Its script (Linux) ends with it; where something that the game
    /// opened holds the script's log open, the script is ended too, or it would wait for that</summary>
    static void End(int game, int started, Task over)
    {
        Kill(game, started);
        if (game != started && !over.Wait(TimeSpan.FromSeconds(2)) && !Within(game, started)) Kill(started, started);
    }
    static void Kill(int game, int started)
    {
        // (a number that is another program's by now does not come from what this launcher started; on Windows it is not given away while the launcher holds the process)
        try { using var process = Process.GetProcessById(game); if (Within(game, started)) process.Kill(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { }
    }

    /// <summary>the process of the game's window, whatever state that is in; 0: it has none; -1: it cannot be told</summary>
    static int WindowOwner(int started) => OperatingSystem.IsWindows() ? HasAnyWindow(started) ? started : 0 : OperatingSystem.IsLinux() ? X11Owner(started) : -1;

    /// <summary>the process is what this launcher started, or comes from it</summary>
    static bool Within(int process, int started)
    {
        for (int i = 0; process > 1 && i < 64; i++)
        {
            if (process == started) return true;
            if (!OperatingSystem.IsLinux()) return false;
            try
            {   // ("pid (name) state parent ...", and the name can hold anything)
                string stat = File.ReadAllText($"/proc/{process}/stat"); string[] rest = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                if (rest[0] is "Z" or "X") return false;   // (over, and not collected yet)
                process = int.Parse(rest[1]);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException) { return false; }
        }
        return false;
    }

    // ---- X11: a connection of its own for each look, so that nothing is shared with the launcher's

    static readonly object _x11 = new(); static IntPtr _x11Display, _x11Before; static XErrorHandler? _x11Handler;

    static int X11Owner(int started)
    {
        lock (_x11)
        {
            IntPtr display = IntPtr.Zero;
            try
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) || (display = XOpenDisplay(null)) == IntPtr.Zero) return -1;
                _x11Display = display;
                // (a window can go between two questions about it, and Xlib ends the program for an error that nobody takes. Those of
                // other connections go to who took them before)
                if (_x11Handler == null)
                {
                    _x11Handler = (of, error) => of == _x11Display || _x11Before == IntPtr.Zero ? 0 : Marshal.GetDelegateForFunctionPointer<XErrorHandler>(_x11Before)(of, error);
                    _x11Before = XSetErrorHandler(_x11Handler);
                }
                IntPtr pid = XInternAtom(display, "_NET_WM_PID", false), list = XInternAtom(display, "_NET_CLIENT_LIST", false), root = XDefaultRootWindow(display);
                int Of(IntPtr window) => Property(display, window, pid) is [var p, ..] && p is > 0 and <= int.MaxValue && Within((int)p, started) ? (int)p : 0;
                // (the desktop's own list first: minimized ones and other desktops' are in it. Then every window there is)
                foreach (long window in Property(display, root, list)) if (Of((IntPtr)window) is > 0 and var owner) return owner;
                int left = 5000;
                int Under(IntPtr window, int deep)
                {
                    if (XQueryTree(display, window, out _, out _, out IntPtr children, out uint count) == 0) return 0;
                    var inside = new IntPtr[children == IntPtr.Zero ? 0 : count]; if (children != IntPtr.Zero) { Marshal.Copy(children, inside, 0, inside.Length); XFree(children); }
                    foreach (var one in inside) { if (--left < 0) return -1; if (Of(one) is > 0 and var owner) return owner; if (deep > 1 && Under(one, deep - 1) is not 0 and var deeper) return deeper; }
                    return 0;
                }
                return Under(root, 4);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return -1; }
            finally { if (display != IntPtr.Zero) { XCloseDisplay(display); _x11Display = IntPtr.Zero; } }
        }
    }

    static long[] Property(IntPtr display, IntPtr window, IntPtr name)
    {
        if (XGetWindowProperty(display, window, name, 0, 4096, false, IntPtr.Zero, out _, out int format, out nuint count, out _, out IntPtr data) != 0 || data == IntPtr.Zero) return [];
        try { if (format != 32) return []; var values = new long[count]; Marshal.Copy(data, values, 0, values.Length); return values; }   // (32 bits come as C longs)
        finally { XFree(data); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int XErrorHandler(IntPtr display, IntPtr error);
    const string X11 = "libX11.so.6";   // (the launcher's own window needs it too)
    [DllImport(X11)] static extern IntPtr XOpenDisplay(string? name);
    [DllImport(X11)] static extern int XCloseDisplay(IntPtr display);
    [DllImport(X11)] static extern IntPtr XSetErrorHandler(XErrorHandler handler);
    [DllImport(X11)] static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport(X11)] static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfThere);
    [DllImport(X11)] static extern int XQueryTree(IntPtr display, IntPtr window, out IntPtr root, out IntPtr parent, out IntPtr children, out uint count);
    [DllImport(X11)] static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr name, nint offset, nint length, bool delete, IntPtr type, out IntPtr actual, out int format, out nuint count, out nuint after, out IntPtr data);
    [DllImport(X11)] static extern int XFree(IntPtr data);
}
