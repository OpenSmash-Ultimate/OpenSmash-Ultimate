// The player's update file read in place (OpenSmash.Core GameSource.cs): which file it is, what is said about it before and after an
// install and when it is gone, and what "Make my own copy" shows. MakeInstall is used by the other launcher tests too.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using OpenSmash.Core;

static class OwnCopyChecks
{
    /// <summary>a made-up install that reads a game file and an update file in place; the update's file, whose data is `bytes` long from 4096 on</summary>
    public static (string Game, string Update) MakeInstall(string root, string games, long bytes = 3_839_000_000)
    {
        string modules = Path.Combine(root, "dump", "modules"), game = Path.Combine(games, "Game.xci"), update = Path.Combine(games, "Update 13.0.5.nsp"), map = Path.Combine(modules, "romfs_inplace_00000001.layers");
        Directory.CreateDirectory(modules); Directory.CreateDirectory(games);
        File.WriteAllText(game, "g"); File.WriteAllText(update, "the update"); File.WriteAllText(map, "m");
        File.WriteAllText(Path.Combine(modules, "romfs.cfg"), "layered\n" + map + "\n" + game + "\n" + update + "\n");
        File.WriteAllText(Path.Combine(modules, "romfs.crypt"), game + "\t0\t16\t0\t" + new string('0', 32) + "\t" + new string('0', 16) + "\n"
                          + update + "\t=\t4096\t16\t00000000\n" + update + "\t=\t" + (4096 + bytes - 16) + "\t16\t00000000\n");
        return (game, update);
    }

    public static void Run(string top, Action<bool, string> check)
    {
        string root = Path.Combine(top, "own_copy"), modules = Path.Combine(root, "dump", "modules"), cfg = Path.Combine(modules, "romfs.cfg");
        string T(string s) => "<" + s + ">";
        Directory.CreateDirectory(Path.Combine(root, "config"));
        check(GameSource.Update(root) == "" && GameSource.WillKeep(root) == OperatingSystem.IsWindows(), "own copy: nothing set up: no update file, and the player is told before the install");
        DiskSpace.SetSaving(root, false);
        check(!GameSource.WillKeep(root), "own copy: not told where copies are made (Save disk space off)");
        DiskSpace.SetSaving(root, true);
        var (game, update) = MakeInstall(root, Path.Combine(root, "games"));
        check(!GameSource.WillKeep(root), "own copy: not told again before a build of an install that is there");
        check(GameSource.Update(root) == update && GameSource.UpdateBytes(root) == 3_839_000_000, "own copy: the update's file and how much a copy takes");
        string keep = GameSource.KeepNow(root, T);
        check(keep.Contains(game) && keep.Contains(update) && keep.Contains(T(GameSource.KeepAfter)) && keep.Contains(T(GameSource.KeepCopy)), "own copy: after the install both files are named");
        check(GameSource.KeepNow(root, T) == "", "own copy: once");
        // (never "you can delete it" for a file that something else reads, or may read)
        string said = Path.Combine(root, "dump", "keep_said.txt"), whole = File.ReadAllText(cfg), baseCfg = Path.Combine(modules, "romfs_base.cfg");
        check(GameSource.Spare(root) == update && GameSource.CopySaid(root, update, T).StartsWith(T(GameSource.KeepAfter)), "own copy: offered; while the game reads the file it is not called deletable");
        void Never(string what)
        {
            File.Delete(said);
            string now = GameSource.KeepNow(root, T);
            check(GameSource.Spare(root) == "" && now.Contains(T(GameSource.KeepAfter)) && now.Contains(update) && !now.Contains(T(GameSource.KeepCopy)) && GameSource.CopySaid(root, update, T).StartsWith(T(GameSource.KeepAfter)), "own copy: not offered, and nothing says the file can go: " + what);
        }
        File.WriteAllText(cfg, whole.Replace(game, update));
        Never("one package holds the game and the update");
        File.WriteAllText(cfg, whole);
        File.WriteAllText(baseCfg, update + "\n16\n");
        Never("the base's list names it");
        File.WriteAllText(baseCfg, game + "\n16\n");
        check(GameSource.Spare(root) == update, "own copy: offered with the base's list of a game file of its own");
        File.WriteAllText(game, "the update");
        Never("the game's file may be the same one under another name");
        File.Delete(game);
        Never("the game's file is not there to be looked at");
        File.WriteAllText(game, "g");
        using (var held = new FileStream(cfg, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            if (OperatingSystem.IsWindows()) check(GameSource.Spare(root) == "" && !GameSource.OnlyTheUpdate(root, update, copied: true), "own copy: not offered while a list can't be read");
        File.Delete(baseCfg);
        // (mods: romfs.cfg is theirs, with the update in the same place)
        File.Copy(cfg, Path.Combine(modules, "romfs_vanilla.cfg"));
        File.AppendAllText(cfg, Path.Combine(modules, "mod.bin") + "\n");
        check(GameSource.Update(root) == update, "own copy: with mods too");
        File.Delete(Path.Combine(modules, "romfs_vanilla.cfg"));
        check(GameSource.CopyPercent(root, 1000) == -1, "own copy: nothing written yet");
        File.WriteAllBytes(Path.Combine(modules, "romfs_patch.bin.partial"), new byte[4096 + 500]);
        check(GameSource.CopyPercent(root, 1000) == 49, "own copy: half of it");
        File.Delete(Path.Combine(modules, "romfs_patch.bin.partial"));
        File.Delete(update);
        check(GameSource.Missing(root).SequenceEqual(new[] { update }), "own copy: the update's file is missed as the game's");
        string gone = GameSource.MissingText(root, update, T), goneGame = GameSource.MissingText(root, game, T);
        check(gone.Contains(T(GameSource.MissingUpdate)) && gone.Contains(update) && gone.Contains(T(GameSource.MissingWhat)) && goneGame.Contains(T(GameSource.MissingGame)), "own copy: which of the two is missing is said");
        // (as tools/update.py own_copy leaves it: the copy in the cfg, the update's samples gone)
        string own = Path.Combine(modules, "romfs_patch.bin");
        File.WriteAllText(own, "o");
        File.WriteAllText(cfg, File.ReadAllText(cfg).Replace(update, own));
        check(GameSource.Update(root) == "" && GameSource.Missing(root).Count == 0, "own copy: made: the update's file is not needed, though its samples are still listed");
        File.WriteAllText(update, "the update"); File.WriteAllText(Path.Combine(modules, "mod.bin"), "a mod's data");
        check(GameSource.Spare(root) == "" && GameSource.CopySaid(root, update, T) == T(GameSource.CopyDone) + "\n" + update, "own copy: made: now the file can go, and is named");
        File.WriteAllText(baseCfg, update + "\n16\n");
        check(GameSource.CopySaid(root, update, T).StartsWith(T(GameSource.KeepAfter)), "own copy: made, but the base is read from that file: it has to stay");
        File.Delete(baseCfg);
        check(GameSource.CopyProblem(root, T) == "" || GameSource.CopyProblem(root, T).StartsWith("<Not enough free space"), "own copy: room or not");
    }
}
