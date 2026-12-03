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
        UpdateAvailable,   // Installed < Latest (UpdateRequired: Play stays off): Update
        Ready,             // Play
        // Starting and Playing: for Play() (SSBU Arena's protocol v2, --play): not set by anything yet
        Starting,
        Playing,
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

        public override string ToString() => $"{Phase} {Percent:0.#}% {Title}" + (EtaSeconds is double e ? $" ~{Math.Round(e / 60)} min" : "") + (Detail != null ? " " + Detail : "");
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

        // ---- the latest release (at most one look at GitHub an hour)
        public ArenaRelease Latest { get; internal set; }
        public SemVer LatestVersion => Latest?.Version;
        /// <summary>the update is needed to play: the install is older than the hand-off (0.2.80), or the release says so</summary>
        public bool UpdateRequired { get; internal set; }
        /// <summary>GitHub did not answer the last look (the card still works with what is installed)</summary>
        public string ReleaseError { get; internal set; }

        // ---- a setup
        /// <summary>"install" or "update" while Installing (and on the Error of one)</summary>
        public string Operation { get; internal set; }
        public ArenaProgress Progress { get; internal set; }
        /// <summary>the last setup's result: installed, updated, repaired, up_to_date</summary>
        public string Result { get; internal set; }
        /// <summary>the last setup was cancelled (it resumes at the next Install / Update)</summary>
        public bool Cancelled { get; internal set; }

        // ---- the error of the last setup (Kind Error)
        public int? ErrorCode { get; internal set; }
        /// <summary>the code's name (disk_space...), for a translated text</summary>
        public string ErrorName { get; internal set; }
        /// <summary>SSBU Arena's English sentence (the card's details)</summary>
        public string Message { get; internal set; }
        public ArenaOffer Offer { get; internal set; } = ArenaOffer.None;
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
            if (Kind == ArenaStateKind.Installing && Progress != null) s += " " + Operation + ": " + Progress;
            if (Kind == ArenaStateKind.Error) s += " " + ErrorCode + " " + ErrorName + " (" + Offer + "): " + Message;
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
        public static ArenaState FromInstall(ArenaLine status, SemVer exeVersion, string exe, ArenaRelease latest, bool windows = true)
        {
            var s = new ArenaState { Latest = latest };
            if (!windows) { s.Kind = ArenaStateKind.NotSupported; return s; }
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
            s.Commit = status.Commit; s.GameVersion = status.GameVersion; s.SharedFrom = status.SharedFrom;
            s.Protocol = status.Protocol ?? 1;
            s.Commands = status.Commands ?? Array.Empty<string>();
            Settle(s);
            return s;
        }

        /// <summary>Ready, Incomplete or UpdateAvailable for an install that is there</summary>
        static void Settle(ArenaState s)
        {
            bool newer = s.Latest != null && s.Version != null && s.Latest.Version > s.Version;
            s.UpdateRequired = newer && (s.Latest.Required || s.Latest.MinProtocol > s.Protocol);
            s.Kind = !s.Ready ? ArenaStateKind.Incomplete : newer ? ArenaStateKind.UpdateAvailable : ArenaStateKind.Ready;
        }

        /// <summary>a setup begins: Installing, nothing of the last one's end kept</summary>
        public static ArenaState Begin(ArenaState s, string operation, ArenaProgress first = null)
        {
            var n = s.Copy();
            n.Kind = ArenaStateKind.Installing; n.Operation = operation; n.Progress = first ?? new ArenaProgress { Phase = "prepare", Percent = 0 };
            n.Result = null; n.Cancelled = false; ClearError(n);
            return n;
        }

        static void ClearError(ArenaState n)
        {
            n.ErrorCode = null; n.ErrorName = null; n.Message = null; n.Offer = ArenaOffer.None; n.ErrorStep = null; n.NeedGb = null; n.FreeGb = null; n.Drive = null;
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
                    n.Progress = new ArenaProgress
                    {
                        Phase = l.Phase, Step = l.Step, Title = l.Title ?? n.Progress?.Title, Percent = Math.Max(0, Math.Min(100, l.Percent ?? n.Progress?.Percent ?? 0)),
                        EtaSeconds = l.EtaSeconds, Detail = l.Detail,
                    };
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
                    n.GameVersion = l.GameVersion ?? n.GameVersion; n.SharedFrom = l.SharedFrom ?? n.SharedFrom;
                    n.Result = l.Result;
                    n.Progress = new ArenaProgress { Phase = "finish", Title = n.Progress?.Title, Percent = 100 };
                    Settle(n);
                    return n;
                }
                case "error":
                {
                    var n = s.Copy();
                    int code = l.Code ?? ArenaCodes.Internal;
                    n.Kind = code == ArenaCodes.NotSupported ? ArenaStateKind.NotSupported : ArenaStateKind.Error;
                    n.ErrorCode = code; n.ErrorName = l.Error ?? ArenaCodes.Name(code); n.Message = l.Msg; n.Offer = ArenaCodes.Offer(code);
                    n.ErrorStep = l.Step; n.NeedGb = l.NeedGb; n.FreeGb = l.FreeGb; n.Drive = l.Drive;
                    return n;
                }
                case "status":
                {
                    var n = FromInstall(l, null, l.Exe, s.Latest);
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
            n.ErrorStep = null; n.NeedGb = null; n.FreeGb = null; n.Drive = null;
            return n;
        }

        /// <summary>"SSBU Arena" beside the OpenSmash folder (SSBU Arena's own default, when it can write there) and its drive's free GB</summary>
        public static (string Dir, string Drive, double? FreeGb) Hint(string openSmashRoot)
        {
            try
            {
                string parent = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(openSmashRoot).TrimEnd('\\', '/'));
                if (parent == null) return (null, null, null);
                string dir = System.IO.Path.Combine(parent, "SSBU Arena"), drive = System.IO.Path.GetPathRoot(dir);
                double? free = null;
                try { free = Math.Round(new System.IO.DriveInfo(drive).AvailableFreeSpace / 1073741824.0, 1); } catch { }
                return (dir, drive, free);
            }
            catch { return (null, null, null); }
        }
    }
}
