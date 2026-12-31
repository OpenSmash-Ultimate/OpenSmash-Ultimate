using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OpenSmash.Launcher
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // The PC's variables that send a Python to other modules or start it differently, off for this program and what it starts
            // (the tools, the game's Mods menu); the installer does the same (install_opensmash.ps1, Clear-PythonVariables).
            OpenSmash.Core.Updater.ClearPythonVariables();

            // Test entry points (ProjectSetup.RunHeadless): no window, no single-instance check.
            if (ProjectSetup.IsHeadless(args)) { Environment.ExitCode = ProjectSetup.RunHeadless(args); return; }

            // The Play SSBU shortcut: the game straight away once it is built (the launcher waits, hidden, for it).
            if (args.Contains("--play", StringComparer.OrdinalIgnoreCase) && ProjectSetup.FindProject(AppContext.BaseDirectory) is string built
                && GameFolder.IsBuilt(built))
            {
                // HDR played last: its workspace is left first, as every Play of the window does (LauncherForm.Hdr.cs); no start in it
                try { ModManagerProcess.LeaveHdr(built); }
                catch (Exception ex)
                {
                    UiLocale.Initialize(built);
                    UiLocale.Message(UiLocale.Text("HDR's workspace couldn't be left: ") + ex.Message, "OpenSmash");
                    return;
                }
                // (no lobby line yet: the official lobby, the launchers' default - OpenSmash.Core.OnlineSettings)
                OpenSmash.Core.OnlineSettings.EnsureLine(GameFolder.ConfigFile(built, "online_server.txt"));
                // (v0.5.0) the signed-in account's lobby ticket, kept fresh while the game runs
                string? pass = null;
                OpenSmash.Core.OnlinePass? keeper = null;
                try
                {
                    var account = new OpenSmash.Core.Account(built);
                    if (account.Service.Configured && account.ResumeAsync().GetAwaiter().GetResult())
                    {
                        keeper = new OpenSmash.Core.OnlinePass(account, built);
                        if (keeper.WriteAsync().GetAwaiter().GetResult()) { pass = keeper.File; keeper.KeepFresh(); }
                    }
                }
                catch { }
                using var game = GameFolder.StartGame(built, pass);
                game?.WaitForExit();
                keeper?.Dispose();
                return;
            }

            ApplicationConfiguration.Initialize();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Per-monitor aware: the windows are drawn at the screen's own resolution. Both forms scale everything
            // they paint from their client height, and Theme.WindowSize sizes them for the monitor's scaling.
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            // (v0.5.5) the launcher's own crashes written and reported (SetupReports.cs; OPENSMASH_SETUP_REPORTS=0: not)
            SetupReports.InstallCrashHandlers();

            // Ensure single instance
            using var mutex = new Mutex(true, "Global\\OpenSmashLauncher", out bool createdNew);
            if (!createdNew && args.Contains("--updated", StringComparer.OrdinalIgnoreCase))
            {   // (v0.5.0: the launcher that replaced itself is still closing: its successor waits for it)
                try { createdNew = mutex.WaitOne(TimeSpan.FromSeconds(20)); } catch (AbandonedMutexException) { createdNew = true; }
            }
            if (!createdNew) return;
            OpenSmash.Core.Updater.CleanUp();   // (the .old exe a self-update left)

            // Resolve repo root (where the .exe lives, or the repo above its build output folder)
            string repo = ProjectSetup.ExeRoot(AppContext.BaseDirectory);
            UiLocale.Initialize(repo);
            if (ProjectSetup.IsProject(repo)) SetupReports.Root = repo;

            // Extract embedded resources (PowerShell scripts, icon) to a temp folder
            string workDir = Path.Combine(Path.GetTempPath(), "OpenSmash_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(workDir);
            ExtractResources(workDir);

            // On its own (the release's OpenSmash.exe, or OpenSmash.exe anywhere): the folder set up before,
            // or the first-start screen, which downloads the project and makes the shortcuts. Then the launcher
            // copied into that folder takes over, so everything starts from there as from a copy of the repo.
            if (!ProjectSetup.IsProject(repo))
            {
                string? found = ProjectSetup.FindProject(AppContext.BaseDirectory);
                // (0.6.4) a test version started from Downloads: asked whether that install becomes the test version - its
                // launcher too - or a new one is made (ProjectSetup.TakesOver). A git checkout: as before.
                if (found != null && !Directory.Exists(Path.Combine(found, ".git"))
                    && ProjectSetup.TakesOver(OpenSmash.Core.Updater.Current, ProjectSetup.LauncherVersion(found)))
                {
                    var answer = UiLocale.Message(UiLocale.Interpolate($"This is OpenSmash {OpenSmash.Core.Updater.Current}, a test version. OpenSmash is already in {found}.\n\nYes: update that OpenSmash to the test version. Its save, settings and mods stay.\nNo: leave it as it is and make a new install in another folder."),
                                                  "OpenSmash", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.No) found = null;
                    else if (answer != DialogResult.Yes) return;
                    else
                    {
                        bool put = false;
                        try
                        {
                            ProjectSetup.PutLauncher(found, Environment.ProcessPath!);
                            put = true;
                            mutex.ReleaseMutex();
                            mutex.Dispose();
                            Process.Start(new ProcessStartInfo(Path.Combine(found, "OpenSmash.exe")) { WorkingDirectory = found, UseShellExecute = true });
                        }
                        catch (Exception ex)
                        {
                            if (put) OpenSmash.Core.Updater.RestoreOld(Path.Combine(found, "OpenSmash.exe"));   // (Windows did not let the new one start)
                            UiLocale.Message(UiLocale.Interpolate($"The test version could not be put in {found}: {ex.Message}\n\nClose OpenSmash there and try again. Nothing was changed."), "OpenSmash");
                        }
                        return;
                    }
                }
                if (found == null)
                {
                    using var first = new FirstRunForm(workDir, ProjectSetup.DefaultFolder(repo));
                    UiLocale.Attach(first);
                    Application.Run(first);
                    if (first.Folder == "") return;
                    found = first.Folder;
                    string exe = Path.Combine(found, "OpenSmash.exe");
                    if (File.Exists(exe) && !string.Equals(Path.GetFullPath(exe), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    {
                        mutex.ReleaseMutex();
                        mutex.Dispose();
                        try
                        {
                            Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = found, UseShellExecute = true });
                            return;
                        }
                        catch { }
                    }
                }
                repo = found;
            }

            UiLocale.Initialize(repo);
            SetupReports.Root = repo;

            // No build yet (or --installer): Install OpenSmash comes first.
            if (!GameFolder.IsBuilt(repo) || args.Contains("--installer", StringComparer.OrdinalIgnoreCase))
            {
                LauncherForm.NameReleaseForInstaller(repo);   // (v0.5.0: a release's install takes its prebuilt runtime)
                BetaData.Tell(repo);   // (a pre-release: what it sends, said before the first install)
                using var installer = new InstallerForm(workDir, repo);
                UiLocale.Attach(installer);
                Application.Run(installer);
                Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_COMMIT", null);   // (NameReleaseForInstaller's, for that install only)
                if (!installer.Installed || !GameFolder.IsBuilt(repo)) return;
            }
            using var launcher = new LauncherForm(workDir, repo, GameFolder.BuildDir(repo));
            UiLocale.Attach(launcher);
            Application.Run(launcher);
        }

        // ---------------------------------------------------------------------------
        // P/Invoke for DPI awareness
        [DllImport("user32.dll")]
        private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        // ---------------------------------------------------------------------------
        // Extract embedded resources to working directory
        static void ExtractResources(string workDir)
        {
            var asm = Assembly.GetExecutingAssembly();
            foreach (string name in asm.GetManifestResourceNames())
            {
                // The marketplace UI is read straight out of the assembly on demand.
                if (name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Locales.", StringComparison.Ordinal)) continue;

                // Resources carry their file name as the logical name; fall back to
                // the last two dot-separated segments for the default naming scheme.
                int lastDot = name.LastIndexOf('.');
                int prevDot = lastDot > 0 ? name.LastIndexOf('.', lastDot - 1) : -1;
                string fileName = prevDot >= 0 ? name[(prevDot + 1)..] : name;

                string dest = Path.Combine(workDir, fileName);
                using var stream = asm.GetManifestResourceStream(name);
                if (stream == null) continue;
                using var file = File.Create(dest);
                stream.CopyTo(file);
            }
        }

    }

    // What the setup and Play SSBU.bat do, so the window and those files start the same game.
    static class GameFolder
    {
        static readonly string[] ClearedVars =
        {
            "SSBU_NET_BACKEND", "SSBU_YUZU_PASSWORD", "SSBU_YUZU_TOKEN", "SSBU_DATA_ROOT", "SSBU_INPUT", "SSBU_RENDERER", "SSBU_DISPLAY", "SSBU_NET_HOST", "SSBU_NET_RELAY", "SSBU_NET_BIND",
            "SSBU_NET_ROOM", "SSBU_NET_NAME", "SSBU_NET_DIRECT", "SSBU_NET_PORT", "SSBU_PRIVATE_PLAY"
        };

        // The setup: tools\install_opensmash.ps1, else tools\install_windowsmash.ps1 in a copy from before the rename
        // (the same installer; this launcher can be newer than the folder it updates).
        public static string Installer(string repo)
        {
            string now = Path.Combine(repo, "tools", "install_opensmash.ps1"), old = Path.Combine(repo, "tools", "install_windowsmash.ps1");
            return File.Exists(now) || !File.Exists(old) ? now : old;
        }

        public static string BuildDir(string repo) => Path.GetFullPath(Path.Combine(repo, "build"));
        public static bool IsBuilt(string repo) => File.Exists(Path.Combine(BuildDir(repo), "ssbu.exe"));

        public static string ConfigFile(string repo, string name)
        {
            string folder = Path.Combine(repo, "config");
            string inFolder = Path.Combine(folder, name);
            bool made = File.Exists(Path.Combine(folder, "version.ini"));
            if (!made || (name == "online_server.txt" && !File.Exists(inFolder)))
                return Path.Combine(repo, name);
            return inFolder;
        }

        public static string Version(string repo)
        {
            string file = Path.Combine(repo, "version.txt");
            if (!File.Exists(file)) return "";
            foreach (string raw in File.ReadAllLines(file))
            {
                string line = raw.Trim();
                if (line.Length > 0 && line[0] != ';' && line[0] != '#') return line;
            }
            return "";
        }

        // Play SSBU.bat's direct start: build\ssbu.exe dump\modules --status 30 --online, log in build\play.log.
        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int dwProcessId);

        public static Process? StartGame(string repo, string? onlinePassFile = null, IDictionary<string, string>? extraEnv = null)
        {
            string exe = Path.Combine(BuildDir(repo), "ssbu.exe");
            if (!File.Exists(exe)) return null;
            string log = Path.Combine(BuildDir(repo), "play.log");
            // (0.6.0) the save completed first, while the game is still closed: everything unlocked and already shown, so the
            // game announces nothing new (OpenSmash.Core CompleteSave.cs; Settings > Save, SSBU_COMPLETE_SAVE; build\complete_save.log)
            OpenSmash.Core.CompleteSave.Apply(repo);
            // The last session's log kept as play.prev.log: a player who starts again before sending it still has it
            // (the settings' Experimental tab, "Open log folder"; docs/adr/0002).
            // (0.6.4: lines of a game just closed that a slow disk has not taken yet go there too)
            OpenSmash.Core.GameLog.NewSession(s_log, log, Path.Combine(BuildDir(repo), "play.prev.log"));
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "dump\\modules --status 30 --online",
                WorkingDirectory = repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string v in ClearedVars) psi.EnvironmentVariables.Remove(v);
            psi.EnvironmentVariables[OpenSmash.Core.VersionInfo.EnvName] = OpenSmash.Core.VersionInfo.Launcher;   // (the game's Esc menu shows it)
            if (onlinePassFile != null) psi.EnvironmentVariables["SSBU_ONLINE_TICKET_FILE"] = onlinePassFile;   // (v0.5.0: the account's lobby ticket)
            if (OpenSmash.Core.BetaReport.GameEnvironment(repo) is { } beta) foreach (var (key, value) in beta) psi.EnvironmentVariables[key] = value;   // (a pre-release: fight by fight)
            if (extraEnv != null) foreach (var (key, value) in extraEnv) psi.EnvironmentVariables[key] = value;   // (Host / Join)
            var proc = StartLogged(psi, log);
            if (proc != null) try { AllowSetForegroundWindow(proc.Id); } catch { }
            return proc;
        }

        delegate bool WindowProc(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(WindowProc proc, IntPtr data);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
        static bool IsGameWindow(IntPtr w) { var n = new StringBuilder(64); return GetClassName(w, n, n.Capacity) > 0 && n.ToString().Equals("ssbu", StringComparison.OrdinalIgnoreCase); }

        /// <summary>(v0.5.5) the launcher wants the game closed: WM_CLOSE to its window (class "ssbu") first - the game's own close
        /// (runtime/gpu_window.c: the session's summary with clean_exit true, the caches saved) - and Kill only when it
        /// has not ended after waitMs (or has no window). Before, Kill at once: telemetry counted that as a crash.
        /// (0.6.4) A game that has said it is saving its shaders (runtime/gpu_vk.c vk_closing) gets SaveMs more (the game's own longest
        /// wait is 90 s) when the caller gives saving, called then so that the player is told: killed after 2 s, a slow disk's save was
        /// lost, and those shaders were made again. Not on the window's own thread: it would not answer meanwhile.
        /// OPENSMASH_CLEAN_EXIT=0: Kill at once, as before. True when it ended by itself.</summary>
        public static bool Close(Process proc, int waitMs = 2000, Action? saving = null)
        {
            const int SaveMs = 95000;
            try
            {
                if (proc.HasExited) return true;
                string v = (Environment.GetEnvironmentVariable("OPENSMASH_CLEAN_EXIT") ?? "").Trim();
                bool asked = false;
                if (!(v == "0" || v.Equals("off", StringComparison.OrdinalIgnoreCase)))
                {
                    uint id = (uint)proc.Id;
                    EnumWindows((w, _) => { if (GetWindowThreadProcessId(w, out uint pid) != 0 && pid == id && IsGameWindow(w)) asked |= PostMessage(w, 0x0010, IntPtr.Zero, IntPtr.Zero); return true; }, IntPtr.Zero);
                }
                if (asked && proc.WaitForExit(waitMs)) return true;
                if (asked && saving != null && s_saving.TryGetValue(proc, out _))
                {
                    saving();
                    if (proc.WaitForExit(SaveMs)) return true;
                }
                proc.Kill();
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            return false;
        }

        /// <summary>psi (its output redirected) started, every line it writes appended to log. A game started again from
        /// its settings (runtime/hle_settings.c settings_restart) is a new process with the same output, so its lines go
        /// on into the same log after proc has ended. (0.6.4) A slow disk never holds the game up: OpenSmash.Core GameLog.cs.</summary>
        internal static Process? StartLogged(ProcessStartInfo psi, string log)
        {
            var proc = Process.Start(psi);
            if (proc == null) return null;
            void Seen(string line)
            {
                // (0.6.4) the game started again: opened while it runs, so that its exit code can be read at its end
                if (System.Text.RegularExpressions.Regex.Match(line, @"^\[settings\] started again as process (\d{1,9})$") is { Success: true } again)
                    try { var p = Process.GetProcessById(int.Parse(again.Groups[1].Value)); _ = p.SafeHandle; s_again.AddOrUpdate(proc, p); }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
                if (line.StartsWith("[vulkan] closing: saving", StringComparison.Ordinal)) s_saving.AddOrUpdate(proc, new object());   // (Close)
            }
            var to = s_log = new OpenSmash.Core.GameLog(log);
            s_logs.AddOrUpdate(proc, to);
            to.Read(proc, Seen);
            return proc;
        }
        static OpenSmash.Core.GameLog? s_log;   // (the last one)
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Process, OpenSmash.Core.GameLog> s_logs = new();
        /// <summary>until the lines read from proc so far are in its log, at most ms</summary>
        public static void LogWritten(Process proc, int ms) { if (s_logs.TryGetValue(proc, out var log)) log.WaitWritten(ms); }

        /// <summary>the end of a game StartLogged started: of proc and of every game started again after it. proc's Exited
        /// (and HasExited) come with proc's own end, the first of them; WaitForExit() with no time limit waits for the end
        /// of the redirected output too, which a game started again keeps open until it ends (and all its lines are in
        /// the log by then).</summary>
        /// <returns>the exit code of the last of them, null if not known. (0.6.4: before, the first one's, always 0 for a game
        /// started again from its settings: such a game's crash made no report.)</returns>
        public static Task<int?> Ended(Process proc) => Task.Run(() =>
        {
            try { proc.WaitForExit(); LogWritten(proc, 30000); var last = Last(proc); if (last != proc) last.WaitForExit(); return (int?)last.ExitCode; }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
        });
        /// <summary>proc, or the game started again from its settings after it</summary>
        public static Process Last(Process proc) => s_again.TryGetValue(proc, out var p) ? p : proc;
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Process, Process> s_again = new();
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Process, object> s_saving = new();   // (being closed, it saves its shaders)
    }
}