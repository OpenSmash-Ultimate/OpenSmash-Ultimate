// SPDX-License-Identifier: GPL-3.0-or-later
// SSBU Arena for the Ranked card: the one object the card talks to (no window here: the card is the launcher's).
//   var arena = new ArenaHandoff(root);                 // made on the UI thread: its events come back on it
//   arena.StateChanged += (_, s) => Show(s);            // s.Kind: NotInstalled, Installing, Ready, UpdateAvailable, Error...
//   arena.Progress += (_, p) => Bar(p.Percent, p.Title, p.EtaSeconds);
//   await arena.RefreshAsync();                         // when the page opens (and after a setup or the game's exit)
//   _ = arena.InstallAsync();  _ = arena.UpdateAsync();  arena.Cancel();
// What it does (the hand-off contract of SSBU Arena 0.2.80, protocol v1):
// - RefreshAsync: the install of this PC (install_path.txt, then --os-status: about a second, so not in a loop) and the latest
//   release (at most one look at GitHub an hour: ArenaReleases). A setup started by an earlier launcher that still runs is
//   taken over (its pid in <cache>\setup.pid, its last line in the status file).
// - InstallAsync: SSBU-Arena.exe of the latest release downloaded and checked (SHA-256), or the one of an install that is
//   already there, run with --setup-from-opensmash "<OpenSmash folder>" --no-ui --status-file; its lines become the state.
//   The player may keep playing OpenSmash meanwhile (below-normal priority). The task ends with the setup.
// - UpdateAsync: the same with the install's own SSBU-Arena.exe (it first updates itself to the latest release).
// - Cancel: the setup's whole process tree ended; it resumes at the next Install / Update.
// Also (protocol 2, SSBU Arena 0.2.81+; docs/ARENA.md): PlayAsync (ArenaPlay.cs: --play --ticket-stdin, or 0.2.80's
// --play-ranked), the settings, the actions, the pages and the uninstall (ArenaSettings.cs).
// Never a ticket, token or password on a command line or in a log: nothing of the account goes through this file.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core.Arena
{
    public sealed class ArenaOptions
    {
        /// <summary>where the downloaded exe, the release cache, the status file and the setup's pid are kept
        /// (default &lt;OpenSmash folder&gt;\build\cache\arena)</summary>
        public string CacheDir;
        /// <summary>SSBU Arena's install_path.txt (default %LOCALAPPDATA%\SSBU Arena\install_path.txt)</summary>
        public string InstallPathFile;
        public ArenaSetupOptions Setup = new ArenaSetupOptions();
        /// <summary>(tests) more environment for SSBU-Arena.exe</summary>
        public IDictionary<string, string> Environment;
        /// <summary>(tests) the platform; default: this PC's</summary>
        public bool? Windows;
        /// <summary>(tests) whether SSBU Arena runs on it; default: ArenaEdition.Here</summary>
        public bool? Here;
        /// <summary>(macOS, Linux) OpenSmash's own Python, which runs SSBU Arena's program</summary>
        public string Python;
        /// <summary>(tests) the client for GitHub</summary>
        public HttpClient Http;
        /// <summary>(tests) a new ticket this often instead of at half the life of the last one</summary>
        public TimeSpan? RenewEvery;
        /// <summary>(tests) how long the shaders' preparation may say nothing: the first time, and once it was begun again</summary>
        public TimeSpan? ShadersQuiet, ShadersQuietAgain;
    }

    public sealed partial class ArenaHandoff : IDisposable
    {
        public readonly string Root;
        readonly ArenaOptions opt;
        readonly SynchronizationContext ui;
        readonly object gate = new object();
        readonly string cache, statusFile, pidFile, rememberFile;
        ArenaState state = new ArenaState();
        Process proc;                 // the setup this object started, or the one it took over
        bool cancelled, disposed;
        Task<ArenaState> running;
        Task sweep = Task.CompletedTask;      // (Cancel's: the process tree ended, then what still runs from the install folder)
        CancellationTokenSource stop = new CancellationTokenSource();      // (the download before the setup)

        /// <summary>the state changed (a new object each time). On the thread that made this object when it had a
        /// SynchronizationContext (a WinForms / Avalonia UI thread), else on a worker thread.</summary>
        public event EventHandler<ArenaState> StateChanged;
        /// <summary>a running setup's progress (also in State.Progress), same thread rule</summary>
        public event EventHandler<ArenaProgress> Progress;
        /// <summary>every line SSBU-Arena.exe printed (details, a log); same thread rule</summary>
        public event EventHandler<ArenaLine> Line;
        /// <summary>for the launcher's log (any thread)</summary>
        public Action<string> Log = _ => { };

        public ArenaHandoff(string openSmashRoot, ArenaOptions options = null)
        {
            Root = Path.GetFullPath(openSmashRoot);
            opt = options ?? new ArenaOptions();
            ui = SynchronizationContext.Current;
            cache = opt.CacheDir ?? Path.Combine(Root, "build", "cache", "arena");
            statusFile = Path.Combine(cache, "setup_status.json");
            pidFile = Path.Combine(cache, "setup.pid");
            rememberFile = Path.Combine(cache, "install_dir.txt");
            if (opt.Python != null)
            {
                opt.Environment = opt.Environment == null ? new Dictionary<string, string>() : opt.Environment;
                opt.Environment[ArenaInstall.PythonVariable] = opt.Python;
            }
        }

        public ArenaState State { get { lock (gate) return state; } }
        /// <summary>a setup, an action or a play runs (Install / Update / Play / Refresh do nothing new then)</summary>
        public bool Busy { get { lock (gate) return running != null || proc != null || playing != null; } }
        bool Windows => opt.Windows ?? OperatingSystem.IsWindows();
        /// <summary>SSBU Arena runs on this system: SSBU-Arena.exe on Windows, tools/arena_cli elsewhere (docs/ARENA.md, 10)</summary>
        bool Here => opt.Here ?? (Windows || ArenaEdition.Here);
        /// <summary>whose download of a release: null = Windows'</summary>
        string SystemName => Windows ? null : ArenaReleases.SystemName ?? "linux";      // (a test of the others on Windows)
        string LogPath(string installDir, string name) => Windows ? Path.Combine(installDir, "build", "logs", name) : Path.Combine(installDir, "logs", name);

        /// <summary>the folder SSBU Arena's logs are in; null without one</summary>
        public static string LogsFolder(string installDir)
        {
            if (string.IsNullOrEmpty(installDir)) return null;
            string dir = OperatingSystem.IsWindows() ? Path.Combine(installDir, "build", "logs") : Path.Combine(installDir, "logs");
            return Directory.Exists(dir) ? dir : Directory.Exists(installDir) ? installDir : null;
        }

        void Say(string s) { try { Log?.Invoke(s); } catch { } }

        void Raise<T>(EventHandler<T> h, T arg)
        {
            if (h == null) return;
            if (ui != null) ui.Post(_ => h(this, arg), null);
            else try { h(this, arg); } catch (Exception e) { Say("SSBU Arena: an event handler failed: " + e.Message); }
        }

        void Set(ArenaState s)
        {
            ArenaState old;
            lock (gate) { old = state; state = s; }
            if (!ReferenceEquals(old, s)) Raise(StateChanged, s);
            if ((s.Kind == ArenaStateKind.Installing || s.Kind == ArenaStateKind.Starting) && s.Progress != null && !ReferenceEquals(old.Progress, s.Progress)) Raise(Progress, s.Progress);
        }

        // ---- the look

        /// <summary>the install of this PC and the latest release (the cached one when read less than an hour ago, unless
        /// forceRelease). During a setup: the current state, nothing asked.</summary>
        public async Task<ArenaState> RefreshAsync(bool checkRelease = true, bool forceRelease = false, CancellationToken cancel = default)
        {
            if (disposed) return State;
            if (!Here) { Set(ArenaCard.FromInstall(null, null, null, null, false)); return State; }
            if (Busy || TakeOver()) return State;
            var s = await LookAsync(checkRelease, forceRelease, cancel);
            if (!Busy) Set(s);
            return State;
        }

        static readonly TimeSpan ReleaseWait = TimeSpan.FromMilliseconds(700);

        async Task<ArenaState> LookAsync(bool checkRelease, bool forceRelease, CancellationToken cancel)
        {
            string relWhy = null;
            async Task<ArenaRelease> Latest()
            {
                try { return await ArenaReleases.LatestAsync(cache, forceRelease, Say, opt.Http, cancel, SystemName); }
                catch (Exception e) when (!cancel.IsCancellationRequested) { relWhy = e.Message; Say("SSBU Arena release: " + relWhy); return ArenaReleases.Cached(cache); }
            }
            var asking = checkRelease ? Latest() : null;   // (beside the look at the install, which needs no connection)
            string exe = ArenaInstall.Find(opt.InstallPathFile, rememberFile, Windows);
            SemVer ver = exe != null && Windows ? ArenaInstall.FileVersion(exe) : null;
            ArenaLine status = null;
            if (exe != null && (!Windows || ver != null && !(ver < ArenaCard.MinHandoff)))
            {
                var (st, why) = await ArenaInstall.StatusAsync(exe, opt.Environment, cancel);
                status = st;
                if (st == null) Say("SSBU Arena: " + exe + " --os-status: " + why);
            }
            var (dir, drive, free) = ArenaCard.Hint(Root);
            ArenaState With(ArenaRelease latest)
            {
                var s = ArenaCard.FromInstall(status, ver, exe, latest, true, Windows || exe == null ? null : ArchiveOf(status?.InstallDir));
                s.ReleaseError = relWhy;
                if (shadersGivenUp && s.Shaders == "needed") s.Shaders = "failed";
                s.HintDir = dir; s.HintDrive = drive; s.HintFreeGb = free;
                if (State.Cancelled && (s.Kind != ArenaStateKind.Ready || s.NeedsShaders)) s.Cancelled = true;
                return s;
            }
            if (asking == null) return With(ArenaReleases.Cached(cache));
            // (GitHub says nothing for now: what is known is shown, so that an installed SSBU Arena can be started meanwhile)
            if (await Task.WhenAny(asking, Task.Delay(ReleaseWait, cancel)) != asking && State.Kind == ArenaStateKind.Checking && !Busy) Set(With(ArenaReleases.Cached(cache)));
            return With(await asking);
        }

        // (macOS, Linux) archive.txt: "<SHA-256> <install folder>" of the release's archive the install was made from. A release whose archive was
        // changed under the same version number is so seen as another one
        string ArchiveFile => Path.Combine(cache, "archive.txt");
        string archive;      // (the one the running setup is of)
        string ArchiveOf(string installDir)
        {
            try
            {
                string t = File.Exists(ArchiveFile) ? File.ReadAllText(ArchiveFile).Trim() : "";
                return t.Length > 65 && installDir != null && t.Substring(65) == installDir ? t.Substring(0, 64) : null;
            }
            catch { return null; }
        }

        // ---- install, update, cancel

        /// <summary>installs SSBU Arena from this OpenSmash folder, or resumes / repairs the install there is (installDir: only
        /// for a new install; default "SSBU Arena" beside the OpenSmash folder). Ends with the setup: the final state.</summary>
        public Task<ArenaState> InstallAsync(string installDir = null) => Start("install", installDir);

        /// <summary>brings the install to the latest release (minutes; the game is compiled again only when a release says so)</summary>
        public Task<ArenaState> UpdateAsync() => Start("update", null);

        Task<ArenaState> Start(string op, string installDir) => StartRun(() => RunAsync(op, installDir));

        /// <summary>a setup-like run (a setup, an action, the uninstall): one at a time, never during a play</summary>
        Task<ArenaState> StartRun(Func<Task<ArenaState>> body)
        {
            lock (gate)
            {
                if (disposed) return Task.FromResult(state);
                if (running != null) return running;
                if (proc != null || playing != null) return Task.FromResult(state);
                cancelled = false;
                stop = new CancellationTokenSource();
                running = Task.Run(async () =>
                {
                    try { return await body(); }
                    finally { lock (gate) { running = null; proc = null; } }
                });
                return running;
            }
        }

        async Task<ArenaState> RunAsync(string op, string installDir)
        {
            try
            {
                if (!Here) { Set(ArenaCard.FromInstall(null, null, null, null, false)); return State; }
                Set(ArenaCard.Begin(State, op, new ArenaProgress { Phase = "prepare", Title = "Looking for SSBU Arena", Percent = 0 }));
                archive = null;
                string exe = ArenaInstall.Find(opt.InstallPathFile, rememberFile, Windows);
                SemVer ver = exe != null && Windows ? ArenaInstall.FileVersion(exe) : null;
                if (Windows ? exe == null || ver == null || ver < ArenaCard.MinHandoff || await OlderThanReleaseAsync(ver) : await NeedsArchiveAsync(exe))
                {
                    // a new install, or one older than the latest release: that release's exe (an old install is updated where it is)
                    if (exe != null && installDir == null) installDir = Path.GetDirectoryName(exe);
                    ArenaRelease r;
                    try { r = await ArenaReleases.LatestAsync(cache, false, Say, opt.Http, stop.Token, SystemName); }
                    catch (Exception e)
                    {
                        if (cancelled) return await AfterCancelAsync();
                        r = ArenaReleases.Cached(cache);
                        if (r == null) return Fail(ArenaCodes.DownloadFailed, "SSBU Arena's release could not be read from GitHub: " + e.Message);
                    }
                    if (r == null) return Fail(ArenaCodes.DownloadFailed, "SSBU Arena has no release to install yet");
                    if (r.NotHere) return Fail(ArenaCodes.NotSupported, "SSBU Arena " + r.Version + " has nothing for this system");
                    if (cancelled) return await AfterCancelAsync();
                    Set(Step(op, "download", "Downloading SSBU Arena " + r.Version, 0));
                    double shown = 0;
                    var pr = new System.Progress<double>(f =>
                    {
                        double pct = Math.Round(f * 2, 1);      // (the download is the first 2 % of the bar; a change shown every 0.5 %)
                        if (pct - shown < 0.5 || !Busy || cancelled) return;
                        shown = pct;
                        Set(Step(op, "download", "Downloading SSBU Arena " + r.Version, pct));
                    });
                    try
                    {
                        exe = await ArenaReleases.DownloadExeAsync(r, cache, pr, opt.Http, stop.Token);
                        if (!Windows) { exe = await Task.Run(() => ArenaReleases.Unpack(exe, stop.Token)); archive = r.ExpectedSha256; }
                    }
                    catch (Exception e) when (e is InvalidDataException || e is HttpRequestException || e is IOException || e is OperationCanceledException)
                    {
                        if (cancelled) return await AfterCancelAsync();
                        return Fail(ArenaCodes.DownloadFailed, e is InvalidDataException ? e.Message : "SSBU Arena could not be downloaded: " + e.Message + ". Try again later.");
                    }
                    Say("SSBU Arena: " + Path.GetFileName(exe) + " " + r.Version + " downloaded and checked (SHA-256)");
                }
                if (cancelled) return await AfterCancelAsync();
                seenDir = installDir;
                return await SetupAsync(exe, installDir);
            }
            catch (Exception e)
            {
                Say("SSBU Arena: " + op + " failed: " + e);
                return Fail(ArenaCodes.Internal, e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                lock (gate) { running = null; proc = null; }
            }
        }

        /// <summary>(Windows) the install is of an older version than the latest release: the setup is run by the release's own launcher. The
        /// installed one checks OpenSmash's files first, with its own rules: 0.2.93 and older refuse game data read in place from the encrypted
        /// game file, at every Retry. No release that can be read (nor one in the cache): the installed launcher, as before</summary>
        async Task<bool> OlderThanReleaseAsync(SemVer have)
        {
            ArenaRelease r;      // (asked for by hand: what GitHub has now, not an hour ago)
            try { r = await ArenaReleases.LatestAsync(cache, true, Say, opt.Http, stop.Token, SystemName); }
            catch (Exception) { r = ArenaReleases.Cached(cache); }
            return r is { NotHere: false, ExeUrl: not null } && have < r.Version;
        }

        /// <summary>(macOS, Linux) whether an install or update is made with the latest release's archive. The install has no window that
        /// updates itself: its own program is only used to finish or repair the version it is of (or when no release can be read)</summary>
        async Task<bool> NeedsArchiveAsync(string exe)
        {
            ArenaRelease r;      // (asked for by hand: what GitHub has now, not an hour ago)
            try { r = await ArenaReleases.LatestAsync(cache, true, Say, opt.Http, stop.Token, SystemName); }
            catch (Exception) { r = ArenaReleases.Cached(cache); }
            if (exe == null) return true;
            if (r == null || r.NotHere) return false;
            var (st, _) = await ArenaInstall.StatusAsync(exe, opt.Environment, stop.Token);
            if (st?.Installed != true || !SemVer.TryParse(st.Version, out var have)) return true;
            if (!(have > r.Version) && ArchiveOf(st.InstallDir) is { } mine && r.ExpectedSha256 != null && mine != r.ExpectedSha256) return true;
            return r.Version > have || !(have > r.Version) && r.Commit != null && !string.Equals(r.Commit, st.Commit, StringComparison.OrdinalIgnoreCase);
        }

        ArenaState Step(string op, string phase, string title, double percent)
        {
            var n = State.Kind == ArenaStateKind.Installing ? State.Copy() : ArenaCard.Begin(State, op);
            n.Progress = new ArenaProgress { Phase = phase, Title = title, Percent = percent };
            return n;
        }

        ArenaState Fail(int code, string msg)
        {
            Say("SSBU Arena: " + ArenaCodes.Name(code) + ": " + msg);
            Set(ArenaCard.Failed(State, code, msg));
            return State;
        }

        Task<ArenaState> SetupAsync(string exe, string installDir) => RunToolAsync(exe, ArenaInstall.SetupArgs(Root, statusFile, installDir, opt.Setup));

        /// <summary>SSBU-Arena.exe with args (a setup, an --action, --uninstall: each with --status-file) followed to its end;
        /// its lines are the state (Installing while it runs)</summary>
        async Task<ArenaState> RunToolAsync(string exe, List<string> args)
        {
            try { File.Delete(statusFile); } catch { }
            Directory.CreateDirectory(cache);
            Process p;
            try { p = Process.Start(ArenaInstall.StartInfo(exe, args, opt.Environment)); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is IOException)
            {
                return Fail(ArenaCodes.Internal, "SSBU-Arena.exe did not start (" + e.Message + "): an antivirus may hold it");
            }
            lock (gate) proc = p;
            Say("SSBU Arena: " + exe + " " + string.Join(" ", args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a)) + " (pid " + p.Id + ")");
            try { File.WriteAllText(pidFile, p.Id + " " + p.StartTime.ToUniversalTime().Ticks + "\n"); } catch { }
            ArenaLine last = null;
            shadersGivenUp = false;
            using (p)
            using (var watch = WatchShaders(p, () => cancelled))
            {
                p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Say("SSBU Arena (stderr): " + e.Data); };
                p.BeginErrorReadLine();
                string raw;
                while ((raw = await p.StandardOutput.ReadLineAsync()) != null)
                {
                    var l = ArenaLine.Parse(raw);
                    if (l == null) { if (raw.Trim() != "") Say("SSBU Arena: " + raw); continue; }
                    last = l;
                    watch.Heard();
                    Feed(l);
                }
                await p.WaitForExitAsync();
                int code = -1;
                try { code = p.ExitCode; } catch { }
                return await EndAsync(last, code);
            }
        }

        string seenDir;   // (the install folder SSBU Arena said it chose, for an error's log paths)

        /// <summary>(0.6.2) SSBU Arena's relative log paths ("build\bootstrap.log", "build\logs\os_setup.log") in its
        /// sentence made absolute with its install folder; the sentence as it was when the folder is not known</summary>
        public static string WithFullLogPaths(string message, string installDir)
        {
            if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(installDir)) return message;
            return System.Text.RegularExpressions.Regex.Replace(message, @"(?<![\\/:\w])(?:build[\\/]|logs/)[\w\\/.-]*?\.log\b",
                m => Path.Combine(installDir, m.Value.Replace('/', Path.DirectorySeparatorChar)));
        }

        void Feed(ArenaLine l)
        {
            Raise(Line, l);
            if (l.Ev == "info" || l.Ev == "error" || l.Ev == "done" || l.Ev == "start") Say("SSBU Arena: " + l.Raw);
            // the install folder, as soon as SSBU Arena chose it: a setup cancelled or stopped is found again (Incomplete: Install resumes it)
            if (l.Ev == "info" && l.InstallDir != null) { ArenaInstall.Remember(rememberFile, l.InstallDir); seenDir = l.InstallDir; }
            if (cancelled) return;
            var n = ArenaCard.Apply(State, l);
            if (l.Ev == "done" || l.Ev == "error") return;      // (EndAsync settles it with the exit code)
            Set(n);
        }

        /// <summary>the setup ended: done -> the install asked again (--os-status); error -> the card's error; killed -> as before</summary>
        async Task<ArenaState> EndAsync(ArenaLine last, int exitCode)
        {
            try { File.Delete(pidFile); } catch { }
            lock (gate) proc = null;
            if (cancelled) return await AfterCancelAsync();
            string op = State.Operation ?? "install";
            bool removed = op == "uninstall" && last?.Result == "removed";
            if (last?.Ev == "done" && exitCode is 0 or -1)
            {
                if (removed) try { File.Delete(rememberFile); } catch { }
                else ArenaInstall.Remember(rememberFile, last.InstallDir);
                if (archive != null && last.InstallDir != null) try { File.WriteAllText(ArchiveFile, archive + " " + last.InstallDir + "\n"); } catch { }
                archive = null;
                var done = ArenaCard.Apply(State, last);
                var look = await LookAsync(false, false, default);
                if (look.Installed || removed)
                {
                    look.Result = last.Result; look.Operation = done.Operation;
                    look.Removed = done.Removed; look.Kept = done.Kept; look.Left = done.Left;   // (--uninstall's lists)
                    look.LastBenchmark = done.LastBenchmark;
                    Set(look);
                }
                else Set(done);
                Say("SSBU Arena: " + op + " ended: " + last.Result + (last.Secs != null ? " (" + last.Secs + " s)" : "") + ": " + State);
                return State;
            }
            // (shaders that could not be prepared, twice, never keep anybody from playing: the card is Ready and says so)
            if ((last?.Ev == "error" || shadersGivenUp) && op == "action:" + ArenaCard.PrepareShaders && await LookAsync(false, false, default) is { Ready: true, Shaders: "failed" } plays)
            {
                Say("SSBU Arena: the shaders could not be prepared: " + (last?.Ev == "error" ? last.Msg : "nothing was heard of it any more"));
                plays.Operation = op; Set(plays);
                return State;
            }
            if (last?.Ev == "error")
            {
                var failed = ArenaCard.Apply(State, last);
                // (0.6.2, Code 21: "See build\bootstrap.log" - the player looked in OpenSmash's build folder, not SSBU Arena's)
                failed.Message = WithFullLogPaths(failed.Message, failed.InstallDir ?? last.InstallDir ?? seenDir);
                Set(failed);
                return State;
            }
            string log = op.StartsWith("action:", StringComparison.Ordinal) ? "os_action.log" : "os_setup.log";
            return Fail(exitCode > 0 ? exitCode : ArenaCodes.Internal, "SSBU Arena's " + (op.StartsWith("action:", StringComparison.Ordinal) ? op.Substring(7) : op) +
                        " stopped without saying why (exit code " + exitCode + ")" +
                        (State.InstallDir != null ? ": its log is " + LogPath(State.InstallDir, log) : ""));
        }

        async Task<ArenaState> AfterCancelAsync()
        {
            Task sw;
            lock (gate) { proc = null; sw = sweep; }
            try { await sw; } catch { }      // (the cancel's sweep first: it would end the --os-status asked next)
            var s = await LookAsync(false, false, default);
            s.Cancelled = true;
            Set(s);
            Say("SSBU Arena: setup cancelled: " + s);
            return s;
        }

        /// <summary>ends the running setup or action (its whole process tree: the exe, its copy in the install folder, Python, the
        /// compilers; the install resumes where it was at the next Install / Update), or a play still Starting (never a game
        /// that runs: the player closes it)</summary>
        public void Cancel()
        {
            if (CancelPlay()) return;      // (a play still Starting: ArenaPlay.cs; a game that runs is never ended from here)
            Process p;
            string dir;
            lock (gate)
            {
                if (running == null && proc == null) return;
                cancelled = true;
                p = proc;
                dir = state.InstallDir;
                try { stop.Cancel(); } catch { }
            }
            Say("SSBU Arena: cancel" + (p != null ? " (pid " + SafeId(p) + ")" : ""));
            if (p != null)
                lock (gate)
                    sweep = Task.Run(() =>
                    {
                        if (!Windows && Asked(p)) { Leftovers(dir); return; }
                        try { p.Kill(true); } catch (Exception e) { Say("SSBU Arena: cancel: " + e.Message); }
                        Leftovers(dir);
                    });
            if (!Windows && p != null) Set(Step(State.Operation, "stopping", null, State.Progress?.Percent ?? 0));
        }

        /// <summary>(macOS, Linux) asked to end, so that a shader preparation keeps what it has made; true: it did, within 40 s</summary>
        static bool Asked(Process p)
        {
            try
            {
                if (OperatingSystem.IsWindows() || p.HasExited || kill(p.Id, 15) != 0) return false;
                return p.WaitForExit(40000);
            }
            catch (Exception e) when (e is InvalidOperationException || e is DllNotFoundException || e is EntryPointNotFoundException) { return false; }
        }
        [System.Runtime.InteropServices.DllImport("libc")] static extern int kill(int pid, int signal);

        static int SafeId(Process p) { try { return p.Id; } catch { return 0; } }

        /// <summary>anything still running from the install folder after the tree was ended (a process whose parent had already
        /// gone is not in the tree): only programs under that folder, never anything else</summary>
        void Leftovers(string installDir) => EndUnder(installDir, "cancel", _ => true);

        /// <summary>the programs running from the install folder that are meant (by their file name), ended: how many</summary>
        int EndUnder(string installDir, string why, Func<string, bool> meant)
        {
            if (string.IsNullOrEmpty(installDir)) return 0;
            string under = Path.GetFullPath(installDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            int ended = 0;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string f = p.MainModule?.FileName;
                    if (f != null && f.StartsWith(under, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && meant(Path.GetFileName(f)))
                    {
                        Say("SSBU Arena: " + why + ": ended " + f + " (pid " + p.Id + ")");
                        p.Kill(true); ended++;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
            return ended;
        }

        // ---- shaders whose preparation says nothing any more

        volatile bool shadersGivenUp;      // (SSBU Arena itself had to be ended: Play is offered without them until they are tried again)

        /// <summary>SSBU Arena's hidden game speaks twice a second while it prepares the shaders, also when its percent stands still
        /// (runtime/nvn_vk_m4.c, prep_only_progress). It is silent only between its work's end and its first picture, 148 s after its start
        /// on the slowest PC measured (GTX 1050 Ti). One that said nothing for 5 minutes (10 on a Mac) hangs, or was done and did not close: it is ended,
        /// never waited for. SSBU Arena then tries again or goes on without them, as after any preparation that failed. Without a hidden
        /// game to end, SSBU Arena itself is.</summary>
        ShaderWatch WatchShaders(Process tool, Func<bool> stopped)
        {
            var w = new ShaderWatch();
            _ = WatchAsync(tool, w, stopped);
            return w;
        }

        sealed class ShaderWatch : IDisposable
        {
            readonly CancellationTokenSource over = new CancellationTokenSource();
            public readonly CancellationToken Over;
            int quiet;      // (looks in a row without a line, not the clock's time: a PC that slept was not silent)
            public ShaderWatch() { Over = over.Token; }
            public int Look() => Interlocked.Increment(ref quiet);
            public void Heard() => Interlocked.Exchange(ref quiet, 0);
            public void Dispose() => over.Cancel();
        }

        async Task WatchAsync(Process tool, ShaderWatch w, Func<bool> stopped)
        {
            // (begun again it goes on from where it was; after two silent ones the others, two at most, are not waited for)
            // (10 minutes on a Mac: while macOS compiles again the shaders it has lost, the hidden game says nothing: 152 s measured on one Mac)
            TimeSpan first = opt.ShadersQuiet ?? TimeSpan.FromMinutes(OperatingSystem.IsMacOS() ? 10 : 5), again = opt.ShadersQuietAgain ?? TimeSpan.FromMinutes(3);
            for (int ended = 0; ;)
            {
                TimeSpan limit = ended == 0 ? first : ended == 1 ? again : again / 18;
                try { await Task.Delay(limit / 20, w.Over); } catch (OperationCanceledException) { return; }
                var s = State;
                if (stopped() || s.Kind is not (ArenaStateKind.Installing or ArenaStateKind.Starting) || s.Progress?.Phase != "shaders") { w.Heard(); continue; }
                if (w.Look() < 20) continue;
                Say("SSBU Arena: the shaders' preparation said nothing for " + (int)limit.TotalSeconds + " s: ended");
                int games = ended < 8 ? EndUnder(s.InstallDir ?? seenDir, "shaders", n => !n.StartsWith("SSBU-Arena", StringComparison.OrdinalIgnoreCase)) : 0;
                ended++;
                w.Heard();
                if (games > 0) continue;
                shadersGivenUp = true;
                try { tool.Kill(true); } catch (Exception e) { Say("SSBU Arena: shaders: " + e.Message); }
                return;
            }
        }

        // ---- a setup started by an earlier launcher (closed and opened again meanwhile)

        /// <summary>a setup of an earlier launcher still running: followed through its status file until it ends (Cancel ends it)</summary>
        bool TakeOver()
        {
            Process p = null;
            try
            {
                if (!File.Exists(pidFile)) return false;
                var w = File.ReadAllText(pidFile).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (w.Length < 2 || !int.TryParse(w[0], out int pid) || !long.TryParse(w[1], out long ticks)) { File.Delete(pidFile); return false; }
                p = Process.GetProcessById(pid);
                if (p.HasExited || Math.Abs(p.StartTime.ToUniversalTime().Ticks - ticks) > TimeSpan.TicksPerSecond) { p.Dispose(); File.Delete(pidFile); return false; }
            }
            catch (Exception) { p?.Dispose(); try { File.Delete(pidFile); } catch { } return false; }
            lock (gate)
            {
                if (running != null || proc != null) { p.Dispose(); return true; }
                proc = p;
                cancelled = false;
                var s = ArenaCard.Begin(state, "install");
                var l = ArenaInstall.ReadStatusFile(statusFile);
                state = l != null ? ArenaCard.Apply(s, l) : s;
                running = Task.Run(() => FollowAsync(p));
            }
            Say("SSBU Arena: a setup started earlier is still running (pid " + SafeId(p) + "): followed");
            Raise(StateChanged, State);
            return true;
        }

        async Task<ArenaState> FollowAsync(Process p)
        {
            try
            {
                string seen = null;
                ArenaLine last = null;
                using var watch = WatchShaders(p, () => cancelled);
                while (true)
                {
                    bool exited;
                    try { exited = p.HasExited; } catch { exited = true; }
                    var l = ArenaInstall.ReadStatusFile(statusFile);
                    if (l != null && l.Raw != seen) { seen = l.Raw; last = l; watch.Heard(); Feed(l); }
                    if (exited) break;
                    await Task.Delay(1000);
                }
                int code = -1;
                try { code = p.ExitCode; } catch { }
                return await EndAsync(last, code);
            }
            finally
            {
                p.Dispose();
                lock (gate) { running = null; proc = null; }
            }
        }

        /// <summary>stops following; a running setup goes on by itself (the next launcher takes it over)</summary>
        public void Dispose()
        {
            disposed = true;
        }
    }
}
