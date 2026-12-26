// SPDX-License-Identifier: GPL-3.0-or-later
// Reading the matches SSBU Arena recorded: OpenSmash.Core/Arena/ReplayFile.cs and ArenaReplays.cs.
// arena/replay5.ssbv is ReplaySample's match (seed 7, 400 frames) made small by SSBU Arena's own tools/replay/ssbv5.py pack.
using System;
using System.IO;
using System.Linq;
using OpenSmash.Core;
using OpenSmash.Core.Arena;

static class ReplayChecks
{
    static readonly DateTime When = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    public static int Small(string path) => ReplaySample.Write(path, new ReplaySample.Side { Name = "One" }, new ReplaySample.Side { Name = "Zwölf", Fighter = "ptrainer_low" }, When, seed: 7, most: 400, ended: false);

    public static void Run(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "opensmash-replays-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try { Reading(check, dir); Folders(check, dir); }
        finally { Directory.Delete(dir, true); }
    }

    static void Reading(Action<bool, string> check, string dir)
    {
        string small = Path.Combine(dir, "small.ssbv"), full = Path.Combine(dir, "full.ssbv"); Small(small);
        var a = ReplayFile.Read(small);
        check(a.Version == 4 && a.Frames.Count == 400 && a.Length == 400 && a.When.ToUniversalTime() == When, "a replay's frames and date are read");
        check(a.Players.Select(p => p.Name).SequenceEqual(new[] { "One", "Zwölf" }) && a.Players[0].Fighter == "mario" && a.Players[1].Fighter == "ptrainer", "a replay's players and fighters are named");
        static string Called(string fighter, int colour) => new ReplayPlayer { Chara = ReplayNames.Hash40("ui_chara_" + fighter), Colour = colour }.CostumeName;
        ulong flame = 0xc10073143829f67e, light = 0xc1007414c6fc852a;      // (as the records of played matches hold them)
        check(ReplayNames.Fighter(flame) == "eflame" && ReplayNames.Fighter(light) == "elight" && ReplayNames.FighterInGame(flame) == "flame_first" && ReplayNames.FighterInGame(ReplayNames.Hash40("ui_chara_popo")) == "popo" && ReplayNames.FighterInGame(1) == null, "Pyra and Mythra are known by the names a match has them under");
        check(Called("pickel", 0) == null && Called("pickel", 3) == "Alex" && Called("pickel", 7) == "Enderman" && Called("koopajr", 2) == "Roy" && Called("mario", 1) == null, "costumes with a name of their own have it");
        check(ReplayNames.Stage(a.Stage) == "Battlefield" && a.Lines.Count == 7 && a.Lines[4].Passable && !a.Lines[0].Passable && a.Blast == (-240, 240, 192, -140), "a replay's stage and blast zones are read");
        check(a.Me == 0 && a.Won == null, "a match without an end has no winner");
        check(a.Frames.Any(f => f.Main[0]?.Hits.Length > 0) && a.Frames.All(f => f.Main[0] == null || f.Main[0].Hurts.Length == 10), "a replay's hit and hurt boxes are read");

        string script = Path.Combine(dir, "small.osrp"); ReplayScript.Write(a, script); byte[] said = File.ReadAllBytes(script); int number = a.Frames[^1].Number, last = 16 + (number * 2 - 1) * 40; var end = a.Frames[^1].Main[1]; int at = 16 + number * 80, things = BitConverter.ToInt32(said, at), spots = BitConverter.ToInt32(said, at + 4);
        check(said.Length == at + 8 + things * 16 + spots * 12 && BitConverter.ToInt32(said, 4) == 2 && BitConverter.ToInt32(said, 8) == 2 && BitConverter.ToUInt64(said, last) == (end.Motion & 0xffffffffff) && BitConverter.ToSingle(said, last + 8) == end.X && BitConverter.ToInt16(said, last + 28) == end.Status && said[last + 33] == 1, "a match is written down for the game to play it back");
        check(ReplayScript.Match(a) is { } match && match.StartsWith("p1=mario,c1=") && match.Contains(",p2=human,stage=battle_field,form=normal,hazards=off,items=off,rule=stock,stock=3,seconds=420"), $"and how it has to be set up ({ReplayScript.Match(a)})");

        // the match in the game: on a copy of the save, which alone is completed
        string root = Path.Combine(dir, "game"), save = CompleteSave.SaveFile(root); check(ReplayGame.Fits(a) && !ReplayGame.HasSave(root), "a match fits the game; without a save there is nothing to play it on");
        var body = a.Frames[200].Main[1]; a.Frames[200].Main[1] = null; bool gone = ReplayGame.Fits(a); var others = a.Frames[200].Others; a.Frames[200].Others = new() { (1, body) }; check(gone && !ReplayGame.Fits(a), "a match in which somebody changes into another fighter does not"); (a.Frames[200].Main[1], a.Frames[200].Others) = (body, others);
        Directory.CreateDirectory(Path.GetDirectoryName(save)); var kept = new byte[CompleteSave.Size]; BitConverter.GetBytes(CompleteSave.Size).CopyTo(kept, 0); BitConverter.GetBytes(CompleteSave.Format).CopyTo(kept, 4); BitConverter.GetBytes(CompleteSave.Version1305).CopyTo(kept, 8); foreach (int n in CompleteSave.Starters) kept[CompleteSave.Flags + 8 * n] = 1; File.WriteAllBytes(save, kept);
        for (int again = 0; again < 2; again++)
        {
            var with = ReplayGame.Start(root); ReplayGame.Play(root, small); string own = with["SSBU_DATA_ROOT"]; byte[] copy = File.ReadAllBytes(CompleteSave.SaveFile(own));
            check(ReplayGame.HasSave(root) && File.ReadAllBytes(save).SequenceEqual(kept) && copy.Length == kept.Length && copy[CompleteSave.Flags + 8 * 73] == 1, "a match in the game: the player's save stays as it is, its copy has everything");
            string[] order = File.ReadAllText(with["SSBU_REPLAY_WAIT"]).Split('\n'); check(order.Length == 4 && File.ReadAllBytes(order[0]).SequenceEqual(said) && order[1] == ReplayScript.Match(a) && order[2] == (number + 45).ToString() && order[3] == "" && with["SSBU_SEQ"].Contains(" @replay ") && !ReplayGame.IsReady(root), "a match in the game: the match and its end are said");
        }
        string old = Path.Combine(dir, "old.exe"), able = Path.Combine(dir, "able.exe"); var program = new byte[(1 << 20) + 500]; File.WriteAllBytes(old, program); System.Text.Encoding.ASCII.GetBytes("SSBU_REPLAY_WAIT").CopyTo(program, (1 << 20) - 7); File.WriteAllBytes(able, program);
        check(!ReplayGame.Knows(old) && ReplayGame.Knows(able), "a game made before replays could play in it is told apart");

        var b = ReplayFile.Read(Path.Combine(AppContext.BaseDirectory, "arena", "replay5.ssbv")); double most = 0, box = 0; bool same = b.Frames.Count == a.Frames.Count;
        for (int i = 0; same && i < a.Frames.Count; i++)
            for (int k = 0; k < 2; k++)
            {
                ReplayBody x = a.Frames[i].Main[k], y = b.Frames[i].Main[k];
                if (x == null || y == null) { same &= x == y; continue; }
                same &= x.Motion == y.Motion && x.Stocks == y.Stocks && x.Facing == y.Facing && x.Hits.Length == y.Hits.Length && x.Hurts.Length == y.Hurts.Length && a.Frames[i].Objects.Length == b.Frames[i].Objects.Length;
                if (!same) break;
                most = new[] { most, Math.Abs(x.X - y.X), Math.Abs(x.Y - y.Y), Math.Abs(x.Damage - y.Damage) }.Max();
                for (int h = 0; h < x.Hurts.Length; h++) box = new[] { box, Math.Abs(x.Hurts[h].X - y.Hurts[h].X), Math.Abs(x.Hurts[h].Y2 - y.Hurts[h].Y2) }.Max();
                for (int h = 0; h < x.Hits.Length; h++) box = Math.Max(box, Math.Abs(x.Hits[h].X2 - y.Hits[h].X2));
            }
        check(b.Version == 5 && same && most < .01 && box < 1, $"the small kind of replay reads as the one it was made from ({most:0.0000}, boxes {box:0.00})");

        ReplaySample.Write(full, new ReplaySample.Side { Name = "One" }, new ReplaySample.Side { Name = "CPU", Fighter = "link", Type = 1 }, When.AddDays(1), seed: 3, most: 60 * 600, kind: 0);
        var c = ReplayFile.Read(full); var s = ReplayStats.Of(c); int loser = 1 - c.Winner;
        check(c.Winner >= 0 && c.Me == 0 && c.Won == (c.Winner == 0) && s.Players[loser].Lost == 3 && s.Knockouts.Count(k => k.Player == loser) == 3, "a match against a computer is this PC's player's, and its knockouts are counted");
        check(s.Players[0].Dealt > 0 && s.Players[0].Hits > 0 && s.Players[0].Moves.Count > 0 && s.Knockouts.All(k => k.Damage >= 0 && k.At > 0), "damage, hits and moves are counted");
        string time = Path.Combine(dir, "time.ssbv"); ReplaySample.Write(time, new ReplaySample.Side { Name = "One" }, new ReplaySample.Side { Name = "CPU", Fighter = "link", Type = 1 }, When, seed: 3, most: 9000, kind: 0, timed: true);
        var d = ReplayFile.Read(time); File.Delete(time); var o = ReplayStats.Of(d); int away = Enumerable.Range(0, 2).Sum(k => Enumerable.Range(1, d.Frames.Count - 1).Count(i => d.Frames[i].Main[k].Out && !d.Frames[i - 1].Main[k].Out));
        check(ReplayScript.Match(d) is { } onTime && onTime.EndsWith($",rule=time,seconds={(d.Frames[^1].Number + 1679) / 1800 * 30}") && !onTime.Contains("stock"), $"a match on time is set up as one, for as long as it went ({ReplayScript.Match(d)}, {d.Frames[^1].Number} frames)");
        check(d.Timed && !c.Timed && d.Won == null && away > 2 && o.Knockouts.Count == away && o.Players.Sum(p => p.Lost) == away, $"a match on time: who is out is counted, without any stocks ({away})");
        check(ReplayNames.Move(ReplayNames.Hash40("attack_s4_s")) == "Forward smash" && ReplayNames.Move(ReplayNames.Hash40("wait")) == null && ReplayNames.Fighter(1) == null && ReplayNames.Stage(1) == "", "unknown moves, fighters and stages say so");

        // damaged files are refused, never a crash
        byte[] good = File.ReadAllBytes(small), five = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "arena", "replay5.ssbv")); var random = new Random(5); string bad = Path.Combine(dir, "bad.ssbv"), odd = null;
        for (int i = 0; i < 300 && odd == null; i++)
        {
            var f = (byte[])(i % 2 == 0 ? good : five).Clone();
            if (i % 3 == 0) f = f.Take(random.Next(f.Length)).ToArray(); else for (int n = 0; n < 4; n++) f[random.Next(i % 3 == 1 ? 0x200 : f.Length)] = (byte)random.Next(256);
            File.WriteAllBytes(bad, f);
            try { ReplayStats.Of(ReplayFile.Read(bad)); } catch (Exception e) when (e is IOException || e is InvalidDataException || e is NotSupportedException) { } catch (Exception e) { odd = i + ": " + e; }
        }
        File.Delete(bad); check(odd == null, "a damaged replay is refused " + odd);
    }

    static void Folders(Action<bool, string> check, string dir)
    {
        string install = Path.Combine(dir, "install"), build = Path.Combine(install, "build"), other = Path.Combine(dir, "elsewhere"); Directory.CreateDirectory(Path.Combine(build, "config"));
        check(ArenaReplays.Folder(null) == null && ArenaReplays.Folder(install) == Path.Combine(build, "saves", "replays"), "replays are in the saves folder of SSBU Arena's build");
        File.WriteAllText(Path.Combine(build, "config", "launcher.ini"), "theme=1\nsaves = " + other + "\n");
        check(ArenaReplays.Folder(install) == Path.Combine(other, "replays"), "a saves folder chosen in SSBU Arena is followed");
        check(ArenaReplays.Look(install).Recorded, "matches are recorded unless that is switched off");
        File.AppendAllText(Path.Combine(build, "config", "launcher.ini"), "replay_matchmaking = off\nreplay_ldn = off\n"); check(ArenaReplays.Look(install).Recorded, "one kind of match is still recorded");
        File.AppendAllText(Path.Combine(build, "config", "launcher.ini"), "replay_local = off\n"); check(!ArenaReplays.Look(install).Recorded, "recording is off when every kind is off");
        File.WriteAllText(Path.Combine(install, "build_location.txt"), "\"" + other + "\"\n");
        check(ArenaReplays.Folder(install) == Path.Combine(other, "saves", "replays"), "a build on another drive is followed");
        Directory.CreateDirectory(Path.Combine(dir, "dump", "romfs"));
        check(ArenaReplays.Folder(install) == Path.Combine(dir, "saves", "replays"), "the portable layout keeps its saves beside the build");
        check(ArenaReplays.List(Path.Combine(dir, "none")).Count == 0 && ArenaReplays.List(null).Count == 0, "no replays folder, no replays");
        File.WriteAllText(Path.Combine(dir, "junk.ssbv"), "not a replay");
        check(ArenaReplays.List(dir).Select(r => Path.GetFileName(r.Path)).SequenceEqual(new[] { "full.ssbv", "small.ssbv" }), "replays are listed newest first, without what is none");
        var small = ArenaReplays.List(dir)[1]; bool kept = false; try { ArenaReplays.Delete(other, small); } catch (IOException) { kept = File.Exists(small.Path); }
        ArenaReplays.Delete(dir, small); check(kept && !File.Exists(small.Path) && ArenaReplays.List(dir).Count == 1, "only a replay of the replays folder can be deleted");
    }
}
