// SPDX-License-Identifier: GPL-3.0-or-later
// What the Ranked card shows (the hand-off contract, section 7), worked out without a window or a process: from an install
// found on this PC and SSBU Arena's latest release (FromInstall), then line by line while a setup runs (Apply). ArenaHandoff
// keeps the current one and says when it changes.
using System;
using System.Linq;

namespace OpenSmash.Core.Arena
{
    public enum ArenaStateKind
    {
        Checking,          // the first look has not ended yet
        NotSupported,      // not Windows, or Wine / Proton / CrossOver (code 60): "Windows only", no button (or hide the card)
        NotInstalled,      // Install (needs NeedGb free on HintDrive)
        Incomplete,        // installed but not built (a setup stopped or was cancelled): Install resumes it
        Installing,        // a setup runs (Operation install / update): Progress, Cancel
        Error,             // the last setup ended with an error line: Message, Offer, Retry = the same Install / Update again
        UpdateAvailable,   // Installed < Latest (UpdateRequired: Play stays off), or its game was left behind (GameBehind): Update
        Ready,             // Play
        Starting,          // PlayAsync: before the game (Progress: check, relink, shaders, ticket, launch; Indeterminate when no percent)
        Playing,           // PlayAsync: the game runs (Play: Online, GamePid; Play.Exited once it ended, until the run's last line)
    }

    /// <summary>a crash report SSBU Arena prepared after a game of --play (its crash_report line, protocol 2): cleaned files in
    /// &lt;install&gt;\build\crash_reports, uploaded by OpenSmash with its own session</summary>
    public sealed class ArenaCrashReport
    {
        /// <summary>crash (the game wrote a crash file) or exit (an abnormal exit code, no crash file)</summary>
        public string Kind;
        /// <summary>false: the player turned crash reports off (nothing written, nothing to upload)</summary>
        public bool Send;
        public string Product, Stamp, CrashFile, LogFile, Exception, Stack, Gpu, Version, Commit, Windows;
        public int? ExitCode;

        public static ArenaCrashReport From(ArenaLine l) => l == null ? null : new ArenaCrashReport
        {
            Kind = l.Kind, Send = l.Send == true, Product = l.Product ?? "arena", Stamp = l.Stamp, CrashFile = l.CrashFile, LogFile = l.LogFile,
            Exception = l.Exception, Stack = l.Stack, Gpu = l.Gpu, Version = l.Version, Commit = l.Commit, Windows = l.Windows, ExitCode = l.ExitCode,
        };

        public override string ToString() => Kind + (Send ? "" : " (not sent: off)") + ": " + Exception;
    }

    /// <summary>the last (or the running) PlayAsync: never a ticket in here</summary>
    public sealed class ArenaPlayInfo
    {
        /// <summary>"play" (protocol 2, no window) or "play-ranked" (protocol 1: SSBU Arena's window presses PLAY)</summary>
        public string Mode;
        public bool Online, Adopted, Exited, GaveUp, Forwarded, AccountChanged;
        public int? GamePid, ExitCode;
        /// <summary>game_exited's hint ("graphics": the driver could not load the shader translator) and its English sentence</summary>
        public string Hint, HintMessage;
        /// <summary>tickets written on the pipe after the first one, and how many SSBU Arena said reached the game</summary>
        public int TicketsSent, Renewed;
        /// <summary>the game's pass expires within 10 minutes and no newer one came (a renewal failed: the accounts server)</summary>
        public bool Expiring;
        public long? TicketExpires;
        public ArenaCrashReport Crash;
        /// <summary>the crash report uploaded (null: nothing to upload or not tried; false: tried, not sent: Log says why)</summary>
        public bool? CrashSent;
        public string Result;
        public double? Secs;

        internal ArenaPlayInfo Copy() => (ArenaPlayInfo)MemberwiseClone();

        public override string ToString() =>
            Mode + (Online ? " online" : " offline") + (GamePid != null ? " pid " + GamePid : "") + (Adopted ? " adopted" : "") +
            (Exited ? " exited " + ExitCode : "") + (Hint != null ? " hint " + Hint : "") + (Renewed > 0 ? " renewed " + Renewed : "") +
            (Crash != null ? " crash_report " + Crash.Kind + (CrashSent == true ? " sent" : CrashSent == false ? " not sent" : "") : "");
    }

    /// <summary>a running setup's progress (a progress line of SSBU-Arena.exe)</summary>
    public sealed class ArenaProgress
    {
        /// <summary>prepare, download, tools, check, install, build (the long one: the compile), finish</summary>
        public string Phase, Step;
        /// <summary>a short English text of the step ("Compile the game and the script modules")</summary>
        public string Title;
        /// <summary>0-100 for the whole run (it starts again from 1 once, when the exe moved itself into the install folder)</summary>
        public double Percent;
        /// <summary>seconds left, an estimate ("about N min left"); null = not known yet (hide it)</summary>
        public double? EtaSeconds;
        /// <summary>e.g. "812/2216", or null</summary>
        public string Detail;
        /// <summary>(Starting) the step has no percent (show a moving bar)</summary>
        public bool Indeterminate;

        public override string ToString() => $"{Phase} " + (Indeterminate ? "" : $"{Percent:0.#}% ") + Title + (EtaSeconds is double e ? $" ~{Math.Round(e / 60)} min" : "") + (Detail != null ? " " + Detail : "");
    }

    /// <summary>structured result of SSBU Arena's --action benchmark</summary>
    public sealed class ArenaBenchResult
    {
        public string Result;                // "passed" | "passed_fallback" | "failed"
        public bool Eligible;
        public bool FallbackUsed;
        public string AppliedScale;          // e.g. "0.5" or "0.25", or null if unchanged
        public bool AppliedBlackBg;
        public string AppliedLabel;
        public double? FpsAvg, FpsLow1, LatePct, RbMsAvg, RbOverPct;
        public bool FailFast;
        public string Reason, Summary;
        public string[] Attempts = Array.Empty<string>();
    }

    /// <summary>one state of the card. A new object for every change (never changed once given out).</summary>
    public sealed class ArenaState
    {
        /// <summary>free space a new install wants on its drive (the contract's 4: 9 GB; 3 GB for an update)</summary>
        public const double NeedGbNew = 9, NeedGbUpdate = 3;

        public ArenaStateKind Kind { get; internal set; } = ArenaStateKind.Checking;

        // ---- the install of this PC (--os-status, or the end of a setup)
        public bool Installed { get; internal set; }
        public bool Ready { get; internal set; }
        public string InstallDir { get; internal set; }
        /// <summary>&lt;install folder&gt;\SSBU-Arena.exe</summary>
        public string Exe { get; internal set; }
        public SemVer Version { get; internal set; }
        public string Commit { get; internal set; }
        public string GameVersion { get; internal set; }
        /// <summary>the OpenSmash folder the game data is shared from</summary>
        public string SharedFrom { get; internal set; }
        /// <summary>the hand-off protocol the install speaks (--os-status "protocol": 1 until SSBU Arena's v2)</summary>
        public int Protocol { get; internal set; } = 1;
        public string[] Commands { get; internal set; } = Array.Empty<string>();
        /// <summary>the install has this protocol-2 command (play, settings-get, settings-set, action, page, uninstall)</summary>
        public bool Has(string command) => Protocol >= 2 && Commands.Contains(command);
        /// <summary>the game that is installed can be started with no server (0.2.80, protocol 1, has no offline play)</summary>
        public bool PlaysOffline => Installed && Ready && Protocol >= 2;
        /// <summary>(--os-status shaders_state) "ready", "needed", "failed" (twice, on this graphics card and driver: it may be played all the
        /// same), "not_supported" (the game makes them while it is played); null: an SSBU Arena that does not say</summary>
        public string Shaders { get; internal set; }
        /// <summary>the shaders are prepared before Play is offered (RunActionAsync(ArenaCard.PrepareShaders)): a first start, an update, a new
        /// graphics driver, a deleted cache</summary>
        public bool NeedsShaders => Installed && Ready && Shaders == "needed";
        /// <summary>(--os-status bench_ok) whether SSBU Arena's 60 FPS benchmark pass covers its current graphics settings (null: older Arena)</summary>
        public bool? BenchOk { get; internal set; }
        public string BenchCode { get; internal set; }
        public string BenchReason { get; internal set; }
        public bool NeedsBenchmark => Installed && Ready && BenchOk == false;
        /// <summary>structured result of the last --action benchmark run</summary>
        public ArenaBenchResult LastBenchmark { get; internal set; }
        /// <summary>(macOS, Linux) the SHA-256 of the archive this install was made from; null: not known</summary>
        internal string Archive { get; set; }
        /// <summary>an update to begin by itself when the launcher opens: there is one, and nothing of SSBU Arena runs</summary>
        public bool UpdateToBegin => Kind == ArenaStateKind.UpdateAvailable && Installed && !GameRunning && !LauncherOpen && !SetupRunning && !PlayRunning;
        // ---- protocol 2's --os-status (as it was at the last look)
        /// <summary>SSBU Arena's game of this install runs (PlayAsync online follows it: "adopted")</summary>
        public bool GameRunning { get; internal set; }
        /// <summary>SSBU Arena's own window (its launcher, or a page) is open: settings-set and actions answer busy</summary>
        public bool LauncherOpen { get; internal set; }
        public bool SetupRunning { get; internal set; }
        public bool PlayRunning { get; internal set; }
        /// <summary>changes whenever SSBU Arena's settings change: read the settings again only when it changed</summary>
        public string SettingsRev { get; internal set; }

        // ---- PlayAsync (Starting / Playing, and the last one's end)
        public ArenaPlayInfo Play { get; internal set; }

        // ---- the latest release (at most one look at GitHub an hour)
        public ArenaRelease Latest { get; internal set; }
        public SemVer LatestVersion => Latest?.Version;
        /// <summary>the update is needed to play: the install is older than the hand-off (0.2.80), or the release says so</summary>
        public bool UpdateRequired { get; internal set; }
        /// <summary>(--os-status update_pending) an update of SSBU Arena's game began and has not ended well</summary>
        public bool UpdatePending { get; internal set; }
        /// <summary>SSBU Arena's launcher is the latest, its game is not: an update replaces the launcher first, and one that stopped after
        /// that (cancelled, no space, the game data refused) left the old game under the new version's number. The lobby refuses that game
        /// (error 2618-0201). Update brings it along, and so does the launcher's next opening (UpdateToBegin)</summary>
        public bool GameBehind { get; internal set; }
        /// <summary>GitHub did not answer the last look (the card still works with what is installed)</summary>
        public string ReleaseError { get; internal set; }

        // ---- a setup
        /// <summary>"install" or "update" while Installing (and on the Error of one)</summary>
        public string Operation { get; internal set; }
        public ArenaProgress Progress { get; internal set; }
        /// <summary>the last setup's result: installed, updated, repaired, up_to_date</summary>
        public string Result { get; internal set; }
        /// <summary>(--uninstall) the folders that go (dry run) or went, the ones kept (saves) and the ones left in place as not
        /// SSBU Arena's: show them, never say "everything is gone"</summary>
        public string[] Removed { get; internal set; }
        public string[] Kept { get; internal set; }
        public string[] Left { get; internal set; }
        /// <summary>the last setup was cancelled (it resumes at the next Install / Update)</summary>
        public bool Cancelled { get; internal set; }

        // ---- the error of the last setup (Kind Error)
        public int? ErrorCode { get; internal set; }
        /// <summary>the code's name (disk_space...), for a translated text</summary>
        public string ErrorName { get; internal set; }
        /// <summary>SSBU Arena's English sentence (the card's details)</summary>
        public string Message { get; internal set; }
        public ArenaOffer Offer { get; internal set; } = ArenaOffer.None;
        /// <summary>(protocol 2) the error line's "action": repair-files, repair-code, install-codecs, settings, setup, ticket (or null)</summary>
        public string ErrorAction { get; internal set; }
        /// <summary>(51 game_files, 52 codecs) what is wrong, in English</summary>
        public string[] Problems { get; internal set; }
        public string ErrorStep { get; internal set; }
        public double? NeedGb { get; internal set; }
        public double? FreeGb { get; internal set; }
        public string Drive { get; internal set; }

        // ---- before an install: where SSBU Arena will go by default ("SSBU Arena" beside the OpenSmash folder) and its drive's space
        public string HintDir { get; internal set; }
        public string HintDrive { get; internal set; }
        public double? HintFreeGb { get; internal set; }

        internal ArenaState Copy() => (ArenaState)MemberwiseClone();

        public override string ToString()
        {
            string s = Kind.ToString();
            if (Version != null) s += " v" + Version;
            if (Latest != null && Kind == ArenaStateKind.UpdateAvailable) s += " -> " + Latest.Version + (UpdateRequired ? " (required)" : "");
            if ((Kind == ArenaStateKind.Installing || Kind == ArenaStateKind.Starting) && Progress != null) s += " " + Operation + ": " + Progress;
            if (Kind == ArenaStateKind.Playing && Play != null) s += " " + Play;
            if (Kind == ArenaStateKind.Error) s += " " + ErrorCode + " " + ErrorName + " (" + Offer + (ErrorAction != null ? ", action " + ErrorAction : "") + "): " + Message;
            if (Result != null && Kind != ArenaStateKind.Installing) s += " [" + Result + "]";
            if (Cancelled) s += " [cancelled]";
            return s;
        }
    }

    /// <summary>the card's state, worked out (no process, no network)</summary>
    public static class ArenaCard
    {
        /// <summary>the first SSBU Arena with the hand-off's commands (--setup-from-opensmash, --os-status, --play-ranked)</summary>
        public static readonly SemVer MinHandoff = SemVer.Parse("0.2.80");

        /// <summary>the state from what --os-status said (null: no install found), the exe's own version (an install older than
        /// the hand-off is not asked: it would open its window) and the latest release (null: not known)</summary>
        public static ArenaState FromInstall(ArenaLine status, SemVer exeVersion, string exe, ArenaRelease latest, bool windows = true, string archive = null)
        {
            var s = new ArenaState { Latest = latest, Archive = archive };
            if (!windows || latest?.NotHere == true && status?.Installed != true && exe == null) { s.Kind = ArenaStateKind.NotSupported; return s; }
            if (exe != null && exeVersion != null && exeVersion < MinHandoff)
            {
                s.Installed = true; s.Exe = exe; s.Version = exeVersion; s.InstallDir = System.IO.Path.GetDirectoryName(exe);
                s.Kind = ArenaStateKind.UpdateAvailable; s.UpdateRequired = true;
                return s;
            }
            if (status == null || status.Installed != true) { s.Kind = ArenaStateKind.NotInstalled; return s; }
            s.Installed = true;
            s.Ready = status.Ready == true;
            s.InstallDir = status.InstallDir;
            s.Exe = status.Exe ?? exe;
            s.Version = SemVer.TryParse(status.Version, out var v) ? v : exeVersion;
            s.Commit = status.Commit; s.UpdatePending = status.UpdatePending == true; s.GameVersion = status.GameVersion; s.SharedFrom = status.SharedFrom;
            s.Protocol = status.Protocol ?? 1;
            s.Commands = status.Commands ?? Array.Empty<string>();
            s.GameRunning = status.GameRunning == true; s.LauncherOpen = status.LauncherOpen == true;
            s.SetupRunning = status.SetupRunning == true; s.PlayRunning = status.PlayRunning == true; s.SettingsRev = status.SettingsRev;
            s.Shaders = status.ShadersState;
            s.BenchOk = status.BenchOk; s.BenchCode = status.BenchCode; s.BenchReason = status.BenchReason;
            Settle(s);
            return s;
        }

        /// <summary>Ready, Incomplete or UpdateAvailable for an install that is there</summary>
        static void Settle(ArenaState s)
        {
            bool newer = s.Latest is { NotHere: false } && s.Version != null && s.Latest.Version > s.Version;
            s.UpdateRequired = newer && (s.Latest.Required || s.Latest.MinProtocol > s.Protocol);
            s.GameBehind = s.Ready && Behind(s);
            s.Kind = !s.Ready ? ArenaStateKind.Incomplete : newer || s.GameBehind ? ArenaStateKind.UpdateAvailable : ArenaStateKind.Ready;
        }

        /// <summary>the same version as the latest release, but an update that did not end, or files of another commit or another archive. SSBU Arena's own rule
        /// for its game (Updater.GameOutdated), so that its update has something to do. Not known (no release, no commit), or a version newer
        /// than the published one: no</summary>
        static bool Behind(ArenaState s)
        {
            if (s.Latest?.Version == null || s.Latest.NotHere || s.Version == null || s.Latest.Version > s.Version || s.Version > s.Latest.Version) return false;
            if (s.Archive != null && s.Latest.ExpectedSha256 != null && s.Archive != s.Latest.ExpectedSha256) return true;
            return s.Latest.Commit != null && (s.UpdatePending || IsCommit(s.Commit) && IsCommit(s.Latest.Commit)
                                                                 && !string.Equals(s.Commit, s.Latest.Commit, StringComparison.OrdinalIgnoreCase));
        }

        static bool IsCommit(string c) => c != null && c.Length == 40 && c.All(Uri.IsHexDigit);

        /// <summary>a setup begins: Installing, nothing of the last one's end kept</summary>
        public static ArenaState Begin(ArenaState s, string operation, ArenaProgress first = null)
        {
            var n = s.Copy();
            n.Kind = ArenaStateKind.Installing; n.Operation = operation; n.Progress = first ?? new ArenaProgress { Phase = "prepare", Percent = 0 };
            n.Result = null; n.Cancelled = false; ClearError(n);
            n.Removed = null; n.Kept = null; n.Left = null;
            return n;
        }

        public const string PrepareShaders = "prepare-shaders";

        /// <summary>while the shaders are prepared neither the percent goes back nor the time left rises, whatever the run says</summary>
        static ArenaProgress Onward(ArenaProgress before, ArenaProgress p)
        {
            if (before?.Phase != "shaders" || p.Phase != "shaders") return p;
            p.Percent = Math.Max(p.Percent, before.Percent);
            p.EtaSeconds = p.EtaSeconds is double now && before.EtaSeconds is double then ? Math.Min(now, then) : p.EtaSeconds ?? before.EtaSeconds;
            return p;
        }

        static void ClearError(ArenaState n)
        {
            n.ErrorCode = null; n.ErrorName = null; n.Message = null; n.Offer = ArenaOffer.None; n.ErrorStep = null; n.NeedGb = null; n.FreeGb = null; n.Drive = null;
            n.ErrorAction = null; n.Problems = null;
        }

        /// <summary>a PlayAsync begins: Starting (the last play's end and error not kept)</summary>
        public static ArenaState BeginPlay(ArenaState s, string mode, bool online)
        {
            var n = s.Copy();
            n.Kind = ArenaStateKind.Starting; n.Operation = "play"; n.Result = null; n.Cancelled = false; ClearError(n);
            n.Progress = new ArenaProgress { Phase = "prepare", Title = "Starting SSBU Arena", Indeterminate = true };
            n.Play = new ArenaPlayInfo { Mode = mode, Online = online };
            return n;
        }

        /// <summary>the state after one line of a running --play (protocol 2) or --play-ranked (protocol 1); a line that changes
        /// nothing gives s back. done ends at Ready (ArenaHandoff then looks at the install again), error at Error.</summary>
        public static ArenaState ApplyPlay(ArenaState s, ArenaLine l)
        {
            if (l == null) return s;
            ArenaState n;
            switch (l.Ev)
            {
                case "progress":
                    if (s.Kind == ArenaStateKind.Playing) return s;
                    n = s.Copy();
                    n.Kind = ArenaStateKind.Starting;
                    n.Progress = Onward(s.Progress, new ArenaProgress
                    {
                        Phase = l.Phase, Step = l.Step, Title = l.Title ?? n.Progress?.Title, Percent = Math.Max(0, Math.Min(100, l.Percent ?? 0)),
                        EtaSeconds = l.EtaSeconds, Detail = l.Detail, Indeterminate = l.Percent == null,
                    });
                    return n;
                case "play":
                    n = s.Copy();
                    n.Play = (s.Play ?? new ArenaPlayInfo()).Copy();
                    switch (l.State)
                    {
                        case "game_started":
                            n.Kind = ArenaStateKind.Playing; n.Progress = null;
                            n.Play.Online = l.Online ?? n.Play.Online; n.Play.GamePid = l.Pid; n.Play.Adopted = l.Adopted == true; n.Play.Exited = false;
                            break;
                        case "game_exited":
                            n.Play.Exited = true; n.Play.ExitCode = l.ExitCode; n.Play.Hint = l.Hint; n.Play.HintMessage = l.Hint != null ? l.Msg : null;
                            if (n.Kind != ArenaStateKind.Playing) n.Kind = ArenaStateKind.Playing;
                            if (n.Play.Mode == "play-ranked") n.Kind = ArenaStateKind.Ready;      // (v1: SSBU Arena's launcher stays, the card is free again)
                            break;
                        case "launcher": case "launching": case "sign_in":
                            n.Kind = ArenaStateKind.Starting;
                            n.Progress = new ArenaProgress
                            {
                                Phase = l.State, Indeterminate = true,
                                Title = l.State == "launcher" ? "SSBU Arena's launcher is getting ready" : l.State == "sign_in" ? "Sign in in SSBU Arena's window" : "Starting SSBU Arena",
                            };
                            break;
                        case "gave_up": n.Play.GaveUp = true; n.Kind = ArenaStateKind.Ready; n.Progress = null; break;
                        case "forwarded": n.Play.Forwarded = true; n.Kind = ArenaStateKind.Ready; n.Progress = null; break;
                        default: return s;
                    }
                    return n;
                case "info":
                    if (l.Renewed != true && l.Expiring != true && l.AccountChanged != true) return s;
                    n = s.Copy();
                    n.Play = (s.Play ?? new ArenaPlayInfo()).Copy();
                    if (l.Renewed == true) { n.Play.Renewed++; n.Play.TicketExpires = l.Expires ?? n.Play.TicketExpires; n.Play.Expiring = false; }
                    if (l.Expiring == true) n.Play.Expiring = true;
                    if (l.AccountChanged == true) n.Play.AccountChanged = true;
                    return n;
                case "crash_report":
                    n = s.Copy();
                    n.Play = (s.Play ?? new ArenaPlayInfo()).Copy();
                    n.Play.Crash = ArenaCrashReport.From(l);
                    return n;
                case "done":
                    n = s.Copy();
                    n.Play = (s.Play ?? new ArenaPlayInfo()).Copy();
                    n.Play.Result = l.Result; n.Play.Secs = l.Secs; n.Play.ExitCode = l.ExitCode ?? n.Play.ExitCode;
                    n.Kind = ArenaStateKind.Ready; n.Progress = null; n.Result = l.Result;
                    return n;
                case "error":
                {
                    n = Apply(s, l);
                    n.Operation = "play"; n.Progress = null;
                    return n;
                }
                default: return s;
            }
        }

        /// <summary>the state after one line of a running setup (a line that changes nothing gives s back)</summary>
        public static ArenaState Apply(ArenaState s, ArenaLine l)
        {
            if (l == null) return s;
            switch (l.Ev)
            {
                case "start":
                {
                    var n = s.Kind == ArenaStateKind.Installing ? s.Copy() : Begin(s, s.Operation ?? "install");
                    return n;
                }
                case "progress":
                {
                    var n = s.Kind == ArenaStateKind.Installing ? s.Copy() : Begin(s, s.Operation ?? "install");
                    n.Progress = l.Phase == "bench"
                        ? new ArenaProgress { Phase = l.Phase, Step = l.Step, Title = l.Title ?? n.Progress?.Title, Percent = Math.Max(0, Math.Min(100, l.Percent ?? 0)), EtaSeconds = l.EtaSeconds, Detail = l.Detail }
                        : Onward(s.Progress, new ArenaProgress
                    {
                        Phase = l.Phase, Step = l.Step, Title = l.Title ?? n.Progress?.Title, Percent = Math.Max(0, Math.Min(100, l.Percent ?? n.Progress?.Percent ?? 0)),
                        EtaSeconds = l.EtaSeconds, Detail = l.Detail,
                    });
                    return n;
                }
                case "info":
                {
                    if (l.InstallDir == null) return s;
                    var n = s.Copy();
                    n.InstallDir = l.InstallDir;
                    return n;
                }
                case "done":
                {
                    var n = s.Copy();
                    ClearError(n);
                    n.Installed = true; n.Ready = l.Result != "dry_run" || n.Ready;
                    n.InstallDir = l.InstallDir ?? n.InstallDir; n.Exe = l.Exe ?? n.Exe;
                    if (SemVer.TryParse(l.Version, out var v)) n.Version = v;
                    n.Shaders = l.ShadersState ?? n.Shaders; n.Archive = null;
                    n.Commit = l.Commit; n.UpdatePending = false;   // (not the ones from before the setup)
                    n.GameVersion = l.GameVersion ?? n.GameVersion; n.SharedFrom = l.SharedFrom ?? n.SharedFrom;
                    n.Result = l.Result;
                    n.Removed = l.Removed ?? l.Remove; n.Kept = l.Kept; n.Left = l.Left;
                    if (l.BenchOk.HasValue) { n.BenchOk = l.BenchOk; n.BenchCode = l.BenchCode; n.BenchReason = l.BenchReason; }
                    if (l.Eligible.HasValue)
                    {
                        n.LastBenchmark = new ArenaBenchResult
                        {
                            Result = l.Result, Eligible = l.Eligible == true, FallbackUsed = l.FallbackUsed == true,
                            AppliedScale = l.AppliedScale, AppliedBlackBg = l.AppliedBlackBg == true, AppliedLabel = l.AppliedLabel,
                            FpsAvg = l.FpsAvg, FpsLow1 = l.FpsLow1, LatePct = l.LatePct, RbMsAvg = l.RbMsAvg, RbOverPct = l.RbOverPct,
                            FailFast = l.FailFast == true, Reason = l.Reason, Summary = l.Summary, Attempts = l.Attempts ?? Array.Empty<string>(),
                        };
                    }
                    n.Progress = new ArenaProgress { Phase = "finish", Title = n.Progress?.Title, Percent = 100 };
                    Settle(n);
                    return n;
                }
                case "error":
                {
                    var n = s.Copy();
                    int code = l.Code ?? ArenaCodes.Internal;
                    n.Kind = code == ArenaCodes.NotSupported ? ArenaStateKind.NotSupported : ArenaStateKind.Error;
                    n.ErrorCode = code; n.ErrorName = l.Error ?? ArenaCodes.Name(code); n.Message = l.Msg; n.Offer = ArenaCodes.OfferFor(code, l.Action);
                    n.ErrorStep = l.Step; n.NeedGb = l.NeedGb; n.FreeGb = l.FreeGb; n.Drive = l.Drive;
                    n.ErrorAction = l.Action; n.Problems = l.Problems ?? l.Missing;
                    return n;
                }
                case "status":
                {
                    var n = FromInstall(l, null, l.Exe, s.Latest, true, s.Archive);
                    n.ReleaseError = s.ReleaseError; n.HintDir = s.HintDir; n.HintDrive = s.HintDrive; n.HintFreeGb = s.HintFreeGb;
                    return n;
                }
                default: return s;      // (an ev of a later version)
            }
        }

        /// <summary>an error the card shows that SSBU-Arena.exe did not print (the download, a process that did not start or
        /// stopped without its error line)</summary>
        public static ArenaState Failed(ArenaState s, int code, string msg)
        {
            var n = s.Copy();
            n.Kind = code == ArenaCodes.NotSupported ? ArenaStateKind.NotSupported : ArenaStateKind.Error;
            n.ErrorCode = code; n.ErrorName = ArenaCodes.Name(code); n.Message = msg; n.Offer = ArenaCodes.Offer(code);
            n.ErrorStep = null; n.NeedGb = null; n.FreeGb = null; n.Drive = null; n.ErrorAction = null; n.Problems = null;
            return n;
        }

        /// <summary>"SSBU Arena" beside the OpenSmash folder (SSBU Arena's own default, when it can write there) and its drive's free GB</summary>
        public static (string Dir, string Drive, double? FreeGb) Hint(string openSmashRoot)
        {
            try
            {
                string parent = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(openSmashRoot).TrimEnd('\\', '/'));
                if (parent == null) return (null, null, null);
                string dir = System.IO.Path.Combine(parent, "SSBU Arena"), drive = DriveOf(parent);
                double? free = null;
                try { free = Math.Round(new System.IO.DriveInfo(drive).AvailableFreeSpace / 1073741824.0, 1); } catch { }
                return (dir, drive, free);
            }
            catch { return (null, null, null); }
        }

        /// <summary>the drive a folder is on: C:\, or where its file system is mounted (macOS, Linux)</summary>
        static string DriveOf(string dir)
        {
            if (OperatingSystem.IsWindows()) return System.IO.Path.GetPathRoot(dir);
            bool On(string m) => m == "/" || dir == m || dir.StartsWith(m + "/", StringComparison.Ordinal);
            return System.IO.DriveInfo.GetDrives().Select(d => d.Name).Where(On).OrderByDescending(m => m.Length).FirstOrDefault() ?? "/";
        }
    }
}
