// SPDX-License-Identifier: GPL-3.0-or-later
// The matches SSBU Arena recorded on this PC: where they are, the list, and what a match comes to in numbers. Read from its
// saves folder, so neither its window nor its program is needed. Its own `--play` keeps the newest 100 and makes them small.
// Names and statistics after SSBU Arena's launcher (ReplayState.cs, GPL-3.0-or-later).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenSmash.Core.Arena
{
    public static class ArenaReplays
    {
        /// <summary>&lt;saves&gt;\replays of the install in installDir (null: none), and whether its matches are recorded at all. The
        /// saves folder is the one its launcher.ini names, else beside its build, which build_location.txt can put on another drive</summary>
        public static (string Folder, bool Recorded) Look(string installDir)
        {
            if (string.IsNullOrEmpty(installDir)) return (null, true);
            try
            {
                string build = Build(installDir);
                string saves = Directory.Exists(Path.Combine(build, "..", "dump", "romfs")) ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(build)), "saves") : Path.Combine(build, "saves");
                string ini = Path.Combine(build, "config", "launcher.ini"); var off = new HashSet<string>();
                if (File.Exists(ini))
                    foreach (string line in File.ReadLines(ini))
                    {
                        int eq = line.IndexOf('='); if (eq <= 0) continue;
                        string key = line.Substring(0, eq).Trim().ToLowerInvariant(), value = line.Substring(eq + 1).Trim();
                        if (key == "saves" && value != "") saves = Path.GetFullPath(value, build);
                        if (value == "off") off.Add(key);
                    }
                return (Path.Combine(saves, "replays"), !off.IsSupersetOf(Kinds));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException) { return (null, true); }
        }
        /// <summary>the install's build folder, which build_location.txt can put on another drive</summary>
        internal static string Build(string installDir)
        {
            string at = Path.Combine(installDir, "build_location.txt");
            return File.Exists(at) && File.ReadLines(at).FirstOrDefault()?.Trim().Trim('"') is { Length: > 0 } moved ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(moved), installDir) : Path.Combine(installDir, "build");
        }
        // (what can be recorded: ranked matches, rooms, matches on this PC. Its fourth switch is for what it does not have yet)
        static readonly string[] Kinds = { "replay_matchmaking", "replay_ldn", "replay_local" };
        public static string Folder(string installDir) => Look(installDir).Folder;

        /// <summary>the folder's matches, the newest first; a file that is no replay is left out</summary>
        public static List<ReplayFile> List(string folder)
        {
            var list = new List<ReplayFile>();
            if (folder == null || !Directory.Exists(folder)) return list;
            foreach (string path in Directory.GetFiles(folder, "*.ssbv"))
                try { if (ReplayFile.ReadHead(path) is { LoopTest: false, Players.Count: > 0 } r) list.Add(r); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is NotSupportedException || e is InvalidDataException) { }
            return list.OrderByDescending(r => r.UnixTime).ThenByDescending(r => r.Path, StringComparer.Ordinal).ToList();
        }

        /// <summary>removes one recorded match for good; nothing else can be removed with it</summary>
        public static void Delete(string folder, ReplayFile replay)
        {
            string path = Path.GetFullPath(replay.Path);
            if (!path.EndsWith(".ssbv", StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(path) != Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar)) throw new IOException("not in the replays folder");
            File.Delete(path);
        }
    }

    /// <summary>a match in numbers</summary>
    public sealed class ReplayStats
    {
        public sealed class Player { public float Dealt; public int Hits, Lost; public List<(string Move, int Times)> Moves = new List<(string, int)>(); }
        /// <summary>a stock lost, or in a match on time a knockout: whose, the place in Frames, the damage it had</summary>
        public List<(int At, int Player, float Damage)> Knockouts = new List<(int, int, float)>();
        public Player[] Players;
        /// <summary>every hit: the first frame with its damage, who took it and how much it was</summary>
        public List<(int At, int Player, float Damage)> Struck = new List<(int, int, float)>();

        public static ReplayStats Of(ReplayFile r)
        {
            int n = r.Players.Count; var s = new ReplayStats { Players = Enumerable.Range(0, n).Select(_ => new Player()).ToArray() };
            var last = new ReplayBody[n]; var moves = Enumerable.Range(0, n).Select(_ => new Dictionary<string, int>()).ToArray();
            for (int at = 0; at < r.Frames.Count; at++)
                for (int k = 0; k < n; k++)
                {
                    var now = r.Frames[at].Of(k); if (now == null) continue;
                    var was = last[k]; last[k] = now;
                    if (was != null && now.Stocks == was.Stocks && !now.Out && now.Damage - was.Damage > .05f && n == 2) { s.Players[1 - k].Dealt += now.Damage - was.Damage; s.Players[1 - k].Hits++; }
                    if (was != null && now.Stocks == was.Stocks && !now.Out && now.Damage - was.Damage > .05f) s.Struck.Add((at, k, now.Damage - was.Damage));
                    if (was != null && now.Stocks < was.Stocks) { s.Players[k].Lost += was.Stocks - now.Stocks; s.Knockouts.Add((at, k, was.Damage)); }
                    if (r.Timed && now.Out && was is { Out: false }) { s.Players[k].Lost++; s.Knockouts.Add((at, k, was.Damage)); }
                    if ((was == null || was.Motion != now.Motion) && ReplayNames.Move(now.Motion) is { } move) moves[k][move] = moves[k].GetValueOrDefault(move) + 1;
                }
            // (the last knockout comes after the last frame that is recorded: only the stocks at the end tell of it)
            for (int k = 0; k < n && r.Ended; k++)
                if (last[k] != null && r.Players[k].EndStocks < last[k].Stocks) { s.Players[k].Lost += last[k].Stocks - r.Players[k].EndStocks; s.Knockouts.Add((r.Frames.Count - 1, k, last[k].Damage)); }
            for (int k = 0; k < n; k++) s.Players[k].Moves = moves[k].OrderByDescending(m => m.Value).ThenBy(m => m.Key, StringComparer.Ordinal).Select(m => (m.Key, m.Value)).ToList();
            return s;
        }
    }

    /// <summary>the names behind the game's hash40 ids (a name's length and its CRC-32)</summary>
    public static class ReplayNames
    {
        const ulong Bits40 = 0xffffffffff;
        public static ulong Hash40(string name)
        {
            uint crc = 0xffffffff;
            foreach (byte b in Encoding.ASCII.GetBytes(name)) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xedb88320u & (uint)-(int)(crc & 1)); }
            return ((ulong)name.Length << 32) | ~crc;
        }

        // (keys of the select screen that are a fighter under another name)
        // Pyra and Mythra: a match names them without the e.
        static readonly Dictionary<ulong, (string Name, string Key)> _fighters = Mastery.Names.Keys.Select(k => (Id: k, Key: k))
            .Concat(new[] { ("flame_first", "eflame"), ("flame_only", "eflame"), ("light_first", "elight"), ("light_only", "elight"), ("eflame_first", "eflame"), ("eflame_only", "eflame"), ("elight_first", "elight"), ("elight_only", "elight"), ("ptrainer_low", "ptrainer"), ("popo", "ice_climber") })
            .GroupBy(f => Hash40("ui_chara_" + f.Item1)).ToDictionary(g => g.Key, g => g.First());
        public static string Fighter(ulong chara) => _fighters.GetValueOrDefault(chara & Bits40).Key;
        /// <summary>the name in the id itself, by which the game has them ("flame_first"), null for one that is not known here</summary>
        public static string FighterInGame(ulong chara) => _fighters.GetValueOrDefault(chara & Bits40).Name;

        static readonly Dictionary<ulong, (string Key, string Name)> _stages = new[]
        {
            ("battle_field", "Battlefield"), ("battle_field_s", "Small Battlefield"), ("battle_field_l", "Big Battlefield"), ("end", "Final Destination"), ("poke_stadium2", "Pokémon Stadium 2"),
            ("animal_village", "Smashville"), ("animal_city", "Town and City"), ("yoshi_story", "Yoshi's Story"), ("fox_lylatcruise", "Lylat Cruise"), ("kalos_pokemon_league", "Kalos Pokémon League"),
            ("dolly_stadium", "King of Fighters Stadium"), ("trail_castle", "Hollow Bastion"),
        }.ToDictionary(s => Hash40("ui_stage_" + s.Item1));
        /// <summary>the stage's name, "" for one that is not known here</summary>
        public static string Stage(ulong stage) => _stages.GetValueOrDefault(stage & Bits40).Name ?? "";
        /// <summary>the game's own key for it ("battle_field"), null for one that is not known here</summary>
        public static string StageKey(ulong stage) => _stages.GetValueOrDefault(stage & Bits40).Key;

        static readonly Dictionary<ulong, string> _moves = MakeMoves();
        static Dictionary<ulong, string> MakeMoves()
        {
            var d = new Dictionary<ulong, string>();
            void Add(string name, params string[] motions) { foreach (string m in motions) d[Hash40(m)] = name; }
            Add("Jab", "attack_11", "attack_12", "attack_13", "attack_100", "attack_100_start", "attack_100_end"); Add("Dash attack", "attack_dash");
            Add("Forward tilt", "attack_s3_s", "attack_s3_hi", "attack_s3_lw", "attack_s3_s2"); Add("Up tilt", "attack_hi3"); Add("Down tilt", "attack_lw3");
            Add("Forward smash", "attack_s4_s", "attack_s4_hi", "attack_s4_lw", "attack_s4_s2"); Add("Up smash", "attack_hi4"); Add("Down smash", "attack_lw4");
            Add("Neutral air", "attack_air_n"); Add("Forward air", "attack_air_f"); Add("Back air", "attack_air_b"); Add("Up air", "attack_air_hi"); Add("Down air", "attack_air_lw");
            foreach (var (part, name) in new[] { ("n", "Neutral special"), ("s", "Side special"), ("hi", "Up special"), ("lw", "Down special") })
                Add(name, "special_" + part, "special_air_" + part, "special_" + part + "_start", "special_air_" + part + "_start");
            Add("Grab", "catch", "catch_dash", "catch_turn"); Add("Pummel", "catch_attack");
            Add("Forward throw", "throw_f"); Add("Back throw", "throw_b"); Add("Up throw", "throw_hi"); Add("Down throw", "throw_lw");
            Add("Spot dodge", "escape"); Add("Roll", "escape_f", "escape_b"); Add("Air dodge", "escape_air", "escape_air_slide");
            Add("Ledge attack", "cliff_attack"); Add("Getup attack", "down_attack_u", "down_attack_d", "slip_attack"); Add("Final Smash", "final", "final_air");
            return d;
        }
        /// <summary>the move a motion is; null: none that counts as one (standing, running, being hit)</summary>
        public static string Move(ulong motion) => _moves.GetValueOrDefault(motion & Bits40);

        static readonly HashSet<ulong> _guard = new[] { "guard", "guard_on", "guard_damage" }.Select(Hash40).ToHashSet();
        public static bool Shielding(ReplayBody b) => b.Shield >= 0 && b.Shield <= 50 && _guard.Contains(b.Motion & Bits40);
    }
}
