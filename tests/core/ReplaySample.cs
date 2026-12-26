// SPDX-License-Identifier: GPL-3.0-or-later
// A made-up match in SSBU Arena's replay format (version 4, as its game writes it: fighter_sdk/replay_state.c), for the tests
// and the pictures of the Replays pages: two stick figures that walk, jump, hit, shield and fall. Nothing in it comes from
// the game or from a real match.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using OpenSmash.Core.Arena;

static class ReplaySample
{
    public sealed class Side { public string Name = "", Fighter = "mario"; public int Type, X; }

    sealed class Man
    {
        public float X, Y, Vx, Vy, Damage, Shield = 50; public int Facing, Stocks, Left, At, Wait, Dead; public string Motion = "wait"; public bool Air, Struck;
        public ReplayHit[] Hits = Array.Empty<ReplayHit>();
        public void Do(string motion, int left) { Motion = motion; Left = left; At = 0; Struck = false; }
    }

    const float Ledge = 84;
    static readonly float[][] Stage = { new[] { -Ledge, 0f, Ledge, 0f }, new[] { -Ledge, 0f, -60f, -38f }, new[] { Ledge, 0f, 60f, -38f }, new[] { -60f, -38f, 60f, -38f }, new[] { -57f, 27f, -20f, 27f }, new[] { 20f, 27f, 57f, 27f }, new[] { -18f, 54f, 18f, 54f } };
    static readonly uint[] StageFlags = { 1, 0, 0, 0, 3, 3, 3 };

    /// <summary>writes the file and says how many frames it has</summary>
    public static int Write(string path, Side a, Side b, DateTime when, int seed = 1, int stocks = 3, int most = 60 * 150, string stage = "battle_field", int kind = 1, int me = 0, int? winner = null, bool ended = true, int codec = 1, bool timed = false)
    {
        var random = new Random(seed); var body = new MemoryStream(); var w = new BinaryWriter(body);
        for (int i = 0; i < Stage.Length; i++) { foreach (float f in Stage[i]) w.Write(f); w.Write(StageFlags[i]); }
        if (timed) stocks = 99;   // (as SSBU Arena writes a match on time: nobody has stocks, who is out stays past the edge in state 470)
        var men = new[] { new Man { X = -40, Facing = 1, Stocks = stocks }, new Man { X = 40, Facing = -1, Stocks = stocks } };
        (float X, float Y, int Way, int Owner, int Left) ball = default; int frames = 0, over = 0;
        for (; frames < most && over < 45; frames++)
        {
            if (men.Any(m => m.Stocks == 0)) over++;
            for (int k = 0; k < 2; k++) Step(men[k], men[1 - k], k, random, ref ball);
            if (ball.Left > 0)
            {
                ball.X += ball.Way * 1.6f; ball.Left--; var other = men[1 - ball.Owner];
                if (other.Dead == 0 && Math.Abs(other.X - ball.X) < 5 && Math.Abs(other.Y + 7 - ball.Y) < 9) { Hurt(other, 5, ball.Way, .6f); ball.Left = 0; }
            }
            w.Write((uint)(frames + 1)); w.Write((byte)(timed ? 3 : (men[0].Dead == 0 ? 1 : 0) | (men[1].Dead == 0 ? 2 : 0))); w.Write((byte)0); w.Write((ushort)(ball.Left > 0 ? 1 : 0)); w.Write((1UL << Stage.Length) - 1);
            foreach (var m in men) if (timed || m.Dead == 0) Put(w, m, frames, timed);
            if (ball.Left > 0)
            {
                w.Write(77u + (uint)ball.Owner); w.Write((ushort)3); w.Write((byte)5); w.Write((sbyte)ball.Way); w.Write(Six(ball.X)); w.Write(Six(ball.Y)); w.Write((ushort)0); w.Write((short)0); w.Write(0u);
                w.Write((byte)0); w.Write((byte)ball.Owner); w.Write((byte)1); w.Write((byte)32);
                Put(w, new ReplayHit { X = ball.X, Y = ball.Y, X2 = ball.X, Y2 = ball.Y, R = 2.6f, Damage = 5 });
            }
        }
        if (winner is { } won && men[0].Stocks > 0 && men[1].Stocks > 0) men[1 - won].Stocks = 0;   // (cut short, and somebody has won)
        byte[] raw = body.ToArray(), stored = raw;
        if (codec == 1) { var z = new MemoryStream(); using (var d = new DeflateStream(z, CompressionLevel.Optimal, true)) d.Write(raw); stored = z.ToArray(); }
        var head = new byte[0x200]; var h = new BinaryWriter(new MemoryStream(head));
        void At(int o) => h.BaseStream.Position = o;
        h.Write(Encoding.ASCII.GetBytes("SSBV")); h.Write((ushort)4); h.Write((ushort)0x200); h.Write(ended ? 4 : 0); h.Write(frames); h.Write(new DateTimeOffset(when).ToUnixTimeSeconds());
        h.Write(stored.Length); h.Write(raw.Length); h.Write((byte)codec); h.Write((byte)2); h.Write((byte)1); h.Write((byte)(timed ? 0 : stocks)); At(0x28); h.Write(ReplayNames.Hash40("ui_stage_" + stage));
        At(0x38); foreach (float f in new[] { -240f, 240f, 192f, -140f, -170f, 170f, 130f, -70f }) h.Write(f);
        h.Write(Stage.Length);
        for (int k = 0; k < 2; k++)
        {
            var s = k == 0 ? a : b;
            At(0x60 + 0x40 * k); h.Write(ReplayNames.Hash40("ui_chara_" + s.Fighter)); h.Write(k); h.Write((byte)0); h.Write((byte)s.Type); h.Write((byte)k); h.Write((byte)k); h.Write(Encoding.UTF8.GetBytes(s.Name));
            At(0x60 + 0x40 * k + 48); h.Write(timed ? 0 : men[k].Stocks); h.Write(men[k].Damage);
        }
        At(0x180); h.Write(me); At(0x198); h.Write(winner ?? (ended && !timed && men[0].Stocks != men[1].Stocks ? men[0].Stocks > men[1].Stocks ? 0 : 1 : -1));
        At(0x1a0); h.Write(new byte[] { 0, 1, 0xff, 0xff }); At(0x1a8); h.Write((byte)kind);
        using var file = File.Create(path); file.Write(head); file.Write(stored);
        return frames;
    }

    static void Hurt(Man m, float damage, int way, float up)
    {
        if (m.Motion == "guard") { m.Shield = Math.Max(0, m.Shield - damage); m.Vx = way * .5f; return; }
        m.Damage += damage; float hard = .5f + m.Damage * .021f + damage * .05f; m.Vx = way * hard; m.Vy = hard * up + .5f; m.Air = true; m.Hits = Array.Empty<ReplayHit>(); m.Do("damage_fly_n", (int)Math.Min(12 + hard * 9, 60));
    }

    static void Step(Man m, Man other, int who, Random random, ref (float X, float Y, int Way, int Owner, int Left) ball)
    {
        if (m.Dead > 0) { if (m.Stocks > 0 && --m.Dead == 0) { m.X = who == 0 ? -20 : 20; m.Y = 60; m.Vx = m.Vy = 0; m.Damage = 0; m.Air = true; m.Do("fall", 0); } return; }
        m.At++; m.Hits = Array.Empty<ReplayHit>(); if (m.Left > 0) m.Left--;
        float away = other.X - m.X; bool there = other.Dead == 0;
        if (m.Left == 0)
        {
            bool off = Math.Abs(m.X) > Ledge;
            if (m.Air) { if (m.Motion != "fall") m.Do("fall", 0); if (off && m.Vy < 0) { m.Vy = 2.9f; m.Vx = -Math.Sign(m.X) * 1.7f; m.Do("special_air_hi", 26); } else if (there && Math.Abs(away) < 15 && random.Next(9) == 0) m.Do(random.Next(2) == 0 ? "attack_air_n" : "attack_air_f", 26); }
            else
            {
                m.Facing = there && away != 0 ? Math.Sign(away) : m.Facing; int pick = random.Next(100);
                if (there && Math.Abs(away) < 15 && Math.Abs(other.Y - m.Y) < 14) m.Do(pick < 22 ? "attack_11" : pick < 44 ? "attack_s3_s" : pick < 58 ? "attack_s4_s" : pick < 72 ? "attack_hi3" : pick < 90 ? "guard" : "catch", pick is >= 72 and < 90 ? 22 : pick is >= 44 and < 58 ? 42 : 24);
                else if (pick < 58) { m.Do("run", 12); m.Vx = m.Facing * 1.55f; }
                else if (pick < 76) { m.Vy = 2.7f; m.Vx = m.Facing * .9f; m.Air = true; m.Do("jump_f", 14); }
                else if (pick < 86 && ball.Left == 0) { m.Do("special_n", 34); ball = (m.X + m.Facing * 6, m.Y + 8, m.Facing, who, 60); }
                else m.Do("wait", 10);
            }
        }
        var (from, to, reach, high, damage, up) = m.Motion switch
        { "attack_11" => (4, 7, 9f, 9f, 3f, .3f), "attack_s3_s" => (6, 10, 12f, 7f, 9f, .6f), "attack_s4_s" => (15, 19, 14f, 8f, 17f, .75f), "attack_hi3" => (5, 11, 4f, 17f, 7f, 2.4f), "catch" => (7, 9, 9f, 8f, 0f, 0f), "attack_air_n" => (4, 16, 3f, 6f, 8f, .7f), "attack_air_f" => (8, 13, 10f, 7f, 11f, .4f), _ => (1, 0, 0f, 0f, 0f, 0f) };
        if (m.At >= from && m.At <= to)
        {
            float x = m.X + m.Facing * reach, y = m.Y + high; bool grab = m.Motion == "catch";
            m.Hits = new[] { new ReplayHit { X = m.X + m.Facing * 3, Y = y, X2 = x, Y2 = y, R = grab ? 3.2f : 3.6f, Damage = damage, Flags = grab ? 4 : 0 }, new ReplayHit { X = x, Y = y, X2 = x, Y2 = y, R = grab ? 3.2f : 4.4f, Damage = damage, Flags = grab ? 4 : 0 } };
            if (!grab && !m.Struck && there && Math.Abs(other.X - x) < 8 && Math.Abs(other.Y + 7 - y) < 11) { m.Struck = true; Hurt(other, damage, m.Facing, up); }
        }
        float before = m.Y; m.X += m.Vx; m.Y += m.Vy;
        if (m.Air) { m.Vy = Math.Max(m.Vy - (m.Motion.StartsWith("damage") ? .07f : .11f), -2.1f); m.Vx *= .992f; } else m.Vx *= m.Motion == "run" ? 1 : .8f;
        float floor = float.NaN; if (m.Motion != "damage_fly_n" || m.Vy < 0) for (int i = 0; i < Stage.Length; i++) if ((StageFlags[i] & 1) != 0 && m.X >= Stage[i][0] && m.X <= Stage[i][2] && before >= Stage[i][1] - .01f && m.Y <= Stage[i][1]) floor = Stage[i][1];
        if (float.IsNaN(floor)) { if (!m.Air) { m.Air = true; m.Vy = 0; m.Do("fall", 0); } }
        else { m.Y = floor; m.Vy = 0; if (m.Air) { m.Air = false; m.Vx *= .4f; m.Do("landing", 4); } }
        if (Math.Abs(m.X) > 240 || m.Y < -140 || m.Y > 192) { m.Stocks--; m.Dead = 60; }
    }

    static short Six(float v) => (short)Math.Clamp(Math.Round(v * 16), -32768, 32767);
    static void Put(BinaryWriter w, ReplayHit h) { w.Write(Six(h.X)); w.Write(Six(h.Y)); w.Write(Six(h.X2)); w.Write(Six(h.Y2)); w.Write((ushort)Six(h.R)); w.Write((byte)0); w.Write((byte)h.Flags); w.Write((ushort)Math.Round(h.Damage * 10)); w.Write((short)45); w.Write((ushort)80); w.Write((ushort)30); }
    static void Put(BinaryWriter w, Man m, int frame, bool timed)
    {
        var parts = Pose(m);
        w.Write(m.X); w.Write(m.Y); w.Write(m.Damage); w.Write((float)m.At); w.Write(ReplayNames.Hash40(m.Motion)); w.Write(timed && m.Dead > 0 ? 470 : 0); w.Write((sbyte)m.Facing); w.Write((byte)(m.Air ? 2 : 0)); w.Write((byte)(timed ? 0 : m.Stocks));
        w.Write((byte)m.Hits.Length); w.Write((byte)parts.Count); w.Write((byte)0); w.Write((ushort)0); w.Write(m.Shield); w.Write((uint)frame);
        foreach (var h in m.Hits) Put(w, h);
        for (int i = 0; i < parts.Count; i++) { var (x, y, x2, y2, r) = parts[i]; w.Write(Six(m.X + m.Facing * x)); w.Write(Six(m.Y + y)); w.Write(Six(m.X + m.Facing * x2)); w.Write(Six(m.Y + y2)); w.Write((ushort)Six(r)); w.Write((byte)i); w.Write((byte)(m.Motion == "special_air_hi" && m.At < 6 ? 2 : 0)); }
    }

    // a figure of 15 units: head, body, two arms, two legs
    static List<(float X, float Y, float X2, float Y2, float R)> Pose(Man m)
    {
        float swing = m.Motion == "run" ? (float)Math.Sin(m.At * .55) * 3.2f : m.Air ? 1.6f : .9f, lean = m.Motion == "run" ? 1.6f : m.Motion.StartsWith("damage") ? -3f : 0, crouch = m.Motion is "guard" or "landing" ? 1.8f : 0;
        float hip = 5.6f - crouch, neck = 10.4f - crouch * 1.3f; (float X, float Y) hand = (3.4f, 6.8f - crouch), foot = (swing + 1, .8f);
        if (m.Hits.Length > 0) { if (m.Motion is "attack_s3_s" or "attack_air_n") foot = (10, 6.5f); else if (m.Motion == "attack_hi3") hand = (3, 16.5f); else hand = (m.Motion == "attack_s4_s" ? 12 : 9, 9); }
        return new List<(float, float, float, float, float)>
        {
            (lean * 1.3f, neck + 2.6f, lean * 1.3f + .3f, neck + 3, 2.5f), (0, hip, lean, neck, 2.2f), (lean, neck - .6f, (lean + hand.X) / 2 + .5f, (neck + hand.Y) / 2 - .6f, 1.1f), ((lean + hand.X) / 2 + .5f, (neck + hand.Y) / 2 - .6f, hand.X, hand.Y, 1.2f),
            (lean, neck - .6f, lean - 2.6f - swing * .3f, neck - 3.4f, 1.1f), (lean - 2.6f - swing * .3f, neck - 3.4f, lean - 2.2f, neck - 5.6f, 1.1f),
            (0, hip, foot.X * .6f + .7f, hip * .52f + foot.Y * .3f, 1.4f), (foot.X * .6f + .7f, hip * .52f + foot.Y * .3f, foot.X, foot.Y, 1.2f), (0, hip, -swing * .5f + .3f, hip * .52f, 1.4f), (-swing * .5f + .3f, hip * .52f, -swing - 1, .8f, 1.2f),
        };
    }
}
