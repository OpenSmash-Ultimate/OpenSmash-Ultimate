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
        File.WriteAllText(game, "g"); File.WriteAllText(update, "u"); File.WriteAllText(map, "m");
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
        check(GameSource.Update(root) == "" && GameSource.WillKeep(root), "own copy: nothing set up: no update file, and the player is told before the install");
        DiskSpace.SetSaving(root, false);
        check(!GameSource.WillKeep(root), "own copy: not told where copies are made (Save disk space off)");
        DiskSpace.SetSaving(root, true);
        var (game, update) = MakeInstall(root, Path.Combine(root, "games"));
        check(!GameSource.WillKeep(root), "own copy: not told again before a build of an install that is there");
        check(GameSource.Update(root) == update && GameSource.UpdateBytes(root) == 3_839_000_000, "own copy: the update's file and how much a copy takes");
        string keep = GameSource.KeepNow(root, T);
        check(keep.Contains(game) && keep.Contains(update) && keep.Contains(T(GameSource.KeepAfter)) && keep.Contains(T(GameSource.KeepCopy)), "own copy: after the install both files are named");
        check(GameSource.KeepNow(root, T) == "", "own copy: once");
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
        check(GameSource.CopyProblem(root, T) == "" || GameSource.CopyProblem(root, T).StartsWith("<Not enough free space"), "own copy: room or not");
    }
}
