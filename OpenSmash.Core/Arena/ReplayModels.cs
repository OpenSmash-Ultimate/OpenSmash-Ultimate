// SPDX-License-Identifier: GPL-3.0-or-later
// The game's own fighters, stage and items for a recorded match. SSBU Arena's tool (tools/replay/replay_assets.py) makes them
// from the player's data.arc into its build/replay_assets, only what this match needs and only once; its own viewer reads the
// same files. Here: starting that tool without a window, reading what it made, and the bones of a frame.
// The layouts are documented in that tool; reading and posing follow SSBU Arena's ReplayScene.cs (GPL-3.0-or-later).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core.Arena
{
    /// <summary>how a mesh's picture is seen through: not at all, cut out along its edge, or mixed with what is behind it. Unknown: as the picture itself is</summary>
    public enum ModelLook { Unknown, Solid, Cut, Blend }

    public sealed class ModelMesh
    {
        public ModelLook Look; public bool BothSides = true;
        public string Material = ""; public int Texture, Shown = -1; public bool Default, Layer;
        public Vector3[] Points, Normals; public Vector2[] Uv; public byte[] Bones; public float[] Weights; public int[] Index;
        /// <summary>the iris of an eye, which a motion moves</summary>
        public bool Eye => Layer && Material is "EyeL" or "EyeR";
    }

    /// <summary>a bone no motion turns, which goes after another one: an elbow turns half as far as the arm below it (Shares, for each axis,
    /// counted from Middle, as seen from the bone From), or a muscle points to a bone (Aim, its own axis that does)</summary>
    public sealed class ModelHelper { public int Bone, After, From = -1; public Vector3? Aim; public Vector3 Shares; internal Matrix4x4 Middle, Beside;
        /// <summary>how the bone is turned in the model, from how the one it follows is and the one both are seen from</summary>
        internal Matrix4x4 Turn(in Matrix4x4 after, in Matrix4x4 from)
        {
            var m = after * Matrix4x4.Transpose(from) * Matrix4x4.Transpose(Middle);
            return Beside * Matrix4x4.CreateRotationX(MathF.Atan2(m.M23, m.M33) * Shares.X) * Matrix4x4.CreateRotationY(MathF.Asin(Math.Clamp(-m.M13, -1, 1)) * Shares.Y) * Matrix4x4.CreateRotationZ(MathF.Atan2(m.M12, m.M11) * Shares.Z) * Middle * from;
        }
    }

    /// <summary>model.rvm: bones, and meshes that hang on up to four of them</summary>
    public sealed class ReplayModel
    {
        public string Folder; public string[] Names; public ReplayMotion.Place[] Rest; public int[] Parent; public Matrix4x4[] Local, Inverse; public string[] ShownNames; public int Textures;
        public List<ModelMesh> Meshes = new List<ModelMesh>(); public ModelHelper[] Helpers = Array.Empty<ModelHelper>();
        const int Most = 4_000_000;

        public static ReplayModel Read(string folder)
        {
            using var b = new BinaryReader(new MemoryStream(File.ReadAllBytes(Path.Combine(folder, "model.rvm"))));
            if (Encoding.ASCII.GetString(b.ReadBytes(4)) != "RVM2") throw new InvalidDataException("not a model");
            var m = new ReplayModel { Folder = folder }; int bones = Count(b.ReadInt32());
            (m.Parent, m.Local, m.Inverse) = (new int[bones], new Matrix4x4[bones], new Matrix4x4[bones]);
            for (int i = 0; i < bones; i++) { m.Parent[i] = b.ReadInt32(); m.Local[i] = Of<Matrix4x4>(b, 1)[0]; m.Inverse[i] = Of<Matrix4x4>(b, 1)[0]; }
            for (int i = 0; i < bones; i++) if (m.Parent[i] >= bones) throw new InvalidDataException("damaged");
            m.Rest = m.Local.Select(l => Matrix4x4.Decompose(l, out var scale, out var turn, out var at) ? new ReplayMotion.Place { Scale = scale, Turn = turn, At = at } : new ReplayMotion.Place { Scale = Vector3.One, Turn = Quaternion.Identity, At = l.Translation }).ToArray();
            string bonesFile = Path.Combine(folder, "names.txt"); if (File.Exists(bonesFile) && File.ReadAllLines(bonesFile) is var called && called.Length == bones) m.Names = called;
            string helpers = Path.Combine(folder, "helpers.txt"); if (File.Exists(helpers)) m.Helpers = Follow(m, File.ReadLines(helpers));   // (tools/arena_replay.py)
            m.Textures = Count(b.ReadInt32()); for (int i = 0; i < m.Textures; i++) Name(b);
            m.ShownNames = new string[Count(b.ReadInt32())]; for (int i = 0; i < m.ShownNames.Length; i++) m.ShownNames[i] = Name(b);
            string looks = Path.Combine(folder, "looks.txt"); var seen = File.Exists(looks) ? File.ReadAllLines(looks) : Array.Empty<string>();   // (tools/arena_replay.py)
            int meshes = Count(b.ReadInt32()); string materials = Path.Combine(folder, "materials.txt"); var named = File.Exists(materials) ? File.ReadAllLines(materials) : Array.Empty<string>();
            for (int i = 0; i < meshes; i++)
            {
                int texture = b.ReadInt32(), shown = b.ReadInt32(), flags = b.ReadInt32(), points = Count(b.ReadInt32()), index = Count(b.ReadInt32());
                var mesh = new ModelMesh
                {
                    Texture = texture, Shown = shown < m.ShownNames.Length ? shown : -1, Default = (flags & 1) != 0, Layer = (flags & 2) != 0, Material = i < named.Length ? named[i] : "",
                    Points = Of<Vector3>(b, points), Normals = Of<Vector3>(b, points), Uv = Of<Vector2>(b, points), Bones = Of<byte>(b, points * 4), Weights = Of<float>(b, points * 4), Index = Of<int>(b, index),
                };
                if (mesh.Index.Any(v => v < 0 || v >= points) || mesh.Bones.Any(v => v >= bones)) throw new InvalidDataException("damaged");
                if (i < seen.Length && seen[i].Split(' ') is { Length: 2 } look) (mesh.Look, mesh.BothSides) = (look[0] switch { "solid" => ModelLook.Solid, "cut" => ModelLook.Cut, "blend" => ModelLook.Blend, _ => ModelLook.Unknown }, look[1] != "front");
                m.Meshes.Add(mesh);
            }
            return m;
            static int Count(int n) => n >= 0 && n <= Most ? n : throw new InvalidDataException("damaged");
        }
        // "aim <the bone it points to> <bone> -1 <axis> ...", "orient <the bone it follows> <bone> <the bone both are seen from> <share of each axis> <middle> ...":
        // each after those it goes by
        static ModelHelper[] Follow(ReplayModel m, IEnumerable<string> rows)
        {
            var all = new List<ModelHelper>(); bool Bone(string s, out int bone) => int.TryParse(s, out bone) && bone >= 0 && bone < m.Parent.Length;
            foreach (var q in rows.Select(r => r.Split(' ')))
            {
                bool aim = q[0] == "aim"; if (q.Length < (aim ? 7 : 11) || !Bone(q[1], out int after) || !Bone(q[2], out int bone) || after == bone || m.Parent[bone] < 0) continue;
                var n = new Vector3(ReplayModels.Number(q[4]), ReplayModels.Number(q[5]), ReplayModels.Number(q[6])); if (!float.IsFinite(n.LengthSquared()) || n == Vector3.Zero) continue;
                if (aim) { all.Add(new ModelHelper { Bone = bone, After = after, Aim = Vector3.Normalize(n) }); continue; }
                var middle = new Quaternion(ReplayModels.Number(q[7]), ReplayModels.Number(q[8]), ReplayModels.Number(q[9]), ReplayModels.Number(q[10])); if (!Bone(q[3], out int from) || !(Math.Abs(middle.LengthSquared() - 1) < .1f)) continue;
                if (!Matrix4x4.Invert(m.Inverse[bone], out var rest) || !Matrix4x4.Invert(m.Inverse[after], out var other) || !Matrix4x4.Invert(m.Inverse[from], out var seen)) continue;
                var h = new ModelHelper { Bone = bone, After = after, From = from, Shares = n, Middle = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(middle)), Beside = Matrix4x4.Identity }; var follows = Turned(other) * Matrix4x4.Transpose(Turned(seen));
                // (a middle on the other side of where the bone rests, as some right arms have it: half of the way from there could go either way round)
                var off = follows * Matrix4x4.Transpose(h.Middle); if (off.M11 + off.M22 + off.M33 < 0) h.Middle = follows;
                h.Beside = Turned(rest) * Matrix4x4.Transpose(h.Turn(Turned(other), Turned(seen))); all.Add(h);
            }
            var order = new List<ModelHelper>();
            while (all.Count > 0)
            {
                var next = all.FirstOrDefault(h => !all.Any(o => o.Bone != h.Bone && (o.Bone == h.After || o.Bone == h.From || o.Bone == m.Parent[h.Bone]))) ?? all[0]; all.Remove(next); order.Add(next);
            }
            return order.ToArray();
        }
        /// <summary>only how it is turned: neither its size nor its place</summary>
        internal static Matrix4x4 Turned(in Matrix4x4 m)
        {
            var x = Vector3.Normalize(new Vector3(m.M11, m.M12, m.M13)); var z = Vector3.Normalize(Vector3.Cross(x, new Vector3(m.M21, m.M22, m.M23))); var y = Vector3.Cross(z, x);
            return new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        }
        internal static T[] Of<T>(BinaryReader b, int n) where T : struct
        {
            var a = new T[n]; var to = MemoryMarshal.AsBytes(a.AsSpan());
            if (b.BaseStream.Length - b.BaseStream.Position < to.Length) throw new EndOfStreamException();
            b.BaseStream.ReadExactly(to); return a;
        }
        internal static string Name(BinaryReader b) => Encoding.UTF8.GetString(b.ReadBytes(b.ReadUInt16()));
    }

    /// <summary>.rva: one motion's bones, the meshes it shows and hides, and where the eyes look</summary>
    public sealed class ReplayMotion
    {
        public struct Place { public Vector3 Scale; public Quaternion Turn; public Vector3 At; }
        public readonly Dictionary<int, Place[]> Bones = new Dictionary<int, Place[]>();
        public readonly Dictionary<string, byte[]> Shown = new Dictionary<string, byte[]>();
        public readonly Dictionary<string, Vector4[]> Eyes = new Dictionary<string, Vector4[]>();
        /// <summary>the number of its last frame</summary>
        public float Last => _last ??= Bones.Count == 0 ? 0 : Bones.Values.Max(t => t.Length) - 1;
        float? _last;

        /// <summary>null: the game has no animation under this name</summary>
        public static ReplayMotion Read(string file)
        {
            byte[] d = File.ReadAllBytes(file); if (d.Length < 12) return null;
            using var b = new BinaryReader(new MemoryStream(d)); b.ReadInt32(); b.ReadSingle(); var m = new ReplayMotion();
            for (int n = b.ReadInt32(); n > 0; n--) { int bone = b.ReadUInt16(), frames = b.ReadUInt16(); m.Bones[bone] = ReplayModel.Of<Place>(b, frames); }
            for (int n = b.ReadInt32(); n > 0; n--) { string name = ReplayModel.Name(b); m.Shown[name] = b.ReadBytes(b.ReadUInt16()); }
            if (b.BaseStream.Position + 4 <= d.Length) for (int n = b.ReadInt32(); n > 0; n--) { string name = ReplayModel.Name(b); m.Eyes[name] = ReplayModel.Of<Vector4>(b, b.ReadUInt16()); }
            return m;
        }
        public static T At<T>(T[] track, float frame) => track[Math.Clamp((int)frame, 0, track.Length - 1)];
        /// <summary>a bone between two frames</summary>
        public static Place Between(Place[] track, float frame)
        {
            frame = Math.Clamp(frame, 0, track.Length - 1); int at = (int)frame; return frame > at ? Mix(track[at], track[at + 1], frame - at) : track[at];
        }
        public static Place Mix(in Place a, in Place b, float t) => new Place { Scale = Vector3.Lerp(a.Scale, b.Scale, t), Turn = Quaternion.Lerp(a.Turn, b.Turn, t), At = Vector3.Lerp(a.At, b.At, t) };
    }

    /// <summary>a fighter, a projectile or an item: its model, its size in the game and its motions</summary>
    public sealed class ReplayActor
    {
        public ReplayModel Model; public float Scale = 1; public Dictionary<ulong, ReplayMotion> Motions = new Dictionary<ulong, ReplayMotion>();
        /// <summary>the name of its motions' folder, and the motions it is thrown with, by that name of the thrower: the game has them among the thrower's</summary>
        public string Kind = ""; public Dictionary<string, Dictionary<ulong, ReplayMotion>> Thrown = new Dictionary<string, Dictionary<ulong, ReplayMotion>>();
        public ReplayMotion ThrownBy(string kind, ulong id) => Thrown.GetValueOrDefault(kind)?.GetValueOrDefault(id & 0xffffffffff);
        public ReplayMotion Motion(ulong id) => Motions.GetValueOrDefault(id & 0xffffffffff);

        /// <summary>what the game's list says about each motion: its flags, and over how many frames the one before goes on in it. Empty: made by a tool that does not say</summary>
        public Dictionary<ulong, (int Flags, int Blend)> Rows = new Dictionary<ulong, (int, int)>();
        public (int Flags, int Blend) Row(ulong motion) => Rows.TryGetValue(motion & 0xffffffffff, out var row) ? row : (4, 0);

        /// <summary>each bone from where it rests to where it is in this frame of the motion (null: at rest)</summary>
        public void Pose(ReplayMotion motion, float frame, Matrix4x4[] skin)
        {
            var places = new ReplayMotion.Place[skin.Length]; var world = new Matrix4x4[skin.Length]; Places(motion, frame, places, false); World(places, world); Skin(world, skin);
        }
        /// <summary>every bone beside the one it hangs on. goes: also the way the motion itself moves the body (else that is already in the recorded place)</summary>
        public void Places(ReplayMotion motion, float frame, ReplayMotion.Place[] to, bool goes)
        {
            for (int i = 0; i < to.Length; i++)
            {
                bool moves = motion != null && motion.Bones.TryGetValue(i, out var track) && track.Length > 0; to[i] = moves ? ReplayMotion.Between(motion.Bones[i], frame) : Model.Rest[i];
                if (moves && Model.Parent[i] < 0 && !(goes && i == 0)) to[i].At = Vector3.Zero;
            }
        }
        public void World(ReplayMotion.Place[] places, Matrix4x4[] world)
        {
            Stand(places, world); if (Model.Helpers.Length == 0) return;
            foreach (var h in Model.Helpers)
            {
                ref var p = ref places[h.Bone]; var on = world[Model.Parent[h.Bone]]; var own = Matrix4x4.CreateFromQuaternion(p.Turn); var back = Matrix4x4.Transpose(ReplayModel.Turned(on)); Matrix4x4 to;
                if (h.Aim is { } axis)
                {
                    var way = Vector3.TransformNormal(world[h.After].Translation - Vector3.Transform(p.At, on), back); if (!(way.LengthSquared() > 1e-6f)) continue;
                    to = own * Arc(Vector3.TransformNormal(axis, own), Vector3.Normalize(way));
                }
                else to = h.Turn(ReplayModel.Turned(world[h.After]), ReplayModel.Turned(world[h.From])) * back;
                var turn = Quaternion.CreateFromRotationMatrix(to); if (!float.IsFinite(turn.LengthSquared())) continue;
                p.Turn = turn; to = Matrix4x4.CreateScale(p.Scale) * to; to.Translation = p.At; world[h.Bone] = to * on;
            }
            Stand(places, world);
        }
        /// <summary>the shortest turn from one direction to another</summary>
        static Matrix4x4 Arc(Vector3 from, Vector3 to)
        {
            var about = Vector3.Cross(from, to); float with = Vector3.Dot(from, to); if (about.LengthSquared() < 1e-10f) return Matrix4x4.Identity;
            return Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(about), MathF.Atan2(about.Length(), with));
        }
        void Stand(ReplayMotion.Place[] places, Matrix4x4[] world)
        {
            var done = new bool[world.Length]; for (int i = 0; i < world.Length; i++) Hang(i, 0);
            void Hang(int i, int deep)
            {
                if (done[i]) return; int parent = Model.Parent[i]; if (deep > world.Length) throw new InvalidDataException("damaged");
                if (parent >= 0) Hang(parent, deep + 1);
                ref var p = ref places[i]; var at = Matrix4x4.CreateScale(p.Scale) * Matrix4x4.CreateFromQuaternion(p.Turn); at.Translation = p.At;
                world[i] = parent >= 0 ? at * world[parent] : at; done[i] = true;
            }
        }
        public void Skin(Matrix4x4[] world, Matrix4x4[] skin) { for (int i = 0; i < skin.Length; i++) skin[i] = Model.Inverse[i] * world[i]; }
        /// <summary>what brings a thing's bone to a fighter's: for a thing that hangs from them (skin: as the fighter stands). Null: one of them has no such bone</summary>
        public Matrix4x4? Hung(string on, Matrix4x4[] skin, ReplayActor thing, string by, Matrix4x4[] thingSkin)
        {
            int a = Model.Names == null ? -1 : Array.IndexOf(Model.Names, on), b = thing.Model.Names == null ? -1 : Array.IndexOf(thing.Model.Names, by);
            if (a < 0 || b < 0 || !Matrix4x4.Invert(Model.Inverse[a], out var rest) || !Matrix4x4.Invert(thing.Model.Inverse[b], out var thingRest) || !Matrix4x4.Invert(thingRest * thingSkin[b], out var back)) return null;
            // (some motions make the bone of the back itself several times as large: what hangs there keeps its size)
            var to = rest * skin[a]; if (!Matrix4x4.Decompose(to, out _, out var turn, out var at)) return null;
            to = Matrix4x4.CreateFromQuaternion(turn); to.Translation = at; return back * to;
        }
        public static bool Shows(ReplayModel model, ModelMesh mesh, ReplayMotion motion, float frame) => InHand(model, mesh, motion, frame) is { } held ? !held : Named(model, mesh, motion, frame);
        // Link's and Young Link's sword and shield are in the model twice, in the hand (link_ken, link_tate) and on the back (link_kenb, link_tateb).
        // Some motions name both as shown and some neither: what is not in the hand is on the back, as long as the sheath is there. Null: no such part
        static bool? InHand(ReplayModel model, ModelMesh mesh, ReplayMotion motion, float frame)
        {
            if (mesh.Shown < 0 || model.ShownNames[mesh.Shown] is not { } name) return null;
            string whose = new[] { "_kenb", "_tateb" }.Where(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)).Select(e => name[..^e.Length]).FirstOrDefault(); if (whose == null) return null;
            bool? Shown(string part) { var all = model.Meshes.Where(m => m.Shown >= 0 && string.Equals(model.ShownNames[m.Shown], part, StringComparison.OrdinalIgnoreCase)).ToArray(); return all.Length == 0 ? null : all.Any(m => Named(model, m, motion, frame)); }
            bool? held = Shown(name[..^1]); return held == false && Shown(whose + "_sayatuka") == false ? null : held;
        }
        static bool Named(ReplayModel model, ModelMesh mesh, ReplayMotion motion, float frame) =>
            mesh.Shown >= 0 && motion != null && motion.Shown.TryGetValue(model.ShownNames[mesh.Shown], out var track) && track.Length > 0 ? ReplayMotion.At(track, frame) != 0 : mesh.Default;
    }

    /// <summary>the stage: a model without bones, some of whose parts go with the recorded lines</summary>
    public sealed class ReplayStage
    {
        public ReplayModel Model;
        // (Smashville's platform; Town and City's five; Pokemon Stadium 2's transformations)
        (int First, int Count, float X, float Y)? _moving; readonly Dictionary<int, string> _platform = new Dictionary<int, string>(), _form = new Dictionary<int, string>(); float _top;

        public static ReplayStage Read(string folder)
        {
            var s = new ReplayStage { Model = ReplayModel.Read(folder) };
            string[] Lines(string name) => File.Exists(Path.Combine(folder, name)) ? File.ReadAllLines(Path.Combine(folder, name)) : Array.Empty<string>();
            if (Lines("moving.txt").FirstOrDefault()?.Split(' ') is { Length: >= 4 } m) s._moving = (int.Parse(m[0]), int.Parse(m[1]), ReplayModels.Number(m[2]), ReplayModels.Number(m[3]));
            foreach (var row in Lines("forms.txt")) { var q = row.Split(' '); foreach (string mesh in q.Skip(1)) s._form[int.Parse(mesh)] = q[0]; }
            var platforms = Lines("platforms.txt"); if (platforms.Length > 0) s._top = ReplayModels.Number(platforms[0]);
            foreach (var row in platforms.Skip(1)) { var q = row.Split(' '); foreach (string mesh in q.Skip(1)) s._platform[int.Parse(mesh)] = q[0]; }
            return s;
        }

        /// <summary>the meshes that go together: first what stands (also the forms a stage changes between), then each part that moves</summary>
        public int[][] Parts()
        {
            string Of(int i) => _moving is { } m && i >= m.First && i < m.First + m.Count ? "moving" : _platform.TryGetValue(i, out var p) ? p : "";
            var parts = Enumerable.Range(0, Model.Meshes.Count).GroupBy(Of).ToDictionary(g => g.Key, g => g.ToArray());
            return parts.Where(p => p.Key != "").Select(p => p.Value).Prepend(parts.GetValueOrDefault("", Array.Empty<int>())).ToArray();
        }

        /// <summary>where each mesh stands in this frame; null: it is not there</summary>
        public Vector2?[] Places(ReplayFile r, ReplayFrame fr)
        {
            var at = new Vector2?[Model.Meshes.Count]; Array.Fill(at, Vector2.Zero);
            if (_moving is { } moving)
            {
                float left = float.MaxValue, right = float.MinValue, high = float.MinValue;
                for (int i = 0; i < r.Lines.Count; i++)
                    if (r.Lines[i].Passable && fr.Shows(r.Lines[i], i)) { var l = fr.Lines[i]; (left, right, high) = (Math.Min(left, Math.Min(l[0], l[2])), Math.Max(right, Math.Max(l[0], l[2])), Math.Max(high, Math.Max(l[1], l[3]))); }
                Vector2? to = left <= right ? new Vector2((left + right) / 2 - moving.X, high - moving.Y) : null;
                for (int i = Math.Max(0, moving.First); i < Math.Min(at.Length, moving.First + moving.Count); i++) at[i] = to;
            }
            if (_platform.Count > 0)
            {   // (which line is which platform: by where it was first seen; the ones found later or far out are the city's)
                var on = new Dictionary<string, Vector2>();
                for (int i = 0; i < r.Lines.Count; i++)
                {
                    var l = r.Lines[i]; if (!l.Passable || !fr.Shows(l, i)) continue; float middle = (l.X1 + l.X2) / 2; var p = fr.Lines[i];
                    on[(l.FirstFrame > 0 || Math.Abs(middle) > 90 ? "city_" : "village_") + (Math.Abs(middle) < 30 ? "C" : middle < 0 ? "L" : "R")] = new Vector2((p[0] + p[2]) / 2, (p[1] + p[3]) / 2 - _top);
                }
                foreach (var (mesh, name) in _platform) if (mesh < at.Length) at[mesh] = on.TryGetValue(name, out var to) ? to : null;
            }
            if (_form.Count > 0) { string form = Form(r, fr); foreach (var (mesh, name) in _form) if (mesh < at.Length && name != form) at[mesh] = null; }
            return at;
        }

        // Which transformation is on is not recorded; the lines that are there tell it: a floor as wide as the stage (ice), platforms
        // over the middle (ground), slanted ones at the sides (flying), none of these (electric).
        static string Form(ReplayFile r, ReplayFrame fr)
        {
            bool ground = false, flying = false, ice = false;
            for (int i = 0; i < Math.Min(r.Lines.Count, 64); i++)
            {
                var l = r.Lines[i]; if ((fr.LinesOn & (1UL << i)) == 0) continue; var p = fr.Lines[i];
                if (l.FirstFrame == 0) { if (l.Passable) return "normal"; continue; }
                float middle = (p[0] + p[2]) / 2;
                if (l.Passable && Math.Abs(middle) < 20 && p[1] > 10) ground = true;
                else if (l.Passable && Math.Abs(middle) > 40 && Math.Abs(p[3] - p[1]) > 1) flying = true;
                else if (l.Floor && !l.Passable && Math.Max(Math.Abs(p[0]), Math.Abs(p[2])) > 92) ice = true;
            }
            return ground ? "ground" : flying ? "flying" : ice ? "ice" : "electric";
        }
    }

    /// <summary>everything of one match that has a model; what has none is left out</summary>
    public sealed class ReplayModels
    {
        public ReplayActor[] Fighters = Array.Empty<ReplayActor>(); public Dictionary<int, ReplayActor> Others = new Dictionary<int, ReplayActor>();
        public Dictionary<(int Category, int Kind), ReplayActor> Objects = new Dictionary<(int, int), ReplayActor>(); public ReplayStage Stage;
        /// <summary>what each kind of projectile and item is called, also those without a model ("mario_fireball")</summary>
        public Dictionary<(int Category, int Kind), string> Called = new Dictionary<(int, int), string>();
        public bool Any => Stage != null || Fighters.Any(f => f != null);
        /// <summary>the fighters of a frame and their Kind, without one of them: who may throw that one</summary>
        public IEnumerable<(ReplayBody Body, string Kind)> Throwers(ReplayFrame fr, int but) => Enumerable.Range(0, Math.Min(Fighters.Length, fr.Main.Length)).Where(k => k != but && Fighters[k] != null && fr.Main[k] != null).Select(k => (fr.Main[k], Fighters[k].Kind));
        // (the version of the files: what an older tool made is not read. Ours first, then what SSBU Arena's own viewer uses. Both are made
        // in OpenSmash's own folder, `home` below; in SSBU Arena's nothing is ever written, what its viewer made there is only read)
        static readonly (string Folder, string List)[] Kept = { ("replay_assets_opensmash", "replays7"), ("replay_assets", "replays5") };
        internal static float Number(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

        /// <summary>the list of what this match needs, as the tool wrote it, and all of it there; null: still to be made</summary>
        public static string Made(string build, string replay, bool ours = false) => Made(build, replay, Kept[ours ? 0 : 1]);
        static string Made(string build, string replay, (string Folder, string List) kept)
        {
            string assets = Path.Combine(build, kept.Folder), list = Path.Combine(assets, kept.List, Path.GetFileName(replay) + ".txt");
            if (!File.Exists(list)) return null;
            foreach (var p in File.ReadLines(list).Select(l => l.Split(' ')))
                foreach (string folder in p[0] switch { "fighter" => p.Skip(2).Take(2), "extra" => p.Skip(3).Take(2), "object" => p.Skip(4).Take(2), "stage" => p.Skip(1).Take(1), _ => Enumerable.Empty<string>() })
                    if (!Directory.Exists(Path.Combine(assets, folder))) return p[0] == "stage" ? list : null;   // (not every stage has a model)
            return list;
        }

        /// <summary>wrapper: tools/arena_replay.py, which runs SSBU Arena's tool and keeps what a picture's see-through parts need.
        /// The program and what it is given to make this match's files; null: this install can't (its tools or the game's files are not there)</summary>
        public static ProcessStartInfo Tool(string installDir, string build, string home, string replay, string wrapper = null)
        {
            string python = null, script = null;
            foreach (string at in new[] { installDir, Path.GetDirectoryName(Path.GetFullPath(build)) }.Where(d => !string.IsNullOrEmpty(d)).SelectMany(d => new[] { d, Path.Combine(d, "repo"), Path.Combine(d, "ssbu-arena") }))
            {
                string p = Path.Combine(at, "deps", "python", "python.exe"), t = Path.Combine(at, "tools", "replay", "replay_assets.py");
                if (File.Exists(p) && File.Exists(t)) { (python, script) = (p, t); break; }
            }
            string romfs = Path.Combine(build, "..", "dump", "romfs"), state = Path.Combine(build, "state.json");
            if (!Directory.Exists(romfs)) { romfs = null; if (File.Exists(state)) using (var j = JsonDocument.Parse(File.ReadAllText(state))) romfs = Romfs(j.RootElement); }
            if (script == null || romfs == null) return null;
            string arc = Path.GetFullPath(Path.Combine(romfs, "data.arc")); if (!File.Exists(arc) && !File.Exists(arc + "l")) return null;
            var start = new ProcessStartInfo(python) { WorkingDirectory = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(script))), UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in new[] { "-B", wrapper ?? script, "--arc", arc, "--out", Path.Combine(Path.GetFullPath(home), Kept[wrapper != null ? 0 : 1].Folder), "--replay", replay }) start.ArgumentList.Add(a);
            if (wrapper != null) start.Environment["OPENSMASH_ARENA_TOOLS"] = Path.GetDirectoryName(script);
            return start;
            static string Romfs(JsonElement e)
            {
                if (e.ValueKind != JsonValueKind.Object) return null;
                foreach (var p in e.EnumerateObject()) if (p.Name == "romfs" && p.Value.ValueKind == JsonValueKind.String) return p.Value.GetString(); else if (Romfs(p.Value) is { } deeper) return deeper;
                return null;
            }
        }

        // (one match at a time: what is made ahead for one is most of what the next one needs)
        static readonly SemaphoreSlim Making = new SemaphoreSlim(1);
        /// <summary>makes a match's files ahead, so that it opens at once later. Nothing is read, and nothing said when it can't be done</summary>
        public static async Task Prepare(string installDir, string home, string replay, CancellationToken stop)
        {
            if (Made(home, replay, true) == null) await Make(installDir, home, replay, true, null, stop);
        }
        // the list, null where it could not be made, and why; tried: there is a tool for it
        static async Task<(string List, string Said, bool Tried)> Make(string installDir, string home, string replay, bool ours, Action making, CancellationToken stop)
        {
            string wrapper = ours ? Path.Combine(Path.GetFullPath(home), Kept[0].Folder, "arena_replay.py") : null;
            if (Tool(installDir, ArenaReplays.Build(installDir), home, replay, wrapper) is not { } start) return (null, "SSBU Arena's replay tool or the game's files are not there", false);
            making?.Invoke(); await Making.WaitAsync(stop);
            try
            {
                if (Made(home, replay, ours) is { } already) return (already, null, true);
                if (ours)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(wrapper));
                    using var from = typeof(ReplayModels).Assembly.GetManifestResourceStream("OpenSmash.Core.arena_replay.py"); using var to = File.Create(wrapper); from.CopyTo(to);
                }
                string now = await Run(start, stop); return (Made(home, replay, ours), (ours ? "with OpenSmash's additions: " : "") + now, true);
            }
            finally { Making.Release(); }
        }

        /// <summary>home: the folder of OpenSmash's own that the files go into. Makes what is missing (the first time with a fighter some seconds to a minute) and reads it; null: there are no models for this match, and why</summary>
        public static async Task<(ReplayModels Models, string Why)> Load(string installDir, string home, string replay, Action making, CancellationToken stop)
        {
            string said = null; bool tried = false;
            // (an SSBU Arena whose tool ours does not fit any more: its own, as it is)
            foreach (bool with in new[] { true, false })
            {
                string list = Made(home, replay, with) ?? (with ? null : Made(ArenaReplays.Build(installDir), replay));
                if (list == null)
                {
                    string now; bool can; (list, now, can) = await Make(installDir, home, replay, with, making, stop); if (!can) { said = now; continue; }
                    tried = true; if (list == null) { said = (said == null ? "" : said + "\n") + now; continue; }
                }
                stop.ThrowIfCancellationRequested();
                var (models, why) = await Task.Run(() => Read(list, stop), stop);
                return (models, said == null || !tried ? why : said + (why == null ? "" : "\n" + why));
            }
            return (null, tried ? "SSBU Arena's replay tool made no models: " + said : said);
        }

        static async Task<string> Run(ProcessStartInfo start, CancellationToken stop)
        {
            var said = new StringBuilder(); using var p = new Process { StartInfo = start };
            void Hear(object _, DataReceivedEventArgs e) { if (e.Data != null) lock (said) { if (said.Length < 20000) said.AppendLine(e.Data); } }
            p.OutputDataReceived += Hear; p.ErrorDataReceived += Hear;
            try { p.Start(); } catch (System.ComponentModel.Win32Exception e) { return e.Message; }
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception) { }
            using var most = CancellationTokenSource.CreateLinkedTokenSource(stop); most.CancelAfter(TimeSpan.FromMinutes(5));
            try { await p.WaitForExitAsync(most.Token); }
            catch (OperationCanceledException)
            {   // (left, or stuck: every file it writes is whole or not there, the next time goes on from here)
                try { p.Kill(true); } catch (Exception e) when (e is InvalidOperationException || e is System.ComponentModel.Win32Exception) { }
                stop.ThrowIfCancellationRequested(); return "it took longer than five minutes";
            }
            lock (said) return ("exit code " + p.ExitCode + "\n" + said).Trim();
        }

        static (ReplayModels, string) Read(string list, CancellationToken stop)
        {
            string assets = Path.GetDirectoryName(Path.GetDirectoryName(list)); var made = new ReplayModels(); var fighters = new List<ReplayActor>(); string why = null;
            ReplayActor Actor(string model, string motions, string scale)
            {
                stop.ThrowIfCancellationRequested();
                string folder = Path.Combine(assets, model), moves = Path.Combine(assets, motions); if (!File.Exists(Path.Combine(folder, "model.rvm"))) return null;
                try
                {
                    var a = new ReplayActor { Model = ReplayModel.Read(folder), Scale = Number(scale), Kind = motions };
                    if (Directory.Exists(moves))
                    {
                        a.Motions = Motions(moves); foreach (string by in Directory.GetDirectories(moves)) a.Thrown[Path.GetFileName(by)] = Motions(by);
                    }
                    string rows = Path.Combine(moves, "moves.txt");      // (tools/arena_replay.py)
                    if (File.Exists(rows)) foreach (var q in File.ReadLines(rows).Select(l => l.Split(' '))) if (q.Length >= 3) a.Rows[ulong.Parse(q[0], NumberStyles.HexNumber)] = (int.Parse(q[1]), int.Parse(q[2]));
                    return a;
                }
                catch (Exception e) when (Damaged((e as AggregateException)?.InnerException ?? e)) { why = model + ": " + ((e as AggregateException)?.InnerException ?? e).Message; return null; }
            }
            // (side by side: a virus scanner looks into each new file when it is first read, a hundred of them took more than a second)
            static Dictionary<ulong, ReplayMotion> Motions(string folder) => Directory.GetFiles(folder, "*.rva").AsParallel().WithDegreeOfParallelism(8)
                .Select(f => (Id: ulong.TryParse(Path.GetFileNameWithoutExtension(f), NumberStyles.HexNumber, null, out ulong id) ? id : 0, Motion: ReplayMotion.Read(f)))
                .Where(m => m.Id != 0 && m.Motion != null).ToDictionary(m => m.Id, m => m.Motion);
            foreach (var p in File.ReadAllLines(list).Select(l => l.Split(' ')))
            {
                if (p[0] == "object" && p.Length >= 4) made.Called[(int.Parse(p[1]), int.Parse(p[2]))] = p[3];
                if (p[0] == "fighter" && p.Length >= 2 && int.TryParse(p[1], out int k) && k is >= 0 and < 8) { while (fighters.Count <= k) fighters.Add(null); if (p.Length >= 5) fighters[k] = Actor(p[2], p[3], p[4]); }
                else if (p[0] == "extra" && p.Length >= 6) { if (Actor(p[3], p[4], p[5]) is { } a) made.Others[int.Parse(p[2])] = a; }
                else if (p[0] == "object" && p.Length >= 7) { if (Actor(p[4], p[5], p[6]) is { } a) made.Objects[(int.Parse(p[1]), int.Parse(p[2]))] = a; }
                else if (p[0] == "stage" && File.Exists(Path.Combine(assets, p[1], "model.rvm")))
                    try { made.Stage = ReplayStage.Read(Path.Combine(assets, p[1])); if (made.Stage.Model.Meshes.Count == 0) made.Stage = null; }
                    catch (Exception e) when (Damaged(e)) { why = p[1] + ": " + e.Message; }
            }
            made.Fighters = fighters.ToArray();
            return made.Any ? (made, why) : (null, why ?? "no models for these fighters");
        }
        static bool Damaged(Exception e) => e is IOException || e is InvalidDataException || e is UnauthorizedAccessException || e is ArgumentException || e is FormatException || e is OverflowException;
    }
}
