using System.Diagnostics;
using OpenSmash.Core;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The OpenSmash folder's own programs (its Python, tools\*.py, the setup script), run the way the other launchers run
/// them (OpenSmash.Avalonia's Core/Commands.cs and Core/ProcessRunner.cs, linked in). Each run's output goes to a log under
/// build\logs, as theirs does, so a problem can be read afterwards.
/// </summary>
internal static class Tools
{
    /// <summary>The folder as a full install (tools, runtime, its Python); null for a folder with only its settings (a
    /// copy made to try the Settings page on), where nothing can be run.</summary>
    public static Project? Project(string root)
    {
        try { return new Project(root, OpenSmash.Core.Project.CurrentPlatform); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Runs a command to its end. Each line of its output goes to line (on a background thread) and to
    /// build\logs\&lt;log&gt;; the last 20 lines come back, for a message when it stops with an error.</summary>
    public static async Task<(int Exit, IReadOnlyList<string> Last)> RunAsync(Project p, Command command, string log,
        Action<string>? line = null, CancellationToken cancel = default, IReadOnlyDictionary<string, string>? environment = null)
    {
        var last = new List<string>();
        int exit = await ProcessRunner.Run(command, text =>
        {
            lock (last)
            {
                if (last.Count == 20) last.RemoveAt(0);
                last.Add(text);
            }
            line?.Invoke(text);
        }, cancel, logPath: p.PathIn("build", "logs", log), environment: environment);
        AppLog.Write(Path.GetFileName(command.Executable) + " " + string.Join(" ", command.Arguments.Take(3)) + ": exit " + exit);
        return (exit, last);
    }

    /// <summary>A Python tool of the folder (tools\name.py) with its arguments.</summary>
    public static Command Python(Project p, string tool, params string[] args) =>
        new(p.Python, [p.PathIn("tools", tool), .. args], p.Root);

    /// <summary>This folder's game is running (its program, not another copy's).</summary>
    public static bool GameRunning(string root)
    {
        var p = Project(root);
        if (p == null) return false;
        string exe = Path.GetFullPath(p.GameExecutable);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (process)
            {
                try { if (string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true; }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return true; }
            }
        }
        return false;
    }

    /// <summary>The last lines of a run that stopped, for its message.</summary>
    public static string Tail(IReadOnlyList<string> lines, int count = 4) =>
        string.Join("\n", lines.Where(l => l.Trim().Length > 0).TakeLast(count));

    /// <summary>The game's window of this folder, brought to the front (restored when minimized). False when it has none
    /// yet, or not on Windows. As the Windows launcher does when Play is pressed while the game runs.</summary>
    public static bool BringGameToFront(string root)
    {
        if (!OperatingSystem.IsWindows() || Project(root) is not { } p) return false;
        string exe = Path.GetFullPath(p.GameExecutable);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (process)
            {
                try
                {
                    if (!string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) continue;
                    IntPtr window = process.MainWindowHandle;
                    if (window == IntPtr.Zero) continue;
                    ShowWindow(window, 9);   // (SW_RESTORE)
                    SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002);   // (HWND_TOP, no move, no size: never left topmost)
                    return SetForegroundWindow(window);
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

    public static void Open(string path)
    {
        if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        else Process.Start(OperatingSystem.IsMacOS() ? "open" : "xdg-open", path)?.Dispose();
    }
}
