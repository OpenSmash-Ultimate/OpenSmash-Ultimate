// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.0) The complete save: before the game starts, with the game closed, the save gets what the game gives along the way
// already given AND already shown, so the game has nothing new to announce (no "new challenger", no "joined the battle",
// no unlocked song or stage notice, no milestone, no Challenges board panel to reveal). SSBU Arena's launcher does the same
// (tools/launcher/arena/BaseSave.cs, Ensure + FirstStartIn + Complete, on by default since its 0.2.47); this is its port.
//
// What is written, in system_data.bin (13.0.5: 0x5b4af8 bytes, format 0x1b at +4, +8 the version that last wrote it,
// 0xd005). Only bits are SET (never cleared), only where missing:
//  - Fighters: 8 bytes per fighter at FLAGS by save_no (ui_chara_db; 0 Mario ... 73 Mii Gunner): [0] 1 = selectable,
//    [1..3] the challenger state (cleared), [4] the order the fighters were met (the next one when it has none, as
//    tools/unlock_all.py). The DLC fighters (74 and up) are never touched: the game sets them from the add-on contents.
//  - Milestones: dated records of 8 bytes at MILESTONES (bits 0-11 year, 12-15 month, 16-20 day, 21-25 hour, 26-31
//    minute, 32-37 second, 48-55 how, 63 set) and a "reached" bit per record at MILESTONES_REACHED (what the game checks
//    before it announces one). Records 0 (the first start) and 2..65 (the ones the game writes at the next start once
//    every base-game fighter is unlocked, how 4) and 133, 134 (the Challenges board's "panels" milestones, how 2) are
//    written dated now where missing, and their bits set. Their rewards (gold, hammers, a spirit) are not given.
//  - Challenges (the board, 124 panels): 3 bits per challenge at CHALLENGES: +0 cleared, +1 shown (panel revealed and
//    its reward given); +2 (a hammer's mark) left as it is.
//  - Music: every base-game song (ui_bgm_db, not DLC) owned at BGM_OWNED and known at BGM_KNOWN (a song owned but not
//    known is announced as new).
//  - Mii Fighter outfits not sold as add-ons (hats at HATS, bodies at BODIES), the Vault's movies (MOVIES), the
//    "how to play" pages a mode shows the first time (HELP, marked read).
//  - NOTICES (+0x328) bit 4: the "Well done! Spirit Board with up to 4 players" notice, as already shown. Found in the
//    game (13.0.5, 2026-12-13): on a save completed without it the game showed that notice at the next start and, once
//    it was dismissed, set this bit and nothing else of the 0x20 block; every played save sampled has it.
//  - Repair: tools/unlock_all.py and Unlock-All-Fighters.ps1 before 0.6.0 wrote Dark Samus's "joined" record (how 3, bit
//    63) at 0x54fec8, 8 bytes before the milestone table (they took 0x54fea8 for its start), which the game keeps 0:
//    such a record there is cleared (OldDarkSamus). Their other records landed inside the table, as milestones 3-67.
// Never touched: the DLC entries, the profile icon (u16 at 0x424080), name tags, rule sets, settings, online data,
// records, replays, spirits, gold, Mii fighters, the mastery points (kept by the lobby, not in the save) and the
// game's GSP. The masks come from 13.0.5's own lists (tools/complete_save_masks.py prints them from your data.arc and
// --check compares them with these); the offsets were checked on 13.0.5's code: its save section table builder is the
// same code as 13.0.4's, where SSBU Arena found them (SAVE_060_1312.md).
//
// When: Apply, before each start of the game (Windows launcher: GameFolder.StartGame; OpenSmash.Avalonia: GameLaunch),
// only with the game closed (no live save/<user>.work.<pid> folder, no game process of this folder), no save commit
// pending (save/<user>.commit: the game finishes it at its next start) and the save journal's lock free (runtime/hle_fs.c:
// the named mutex Local\ssbu-save-journal on Windows, save/<user>.lock elsewhere). A save of another size, format or
// version, or a game other than 13.0.5 (dump/exefs/main's build id), is left as it is. Nothing to do: nothing written.
// Else a copy first: save_backups/system_data.bin.before-complete-<time> (beside save/, as tools/unlock_all.py's), then
// the new save written beside the old one and moved over it.
// On by default; config/complete_save.txt "off" (Settings > Save) turns it off; SSBU_COMPLETE_SAVE=1 / 0 wins over both.
// Unlock all fighters (Settings > Save, its own setting): with the complete save off, only the fighters' part (the same as
// tools/unlock_all.py: the base-game fighters 0..73 selectable, no challenger left, the fighter milestones 0 and 2..65
// marked as already shown, the old tool's misplaced record cleared). The DLC fighters stay the game's. Same rules as above
// (game closed, lock free, backup save_backups/system_data.bin.before-unlock-<time>, nothing to do: nothing written).
// On by default; config/unlock_fighters.txt "off" turns it off; SSBU_UNLOCK_FIGHTERS=1 / 0 wins. With the complete save
// on the fighters are always unlocked (they are part of it).
// A first start without a save: OpenSmash.Avalonia/Core/FirstSave.cs has the game make one first, on a folder of its own, and TakeFirst
// completes it and gives it to the player. Where that does not work the game makes it itself, and the next start completes it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace OpenSmash.Core
{
    public static class CompleteSave
    {
        public const string SettingFile = "complete_save.txt", EnvName = "SSBU_COMPLETE_SAVE", UnlockSettingFile = "unlock_fighters.txt", UnlockEnvName = "SSBU_UNLOCK_FIGHTERS", User = "0123456789abcdeffedcba9876543210";
        /// <summary>the game version whose save layout this knows, by its main module's build id (tools/unlock_all.py's LAYOUTS)</summary>
        public const string BuildId1305 = "21450C647B8C5940ED5B68218EA128FD3C5D597D";
        public const int Size = 0x5B4AF8, Format = 0x1B, Version1305 = 0xD005;
        public const int Flags = 0x53FF40, BaseFighters = 74, Milestones = 0x54FED8, MilestonesReached = 0x5506A8, OldDarkSamus = 0x54FEC8;
        public const int Challenges = 0x555BB8, ChallengeCount = 124, BgmOwned = 0x1D0, BgmKnown = 0x5B45DC, Hats = 0x20, Bodies = 0x54, Movies = 0x30C, Help = 0x310, Notices = 0x328;
        public static readonly int[] Starters = { 0, 1, 2, 3, 5, 6, 7, 8 };     // Mario, Donkey Kong, Link, Samus, Yoshi, Kirby, Fox, Pikachu
        static readonly int[] FighterMilestones = new[] { 0 }.Concat(Enumerable.Range(2, 64)).ToArray();
        static readonly int[] BoardMilestones = { 133, 134 };
        const string BgmMask =
            "ffffffffdfffff7cfdfeffebffbfffffbfcbdf8984df7ffffffffffffffffdfffffffffffffffbfffffffffffffffbffffffffffffffa3ea3ff8fefff9ffffffffff0100000000000000" +
            "b0ffbafffeff0b3effff7f00ffffffffffffffffff01b0fffffffff3ff0f8e0ffef7fbe5bfaaaaaaaaaaaaca377f1d53eaff679ce37fffbeefffe5fe25f8f7dfff03";
        const string HatsMask = "ffffffffffffffffff7f", BodiesMask = "ffffffffffffffffffffffff", MoviesMask = "ff01", HelpMask = "ffffffffffffff0f", NoticesMask = "10";

        // ---- the setting

        /// <summary>the player's choice (Settings > Save): on unless config/complete_save.txt says off</summary>
        public static bool SettingOn(string root) => FileOn(root, SettingFile);

        public static void SetSetting(string root, bool on) => WriteSetting(root, SettingFile, on);

        /// <summary>SSBU_COMPLETE_SAVE=1 / 0 (also on / off), else the setting</summary>
        public static bool Enabled(string root) => EnvOr(EnvName, () => SettingOn(root));

        /// <summary>the player's choice "Unlock all fighters" (Settings > Save): on unless config/unlock_fighters.txt says off</summary>
        public static bool UnlockSettingOn(string root) => FileOn(root, UnlockSettingFile);

        public static void SetUnlockSetting(string root, bool on) => WriteSetting(root, UnlockSettingFile, on);

        /// <summary>SSBU_UNLOCK_FIGHTERS=1 / 0 (also on / off), else the setting</summary>
        public static bool UnlockEnabled(string root) => EnvOr(UnlockEnvName, () => UnlockSettingOn(root));

        static bool FileOn(string root, string name)
        {
            try { string f = Path.Combine(root, "config", name); return !(File.Exists(f) && File.ReadAllText(f).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase)); }
            catch { return true; }
        }

        static void WriteSetting(string root, string name, bool on)
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            File.WriteAllText(Path.Combine(root, "config", name), on ? "on\n" : "off\n");
        }

        static bool EnvOr(string name, Func<bool> setting)
        {
            string e = (Environment.GetEnvironmentVariable(name) ?? "").Trim().ToLowerInvariant();
            if (e is "1" or "on" or "true") return true;
            if (e is "0" or "off" or "false") return false;
            return setting();
        }

        // ---- the save's bytes

        /// <summary>what CompleteIn changed (counts of bits or entries); Total 0: nothing</summary>
        public sealed class Changes
        {
            public List<int> Fighters = new List<int>();
            public int Milestones, Challenges, Songs, Known, Outfits, Movies, Help, Notices, Repaired;
            public int Total => Fighters.Count + Milestones + Challenges + Songs + Known + Outfits + Movies + Help + Notices + Repaired;
            public bool FightersOnly;
            public override string ToString() => FightersOnly
                ? $"{Fighters.Count} fighters unlocked, {Milestones} milestones marked as already shown" + (Repaired > 0 ? ", the old unlock tool's misplaced record cleared" : "")
                : $"{Fighters.Count} fighters unlocked, {Challenges} challenges cleared, {Songs} songs given ({Known} marked known), {Outfits} Mii outfits, " +
                $"{Movies} movies, {Help} help pages read, {Milestones} milestones and {Notices} notices marked as already shown" +
                (Repaired > 0 ? ", the old unlock tool's misplaced record cleared" : "");
        }

        /// <summary>why d is not a save to change (null: it is one): size, header, version, the fighter table, the milestones</summary>
        public static string NotKnown(byte[] d)
        {
            if (d.Length != Size || BitConverter.ToInt32(d, 0) != Size || BitConverter.ToInt32(d, 4) != Format)
                return "not a system_data.bin of 13.0.5's layout (" + d.Length + " bytes)";
            int version = BitConverter.ToInt32(d, 8);
            if (version != Version1305) return "last written by another game version (0x" + version.ToString("x") + "): the game's next start updates it";
            for (int n = 0; n < BaseFighters; n++)
            {
                int o = Flags + 8 * n;
                if (d[o] > 1 || d[o + 5] != 0 || d[o + 6] != 0 || d[o + 7] != 0) return "the fighter table is not as expected";
            }
            if (Starters.Any(n => d[Flags + 8 * n] != 1)) return "a starter fighter is not selectable";
            foreach (int m in FighterMilestones.Concat(BoardMilestones))
            {
                ulong r = BitConverter.ToUInt64(d, Milestones + 8 * m);
                if (r != 0 && r >> 63 == 0) return "the milestone table is not as expected";
            }
            return null;
        }

        /// <summary>the dated record the game writes for a milestone</summary>
        public static ulong MilestoneRecord(DateTime t, int how) =>
            (ulong)(uint)t.Year | (ulong)(uint)t.Month << 12 | (ulong)(uint)t.Day << 16 | (ulong)(uint)t.Hour << 21 | (ulong)(uint)t.Minute << 26
            | (ulong)(uint)t.Second << 32 | (ulong)(byte)how << 48 | 1UL << 63;

        static byte[] Hex(string h) { var b = new byte[h.Length / 2]; for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(h.Substring(2 * i, 2), 16); return b; }

        /// <summary>the bits of mask set at off; how many were not set</summary>
        static int Or(byte[] d, int off, byte[] mask)
        {
            int n = 0;
            for (int i = 0; i < mask.Length; i++)
            {
                int add = mask[i] & ~d[off + i];
                if (add == 0) continue;
                for (int b = add; b != 0; b &= b - 1) n++;
                d[off + i] |= (byte)add;
            }
            return n;
        }

        static int MarkMilestones(byte[] d, IEnumerable<int> which, ulong record)
        {
            int n = 0;
            foreach (int m in which)
            {
                bool reached = (d[MilestonesReached + m / 8] >> (m % 8) & 1) != 0, has = BitConverter.ToUInt64(d, Milestones + 8 * m) != 0;
                if (reached && has) continue;
                if (!has) Array.Copy(BitConverter.GetBytes(record), 0, d, Milestones + 8 * m, 8);
                d[MilestonesReached + m / 8] |= (byte)(1 << (m % 8));
                n++;
            }
            return n;
        }

        /// <summary>d completed in place (see the top of this file); null when d is not a save to change (NotKnown)</summary>
        public static Changes CompleteIn(byte[] d, DateTime now)
        {
            if (NotKnown(d) != null) return null;
            var c = new Changes();
            UnlockFighters(d, c);
            c.Milestones = MarkMilestones(d, FighterMilestones, MilestoneRecord(now, 4)) + MarkMilestones(d, BoardMilestones, MilestoneRecord(now, 2));
            var ch = new byte[(ChallengeCount * 3 + 7) / 8];
            for (int k = 0; k < ChallengeCount; k++) { ch[3 * k / 8] |= (byte)(1 << (3 * k % 8)); ch[(3 * k + 1) / 8] |= (byte)(1 << ((3 * k + 1) % 8)); }
            Func<int, bool> bit = b => (d[Challenges + b / 8] >> (b % 8) & 1) != 0;
            c.Challenges = Enumerable.Range(0, ChallengeCount).Count(k => !bit(3 * k) || !bit(3 * k + 1));
            Or(d, Challenges, ch);
            byte[] bgm = Hex(BgmMask);
            c.Songs = Or(d, BgmOwned, bgm);
            c.Known = Or(d, BgmKnown, bgm);
            c.Outfits = Or(d, Hats, Hex(HatsMask)) + Or(d, Bodies, Hex(BodiesMask));
            c.Movies = Or(d, Movies, Hex(MoviesMask));
            c.Help = Or(d, Help, Hex(HelpMask));
            c.Notices = Or(d, Notices, Hex(NoticesMask));
            c.Repaired = RepairOldRecord(d);
            return c;
        }

        /// <summary>only the fighters' part of CompleteIn (tools/unlock_all.py): the base-game fighters selectable, the fighter
        /// milestones marked, the old tool's record cleared; null when d is not a save to change (NotKnown)</summary>
        public static Changes UnlockFightersIn(byte[] d, DateTime now)
        {
            if (NotKnown(d) != null) return null;
            var c = new Changes { FightersOnly = true };
            UnlockFighters(d, c);
            c.Milestones = MarkMilestones(d, FighterMilestones, MilestoneRecord(now, 4));
            c.Repaired = RepairOldRecord(d);
            return c;
        }

        static int RepairOldRecord(byte[] d)
        {
            ulong old = BitConverter.ToUInt64(d, OldDarkSamus);
            if (old >> 63 == 1 && (old >> 48 & 0xFF) == 3) { Array.Clear(d, OldDarkSamus, 8); return 1; }
            return 0;
        }

        static void UnlockFighters(byte[] d, Changes c)
        {
            int order = Enumerable.Range(0, BaseFighters).Max(n => (int)d[Flags + 8 * n + 4]);
            for (int n = 0; n < BaseFighters; n++)
            {
                int o = Flags + 8 * n;
                if (d[o] == 1) continue;
                if (d[o + 4] == 0 && order < 255) d[o + 4] = (byte)++order;
                d[o] = 1;
                d[o + 1] = d[o + 2] = d[o + 3] = 0;
                c.Fighters.Add(n);
            }
        }

        // ---- the save on disk

        public static string SaveDir(string root) => Path.Combine(root, "save", User);
        public static string SaveFile(string root) => Path.Combine(SaveDir(root), "save_data", "system_data.bin");
        public static string LogFile(string root) => Path.Combine(root, "build", "complete_save.log");

        /// <summary>dump/exefs/main's build id (the game version built here), "" when unreadable</summary>
        public static string MainBuildId(string root)
        {
            try
            {
                var head = new byte[0x60];
                using (var f = new FileStream(Path.Combine(root, "dump", "exefs", "main"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    if (f.Read(head, 0, head.Length) != head.Length || head[0] != 'N' || head[1] != 'S' || head[2] != 'O' || head[3] != '0') return "";
                return BitConverter.ToString(head, 0x40, 0x20).Replace("-", "").TrimEnd('0');
            }
            catch { return ""; }
        }

        /// <summary>a game of this folder runs: a live save/&lt;user&gt;.work.&lt;pid&gt; (the game's mounted save, runtime/hle_fs.c) or
        /// an ssbu process started from this folder's build</summary>
        public static bool GameRunning(string root)
        {
            try
            {
                string saves = Path.Combine(root, "save");
                if (Directory.Exists(saves))
                    foreach (string w in Directory.GetDirectories(saves, User + ".work.*"))
                        if (int.TryParse(Path.GetExtension(w).TrimStart('.'), out int pid) && Alive(pid, w)) return true;
            }
            catch { }
            // (a game that is still starting has no save mounted yet. Off Windows it is build-linux/ssbu or in build-mac)
            {
                string build = Path.GetFullPath(Path.Combine(root, "build")) + (OperatingSystem.IsWindows() ? Path.DirectorySeparatorChar : '-');
                foreach (string name in new[] { "ssbu", "ssbu_new" })
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try { if ((p.MainModule?.FileName ?? "").StartsWith(build, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return true; }
                        catch { }
                        finally { p.Dispose(); }
                    }
            }
            return false;
        }

        // A game that was ended with the PC's power leaves its folder behind, and the system gives its number to another program some day:
        // with that one open, no game could be started any more ("already open"). So a program that is not called as the game is, and
        // began after the folder was last written in, is not the game. Both: neither a renamed game nor a clock that was set is enough.
        static bool Alive(int pid, string work)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) return false;
                return p.ProcessName.StartsWith("ssbu", StringComparison.OrdinalIgnoreCase) || p.StartTime.ToUniversalTime() <= Directory.GetLastWriteTimeUtc(work).AddSeconds(2);
            }
            catch (ArgumentException) { return false; }
            catch { return true; }      // (one we may not look at is running)
        }

        /// <summary>the save journal's lock (runtime/hle_fs.c lock_saves), null when another process holds it</summary>
        static IDisposable LockSaves(string root)
        {
            if (OperatingSystem.IsWindows())
            {
                var mx = new Mutex(false, @"Local\ssbu-save-journal");
                bool got;
                try { got = mx.WaitOne(3000); }
                catch (AbandonedMutexException) { got = true; }     // (its holder died: ours now, as the game takes it)
                if (got) return new Releaser(() => { mx.ReleaseMutex(); mx.Dispose(); });
                mx.Dispose();
                return null;
            }
            try
            {
                // (flock on save/<user>.lock: .NET takes an exclusive flock for FileShare.None on Linux and macOS)
                var f = new FileStream(SaveDir(root) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return f;
            }
            catch (IOException) { return null; }
        }

        sealed class Releaser : IDisposable
        {
            readonly Action _a; public Releaser(Action a) { _a = a; }
            public void Dispose() { try { _a(); } catch { } }
        }

        static void Log(string root, string s)
        {
            try
            {
                string f = LogFile(root);
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                if (File.Exists(f) && new FileInfo(f).Length > 256 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", System.Globalization.CultureInfo.InvariantCulture) + s + Environment.NewLine);
            }
            catch { }
        }

        /// <summary>the complete save applied to root's save when it is on (Enabled), else the fighters unlocked when that is on
        /// (UnlockEnabled), when allowed now (see the top of this file); what was done, also written to build/complete_save.log
        /// ("" = nothing done). Never throws. force: the complete save whatever the settings say.</summary>
        public static string Apply(string root, bool force = false)
        {
            string said;
            try { said = ApplyCore(root, force || Enabled(root), !force && UnlockEnabled(root)); }
            catch (Exception e) { said = "complete save: not applied, " + e.GetType().Name + ": " + e.Message; }
            if (said != "") Log(root, said);
            return said;
        }

        /// <summary>the game that uses data as its data folder has written its new save, and nothing of it is still to be finished</summary>
        public static bool Made(string data)
        {
            try { return new FileInfo(SaveFile(data)) is { Exists: true, Length: Size } && !File.Exists(SaveDir(data) + ".commit") && !Directory.EnumerateFiles(Path.Combine(data, "save"), User + ".journal.*").Any(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        // Options > Online: the game opens this page by itself the first time a save goes online, and goes on only once it was saved. What
        // the page's Save writes when nothing was changed on it (the block after the profile icon, and two marks), as SSBU Arena's
        // launcher writes it (tools/launcher/arena/BaseSave.cs). Only in the save the game has just made (CompleteFirst), and only over
        // the values it makes it with: options a player chose are never touched.
        public const int OnlineOptions = 0x424082;
        public static readonly int[] OnlineOptionsMarks = { 0x482964, 0x55EBE4 };
        static readonly byte[] OnlineOptionsNew = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 0 },
                               OnlineOptionsSaved = { 9, 0, 5, 0x24, 0x2E, 0x16, 0x3F, 0x4F, 0x30, 0x42, 1, 0, 0, 1, 0, 0 };
        /// <summary>the page's own values written in a save where it was never saved; whether they were</summary>
        public static bool OnlineOptionsIn(byte[] d)
        {
            if (OnlineOptionsMarks.Any(o => d[o] != 0) || !d.AsSpan(OnlineOptions, 16).SequenceEqual(OnlineOptionsNew)) return false;
            OnlineOptionsSaved.CopyTo(d, OnlineOptions);
            foreach (int o in OnlineOptionsMarks) d[o] = 1;
            return true;
        }

        /// <summary>the save the game made in data, its own folder, completed as root's settings say; what was done</summary>
        public static string CompleteFirst(string root, string data)
        {
            byte[] d = File.ReadAllBytes(SaveFile(data));
            string why = NotKnown(d);
            if (why != null) return why;
            var c = Enabled(root) ? CompleteIn(d, DateTime.Now) : UnlockEnabled(root) ? UnlockFightersIn(d, DateTime.Now) : new Changes();
            bool options = OnlineOptionsIn(d);
            if (c.Total > 0 || options) File.WriteAllBytes(SaveFile(data), d);
            return c + (options ? ", Options > Online as its Save leaves it" : "");
        }

        /// <summary>the save the game made in data, completed as the settings say, becomes the player's first one: file by file, the save
        /// itself last. Never over a save that is there. What was done (done: what CompleteFirst had to do before).</summary>
        public static string TakeFirst(string root, string data, string done = null)
        {
            byte[] d = File.ReadAllBytes(SaveFile(data));
            string why = NotKnown(d);
            if (why != null) return "first save: not taken, " + why;
            var c = Enabled(root) ? CompleteIn(d, DateTime.Now) : UnlockEnabled(root) ? UnlockFightersIn(d, DateTime.Now) : new Changes();
            string from = SaveDir(data), to = SaveDir(root), last = SaveFile(root);
            Directory.CreateDirectory(to);
            using (var held = LockSaves(root))
            {
                if (held == null) return "first save: not taken, the save is being written by another process";
                if (File.Exists(last) || File.Exists(to + ".commit")) return "first save: not taken, there is a save already";
                foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                {
                    string at = Path.Combine(to, Path.GetRelativePath(from, f));
                    if (at == last) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(at));
                    File.Copy(f, at, true);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(last));
                string tmp = last + ".complete.tmp";
                using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) { f.Write(d, 0, d.Length); f.Flush(true); }
                File.Move(tmp, last, false);
            }
            string said = "first save: made by the game, " + (c.Total == 0 && done != null ? done : c.ToString());
            Log(root, said);
            return said;
        }

        static string ApplyCore(string root, bool complete, bool unlock)
        {
            if (!complete && !unlock) return "";
            string what = complete ? "complete save" : "unlock fighters";
            string file = SaveFile(root);
            if (!File.Exists(file)) return "";      // (the game makes its save at its first start: FirstSave.cs)
            string id = MainBuildId(root);
            if (id != BuildId1305) return what + ": not applied, the game built here is not 13.0.5 (main " + (id == "" ? "unreadable" : id.Substring(0, Math.Min(16, id.Length))) + ")";
            if (File.Exists(SaveDir(root) + ".commit")) return what + ": not applied, a save the game was writing is still to be finished (its next start does it)";
            if (GameRunning(root)) return what + ": not applied, the game is running";
            using (var held = LockSaves(root))
            {
                if (held == null) return what + ": not applied, the save is being written by another process";
                if (File.Exists(SaveDir(root) + ".commit")) return what + ": not applied, a save the game was writing is still to be finished";
                byte[] d = File.ReadAllBytes(file);
                string why = NotKnown(d);
                if (why != null) return what + ": not applied, " + why;
                var before = (byte[])d.Clone();
                var c = complete ? CompleteIn(d, DateTime.Now) : UnlockFightersIn(d, DateTime.Now);
                if (c == null || c.Total == 0) return "";
                string backups = Path.Combine(root, "save_backups");
                Directory.CreateDirectory(backups);
                string backup = Path.Combine(backups, "system_data.bin.before-" + (complete ? "complete-" : "unlock-") + DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture));
                if (File.Exists(backup)) backup += "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                File.WriteAllBytes(backup, before);
                string tmp = file + ".complete.tmp";
                using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    f.Write(d, 0, d.Length);
                    f.Flush(true);
                }
                File.Move(tmp, file, true);
                return what + ": " + c + " (the save before it: " + backup + ")";
            }
        }
    }
}
