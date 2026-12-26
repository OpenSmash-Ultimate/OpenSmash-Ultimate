// SPDX-License-Identifier: GPL-3.0-or-later
// A recorded match watched in OpenSmash's own game (runtime/hle_replay.c, SSBU_REPLAY): what the game needs for it. The game walks its
// menus by itself, unseen, as far as it can go without knowing the match (SSBU_REPLAY_WAIT). Told of one, it sets it up, which
// takes seconds, and shows its window once the fighters stand on the stage. It plays on a copy of the
// player's save, which is made anew each time: nothing of a replay gets into the real one.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenSmash.Core.Arena
{
    public static class ReplayGame
    {
        /// <summary>the game and the replay fit: two fighters and a stage this game has by name, and nobody who changes into another
        /// fighter on the way (Pyra and Mythra, the Trainer's Pokémon: hle_replay.c leads the one each player begins with)</summary>
        public static bool Fits(ReplayFile r) => r.Players.Count == 2 && ReplayScript.Match(r) != null && !r.Frames.Any(f => Enumerable.Range(0, r.Players.Count).Any(i => f.Main[i] == null && f.Of(i) != null));

        /// <summary>this build of the game can do it (one made before hle_replay.c would start as for playing, menus and all; one from before it could wait would do so for ever)</summary>
        public static bool Knows(string executable)
        {
            byte[] sign = Encoding.ASCII.GetBytes("SSBU_REPLAY_WAIT"), part = new byte[1 << 20]; int kept = 0;
            using var f = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            for (int n; (n = f.Read(part, kept, part.Length - kept)) > 0;)
            {
                int have = kept + n; if (part.AsSpan(0, have).IndexOf(sign) >= 0) return true;
                kept = Math.Min(sign.Length - 1, have); Array.Copy(part, have - kept, part, 0, kept);
            }
            return false;
        }

        public static string Folder(string root) => Path.Combine(root, "build", "replay_play");
        public static bool HasSave(string root) => File.Exists(CompleteSave.SaveFile(root));

        static string Told(string root) => Path.Combine(Folder(root), "match.txt");
        /// <summary>the game stands where only the match has to load</summary>
        public static bool IsReady(string root) => File.Exists(Told(root) + ".ready");

        /// <summary>the match in the game's form, for the game that Start's variables started: it is played as soon as the game is that far</summary>
        public static void Play(string root, string replay)
        {
            var r = ReplayFile.Read(replay); if (!Fits(r)) throw new NotSupportedException("a match the game can't set up");
            string script = Path.Combine(Folder(root), "match.osrp"), told = Told(root); ReplayScript.Write(r, script);
            string ends = (r.Frames.Max(f => f.Number) + 45).ToString(CultureInfo.InvariantCulture);   // (a moment after the last recorded frame)
            File.WriteAllText(told + ".part", script + "\n" + ReplayScript.Match(r) + "\n" + ends + "\n", new UTF8Encoding(false)); File.Move(told + ".part", told, true);   // (there all at once)
        }

        /// <summary>the copy of the save, made anew; what the game is to be started with. It ends with this program.</summary>
        public static Dictionary<string, string> Start(string root)
        {
            string at = Folder(root), save = Path.Combine(at, "save"); if (Directory.Exists(at)) Directory.Delete(at, true); Directory.CreateDirectory(save);
            Copy(CompleteSave.SaveDir(root), Path.Combine(save, CompleteSave.User));
            // (everything unlocked and nothing new to announce: a notice would stand in the way of the menus' walk)
            string file = CompleteSave.SaveFile(at); byte[] bytes = File.ReadAllBytes(file); if (CompleteSave.CompleteIn(bytes, DateTime.Now) != null) File.WriteAllBytes(file, bytes);
            return new()
            {
                ["SSBU_DATA_ROOT"] = at, ["SSBU_REPLAY_WAIT"] = Told(root), ["SSBU_REPLAY_PARENT"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture), ["SSBU_REPLAY_HIDE"] = "1", ["SSBU_SEQ"] = Walk,
                ["SSBU_FIXED_SEED"] = "1", ["SSBU_DETERMINISTIC"] = "1", ["SSBU_SPEED"] = "1", ["SSBU_RUNAHEAD"] = "0", ["SSBU_FRAME_RATE"] = "60", ["SSBU_MOTION"] = "off",
                ["SSBU_SKIP_MOVIES"] = "1", ["SSBU_ERROR_DIALOG"] = "0", ["SSBU_DISCORD"] = "0", ["SSBU_NEWS"] = "0", ["SSBU_RESULTS_LOBBY"] = "off",
                // (nobody plays: a controller that only one program can have stays with the game or the launcher that has it)
                ["SSBU_GC_USB"] = "0", ["SSBU_SWITCH2"] = "0", ["SSBU_PAD_BACKEND"] = "xinput",
            };
        }

        // From the title to the match (runtime/input_seq.h): each menu is known by how much is drawn in it. With the fighters picked it waits
        // for the mark "replay", which the game raises when it is told of a match: that one's fighters and stage are put in, whatever was picked.
        const string Walk = "@movie @draws:430-520/15 10:A @until:2700-3400/30:A/90 30:SUP/30 10:SLEFT/18 15:A 45 @replay 1:PLUS 60:A @untilmark:fight:A/200 1000000";

        static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
            foreach (string d in Directory.GetDirectories(from)) Copy(d, Path.Combine(to, Path.GetFileName(d)));
        }
    }
}
