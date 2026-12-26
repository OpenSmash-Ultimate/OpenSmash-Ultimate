// SPDX-License-Identifier: GPL-3.0-or-later
// A match SSBU Arena's game recorded (.ssbv), read without SSBU Arena: not a video but what the game itself said in every
// frame about each fighter (place, damage, move, shield, stocks, hit and hurt boxes), the stage's lines and the blast zones.
// The layout is documented in SSBU Arena's fighter_sdk/replay_state.c (versions 1 to 4) and tools/replay/ssbv5.py (version 5,
// the small one its launcher makes after a game). Reading follows its launcher's ReplayState.cs and ReplayCompact.cs
// (github.com/SSBUArena/ssbu-arena, GPL-3.0-or-later). Nothing is written here.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace OpenSmash.Core.Arena
{
    public struct ReplayHit
    {
        public float X, Y, X2, Y2, R, Damage; public int Flags;
        /// <summary>where a grab catches, not where an attack hits</summary>
        public bool Grab => (Flags & 4) != 0;
    }

    /// <summary>a part of a fighter that can be hit; Safe: attacks don't get it now (a dodge, a ledge, a respawn)</summary>
    public struct ReplayHurt { public float X, Y, X2, Y2, R; public int Part; public bool Safe; }

    public sealed class ReplayBody
    {
        public float X, Y, Damage, Shield, MotionFrame;
        public ulong Motion;
        public int Status, Facing, Situation, Stocks, Slot;
        /// <summary>past the blast zone, until the platform brings them back: the game keeps them there for a second (its states 181 and 470)</summary>
        public bool Out => Status == 181 || Status == 470;
        public ReplayHit[] Hits; public ReplayHurt[] Hurts;
        public ReplayBody Copy() => (ReplayBody)MemberwiseClone();
    }

    /// <summary>a projectile or an item</summary>
    public sealed class ReplayObject
    {
        public uint Id; public int Kind, Category, Owner, Facing; public float X, Y, MotionFrame, Scale; public ulong Motion; public ReplayHit[] Hits;
        /// <summary>how far it is turned as seen from the side, in degrees</summary>
        public float Turn;
        public ReplayObject Copy() => (ReplayObject)MemberwiseClone();
    }

    public sealed class ReplayLine
    {
        public float X1, Y1, X2, Y2; public int Flags;
        public bool Floor => (Flags & 1) != 0; public bool Passable => (Flags & 2) != 0;
        public int FirstFrame => (int)((uint)Flags >> 8);
    }

    public sealed class ReplayFrame
    {
        /// <summary>the game's own count, and this frame's place in the file</summary>
        public int Number, At;
        /// <summary>how far it is on the way to the next frame, 0 to under 1 (Between)</summary>
        public float Part;
        /// <summary>each player's fighter; null: not in this frame</summary>
        public ReplayBody[] Main;
        /// <summary>the players' other bodies (Nana, the Trainer's next Pokemon): whose, and the body; null: none</summary>
        public List<(int Player, ReplayBody Body)> Others;
        /// <summary>the stage lines' ends now (x1, y1, x2, y2), one array for as many frames as nothing moves</summary>
        public float[][] Lines; public ulong LinesOn;
        public ReplayObject[] Objects = Array.Empty<ReplayObject>();
        public ReplayBody Of(int player) => player < Main.Length && Main[player] != null ? Main[player] : Others?.FirstOrDefault(o => o.Player == player).Body;
        public bool Shows(ReplayLine line, int at) => Number >= line.FirstFrame && (at >= 64 || (LinesOn & (1UL << at)) != 0);

        // (more in one frame than any launch: they were put there, by a respawn or a warp)
        const float Jump = 24;
        /// <summary>the match a part of the way from one frame to the next: the game wrote 60 a second, a screen shows more, and slow
        /// motion needs what lies between them. What comes, goes or is put somewhere else stays as it is in the first of the two</summary>
        public static ReplayFrame Between(ReplayFrame a, ReplayFrame b, float t)
        {
            if (!(t > 0) || b == null || a == b) return a;
            return new ReplayFrame
            {
                Number = a.Number, At = a.At, Part = Math.Min(t, .999f), LinesOn = a.LinesOn, Lines = a.Lines == b.Lines || a.Lines.Length != b.Lines.Length ? a.Lines : a.Lines.Select((l, i) => Moved(l, b.Lines[i])).ToArray(),
                Main = a.Main.Select((m, i) => i < b.Main.Length ? Body(m, b.Main[i]) : m).ToArray(),
                Others = a.Others?.Select(o => (o.Player, Body(o.Body, b.Others?.FirstOrDefault(n => n.Body.Slot == o.Body.Slot).Body))).ToList(),
                Objects = a.Objects.Length == 0 ? a.Objects : a.Objects.Select(o => Thing(o, Array.Find(b.Objects, n => n.Id == o.Id))).ToArray(),
            };
            float Mix(float x, float y) => x + (y - x) * t;
            bool Near(float x, float y, float x1, float y1) => Math.Abs(x1 - x) < Jump && Math.Abs(y1 - y) < Jump;
            float[] Moved(float[] l, float[] n) => l == n || !Near(l[0], l[1], n[0], n[1]) ? l : new[] { Mix(l[0], n[0]), Mix(l[1], n[1]), Mix(l[2], n[2]), Mix(l[3], n[3]) };
            ReplayHit[] Hits(ReplayHit[] h, ReplayHit[] n, float dx, float dy)
            {   // (without the same ones in the next frame they go along with whose they are)
                var to = (ReplayHit[])h.Clone();
                for (int i = 0; i < to.Length; i++)
                    if (n.Length == h.Length && Near(h[i].X, h[i].Y, n[i].X, n[i].Y)) (to[i].X, to[i].Y, to[i].X2, to[i].Y2, to[i].R) = (Mix(h[i].X, n[i].X), Mix(h[i].Y, n[i].Y), Mix(h[i].X2, n[i].X2), Mix(h[i].Y2, n[i].Y2), Mix(h[i].R, n[i].R));
                    else { to[i].X += dx; to[i].X2 += dx; to[i].Y += dy; to[i].Y2 += dy; }
                return to;
            }
            ReplayBody Body(ReplayBody m, ReplayBody n)
            {
                if (m == null || n == null || m.Out != n.Out || !Near(m.X, m.Y, n.X, n.Y)) return m;
                var to = m.Copy(); (to.X, to.Y, to.Shield) = (Mix(m.X, n.X), Mix(m.Y, n.Y), Mix(m.Shield, n.Shield)); to.Hits = Hits(m.Hits, n.Hits, to.X - m.X, to.Y - m.Y); to.Hurts = (ReplayHurt[])m.Hurts.Clone();
                for (int i = 0; i < to.Hurts.Length; i++)
                {
                    ref var h = ref to.Hurts[i];
                    if (n.Hurts.Length == to.Hurts.Length && n.Hurts[i] is var g && g.Part == h.Part) (h.X, h.Y, h.X2, h.Y2, h.R) = (Mix(h.X, g.X), Mix(h.Y, g.Y), Mix(h.X2, g.X2), Mix(h.Y2, g.Y2), Mix(h.R, g.R));
                    else { h.X += to.X - m.X; h.X2 += to.X - m.X; h.Y += to.Y - m.Y; h.Y2 += to.Y - m.Y; }
                }
                return to;
            }
            ReplayObject Thing(ReplayObject o, ReplayObject n)
            {
                if (n == null || n.Kind != o.Kind || n.Category != o.Category || !Near(o.X, o.Y, n.X, n.Y)) return o;
                float turn = n.Turn - o.Turn; turn -= 360 * MathF.Round(turn / 360); float on = n.MotionFrame - o.MotionFrame;
                var to = o.Copy(); (to.X, to.Y, to.Scale) = (Mix(o.X, n.X), Mix(o.Y, n.Y), Mix(o.Scale, n.Scale)); if (o.Facing == n.Facing) to.Turn = o.Turn + turn * t;
                if (o.Motion == n.Motion && on > 0 && on < 4) to.MotionFrame += on * t;
                to.Hits = Hits(o.Hits, n.Hits, to.X - o.X, to.Y - o.Y); return to;
            }
        }
    }

    public sealed class ReplayPlayer
    {
        public ulong Chara; public int Kind, Colour, Type, Entry, Slot, EndStocks; public string Name = "";
        /// <summary>the fighter's game key ("mario"), null when this version does not know it</summary>
        public string Fighter => ReplayNames.Fighter(Chara);
        public bool Computer => Type == 1;
        /// <summary>what the game calls the fighter in some of their costumes; null: as always</summary>
        public string CostumeName => Fighter switch
        {
            "pickel" => Colour == 6 ? "Zombie" : Colour == 7 ? "Enderman" : Colour % 2 == 1 ? "Alex" : null,
            "koopajr" => Colour is > 0 and < 8 ? new[] { "Larry", "Roy", "Wendy", "Iggy", "Morton", "Lemmy", "Ludwig" }[Colour - 1] : null,
            _ => null,
        };
    }

    public sealed class ReplayFile
    {
        const int Head = 0x200, MostBytes = 512 << 20;
        public string Path = "";
        public int Version, Flags, Length, Kind, LocalPlayer, Winner, StageForm;
        public long UnixTime; public ulong Stage;
        public float[] Dead = new float[4];
        public byte[] SlotEntry = new byte[4];
        public List<ReplayPlayer> Players = new List<ReplayPlayer>();
        public List<ReplayLine> Lines = new List<ReplayLine>();
        public List<ReplayFrame> Frames = new List<ReplayFrame>();

        public DateTime When => DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(UnixTime, 0, 253402300799)).LocalDateTime;
        /// <summary>a test of the netcode on one PC: nobody's match</summary>
        public bool LoopTest => (Flags & 2) != 0;
        public bool Ended => (Flags & 4) != 0;
        /// <summary>a match on time: nobody has stocks, and the file counts nothing (its kind of rules says stocks there too)</summary>
        public bool Timed;
        /// <summary>which of the players is the one of this PC, -1: not known (two people here, or only computers)</summary>
        public int Me
        {
            get
            {
                if (LoopTest) return -1;
                if (Kind != 0) return LocalPlayer >= 0 && LocalPlayer < Players.Count ? LocalPlayer : -1;
                return Players.Count(p => p.Type == 0) == 1 ? Players.FindIndex(p => p.Type == 0) : -1;
            }
        }
        /// <summary>true: won, false: lost, null: no result, or nobody's of this PC</summary>
        public bool? Won => Me < 0 || Winner < 0 || Winner >= Players.Count ? null : Winner == Me;
        /// <summary>blast zones: left, right, top, bottom</summary>
        public (float Left, float Right, float Top, float Bottom) Blast
        {
            get
            {
                float l = Math.Min(Dead[0], Dead[1]), r = Math.Max(Dead[0], Dead[1]), t = Math.Max(Dead[2], Dead[3]), b = Math.Min(Dead[2], Dead[3]);
                return r - l >= 50 && t - b >= 50 ? (l, r, t, b) : (-240, 240, 200, -140);
            }
        }

        /// <summary>who fought, when and where, without the match itself (0.5 KB of the file)</summary>
        public static ReplayFile ReadHead(string path)
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var b = new byte[Head];
            f.ReadExactly(b);
            return ParseHead(b, path);
        }

        public static ReplayFile Read(string path)
        {
            byte[] f;
            using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (s.Length > MostBytes) throw new InvalidDataException("too large for a replay");
                f = new byte[s.Length]; s.ReadExactly(f);
            }
            var r = ParseHead(f, path);
            try
            {
                int at = BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(6)), lines = I32(f, 0x58);
                int stored = I32(f, 0x18), raw = I32(f, 0x1c);
                if (stored < 0 || raw < 0 || raw > MostBytes || lines < 0 || lines > 4096 || (long)at + stored > f.Length) throw new InvalidDataException("cut short");
                byte[] body;
                if (f[0x20] == 0) body = f.AsSpan(at, stored).ToArray();
                else if (f[0x20] == 1)
                {
                    body = new byte[raw];
                    using var z = new DeflateStream(new MemoryStream(f, at, stored), CompressionMode.Decompress);
                    z.ReadExactly(body);
                }
                else throw new InvalidDataException("unknown compression");
                if (r.Version == 5) body = Expand(body, lines);
                r.ParseBody(body, lines);
            }
            catch (Exception e) when (e is ArgumentException || e is IndexOutOfRangeException || e is EndOfStreamException || e is OverflowException || e is KeyNotFoundException)
            { throw new InvalidDataException("damaged", e); }
            return r;
        }

        static int I32(byte[] b, int o) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o));
        static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o));
        static float F32(byte[] b, int o) => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o));
        static short I16(byte[] b, int o) => BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(o));
        static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
        static string Text(byte[] b, int o, int n)
        {
            int end = Array.IndexOf(b, (byte)0, o, n);
            return Encoding.UTF8.GetString(b, o, (end < 0 ? o + n : end) - o);
        }

        static ReplayFile ParseHead(byte[] f, string path)
        {
            if (f.Length < Head || f[0] != 'S' || f[1] != 'S' || f[2] != 'B' || f[3] != 'V') throw new InvalidDataException("not a replay");
            var r = new ReplayFile { Path = path, Version = U16(f, 4), Flags = I32(f, 8), Length = I32(f, 0xc), UnixTime = (long)U64(f, 0x10), Stage = U64(f, 0x28), StageForm = I32(f, 0x30) };
            if (r.Version < 1 || r.Version > 5) throw new NotSupportedException("replay version " + r.Version);
            for (int i = 0; i < 4; i++) r.Dead[i] = F32(f, 0x38 + 4 * i);
            for (int i = 0; i < Math.Min((int)f[0x21], 4); i++)
            {
                int o = 0x60 + 0x40 * i;
                if (I32(f, o + 8) < 0 && f[o + 15] == 0xff) continue;   // (the first test builds wrote empty players)
                r.Players.Add(new ReplayPlayer { Chara = U64(f, o), Kind = I32(f, o + 8), Colour = f[o + 12], Type = f[o + 13], Entry = f[o + 14], Slot = f[o + 15], Name = Text(f, o + 16, 32), EndStocks = I32(f, o + 48) });
            }
            r.Timed = f[0x23] == 0; r.LocalPlayer = I32(f, 0x180); r.Winner = I32(f, 0x198);
            Array.Copy(f, 0x1a0, r.SlotEntry, 0, 4);
            r.Kind = f[0x1a8];
            return r;
        }

        void ParseBody(byte[] b, int lines)
        {
            int o = 0; var now = new float[lines][];
            for (int i = 0; i < lines; i++, o += 20)
            {
                var l = new ReplayLine { X1 = F32(b, o), Y1 = F32(b, o + 4), X2 = F32(b, o + 8), Y2 = F32(b, o + 12), Flags = I32(b, o + 16) };
                Lines.Add(l); now[i] = new[] { l.X1, l.Y1, l.X2, l.Y2 };
            }
            int head = Version >= 2 ? 16 : 8;
            while (o + head <= b.Length)
            {
                var fr = new ReplayFrame { Number = I32(b, o), Main = new ReplayBody[Players.Count], LinesOn = Version >= 2 ? U64(b, o + 8) : ulong.MaxValue };
                int mask = b[o + 4], moved = b[o + 5], objects = Version >= 3 ? U16(b, o + 6) : 0; o += head;
                if (moved > 0) now = (float[][])now.Clone();
                for (; moved > 0; moved--, o += 20)
                    if (U16(b, o) is var line && line < lines) now[line] = new[] { F32(b, o + 4), F32(b, o + 8), F32(b, o + 12), F32(b, o + 16) };
                fr.Lines = now;
                for (int slot = 0; slot < 4; slot++)
                {
                    if ((mask & (1 << slot)) == 0) continue;
                    var s = new ReplayBody
                    {
                        X = F32(b, o), Y = F32(b, o + 4), Damage = F32(b, o + 8), MotionFrame = F32(b, o + 12), Motion = U64(b, o + 16), Status = I32(b, o + 24), Facing = (sbyte)b[o + 28],
                        Situation = b[o + 29], Stocks = b[o + 30], Shield = F32(b, o + 36), Slot = slot, Hits = new ReplayHit[b[o + 31]], Hurts = new ReplayHurt[b[o + 32]],
                    };
                    o += 44;
                    for (int i = 0; i < s.Hits.Length; i++, o += 20) s.Hits[i] = Hit(b, o);
                    for (int i = 0; i < s.Hurts.Length; i++, o += 12)
                        s.Hurts[i] = new ReplayHurt { X = I16(b, o) / 16f, Y = I16(b, o + 2) / 16f, X2 = I16(b, o + 4) / 16f, Y2 = I16(b, o + 6) / 16f, R = U16(b, o + 8) / 16f, Part = b[o + 10], Safe = b[o + 11] != 0 };
                    // (the player whose own slot it is, else another body of the one with the same entry)
                    int who = Players.FindIndex(p => p.Slot == slot);
                    if (who >= 0) { fr.Main[who] = s; continue; }
                    who = SlotEntry[slot] != 0xff ? Players.FindIndex(p => p.Entry == SlotEntry[slot]) : -1;
                    if (who >= 0) (fr.Others ??= new List<(int, ReplayBody)>()).Add((who, s));
                    else if (SlotEntry[slot] == 0xff && slot < Players.Count && fr.Main[slot] == null) fr.Main[slot] = s;   // (older files)
                }
                if (objects > 0) fr.Objects = new ReplayObject[objects];
                for (int i = 0; i < objects; i++)
                {
                    var it = new ReplayObject { Id = (uint)I32(b, o), Kind = U16(b, o + 4), Category = b[o + 6], Facing = (sbyte)b[o + 7], X = I16(b, o + 8) / 16f, Y = I16(b, o + 10) / 16f, MotionFrame = U16(b, o + 12) / 8f, Turn = I16(b, o + 14) / 10f,
                        Motion = (uint)I32(b, o + 16) | (ulong)b[o + 20] << 32, Owner = b[o + 21], Hits = new ReplayHit[b[o + 22]], Scale = b[o + 23] / 32f };
                    o += 24;
                    for (int h = 0; h < it.Hits.Length; h++, o += 20) it.Hits[h] = Hit(b, o);
                    fr.Objects[i] = it;
                }
                fr.At = Frames.Count; Frames.Add(fr);
            }
            Length = Frames.Count;
            DropHelpers();
            // (a line of the start is known only after the first frames looked for it: it was there before them too)
            for (int i = 0; i < Math.Min(Lines.Count, 64); i++)
            {
                if (Lines[i].FirstFrame != 0) continue;
                int on = Frames.FindIndex(x => (x.LinesOn & (1UL << i)) != 0);
                for (int j = 0; j < on; j++) Frames[j].LinesOn |= 1UL << i;
            }
        }

        static ReplayHit Hit(byte[] b, int o) => new ReplayHit
        { X = I16(b, o) / 16f, Y = I16(b, o + 2) / 16f, X2 = I16(b, o + 4) / 16f, Y2 = I16(b, o + 6) / 16f, R = U16(b, o + 8) / 16f, Flags = b[o + 11], Damage = U16(b, o + 12) / 10f };

        // What the game keeps for itself (Link's bow while it is put away): there nearly the whole match, never moving, never hitting.
        // Not Steve's crafting table, which does the same but is seen.
        const int SteveTable = 565;
        void DropHelpers()
        {
            var seen = new Dictionary<uint, (int Frames, float Left, float Right, float Low, float High, bool Hits, (int, int) Kind)>();
            foreach (var fr in Frames)
                foreach (var it in fr.Objects)
                {
                    var was = seen.TryGetValue(it.Id, out var w) ? w : (0, it.X, it.X, it.Y, it.Y, false, (it.Category, it.Kind));
                    seen[it.Id] = (was.Item1 + 1, Math.Min(was.Item2, it.X), Math.Max(was.Item3, it.X), Math.Min(was.Item4, it.Y), Math.Max(was.Item5, it.Y), was.Item6 || it.Hits.Length > 0, was.Item7);
                }
            var still = seen.Values.Where(s => s.Frames > Frames.Count * .9 && !s.Hits && s.Right - s.Left < 2 && s.High - s.Low < 2 && s.Kind != (1, SteveTable)).Select(s => s.Kind).ToHashSet();
            if (still.Count > 0) foreach (var fr in Frames) if (fr.Objects.Length > 0) fr.Objects = fr.Objects.Where(i => !still.Contains((i.Category, i.Kind))).ToArray();
        }

        // ---- version 5: numbers as differences from the frame before, in five streams; a pose is kept once per move and frame
        sealed class Stream5
        {
            readonly byte[] _b; readonly int _end; int _at;
            public Stream5(byte[] b, int at, int n) { if (n < 0 || at + (long)n > b.Length) throw new InvalidDataException("cut short"); (_b, _at, _end) = (b, at, at + n); }
            public bool More => _at < _end;
            public byte Byte() => _at < _end ? _b[_at++] : throw new InvalidDataException("cut short");
            public ReadOnlySpan<byte> Raw(int n) { if (_at + n > _end) throw new InvalidDataException("cut short"); _at += n; return _b.AsSpan(_at - n, n); }
            public ulong Number() { ulong n = 0; for (int s = 0; s < 64; s += 7) { byte c = Byte(); n |= (ulong)(c & 0x7f) << s; if ((c & 0x80) == 0) return n; } throw new InvalidDataException("no number"); }
            public long Signed() { ulong u = Number(); return (long)(u >> 1) ^ -(long)(u & 1); }
        }
        sealed class Last { public int X, Y, Damage, Move = -16, Shield; public long Status, Count = -1; public ulong Motion; public int[][] Hurts; }

        /// <summary>a version 5 body as the version 4 body it was made from</summary>
        static byte[] Expand(byte[] b, int lines)
        {
            if (I32(b, 0) != lines) throw new InvalidDataException("damaged");
            int o = 4 + 20 * lines, at = o + 20; var parts = new Stream5[5];
            for (int i = 0; i < 5; i++) { int n = I32(b, o + 4 * i); parts[i] = new Stream5(b, at, n); at += n; }
            Stream5 frames = parts[0], moves = parts[1], hurts = parts[2], hits = parts[3], objects = parts[4];
            using var made = new MemoryStream(b.Length * 6); using var w = new BinaryWriter(made);
            w.Write(b, 4, 20 * lines);
            var last = new Last[4]; var poses = new Dictionary<(int, ulong, int, int), int[][]>(); long number = 0; ulong on = 0;
            while (frames.More)
            {
                number += frames.Signed(); int mask = frames.Byte(), moved = frames.Byte(), count = (int)frames.Number();
                if (frames.Byte() != 0) on = BinaryPrimitives.ReadUInt64LittleEndian(frames.Raw(8));
                w.Write((uint)number); w.Write((byte)mask); w.Write((byte)moved); w.Write((ushort)count); w.Write(on);
                w.Write(moves.Raw(20 * moved));
                for (int k = 0; k < 4; k++)
                {
                    if ((mask & (1 << k)) == 0) continue;
                    var p = last[k] ??= new Last();
                    p.X += (int)frames.Signed(); p.Y += (int)frames.Signed(); p.Damage += (int)frames.Signed(); p.Move += 16 + (int)frames.Signed();
                    if (frames.Byte() != 0) p.Motion = BinaryPrimitives.ReadUInt64LittleEndian(frames.Raw(8));
                    p.Status += frames.Signed(); var eight = frames.Raw(8);
                    p.Shield += (int)frames.Signed(); p.Count += 1 + frames.Signed();
                    w.Write(p.X / 256f); w.Write(p.Y / 256f); w.Write(p.Damage / 256f); w.Write(p.Move / 16f); w.Write(p.Motion); w.Write((int)p.Status); w.Write(eight); w.Write(p.Shield / 256f); w.Write((uint)p.Count);
                    int bx = (p.X + 8) >> 4, by = (p.Y + 8) >> 4;
                    for (int i = 0; i < eight[3]; i++) PutHit(hits, w, bx, by);
                    int way = hurts.Byte(); var pose = (k, p.Motion, (p.Move + 8) >> 4, (int)(sbyte)eight[0]); int[][] body;
                    if (way == 2) body = poses[pose];
                    else if (way == 1)
                    {   // (the frame before, a little moved)
                        body = (p.Hurts ?? throw new InvalidDataException("damaged")).Select(was =>
                        {
                            var c = (int[])was.Clone();
                            for (int t = 0; t < 5; t++) c[t] += (int)hurts.Signed();
                            c[6] = (c[6] + hurts.Byte()) & 255; return c;
                        }).ToArray();
                        poses[pose] = body;
                    }
                    else
                    {
                        body = new int[checked((int)Math.Min(hurts.Number(), 256))][];
                        for (int i = 0; i < body.Length; i++)
                        {
                            var c = body[i] = new int[7];
                            for (int t = 0; t < 4; t++) c[t] = (int)hurts.Signed();
                            c[4] = (int)hurts.Number(); c[5] = hurts.Byte(); c[6] = hurts.Byte();
                        }
                        poses[pose] = body;
                    }
                    if (body.Length != eight[4]) throw new InvalidDataException("damaged");
                    p.Hurts = body;
                    foreach (var c in body) { w.Write((short)(c[0] * 4 + bx)); w.Write((short)(c[1] * 4 + by)); w.Write((short)(c[2] * 4 + bx)); w.Write((short)(c[3] * 4 + by)); w.Write((ushort)(c[4] * 4)); w.Write((byte)c[5]); w.Write((byte)c[6]); }
                }
                for (int i = 0; i < count; i++)
                {
                    w.Write((uint)objects.Number()); w.Write((ushort)objects.Number()); w.Write(objects.Raw(2));
                    short x = (short)objects.Signed(), y = (short)objects.Signed(); w.Write(x); w.Write(y);
                    w.Write((ushort)objects.Number()); w.Write((short)objects.Signed()); w.Write((uint)objects.Number());
                    var four = objects.Raw(4); w.Write(four);
                    for (int h = 0; h < four[2]; h++) PutHit(hits, w, x, y);
                }
                if (made.Length > MostBytes) throw new InvalidDataException("too large for a replay");
            }
            return made.ToArray();
        }

        static void PutHit(Stream5 hits, BinaryWriter w, int bx, int by)
        {
            w.Write((short)(hits.Signed() + bx)); w.Write((short)(hits.Signed() + by)); w.Write((short)(hits.Signed() + bx)); w.Write((short)(hits.Signed() + by));
            w.Write((ushort)hits.Number()); w.Write(hits.Raw(2)); w.Write((ushort)hits.Number()); w.Write((short)hits.Signed()); w.Write((ushort)hits.Number()); w.Write((ushort)hits.Number());
        }
    }
}
