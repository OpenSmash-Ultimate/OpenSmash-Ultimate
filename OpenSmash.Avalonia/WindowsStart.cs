// What a start on Windows does before there is a window, as OpenSmash.exe (OpenSmash.Launcher/Program.cs) does it: one
// launcher at a time, the install that is already on this PC, and --play (the OpenSmash-Ultimate shortcut) without a window.
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenSmash.Core;

namespace OpenSmash;

static class WindowsStart
{
    // (OpenSmash.exe's own name: the two launchers write the same settings and start the same installer)
    const string InstanceName = "Global\\OpenSmashLauncher";
    static Mutex? s_instance;

    /// <summary>the arguments with the folder to open, or null when this start ends here (another launcher is open)</summary>
    public static string[]? Begin(string[] args)
    {
        if (!TakeInstance(args.Contains("--updated") || args.Contains("--handoff"))) { ShowOther(); return null; }
        Updater.CleanUp();   // (the .old exe a self-update left)
        return WithInstall(args, AppContext.BaseDirectory);
    }

    /// <summary>no folder given and none around the program: the one a launcher on this PC set up before</summary>
    internal static string[] WithInstall(string[] args, string launcherDirectory) =>
        !args.Contains("--project") && !args.Contains("--first-run") && FindInstall(launcherDirectory) is { } root
            ? [.. args, "--project", root] : args;

    internal static string? FindInstall(string launcherDirectory)
    {
        if (Project.AtLauncherLocation(launcherDirectory) is { } here) return here;
        string remembered = InstallFolder.Remembered();
        return remembered.Length > 0 && Project.IsProject(remembered) ? remembered : null;
    }

    static bool TakeInstance(bool wait)
    {
        try
        {
            s_instance = new Mutex(true, InstanceName, out bool first);
            if (first) return true;
            // (started by the launcher it takes over from, which is still closing)
            if (wait)
                try { if (s_instance.WaitOne(TimeSpan.FromSeconds(20))) return true; } catch (AbandonedMutexException) { return true; }
            s_instance.Dispose(); s_instance = null;
            return false;
        }
        catch (UnauthorizedAccessException) { return false; }   // (one run as administrator holds it)
    }

    static void ShowOther()
    {
        foreach (string name in new[] { "OpenSmash.Avalonia", "OpenSmash" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                {
                    if (process.Id == Environment.ProcessId || process.MainWindowHandle == IntPtr.Zero) continue;
                    if (IsIconic(process.MainWindowHandle)) ShowWindow(process.MainWindowHandle, 9);
                    SetForegroundWindow(process.MainWindowHandle);
                    return;
                }
    }

    /// <summary>--play: the game straight away, no window, until it ends. false: not built here, so the window opens.</summary>
    public static bool Play(string[] args)
    {
        if (!args.Contains("--play")) return false;
        int at = Array.IndexOf(args, "--project");
        string? root = at >= 0 && at + 1 < args.Length ? args[at + 1] : FindInstall(AppContext.BaseDirectory);
        if (root == null || !Project.IsProject(root)) return false;
        var project = new Project(root, DesktopPlatform.Windows);
        if (!project.IsBuilt) return false;
        PlayAsync(project).GetAwaiter().GetResult();
        return true;
    }

    static async Task PlayAsync(Project project)
    {
        OnlineSettings.EnsureLine(project.ConfigFile("online_server.txt"));
        OnlinePass? pass = null;
        IReadOnlyDictionary<string, string>? ticket = null;
        try
        {
            var account = new Account(project.Root);
            if (account.Service.Configured && await account.ResumeAsync())
            {
                pass = new OnlinePass(account, project.Root);
                if (await pass.WriteAsync()) { ticket = new Dictionary<string, string> { ["SSBU_ONLINE_TICKET_FILE"] = pass.File }; pass.KeepFresh(); }
            }
        }
        catch (Exception error) { Updater.Log(project.Root, "--play: no lobby ticket: " + error.Message); }   // (it plays offline)
        try { await GameLaunch.Monitor(Commands.Play(project, true) with { Environment = ticket }, project.PathIn("build", "opensmash-play.log"), () => { }); }
        catch (Exception error) { Updater.Log(project.Root, "--play: " + error.Message); }
        finally { pass?.Dispose(); }
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetForegroundWindow(IntPtr window);
}
