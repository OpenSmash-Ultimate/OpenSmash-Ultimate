// SPDX-License-Identifier: GPL-3.0-or-later
// A recorded match in the form OpenSmash's own game plays it back in (runtime/hle_replay.c, SSBU_REPLAY): where each fighter is in
// every frame, plain, as runtime/replay_script.h reads it. And the match it has to set up for that (SSBU_DEBUG_MATCH).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OpenSmash.Core.Arena
{
    public static class ReplayScript
    {
        const int Most = 4;

        /// <summary>frame: the game's own count, from 1, as in the recording; what is missing in it stays as it was</summary>
        public static void Write(ReplayFile r, string file)
        {
            int players = Math.Min(Most, r.Players.Count), frames = r.Frames.Count == 0 ? 0 : r.Frames.Max(f => f.Number); if (players == 0 || frames <= 0 || frames > 60 * 60 * 60) throw new InvalidDataException("no frames");
            var order = Order(r); var at = new ReplayFrame[frames + 1]; foreach (var f in r.Frames) if (f.Number > 0) at[f.Number] = f;
            string part = file + ".part";
            using (var w = new BinaryWriter(File.Create(part)))
            {
                w.Write(new[] { (byte)'O', (byte)'S', (byte)'R', (byte)'P' }); w.Write(2); w.Write(players); w.Write(frames); var last = new ReplayBody[players];
                for (int n = 1; n <= frames; n++)
                    for (int p = 0; p < players; p++)
                    {
                        var b = at[n]?.Main.ElementAtOrDefault(order[p]) ?? (at[n] == null ? last[p] : null); last[p] = b ?? last[p]; var s = b ?? last[p] ?? new ReplayBody { Facing = 1 };
                        w.Write(s.Motion & 0xffffffffff); w.Write(s.X); w.Write(s.Y); w.Write(s.MotionFrame); w.Write(s.Damage); w.Write(s.Shield);
                        w.Write((short)s.Status); w.Write((sbyte)(s.Facing < 0 ? -1 : 1)); w.Write((byte)s.Situation); w.Write((byte)s.Stocks); w.Write((byte)(b == null ? 0 : 1)); w.Write(new byte[6]);
                    }
                Things(w, at, order);
            }
            File.Move(part, file, true);
        }

        // Each projectile and item from its first frame to its last, one after the other: what it is, then all their places. (An id that comes
        // back after a while is another one's; a frame or two in which it was not seen are filled with where it was.)
        static void Things(BinaryWriter w, ReplayFrame[] at, int[] order)
        {
            var all = new List<(ReplayObject Of, int First, List<ReplayObject> Spots)>(); var on = new Dictionary<uint, int>();
            for (int n = 1; n < at.Length; n++)
                foreach (var o in at[n]?.Objects ?? Array.Empty<ReplayObject>())
                {
                    if (on.TryGetValue(o.Id, out int i) && n - (all[i].First + all[i].Spots.Count) is var gone and >= 0 and <= 4) all[i].Spots.AddRange(Enumerable.Repeat(all[i].Spots[^1], gone));
                    else { on[o.Id] = i = all.Count; all.Add((o, n, new())); }
                    all[i].Spots.Add(o);
                }
            w.Write(all.Count); w.Write(all.Sum(t => t.Spots.Count)); int from = 0;
            foreach (var (o, first, spots) in all) { w.Write((ushort)o.Kind); w.Write((byte)o.Category); int whose = Array.IndexOf(order, o.Owner); w.Write((byte)(whose < 0 ? 255 : whose)); w.Write(first); w.Write(spots.Count); w.Write(from); from += spots.Count; }
            foreach (var s in all.SelectMany(t => t.Spots)) { w.Write(s.X); w.Write(s.Y); w.Write((sbyte)(s.Facing < 0 ? -1 : 1)); w.Write(new byte[3]); }
        }

        // (the game's players in the order of their entries)
        static int[] Order(ReplayFile r) => Enumerable.Range(0, r.Players.Count).OrderBy(i => r.Players[i].Entry).ToArray();

        /// <summary>the fighters, colours, stage and rules, as SSBU_DEBUG_MATCH takes them; null: a fighter or the stage has no name here</summary>
        public static string Match(ReplayFile r)
        {
            var players = Order(r).Take(Most).Select(i => r.Players[i]).ToArray(); if (players.Length < 2 || ReplayNames.StageKey(r.Stage) is not { } stage || players.Any(p => p.Fighter == null)) return null;
            return string.Join(',', players.Select((p, i) => $"p{i + 1}={ReplayNames.FighterInGame(p.Chara)},c{i + 1}={p.Colour}").Append("p2=human").Append("stage=" + stage).Append("form=" + (r.StageForm switch { 1 => "battlefield", 2 => "omega", _ => "normal" })).Append("hazards=" + (Moves(r) ? "on" : "off")).Append("items=off").Append(Rule(r, players)));
        }
        // Without hazards a stage comes to rest after the first second or two (Smashville's platform in the middle); with them it goes on.
        static bool Moves(ReplayFile r)
        {
            float[][] was = null; int from = 0;
            foreach (var f in r.Frames)
            {
                if (f.Number < 300) continue; if (was == null) { (was, from) = (f.Lines, f.Number); continue; }
                if (f.Number > from + 1800) break; if (f.Lines == was) continue;
                for (int i = 0; i < Math.Min(was.Length, f.Lines.Length); i++) if (r.Lines[i].FirstFrame <= from && was[i].Zip(f.Lines[i], (a, b) => Math.Abs(a - b)).Max() > 1) return true;
            }
            return false;
        }
        // The rule is said in full: the menus have the one the player's save was left with. A match on time goes to the half minute it was
        // recorded up to (its last moments may be a little past it); how long one on stocks could have gone on is not recorded.
        static string Rule(ReplayFile r, ReplayPlayer[] players)
        {
            int last = r.Frames.Count == 0 ? 0 : r.Frames.Max(f => f.Number);
            return r.Timed ? "rule=time,seconds=" + Math.Max(1, (last - 120 + 1799) / 1800) * 30 : $"rule=stock,stock={Math.Max(1, players.Max(p => Stocks(r, p)))},seconds={Math.Max(420, last / 60 + 60)}";
        }
        static int Stocks(ReplayFile r, ReplayPlayer p) => r.Frames.Select(f => f.Main[r.Players.IndexOf(p)]).FirstOrDefault(b => b != null)?.Stocks ?? 3;
    }
}
