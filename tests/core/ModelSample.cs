// SPDX-License-Identifier: GPL-3.0-or-later
// Made-up models in the layout of SSBU Arena's replay_assets.py (model.rvm, .rva, tex<N>.png and the list of a match), for the
// tests of the replay viewer: figures of tubes and balls, a flat stage with three platforms. Nothing in it comes from the game.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using OpenSmash.Core.Arena;

static class ModelSample
{
    /// <summary>the files for one match of ReplaySample, below build/replay_assets, as the tool would leave them</summary>
    public static void Make(string build, string replay, uint one = 0xffc04040, uint two = 0xff4060c8, bool stage = true)
    {
        string at = Path.Combine(build, "replay_assets"); Directory.CreateDirectory(Path.Combine(at, "replays5"));
        Figure(at, "red_c00_v5", "red_m5", one); Figure(at, "blue_c00_v5", "blue_m5", two); if (stage) Stage(Path.Combine(at, "stage3_battlefield")); Ball(Path.Combine(at, "obj_ball_c00_v5"));
        Directory.CreateDirectory(Path.Combine(at, "obj_ball_m5"));
        File.WriteAllText(Path.Combine(at, "replays5", Path.GetFileName(replay) + ".txt"), "fighter 0 red_c00_v5 red_m5 1\nfighter 1 blue_c00_v5 blue_m5 1.10\nobject 5 3 ball obj_ball_c00_v5 obj_ball_m5 1\n" + (stage ? "stage stage3_battlefield\n" : ""));
    }

    sealed class Mesh { public string Name = "", Material = "", Texture = ""; public int Flags = 1; public List<Vector3> P = new List<Vector3>(), N = new List<Vector3>(); public List<Vector2> Uv = new List<Vector2>(); public List<(byte A, byte B, float W)> Skin = new List<(byte, byte, float)>(); public List<int> I = new List<int>(); }

    // a tube from a to b that is round at both ends, on bone ba at a and bb at b
    static void Tube(Mesh m, Vector3 a, Vector3 b, float ra, float rb, byte ba, byte bb, float u0, float u1, int round = 20, int along = 14)
    {
        Vector3 way = b - a, up = way.LengthSquared() > 1e-6f ? Vector3.Normalize(way) : Vector3.UnitY, side = Vector3.Normalize(Vector3.Cross(up, Math.Abs(up.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX)), front = Vector3.Cross(side, up); int first = m.P.Count;
        for (int i = 0; i <= along; i++)
        {
            float t = (float)i / along, turn = t * MathF.PI, r = MathF.Sin(turn), end = -MathF.Cos(turn); float mid = Math.Clamp((t - .3f) / .4f, 0, 1), rad = ra + (rb - ra) * mid; var centre = a + way * mid;
            for (int j = 0; j <= round; j++)
            {
                float q = 2 * MathF.PI * j / round; var n = r * (MathF.Cos(q) * front + MathF.Sin(q) * side) + end * up;
                m.P.Add(centre + n * rad); m.N.Add(n); m.Uv.Add(new Vector2(u0 + (u1 - u0) * j / round, 1 - t)); m.Skin.Add((ba, bb, mid));
            }
        }
        for (int i = 0; i < along; i++) for (int j = 0; j < round; j++) { int k = first + i * (round + 1) + j, l = k + round + 1; m.I.AddRange(new[] { k, k + 1, l, k + 1, l + 1, l }); }
    }

    static readonly (string Name, int Parent, Vector3 At)[] Bones = { ("root", -1, new(0, 0, 0)), ("hip", 0, new(0, 6, 0)), ("chest", 1, new(0, 2.6f, 0)), ("head", 2, new(0, 3.4f, 0)), ("arm_l", 2, new(2.1f, 1.6f, 0)), ("hand_l", 4, new(.5f, -2.6f, 0)), ("arm_r", 2, new(-2.1f, 1.6f, 0)), ("hand_r", 6, new(-.5f, -2.6f, 0)), ("leg_l", 1, new(1.1f, -.6f, 0)), ("foot_l", 8, new(.1f, -2.7f, 0)), ("leg_r", 1, new(-1.1f, -.6f, 0)), ("foot_r", 10, new(-.1f, -2.7f, 0)) };

    static void Figure(string at, string folder, string motions, uint colour)
    {
        var world = new Vector3[Bones.Length]; for (int i = 0; i < Bones.Length; i++) world[i] = (Bones[i].Parent >= 0 ? world[Bones[i].Parent] : default) + Bones[i].At;
        Vector3 W(int i) => world[i]; var body = new Mesh { Name = "body", Material = "body" }; var limbs = new Mesh { Name = "limbs", Material = "limbs", Texture = "limbs" }; var hidden = new Mesh { Name = "sword", Material = "body", Flags = 0 }; var eye = new Mesh { Name = "eyes", Material = "EyeL", Texture = "eye", Flags = 3 };
        Tube(body, W(1), W(2) + new Vector3(0, .9f, 0), 1.9f, 2.2f, 1, 2, 0, 1); Tube(body, W(3) + new Vector3(0, .5f, 0), W(3) + new Vector3(0, 1, .1f), 2.1f, 2.1f, 3, 3, 0, 1, 28, 20);
        foreach (int i in new[] { 4, 6 }) { Tube(limbs, W(i), W(i + 1), .9f, .75f, (byte)i, (byte)(i + 1), 0, 1); Tube(body, W(i + 1), W(i + 1) - new Vector3(0, 1.4f, 0), .95f, 1.05f, (byte)(i + 1), (byte)(i + 1), 0, 1); }
        foreach (int i in new[] { 8, 10 }) { Tube(limbs, W(i), W(i + 1), 1.15f, .9f, (byte)i, (byte)(i + 1), 0, 1); Tube(body, W(i + 1) - new Vector3(0, 1.3f, 0), W(i + 1) + new Vector3(0, -1.5f, 1.4f), 1, .9f, (byte)(i + 1), (byte)(i + 1), 0, 1); }
        Tube(hidden, W(7), W(7) + new Vector3(0, 0, 8), .4f, .2f, 7, 7, 0, 1);
        // two eyes: plates a little in front of the face
        foreach (float x in new[] { -.75f, .75f })
        {
            int k = eye.P.Count; for (int c = 0; c < 4; c++) { float dx = c is 1 or 2 ? .5f : -.5f, dy = c >= 2 ? .8f : -.8f; float px = x + dx, py = .9f + dy; eye.P.Add(W(3) + new Vector3(px, py, .25f + MathF.Sqrt(Math.Max(0, 4.7f - px * px - (py - .8f) * (py - .8f))))); eye.N.Add(Vector3.UnitZ); eye.Uv.Add(new Vector2(dx + .5f, .5f - dy / 1.6f)); eye.Skin.Add((3, 3, 0)); }
            eye.I.AddRange(new[] { k, k + 1, k + 2, k, k + 2, k + 3 });
        }
        string dir = Path.Combine(at, folder); Directory.CreateDirectory(dir);
        Write(dir, Bones.Select((b, i) => (b.Parent, b.At, world[i])).ToArray(), new[] { body, limbs, hidden, eye });
        Picture(Path.Combine(dir, "tex0.png"), 64, (x, y) => y < 6 ? 0xff202020 : (x / 8 + y / 8) % 2 == 0 ? colour : Shade(colour, .86f)); Picture(Path.Combine(dir, "tex1.png"), 64, (x, y) => y / 6 % 2 == 0 ? 0xffe8e0d8 : 0xffcfc4ba);
        Picture(Path.Combine(dir, "tex2.png"), 64, (x, y) => { double d = Math.Sqrt((x - 32) * (x - 32) + (y - 32) * (y - 32)); return d > 30 ? 0x00000000 : d > 16 ? 0xffffffff : 0xff101018; });
        string moves = Path.Combine(at, motions); Directory.CreateDirectory(moves);
        foreach (string move in new[] { "wait", "run", "jump_f", "fall", "landing", "guard", "catch", "attack_11", "attack_s3_s", "attack_s4_s", "attack_hi3", "attack_air_n", "attack_air_f", "special_n", "special_air_hi", "damage_fly_n" }) Motion(Path.Combine(moves, $"{ReplayNames.Hash40(move):x10}.rva"), move);
        File.WriteAllBytes(Path.Combine(moves, $"{ReplayNames.Hash40("entry"):x10}.rva"), Array.Empty<byte>());
    }

    static void Motion(string file, string name)
    {
        const int Frames = 60; var tracks = new Dictionary<int, Quaternion[]>();
        void Turn(int bone, Func<float, float> pitch, float yaw = 0) => tracks[bone] = Enumerable.Range(0, Frames).Select(f => Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch(f))).ToArray();
        float Hit(float f, float at) => MathF.Exp(-(f - at) * (f - at) / 18);
        Turn(4, f => -.3f + .1f * MathF.Sin(f * .1f)); Turn(6, f => -.3f - .1f * MathF.Sin(f * .1f)); Turn(8, f => -.12f); Turn(10, f => .12f); Turn(1, f => 0, .5f); Turn(5, f => -.7f); Turn(7, f => -.7f);
        if (name == "run") { Turn(8, f => 1.1f * MathF.Sin(f * .55f)); Turn(10, f => -1.1f * MathF.Sin(f * .55f)); Turn(4, f => -1.2f * MathF.Sin(f * .55f)); Turn(6, f => 1.2f * MathF.Sin(f * .55f)); Turn(1, f => .3f); Turn(9, f => .6f); Turn(11, f => .6f); }
        if (name is "jump_f" or "fall" or "special_air_hi") { Turn(4, f => -2.4f); Turn(6, f => -2.1f); Turn(8, f => -.9f); Turn(9, f => 1.2f); Turn(10, f => .3f); }
        if (name is "attack_11" or "attack_s4_s" or "catch" or "special_n" or "attack_air_f") { float at = name == "attack_s4_s" ? 17 : name == "attack_air_f" ? 10 : 6; Turn(4, f => .5f - 2.1f * Hit(f, at)); Turn(5, f => -.9f * (1 - Hit(f, at))); Turn(1, f => .25f * Hit(f, at), .6f); }
        if (name == "attack_hi3") { Turn(4, f => -3 * Hit(f, 8)); Turn(5, f => 0); }
        if (name is "attack_s3_s" or "attack_air_n") { Turn(8, f => -1.6f * Hit(f, 8)); Turn(1, f => -.4f * Hit(f, 8), .4f); }
        if (name is "guard" or "landing") { Turn(8, f => -1); Turn(10, f => -1); Turn(9, f => 1.5f); Turn(11, f => 1.5f); Turn(4, f => -1.5f); Turn(6, f => -1.5f); Turn(5, f => -1.4f); Turn(7, f => -1.4f); }
        if (name == "damage_fly_n") { Turn(1, f => -.9f); Turn(4, f => -1.4f); Turn(6, f => -1.2f); Turn(8, f => -.7f); Turn(10, f => -.4f); }
        using var w = new BinaryWriter(File.Create(file)); w.Write(Encoding.ASCII.GetBytes("RVA1")); w.Write((float)(Frames - 1)); w.Write(tracks.Count);
        foreach (var (bone, turns) in tracks)
        {
            w.Write((ushort)bone); w.Write((ushort)Frames);
            foreach (var q in turns) { foreach (float v in new[] { 1, 1, 1, q.X, q.Y, q.Z, q.W, Bones[bone].At.X, Bones[bone].At.Y - (name is "guard" or "landing" && bone == 1 ? 1.4f : 0), Bones[bone].At.Z }) w.Write(v); }
        }
        w.Write(1); Text(w, "sword"); w.Write((ushort)Frames); w.Write(Enumerable.Range(0, Frames).Select(f => (byte)(name == "attack_s4_s" ? 1 : 0)).ToArray());
        w.Write(1); Text(w, "EyeL"); w.Write((ushort)1); foreach (float v in new[] { 1f, 1f, name == "run" ? -.12f : 0f, 0f }) w.Write(v);
    }

    static void Box(Mesh m, Vector3 low, Vector3 high, float slant)
    {
        var size = high - low;
        foreach (var (n, u, v) in new[] { (Vector3.UnitY, Vector3.UnitZ, Vector3.UnitX), (-Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ), (Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY), (-Vector3.UnitZ, Vector3.UnitY, Vector3.UnitX), (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ), (-Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY) })
        {
            int k = m.P.Count; var middle = (low + high) / 2;
            foreach (var (a, b) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
            {
                var p = middle + (n + a * u + b * v) * size / 2; if (p.Y < middle.Y) p.X *= slant; m.P.Add(p); m.N.Add(n); m.Uv.Add(new Vector2(Vector3.Dot(p, u) / 24, -Vector3.Dot(p, v) / 24)); m.Skin.Add((0, 0, 0));
            }
            m.I.AddRange(new[] { k, k + 1, k + 2, k, k + 2, k + 3 });
        }
    }
    static void Stage(string dir)
    {
        var floor = new Mesh { Name = "stage0", Material = "floor" }; Box(floor, new(-84, -38, -40), new(84, 0, 40), .714f); var parts = new List<Mesh> { floor };
        foreach (var (x, y) in new[] { (-38.5f, 27f), (38.5f, 27f), (0f, 54f) }) { var p = new Mesh { Name = "stage" + parts.Count, Material = "plate", Texture = "plate" }; Box(p, new(x - 18.5f, y - 2, -14), new(x + 18.5f, y, 14), 1); parts.Add(p); }
        Directory.CreateDirectory(dir); Write(dir, new[] { (-1, Vector3.Zero, Vector3.Zero) }, parts);
        Picture(Path.Combine(dir, "tex0.png"), 128, (x, y) => x % 32 < 2 || y % 32 < 2 ? 0xff565064 : ((x / 32 + y / 32) & 1) == 0 ? 0xff8a8398 : 0xff7d768c); Picture(Path.Combine(dir, "tex1.png"), 64, (x, y) => y % 16 < 3 ? 0xffd8b878 : 0xff9c7a48);
    }
    static void Ball(string dir)
    {
        var m = new Mesh { Name = "ball", Material = "ball" }; Tube(m, new(0, 0, 0), new(0, .01f, 0), 2, 2, 0, 0, 0, 1); Directory.CreateDirectory(dir); Write(dir, new[] { (-1, Vector3.Zero, Vector3.Zero) }, new[] { m }); Picture(Path.Combine(dir, "tex0.png"), 32, (x, y) => y > 14 && y < 18 ? 0xff202020 : 0xfff0c020);
    }

    static void Text(BinaryWriter w, string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ushort)b.Length); w.Write(b); }
    static void Put(BinaryWriter w, Matrix4x4 m) { foreach (float f in new[] { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 }) w.Write(f); }
    static void Write(string dir, (int Parent, Vector3 At, Vector3 World)[] bones, IReadOnlyList<Mesh> meshes)
    {
        using (var w = new BinaryWriter(File.Create(Path.Combine(dir, "model.rvm"))))
        {
            w.Write(Encoding.ASCII.GetBytes("RVM2")); w.Write(bones.Length); foreach (var (parent, at, world) in bones) { w.Write(parent); Put(w, Matrix4x4.CreateTranslation(at)); Put(w, Matrix4x4.CreateTranslation(-world)); }
            var textures = meshes.Select(m => m.Texture).Distinct().ToList(); w.Write(textures.Count); foreach (string t in textures) Text(w, t);
            w.Write(meshes.Count); foreach (var m in meshes) Text(w, m.Name); w.Write(meshes.Count);
            for (int i = 0; i < meshes.Count; i++)
            {
                var m = meshes[i]; w.Write(textures.IndexOf(m.Texture)); w.Write(i); w.Write(m.Flags); w.Write(m.P.Count); w.Write(m.I.Count);
                foreach (var p in m.P.Concat(m.N)) { w.Write(p.X); w.Write(p.Y); w.Write(p.Z); } foreach (var u in m.Uv) { w.Write(u.X); w.Write(u.Y); }
                foreach (var (a, b, _) in m.Skin) { w.Write(a); w.Write(b); w.Write((ushort)0); } foreach (var (_, _, part) in m.Skin) { w.Write(1 - part); w.Write(part); w.Write(0f); w.Write(0f); } foreach (int k in m.I) w.Write(k);
            }
        }
        File.WriteAllLines(Path.Combine(dir, "materials.txt"), meshes.Select(m => m.Material));
    }

    static uint Shade(uint c, float by) => 0xff000000 | (uint)((c >> 16 & 255) * by) << 16 | (uint)((c >> 8 & 255) * by) << 8 | (uint)((c & 255) * by);
    static void Picture(string file, int size, Func<int, int, uint> at)
    {
        var raw = new MemoryStream(); for (int y = 0; y < size; y++) { raw.WriteByte(0); for (int x = 0; x < size; x++) { uint c = at(x, y); raw.WriteByte((byte)(c >> 16)); raw.WriteByte((byte)(c >> 8)); raw.WriteByte((byte)c); raw.WriteByte((byte)(c >> 24)); } }
        using var f = File.Create(file); f.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var head = new byte[13]; BitConverter.TryWriteBytes(head.AsSpan(0), System.Net.IPAddress.HostToNetworkOrder(size)); BitConverter.TryWriteBytes(head.AsSpan(4), System.Net.IPAddress.HostToNetworkOrder(size)); (head[8], head[9]) = (8, 6);
        var z = new MemoryStream(); using (var d = new ZLibStream(z, CompressionLevel.Fastest, true)) d.Write(raw.ToArray());
        foreach (var (name, data) in new[] { ("IHDR", head), ("IDAT", z.ToArray()), ("IEND", Array.Empty<byte>()) })
        {
            var all = Encoding.ASCII.GetBytes(name).Concat(data).ToArray(); uint crc = 0xffffffff; foreach (byte b in all) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xedb88320u & (uint)-(int)(crc & 1)); }
            f.Write(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(data.Length))); f.Write(all); f.Write(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder((int)~crc)));
        }
    }
}
