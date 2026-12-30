// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.0) The complete save (OpenSmash.Core CompleteSave.cs) on made-up saves: a save of 13.0.5's layout built here with
// a fresh save's starters (no one's real save is in the repository). What changes is only inside the fields it owns, the
// DLC fighters, the profile icon and everything else stay as they were, a second run changes nothing, a save of another
// layout or version is left alone, and Apply keeps a copy, respects the switch, the commit marker and a running game.
// OPENSMASH_TEST_REAL_SAVE=<a copy of a system_data.bin>: the same checks on that copy too (never the file itself).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenSmash.Core;

static class CompleteSaveChecks
{
    /// <summary>a save as 13.0.5 makes it at its first start (as far as these fields go): the eight starters, two DLC fighters
    /// the game set, the first-start milestone, the profile icon, a little of everything else</summary>
    static byte[] Fresh()
    {
        var d = new byte[CompleteSave.Size];
        BitConverter.GetBytes(CompleteSave.Size).CopyTo(d, 0);
        BitConverter.GetBytes(CompleteSave.Format).CopyTo(d, 4);
        BitConverter.GetBytes(CompleteSave.Version1305).CopyTo(d, 8);
        var rnd = new Random(7);
        for (int i = 0x330; i < 0x3000; i++) d[i] = (byte)rnd.Next(256);          // (rule sets: anything)
        foreach (int n in CompleteSave.Starters) d[CompleteSave.Flags + 8 * n] = 1;     // (no order: 13.0.5's own fresh save)
        d[CompleteSave.Flags + 8 * 74] = 1; d[CompleteSave.Flags + 8 * 85] = 1;    // (DLC fighters: the game's)
        d[CompleteSave.Flags + 8 * 20 + 1] = 3;                                    // (Pichu: a challenger lost to)
        BitConverter.GetBytes(CompleteSave.MilestoneRecord(new DateTime(2026, 12, 1, 10, 0, 0), 3)).CopyTo(d, CompleteSave.Milestones);
        d[CompleteSave.MilestonesReached] = 1;
        d[0x424080] = 0xa7; d[0x424081] = 0x01;                                    // (the profile icon)
        d[CompleteSave.BgmOwned] = 0x0f; d[CompleteSave.BgmKnown] = 0x0f;
        d[CompleteSave.BgmOwned + 4] = 0x20;                                       // (a DLC song the game gave: not in the base-game mask)
        return d;
    }

    /// <summary>the byte ranges CompleteSave may change</summary>
    static readonly (int At, int Len)[] Owned =
    {
        (CompleteSave.Hats, 10), (CompleteSave.Bodies, 12), (CompleteSave.BgmOwned, 164), (CompleteSave.Movies, 2), (CompleteSave.Help, 8), (CompleteSave.Notices, 1),
        (CompleteSave.Flags, 8 * CompleteSave.BaseFighters), (CompleteSave.OldDarkSamus, 8), (CompleteSave.Milestones, 8 * 135), (CompleteSave.MilestonesReached, 17),
        (CompleteSave.Challenges, 47), (CompleteSave.BgmKnown, 164),
    };

    static bool InOwned(int i) => Owned.Any(r => i >= r.At && i < r.At + r.Len);

    static void OnSave(Action<bool, string> check, byte[] d, string what)
    {
        var before = (byte[])d.Clone();
        var c = CompleteSave.CompleteIn(d, new DateTime(2026, 12, 13, 12, 0, 0));
        check(c != null && c.Total > 0, what + ": something to complete (" + c + ")");
        if (c == null) return;
        var changed = Enumerable.Range(0, d.Length).Where(i => d[i] != before[i]).ToList();
        check(changed.All(InOwned), what + ": only its own fields change (first other: " + changed.Where(i => !InOwned(i)).Select(i => "0x" + i.ToString("x")).FirstOrDefault() + ")");
        check(changed.All(i => (before[i] & ~d[i]) == 0 || (i >= CompleteSave.Flags && i < CompleteSave.Flags + 8 * CompleteSave.BaseFighters) || (i >= CompleteSave.OldDarkSamus && i < CompleteSave.OldDarkSamus + 8)),
              what + ": bits only set (but the challenger state)");
        check(Enumerable.Range(0, CompleteSave.BaseFighters).All(n => d[CompleteSave.Flags + 8 * n] == 1 && d[CompleteSave.Flags + 8 * n + 1] == 0), what + ": every base-game fighter selectable, no challenger left");
        check(Enumerable.Range(CompleteSave.Flags + 8 * CompleteSave.BaseFighters, 8 * 16).All(i => d[i] == before[i]), what + ": the DLC fighters untouched");
        check(d[0x424080] == before[0x424080] && d[0x424081] == before[0x424081], what + ": the profile icon untouched");
        var orders = c.Fighters.Select(n => d[CompleteSave.Flags + 8 * n + 4]).ToList();
        check(orders.All(o => o != 0) && orders.Distinct().Count() == orders.Count, what + ": every fighter unlocked here has its own order");
        int cleared = 0; for (int k = 0; k < CompleteSave.ChallengeCount; k++) if ((d[CompleteSave.Challenges + 3 * k / 8] >> (3 * k % 8) & 1) != 0 && (d[CompleteSave.Challenges + (3 * k + 1) / 8] >> ((3 * k + 1) % 8) & 1) != 0) cleared++;
        check(cleared == 124, what + ": the board 124/124 (" + cleared + ")");
        check(Enumerable.Range(0, 164).All(i => (d[CompleteSave.BgmOwned + i] & ~d[CompleteSave.BgmKnown + i] & ~before[CompleteSave.BgmOwned + i]) == 0), what + ": every song it gives is known");
        foreach (int m in new[] { 0, 2, 65, 133, 134 })
            check(BitConverter.ToUInt64(d, CompleteSave.Milestones + 8 * m) >> 63 == 1 && (d[CompleteSave.MilestonesReached + m / 8] >> (m % 8) & 1) == 1, what + ": milestone " + m + " recorded and reached");
        check(BitConverter.ToUInt64(d, CompleteSave.Milestones + 8 * 1) == BitConverter.ToUInt64(before, CompleteSave.Milestones + 8 * 1), what + ": milestone 1 as it was");
        var again = (byte[])d.Clone();
        var c2 = CompleteSave.CompleteIn(again, new DateTime(2026, 12, 14, 12, 0, 0));
        check(c2 != null && c2.Total == 0 && again.SequenceEqual(d), what + ": a second run changes nothing");
    }

    /// <summary>(0.6.0) "Unlock all fighters" with the complete save off: only the fighters' part (tools/unlock_all.py)</summary>
    static void UnlockOnly(Action<bool, string> check)
    {
        var d = Fresh();
        var before = (byte[])d.Clone();
        var c = CompleteSave.UnlockFightersIn(d, new DateTime(2026, 12, 13, 12, 0, 0));
        check(c != null && c.FightersOnly && c.Fighters.Count == 66 && !c.Fighters.Contains(74) && c.Milestones == 64 && c.Challenges == 0 && c.Songs == 0,
              "unlock fighters: 66 base-game fighters and the 64 fighter milestones, nothing else (" + c + ")");
        check(Enumerable.Range(0, CompleteSave.BaseFighters).All(n => d[CompleteSave.Flags + 8 * n] == 1 && d[CompleteSave.Flags + 8 * n + 1] == 0),
              "unlock fighters: every base-game fighter selectable, no challenger left");
        check(Enumerable.Range(CompleteSave.Flags + 8 * CompleteSave.BaseFighters, 8 * 16).All(i => d[i] == before[i]), "unlock fighters: the DLC fighters untouched");
        (int At, int Len)[] mine = { (CompleteSave.Flags, 8 * CompleteSave.BaseFighters), (CompleteSave.OldDarkSamus, 8), (CompleteSave.Milestones, 8 * 66), (CompleteSave.MilestonesReached, 9) };
        var changed = Enumerable.Range(0, d.Length).Where(i => d[i] != before[i]).ToList();
        check(changed.All(i => mine.Any(r => i >= r.At && i < r.At + r.Len)), "unlock fighters: only the fighter table and the fighter milestones change");
        foreach (int m in new[] { 0, 2, 65 })
            check(BitConverter.ToUInt64(d, CompleteSave.Milestones + 8 * m) >> 63 == 1 && (d[CompleteSave.MilestonesReached + m / 8] >> (m % 8) & 1) == 1, "unlock fighters: milestone " + m + " recorded and reached");
        check(BitConverter.ToUInt64(d, CompleteSave.Milestones + 8 * 133) == 0, "unlock fighters: the board's milestones left to the complete save");
        var again = (byte[])d.Clone();
        check(CompleteSave.UnlockFightersIn(again, DateTime.Now).Total == 0 && again.SequenceEqual(d), "unlock fighters: a second run changes nothing");
        var full = (byte[])d.Clone();
        var cf = CompleteSave.CompleteIn(full, DateTime.Now);
        check(cf.Fighters.Count == 0 && cf.Challenges == 124, "unlock fighters, then the complete save: the rest still completed");
        var odd = Fresh(); BitConverter.GetBytes(0xD004).CopyTo(odd, 8);
        check(CompleteSave.UnlockFightersIn(odd, DateTime.Now) == null, "unlock fighters: a save of another version left alone");
    }

    public static void Run(Action<bool, string> check)
    {
        OnSave(check, Fresh(), "complete save (made-up fresh save)");
        var first = Fresh();
        var c = CompleteSave.CompleteIn(first, new DateTime(2026, 12, 13, 12, 0, 0));
        check(c.Fighters.Count == 66 && c.Fighters.Contains(4) && c.Fighters.Contains(73) && !c.Fighters.Contains(74), "complete save: 66 base-game fighters unlocked, none past 73");
        check(c.Challenges == 124 && c.Songs == 876 - 4 && c.Known == 876 - 4 && c.Outfits == 79 + 96 && c.Movies == 9 && c.Help == 60 && c.Milestones == 64 + 2 && c.Notices == 1,
              "complete save: the counts of 13.0.5's lists (" + c + ")");
        check((first[CompleteSave.BgmOwned + 4] & 0x20) != 0 && (first[CompleteSave.BgmKnown + 4] & 0x20) == 0,
              "complete save: a DLC song the game gave kept, not marked known by it");
        // a save the unlock tool before 0.6.0 wrote: its records at 0x54fea8 + 8 * save_no (how 3), Dark Samus's at 0x54fec8
        var oldTool = Fresh();
        ulong rec3 = CompleteSave.MilestoneRecord(new DateTime(2026, 11, 1, 9, 0, 0), 3);
        foreach (int n in Enumerable.Range(0, 74).Except(CompleteSave.Starters)) { oldTool[CompleteSave.Flags + 8 * n] = 1; BitConverter.GetBytes(rec3).CopyTo(oldTool, 0x54FEA8 + 8 * n); }
        var oldBefore = (byte[])oldTool.Clone();
        var co = CompleteSave.CompleteIn(oldTool, new DateTime(2026, 12, 13, 12, 0, 0));
        check(co.Repaired == 1 && Enumerable.Range(CompleteSave.OldDarkSamus, 8).All(i => oldTool[i] == 0), "complete save: the old tool's record before the table cleared");
        check(Enumerable.Range(3, 65).All(m => BitConverter.ToUInt64(oldTool, CompleteSave.Milestones + 8 * m) == BitConverter.ToUInt64(oldBefore, CompleteSave.Milestones + 8 * m)),
              "complete save: the old tool's records inside the table kept (only their bits set)");
        check(CompleteSave.CompleteIn(oldTool, DateTime.Now).Total == 0, "complete save: repaired once");
        UnlockOnly(check);
        string real = Environment.GetEnvironmentVariable("OPENSMASH_TEST_REAL_SAVE");
        if (!string.IsNullOrEmpty(real) && File.Exists(real)) OnSave(check, File.ReadAllBytes(real), "complete save (" + Path.GetFileName(real) + ")");

        // not a save to change
        var old = Fresh(); BitConverter.GetBytes(0xD004).CopyTo(old, 8);
        check(CompleteSave.CompleteIn(old, DateTime.Now) == null && CompleteSave.NotKnown(old).Contains("another game version"), "complete save: a save last written by another version left alone");
        var small = new byte[1000];
        check(CompleteSave.CompleteIn(small, DateTime.Now) == null, "complete save: another size left alone");
        var odd = Fresh(); odd[CompleteSave.Flags + 8 * 30 + 6] = 9;
        check(CompleteSave.CompleteIn(odd, DateTime.Now) == null, "complete save: an unexpected fighter table left alone");
        var noStarter = Fresh(); noStarter[CompleteSave.Flags + 8 * 5] = 0;
        check(CompleteSave.CompleteIn(noStarter, DateTime.Now) == null, "complete save: a starter not selectable: left alone");

        // Apply on a made-up folder
        string root = Path.Combine(Path.GetTempPath(), "os-complete-save-" + Guid.NewGuid().ToString("N"));
        string prevEnv = Environment.GetEnvironmentVariable(CompleteSave.EnvName), prevUnlock = Environment.GetEnvironmentVariable(CompleteSave.UnlockEnvName);
        try
        {
            Environment.SetEnvironmentVariable(CompleteSave.EnvName, null);
            Environment.SetEnvironmentVariable(CompleteSave.UnlockEnvName, null);
            Directory.CreateDirectory(Path.Combine(root, "dump", "exefs"));
            var main = new byte[0x100];
            "NSO0"u8.ToArray().CopyTo(main, 0);
            var id = Convert.FromHexString(CompleteSave.BuildId1305);
            id.CopyTo(main, 0x40);
            File.WriteAllBytes(Path.Combine(root, "dump", "exefs", "main"), main);
            string file = CompleteSave.SaveFile(root);
            check(CompleteSave.Apply(root) == "", "apply: no save yet, nothing");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var save = Fresh();
            File.WriteAllBytes(file, save);
            check(CompleteSave.SettingOn(root) && CompleteSave.Enabled(root), "apply: on by default");
            check(CompleteSave.UnlockSettingOn(root) && CompleteSave.UnlockEnabled(root), "apply: unlock all fighters on by default");
            CompleteSave.SetSetting(root, false);
            CompleteSave.SetUnlockSetting(root, false);
            check(!CompleteSave.Enabled(root) && !CompleteSave.UnlockEnabled(root) && CompleteSave.Apply(root) == "" && File.ReadAllBytes(file).SequenceEqual(save),
                  "apply: both off in the settings, nothing");
            check(File.ReadAllText(Path.Combine(root, "config", CompleteSave.UnlockSettingFile)).Trim() == "off", "apply: unlock off written to config/unlock_fighters.txt");
            Environment.SetEnvironmentVariable(CompleteSave.UnlockEnvName, "1");
            check(CompleteSave.UnlockEnabled(root), "apply: SSBU_UNLOCK_FIGHTERS=1 wins over the setting");
            Environment.SetEnvironmentVariable(CompleteSave.UnlockEnvName, null);
            // the complete save off, unlock all fighters on: only the fighters, its own backup, logged
            CompleteSave.SetUnlockSetting(root, true);
            string unlocked = CompleteSave.Apply(root);
            var afterUnlock = File.ReadAllBytes(file);
            string[] ub = Directory.GetFiles(Path.Combine(root, "save_backups"), "*.before-unlock-*");
            check(unlocked.StartsWith("unlock fighters: 66 fighters unlocked, 64 milestones") && ub.Length == 1 && File.ReadAllBytes(ub[0]).SequenceEqual(save),
                  "apply: complete save off, unlock on: fighters only, a copy first (" + unlocked + ")");
            check(Enumerable.Range(0, CompleteSave.BaseFighters).All(n => afterUnlock[CompleteSave.Flags + 8 * n] == 1) && afterUnlock[CompleteSave.Challenges] == save[CompleteSave.Challenges],
                  "apply: unlock only: fighters unlocked, the board as it was");
            check(File.ReadAllText(CompleteSave.LogFile(root)).Contains("unlock fighters: 66 fighters"), "apply: unlock logged");
            check(CompleteSave.Apply(root) == "" && Directory.GetFiles(Path.Combine(root, "save_backups")).Length == 1, "apply: unlock again, nothing written");
            CompleteSave.SetUnlockSetting(root, false);
            File.WriteAllBytes(file, save);
            Directory.Delete(Path.Combine(root, "save_backups"), true);
            Environment.SetEnvironmentVariable(CompleteSave.EnvName, "1");
            check(CompleteSave.Enabled(root), "apply: SSBU_COMPLETE_SAVE=1 wins over the setting");
            Environment.SetEnvironmentVariable(CompleteSave.EnvName, null);
            CompleteSave.SetSetting(root, true);
            Environment.SetEnvironmentVariable(CompleteSave.EnvName, "0");
            check(!CompleteSave.Enabled(root) && CompleteSave.Apply(root) == "", "apply: SSBU_COMPLETE_SAVE=0 wins over the setting");
            Environment.SetEnvironmentVariable(CompleteSave.EnvName, null);
            File.WriteAllText(CompleteSave.SaveDir(root) + ".commit", "x");
            string said = CompleteSave.Apply(root);
            check(said.Contains("still to be finished") && File.ReadAllBytes(file).SequenceEqual(save), "apply: a pending commit, nothing written");
            File.Delete(CompleteSave.SaveDir(root) + ".commit");
            string work = CompleteSave.SaveDir(root) + ".work." + Environment.ProcessId;      // (a live process's mounted save)
            Directory.CreateDirectory(work);
            said = CompleteSave.Apply(root);
            check(said.Contains("running") && File.ReadAllBytes(file).SequenceEqual(save), "apply: the game running (its work folder), nothing written");
            Directory.Delete(work);
            Directory.CreateDirectory(CompleteSave.SaveDir(root) + ".work.999999999");          // (one left by a game that ended)
            said = CompleteSave.Apply(root);
            var after = File.ReadAllBytes(file);
            var backups = Directory.Exists(Path.Combine(root, "save_backups")) ? Directory.GetFiles(Path.Combine(root, "save_backups")) : new string[0];
            check(said.StartsWith("complete save: 66 fighters") && !after.SequenceEqual(save), "apply: written (" + said + ")");
            check(backups.Length == 1 && File.ReadAllBytes(backups[0]).SequenceEqual(save), "apply: one copy of the save before it");
            check(File.ReadAllText(CompleteSave.LogFile(root)).Contains("complete save: 66 fighters"), "apply: logged");
            check(CompleteSave.Apply(root) == "" && File.ReadAllBytes(file).SequenceEqual(after) && Directory.GetFiles(Path.Combine(root, "save_backups")).Length == 1,
                  "apply: again, nothing written, no new copy");
            // the first save, which the game madeFile on a folder of its own (OpenSmash.Avalonia/Core/FirstSave.cs)
            string ownData = Path.Combine(root, "build", "first_save"), madeFile = CompleteSave.SaveFile(ownData);
            check(!CompleteSave.Made(ownData), "first save: nothing there yet");
            Directory.CreateDirectory(Path.GetDirectoryName(madeFile)); File.WriteAllBytes(madeFile, save); File.WriteAllText(Path.Combine(Path.GetDirectoryName(madeFile), "other.bin"), "o");
            File.WriteAllText(CompleteSave.SaveDir(ownData) + ".commit", "x"); check(!CompleteSave.Made(ownData), "first save: not while the game still writes it");
            File.Delete(CompleteSave.SaveDir(ownData) + ".commit"); check(CompleteSave.Made(ownData), "first save: made");
            check(CompleteSave.TakeFirst(root, ownData).Contains("there is a save already") && File.ReadAllBytes(file).SequenceEqual(after), "first save: never over the player's own");
            Directory.Delete(CompleteSave.SaveDir(root), true); said = CompleteSave.TakeFirst(root, ownData); var firstBytes = File.ReadAllBytes(file);
            check(said.Contains("66 fighters") && CompleteSave.CompleteIn(firstBytes, DateTime.Now).Total == 0 && File.Exists(Path.Combine(Path.GetDirectoryName(file), "other.bin")), "first save: complete before the first start (" + said + ")");
            check(CompleteSave.Apply(root) == "", "first save: and the start itself has nothing more to do");
            CompleteSave.SetSetting(root, false); CompleteSave.SetUnlockSetting(root, false); Directory.Delete(CompleteSave.SaveDir(root), true);
            CompleteSave.TakeFirst(root, ownData); check(File.ReadAllBytes(file).SequenceEqual(save), "first save: with both settings off it stays as the game madeFile it");
            {   // Options > Online: answered in a save the game has just made, never where a player answered
                var made = (byte[])save.Clone(); new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 0 }.CopyTo(made, CompleteSave.OnlineOptions); foreach (int o in CompleteSave.OnlineOptionsMarks) made[o] = 0;
                File.WriteAllBytes(madeFile, made); said = CompleteSave.CompleteFirst(root, ownData); var got = File.ReadAllBytes(madeFile);
                int changed = Enumerable.Range(0, got.Length).Count(i => got[i] != made[i]);
                check(said.Contains("Options > Online") && Convert.ToHexString(got, CompleteSave.OnlineOptions, 16) == "090005242E163F4F3042010000010000" && CompleteSave.OnlineOptionsMarks.All(o => got[o] == 1) && changed == 14, $"first save: Options > Online is answered ({changed} bytes)");
                foreach (int o in new[] { CompleteSave.OnlineOptions, CompleteSave.OnlineOptions + 5 }.Concat(CompleteSave.OnlineOptionsMarks))
                {
                    var own = (byte[])made.Clone(); own[o] = 3; File.WriteAllBytes(madeFile, own); CompleteSave.CompleteFirst(root, ownData);
                    check(File.ReadAllBytes(madeFile).SequenceEqual(own), $"first save: a player's own Options > Online stay (0x{o:X})");
                }
                File.WriteAllBytes(file, made); CompleteSave.SetSetting(root, true); CompleteSave.Apply(root); got = File.ReadAllBytes(file);
                check(got.AsSpan(CompleteSave.OnlineOptions, 16).SequenceEqual(made.AsSpan(CompleteSave.OnlineOptions, 16)) && got[0x482964] == 0, "first save: and a save that was there is left as it is");
                CompleteSave.SetSetting(root, false);
            }
            CompleteSave.SetSetting(root, true); CompleteSave.SetUnlockSetting(root, true);
            File.WriteAllBytes(Path.Combine(root, "dump", "exefs", "main"), new byte[0x100]);
            File.WriteAllBytes(file, save);
            check(CompleteSave.Apply(root).Contains("not 13.0.5") && File.ReadAllBytes(file).SequenceEqual(save), "apply: another game version built here, nothing");
        }
        finally
        {
            Environment.SetEnvironmentVariable(CompleteSave.EnvName, prevEnv);
            Environment.SetEnvironmentVariable(CompleteSave.UnlockEnvName, prevUnlock);
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
