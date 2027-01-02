// SPDX-License-Identifier: GPL-3.0-or-later
// The lines SSBU-Arena.exe prints for OpenSmash (the hand-off protocol, docs: SSBU Arena's ARENA_HANDOFF_CONTRACT.md, v1 in
// SSBU Arena 0.2.80): one JSON object per line, ASCII only, with "v" (the protocol's version) and "ev":
//   start    op, arena (version), pid
//   info     msg, sometimes install_dir, priority
//   progress phase (prepare, download, tools, check, install, build, finish), step, title, percent (0-100), eta_s (or null), detail
//   done     ok:true, code:0, result (installed, updated, repaired, up_to_date, dry_run), install_dir, exe, version, game_version,
//            shared_from, cleanup, secs
//   error    ok:false, code, error, msg (an English sentence for the player), sometimes step, need_gb, free_gb, drive
//   status   (--os-status) installed, ready, version, commit, install_dir, build_dir, exe, game_version, shared_from, cleanup,
//            update_pending; protocol 2 adds protocol, min_protocol, commands, game_running, launcher_open, setup_running,
//            play_running, settings_rev
// Protocol 2 (SSBU Arena 0.2.81+, docs/ARENA.md) adds: error "action" (what fixes it) and codes 50-56 (--play); play
// (state game_started / game_exited, online, pid, adopted, exit_code, hint, msg); info renewed / expires / expiring /
// account_changed; crash_report (kind, send, product, stamp, crash_file, log_file, exception, stack, gpu, version, commit,
// windows, exit_code); settings (--settings-get / --settings-set: ArenaSettings.cs reads Raw); page (state, page, handoff).
// Unknown keys and unknown "ev" values are ignored (Arena adds them without changing "v"). Nothing here starts a process.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace OpenSmash.Core.Arena
{
    /// <summary>what the card offers for an exit code (the contract's 5.2)</summary>
    public enum ArenaOffer
    {
        None,                  // nothing to press (a bug on the calling side: bad_arguments)
        Play,                  // 0
        Retry,                 // the same command again (it resumes): install_failed, build_failed, tools_failed, launch_failed, internal_error
        RetryLater,            // download_failed: GitHub did not answer
        CloseArena,            // busy: "Close SSBU Arena, then retry"
        CloseGame,             // game_running: "Close the game, then retry"
        FinishOpenSmashSetup,  // opensmash_not_found
        RepairOpenSmashFiles,  // game_files_invalid, opensmash_data_damaged (action "opensmash_files"): show msg, verify / dump OpenSmash's game files
        FreeSpace,             // disk_space: "Free N GB on X:"
        OtherFolder,           // install_dir_invalid: another folder (installDir of InstallAsync)
        Install,               // not_installed
        Hide,                  // not_supported (Wine / Proton / CrossOver): hide the card
        // protocol 2 (--play's codes 50-56 and the "action" of its error lines)
        OpenSettings,          // online_settings (action "settings"): SSBU Arena's settings (the Settings tab, or OpenPageAsync("settings:online"))
        RepairFiles,           // game_files, arena_menu (action "repair-files"): RunActionAsync("repair-files"); arena_menu may also play with AllowOriginalMenu
        InstallCodecs,         // codecs (action "install-codecs"): RunActionAsync("install-codecs")
        RepairCode,            // game_code (action "repair-code"): RunActionAsync("repair-code")
        Setup,                 // shared_data (action "setup"): InstallAsync() again (it links OpenSmash's game files again)
        NewTicket,             // no_pass (action "ticket"): Play again (a fresh ticket; PlayAsync already retried once by itself)
        RunBenchmark,          // benchmark_required (action "benchmark"): RunActionAsync("benchmark")
        SignIn,                // (OpenSmash's own) online play without an OpenSmash sign-in: "Sign in to play ranked" (or play offline)
    }

    /// <summary>the exit codes (also "code" and "error" of an error line)</summary>
    public static class ArenaCodes
    {
        public const int Ok = 0, BadArguments = 2, Busy = 3, GameRunning = 4, OpenSmashNotFound = 10, GameFilesInvalid = 11,
                         GameVersionUnsupported = 12, DiskSpace = 13, InstallDirInvalid = 14, OpenSmashDataDamaged = 15, DownloadFailed = 20, ToolsFailed = 21,
                         InstallFailed = 30, BuildFailed = 31, NotInstalled = 40, LaunchFailed = 41, NotSupported = 60, Internal = 70,
                         // protocol 2, --play
                         OnlineSettings = 50, GameFiles = 51, Codecs = 52, ArenaMenu = 53, GameCode = 54, SharedData = 55, NoPass = 56, BenchmarkRequired = 58;

        static readonly Dictionary<int, (string Name, ArenaOffer Offer)> Codes = new Dictionary<int, (string, ArenaOffer)>
        {
            [Ok] = ("ok", ArenaOffer.Play), [BadArguments] = ("bad_arguments", ArenaOffer.None), [Busy] = ("busy", ArenaOffer.CloseArena),
            [GameRunning] = ("game_running", ArenaOffer.CloseGame), [OpenSmashNotFound] = ("opensmash_not_found", ArenaOffer.FinishOpenSmashSetup),
            [GameFilesInvalid] = ("game_files_invalid", ArenaOffer.RepairOpenSmashFiles), [GameVersionUnsupported] = ("game_version_unsupported", ArenaOffer.None),
            [DiskSpace] = ("disk_space", ArenaOffer.FreeSpace), [InstallDirInvalid] = ("install_dir_invalid", ArenaOffer.OtherFolder),
            [OpenSmashDataDamaged] = ("opensmash_data_damaged", ArenaOffer.RepairOpenSmashFiles),   // (0.2.81)
            [DownloadFailed] = ("download_failed", ArenaOffer.RetryLater), [ToolsFailed] = ("tools_failed", ArenaOffer.Retry),
            [InstallFailed] = ("install_failed", ArenaOffer.Retry), [BuildFailed] = ("build_failed", ArenaOffer.Retry),
            [NotInstalled] = ("not_installed", ArenaOffer.Install), [LaunchFailed] = ("launch_failed", ArenaOffer.Retry),
            [NotSupported] = ("not_supported", ArenaOffer.Hide), [Internal] = ("internal_error", ArenaOffer.Retry),
            [OnlineSettings] = ("online_settings", ArenaOffer.OpenSettings), [GameFiles] = ("game_files", ArenaOffer.RepairFiles),
            [Codecs] = ("codecs", ArenaOffer.InstallCodecs), [ArenaMenu] = ("arena_menu", ArenaOffer.RepairFiles),
            [GameCode] = ("game_code", ArenaOffer.RepairCode), [SharedData] = ("shared_data", ArenaOffer.Setup), [NoPass] = ("no_pass", ArenaOffer.NewTicket),
            [BenchmarkRequired] = ("benchmark_required", ArenaOffer.RunBenchmark),
        };

        /// <summary>what the card offers for an error line's "action" (protocol 2); null action: the code's offer</summary>
        public static ArenaOffer OfferFor(int code, string action) => action switch
        {
            "settings" => ArenaOffer.OpenSettings,
            "repair-files" => ArenaOffer.RepairFiles,
            "install-codecs" => ArenaOffer.InstallCodecs,
            "repair-code" => ArenaOffer.RepairCode,
            "setup" => ArenaOffer.Setup,
            "ticket" => ArenaOffer.NewTicket,
            "benchmark" => ArenaOffer.RunBenchmark,
            "opensmash_files" => ArenaOffer.RepairOpenSmashFiles,   // (0.2.81, code 15: nothing SSBU Arena can repair)
            _ => Offer(code),
        };

        /// <summary>the code's name ("disk_space"); "internal_error" for a code the contract does not list</summary>
        public static string Name(int code) => Codes.TryGetValue(code, out var c) ? c.Name : "internal_error";

        /// <summary>what the card offers; Retry for a code the contract does not list (a newer Arena's)</summary>
        public static ArenaOffer Offer(int code) => Codes.TryGetValue(code, out var c) ? c.Offer : ArenaOffer.Retry;

        public static IEnumerable<int> All => Codes.Keys;
    }

    /// <summary>one line of SSBU-Arena.exe, parsed. Fields a line does not have are null.</summary>
    public sealed class ArenaLine
    {
        public int V;
        public string Ev, Raw;
        public string Op, Arena, Msg, Phase, Step, Title, Detail, Result, Error, InstallDir, BuildDir, Exe, Version, Commit, GameVersion,
                      SharedFrom, Cleanup, Priority, Drive;
        public double? Percent, EtaSeconds, Secs, NeedGb, FreeGb;
        public int? Code, Pid, Protocol;
        public bool? Ok, Installed, Ready, UpdatePending;
        public string[] Commands;
        // ---- protocol 2
        /// <summary>error: what fixes it (repair-files, repair-code, install-codecs, settings, setup, ticket) or null</summary>
        public string Action;
        /// <summary>play / page: state (game_started, game_exited; v1 also launcher, sign_in, launching, gave_up, forwarded; page: open)</summary>
        public string State, Hint, Page, Handoff, Kind, Product, Stamp, CrashFile, LogFile, Exception, Stack, Gpu, Windows, SettingsRev, ShadersState, Why, Rev;
        public int? MinProtocol, ExitCode;
        public long? Expires;
        public bool? Online, Adopted, Renewed, Expiring, AccountChanged, Send, GameRunning, LauncherOpen, SetupRunning, PlayRunning;
        /// <summary>error / info: problems (51), missing (52)</summary>
        public string[] Problems, Missing;
        /// <summary>--uninstall's done: what goes (dry run: remove) or went (removed), what was kept (the saves), what was left
        /// in place as not SSBU Arena's (left)</summary>
        public string[] Remove, Removed, Kept, Left;
        /// <summary>--os-status / --action benchmark fields</summary>
        public bool? BenchOk, Eligible, FallbackUsed, AppliedBlackBg, FailFast;
        public string BenchCode, BenchReason, AppliedScale, AppliedLabel, Reason, Summary, Override;
        public double? FpsAvg, FpsLow1, LatePct, RbMsAvg, RbOverPct;
        public int? Attempt, AttemptsTotal;
        public string[] Attempts;

        /// <summary>a line printed by SSBU-Arena.exe, or null when it is not one of the protocol's (empty, not JSON, no "ev")</summary>
        public static ArenaLine Parse(string line)
        {
            line = line?.Trim();
            if (string.IsNullOrEmpty(line) || line[0] != '{') return null;
            try
            {
                using var d = JsonDocument.Parse(line);
                var r = d.RootElement;
                if (r.ValueKind != JsonValueKind.Object) return null;
                var l = new ArenaLine { Raw = line, Ev = Str(r, "ev"), V = (int)(Num(r, "v") ?? 0) };
                if (l.Ev == null) return null;
                l.Op = Str(r, "op"); l.Arena = Str(r, "arena"); l.Msg = Str(r, "msg"); l.Phase = Str(r, "phase"); l.Step = Str(r, "step");
                l.Title = Str(r, "title"); l.Detail = Str(r, "detail"); l.Result = Str(r, "result"); l.Error = Str(r, "error");
                l.InstallDir = Str(r, "install_dir"); l.BuildDir = Str(r, "build_dir"); l.Exe = Str(r, "exe"); l.Version = Str(r, "version");
                l.Commit = Str(r, "commit"); l.GameVersion = Str(r, "game_version"); l.SharedFrom = Str(r, "shared_from"); l.Cleanup = Str(r, "cleanup");
                l.Priority = Str(r, "priority"); l.Drive = Str(r, "drive");
                l.Percent = Num(r, "percent"); l.EtaSeconds = Num(r, "eta_s"); l.Secs = Num(r, "secs"); l.NeedGb = Num(r, "need_gb"); l.FreeGb = Num(r, "free_gb");
                l.Code = (int?)Num(r, "code"); l.Pid = (int?)Num(r, "pid"); l.Protocol = (int?)Num(r, "protocol");
                l.Ok = Bool(r, "ok"); l.Installed = Bool(r, "installed"); l.Ready = Bool(r, "ready"); l.UpdatePending = Bool(r, "update_pending");
                l.Commands = Strs(r, "commands");
                l.Action = Str(r, "action"); l.State = Str(r, "state"); l.Hint = Str(r, "hint"); l.Page = Str(r, "page"); l.Handoff = Str(r, "handoff");
                l.Kind = Str(r, "kind"); l.Product = Str(r, "product"); l.Stamp = Str(r, "stamp"); l.CrashFile = Str(r, "crash_file"); l.LogFile = Str(r, "log_file");
                l.Exception = Str(r, "exception"); l.Stack = Str(r, "stack"); l.Gpu = Str(r, "gpu"); l.Windows = Str(r, "windows");
                l.SettingsRev = Str(r, "settings_rev"); l.ShadersState = Str(r, "shaders_state"); l.Why = Str(r, "why"); l.Rev = Str(r, "rev");
                l.MinProtocol = (int?)Num(r, "min_protocol"); l.ExitCode = (int?)Num(r, "exit_code"); l.Expires = (long?)Num(r, "expires");
                l.Online = Bool(r, "online"); l.Adopted = Bool(r, "adopted"); l.Renewed = Bool(r, "renewed"); l.Expiring = Bool(r, "expiring");
                l.AccountChanged = Bool(r, "account_changed"); l.Send = Bool(r, "send"); l.GameRunning = Bool(r, "game_running");
                l.LauncherOpen = Bool(r, "launcher_open"); l.SetupRunning = Bool(r, "setup_running"); l.PlayRunning = Bool(r, "play_running");
                l.Problems = Strs(r, "problems"); l.Missing = Strs(r, "missing");
                l.Remove = Strs(r, "remove"); l.Removed = Strs(r, "removed"); l.Kept = Strs(r, "kept"); l.Left = Strs(r, "left");
                l.BenchOk = Bool(r, "bench_ok"); l.BenchCode = Str(r, "bench_code"); l.BenchReason = Str(r, "bench_reason");
                l.Eligible = Bool(r, "eligible"); l.FallbackUsed = Bool(r, "fallback_used"); l.AppliedScale = Str(r, "applied_scale");
                l.AppliedBlackBg = Bool(r, "applied_black_bg"); l.AppliedLabel = Str(r, "applied_label"); l.FailFast = Bool(r, "fail_fast");
                l.FpsAvg = Num(r, "fps_avg"); l.FpsLow1 = Num(r, "fps_low1"); l.LatePct = Num(r, "late_pct");
                l.RbMsAvg = Num(r, "rb_ms_avg"); l.RbOverPct = Num(r, "rb_over_pct");
                l.Reason = Str(r, "reason"); l.Summary = Str(r, "summary"); l.Override = Str(r, "override");
                l.Attempt = (int?)Num(r, "attempt"); l.AttemptsTotal = (int?)Num(r, "attempts_total");
                l.Attempts = Strs(r, "attempts");
                return l;
            }
            catch (JsonException) { return null; }
        }

        static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static string[] Strs(JsonElement e, string n) =>
            e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToArray() : null;

        static double? Num(JsonElement e, string n)
        {
            if (!e.TryGetProperty(n, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double x)) return x;
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return x;
            return null;
        }

        static bool? Bool(JsonElement e, string n) =>
            e.TryGetProperty(n, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;

        public override string ToString() => Raw ?? Ev;
    }
}
