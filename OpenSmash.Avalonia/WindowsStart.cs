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
        return TakeOver(args, AppContext.BaseDirectory) is { } go ? WithInstall(go, AppContext.BaseDirectory) : null;
    }

    /// <summary>(0.6.4) a test version started from Downloads: asked whether the install on this PC becomes the test version - its
    /// launcher too - or a new one is made (Updater.TakesOver). A git checkout: opened as before. null: this start ends here.</summary>
    static string[]? TakeOver(string[] args, string launcherDirectory)
    {
        if (args.Contains("--project") || args.Contains("--first-run") || Project.AtLauncherLocation(launcherDirectory) != null) return args;
        if (FindInstall(launcherDirectory) is not { } found || Directory.Exists(Path.Combine(found, ".git"))
            || !Updater.TakesOver(Updater.Current, Updater.LauncherVersion(found))) return args;
        OpenSmash.Launcher.UiLocale.Initialize(found);
        int answer = MessageBox(IntPtr.Zero, OpenSmash.Launcher.UiLocale.Format("This is OpenSmash {0}, a test version. OpenSmash is already in {1}.\n\nYes: update that OpenSmash to the test version. Its save, settings and mods stay.\nNo: leave it as it is and make a new install in another folder.", Updater.Current, found),
            "OpenSmash", 0x3 | 0x20 | 0x10000);   // (Yes, No, Cancel; a question; in front)
        if (answer == 7) return [.. args, "--first-run"];
        if (answer != 6) return null;
        bool put = false;
        try
        {
            Updater.PutLauncher(found, Environment.ProcessPath!);
            put = true;
            s_instance?.ReleaseMutex(); s_instance?.Dispose(); s_instance = null;
            using var next = Process.Start(new ProcessStartInfo(Path.Combine(found, "OpenSmash.exe")) { WorkingDirectory = found, UseShellExecute = true });
        }
        catch (Exception error)
        {
            if (put) Updater.RestoreOld(Path.Combine(found, "OpenSmash.exe"));   // (Windows did not let the new one start)
            MessageBox(IntPtr.Zero, OpenSmash.Launcher.UiLocale.Format("The test version could not be put in {0}: {1}\n\nClose OpenSmash there and try again. Nothing was changed.", found, error.Message), "OpenSmash", 0x30 | 0x10000);
        }
        return null;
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

    /// <summary>--play: the game straight away, no window, until it ends. false: not built here, HDR is to be left first, or the player was not asked about direct rooms yet, so the window opens.</summary>
    public static bool Play(string[] args)
    {
        if (!args.Contains("--play")) return false;
        int at = Array.IndexOf(args, "--project");
        string? root = at >= 0 && at + 1 < args.Length ? args[at + 1] : FindInstall(AppContext.BaseDirectory);
        if (root == null || !Project.IsProject(root)) return false;
        var project = new Project(root, DesktopPlatform.Windows);
        if (!project.IsBuilt) return false;
        if (new HdrInstall(root).MustLeave) return false;   // (HDR played last: the window opens and presses Play itself, which leaves HDR first or says why it can't: MainWindow.Hdr.cs)
        if (RoomsQuestion(project)) return false;   // (once: the window asks and plays, MainWindow.Play.cs RoomsAnswered)
        GameSource.FollowFolder(root);
        try { if (GameSource.Missing(root).Any(file => !File.Exists(file))) return false; }   // (the window asks where the game's file is now: MainWindow.GameSource.cs)
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        PlayAsync(project).GetAwaiter().GetResult();
        return true;
    }

    /// <summary>this start is the first on the official servers since rooms can be direct</summary>
    internal static bool RoomsQuestion(Project project)
    {
        try
        {
            string line = IniFile.FirstLine(project.ConfigFile("online_server.txt"));
            return (line == "" || OnlineSettings.OfficialServer(OpenSmash.Launcher.SettingDefaults.LobbyFromLine(line).Item1))   // (none: PlayAsync makes it the official one)
                && !OnlineSettings.RoomModeSaved(project.ConfigFile("launcher.ini")) && !OnlineSettings.RoomsAsked(project.ConfigFile(OnlineSettings.RoomsRelayFile));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }   // (it plays, on the relay)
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
                if (await pass.WriteAsync()) { ticket = MainWindow.WithAccountName(account, new() { ["SSBU_ONLINE_TICKET_FILE"] = pass.File }); pass.KeepFresh(); }
            }
        }
        catch (Exception error) { Updater.Log(project.Root, "--play: no lobby ticket: " + error.Message); }   // (it plays offline)
        if (BetaReport.GameEnvironment(project.Root) is { } beta)
        {   // (a pre-release: fight by fight; MainWindow.BetaData.cs)
            if (ticket != null) foreach (var entry in ticket) beta[entry.Key] = entry.Value;
            ticket = beta;
        }
        try { await GameLaunch.Monitor(Commands.Play(project, true) with { Environment = ticket }, MainWindow.GameLog(project), () => { }); }
        catch (Exception error) { Updater.Log(project.Root, "--play: " + error.Message); }
        finally { pass?.Dispose(); }
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)] static extern int MessageBox(IntPtr window, string text, string title, uint kind);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetForegroundWindow(IntPtr window);
}
