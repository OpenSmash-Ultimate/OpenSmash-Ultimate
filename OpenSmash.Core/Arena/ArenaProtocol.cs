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
//            update_pending; protocol 2 adds protocol, commands (read here already, nothing of v2 is used yet)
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
        RepairOpenSmashFiles,  // game_files_invalid: show msg, repair OpenSmash's game files
        FreeSpace,             // disk_space: "Free N GB on X:"
        OtherFolder,           // install_dir_invalid: another folder (installDir of InstallAsync)
        Install,               // not_installed
        Hide,                  // not_supported (Wine / Proton / CrossOver): hide the card
    }

    /// <summary>the exit codes (also "code" and "error" of an error line)</summary>
    public static class ArenaCodes
    {
        public const int Ok = 0, BadArguments = 2, Busy = 3, GameRunning = 4, OpenSmashNotFound = 10, GameFilesInvalid = 11,
                         GameVersionUnsupported = 12, DiskSpace = 13, InstallDirInvalid = 14, DownloadFailed = 20, ToolsFailed = 21,
                         InstallFailed = 30, BuildFailed = 31, NotInstalled = 40, LaunchFailed = 41, NotSupported = 60, Internal = 70;

        static readonly Dictionary<int, (string Name, ArenaOffer Offer)> Codes = new Dictionary<int, (string, ArenaOffer)>
        {
            [Ok] = ("ok", ArenaOffer.Play), [BadArguments] = ("bad_arguments", ArenaOffer.None), [Busy] = ("busy", ArenaOffer.CloseArena),
            [GameRunning] = ("game_running", ArenaOffer.CloseGame), [OpenSmashNotFound] = ("opensmash_not_found", ArenaOffer.FinishOpenSmashSetup),
            [GameFilesInvalid] = ("game_files_invalid", ArenaOffer.RepairOpenSmashFiles), [GameVersionUnsupported] = ("game_version_unsupported", ArenaOffer.None),
            [DiskSpace] = ("disk_space", ArenaOffer.FreeSpace), [InstallDirInvalid] = ("install_dir_invalid", ArenaOffer.OtherFolder),
            [DownloadFailed] = ("download_failed", ArenaOffer.RetryLater), [ToolsFailed] = ("tools_failed", ArenaOffer.Retry),
            [InstallFailed] = ("install_failed", ArenaOffer.Retry), [BuildFailed] = ("build_failed", ArenaOffer.Retry),
            [NotInstalled] = ("not_installed", ArenaOffer.Install), [LaunchFailed] = ("launch_failed", ArenaOffer.Retry),
            [NotSupported] = ("not_supported", ArenaOffer.Hide), [Internal] = ("internal_error", ArenaOffer.Retry),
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
                if (r.TryGetProperty("commands", out var c) && c.ValueKind == JsonValueKind.Array)
                    l.Commands = c.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToArray();
                return l;
            }
            catch (JsonException) { return null; }
        }

        static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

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
