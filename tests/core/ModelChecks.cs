// SPDX-License-Identifier: GPL-3.0-or-later
// The models of a recorded match: OpenSmash.Core/Arena/ReplayModels.cs, with the made-up ones of ModelSample.cs and, where
// a script can be a program, a stand-in for SSBU Arena's tool.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using OpenSmash.Core.Arena;

static class ModelChecks
{
    public static void Run(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "opensmash-models-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try { Reading(check, dir); Between(check, Path.Combine(dir, "read", "build")); Hanging(check, Path.Combine(dir, "read", "build")); Places(check, dir); Tool(check, dir); }
        finally { Directory.Delete(dir, true); }
    }
    static bool Near(Vector3 a, Vector3 b) => (a - b).Length() < .001f;

    static void Reading(Action<bool, string> check, string dir)
    {
        string install = Path.Combine(dir, "read"), build = Path.Combine(install, "build"), match = Path.Combine(dir, "a.ssbv"); ReplayChecks.Small(match);
        check(ReplayModels.Made(build, match) == null, "models: none are there yet"); ModelSample.Make(build, match);
        var (m, why) = ReplayModels.Load(install, Path.Combine(dir, "own"), match, () => check(false, "models: what is there is not made again"), default).Result;
        check(why == null && m.Fighters.Length == 2 && m.Fighters.All(f => f != null) && m.Stage != null && m.Objects.ContainsKey((5, 3)) && m.Fighters[1].Scale == 1.1f, "models: fighters, stage and item of a match are read " + why);
        var a = m.Fighters[0]; var body = a.Model.Meshes[0]; var skin = new Matrix4x4[a.Model.Parent.Length];
        check(a.Model.Meshes.Count == 4 && a.Model.Meshes[3].Eye && body.Points.Length == body.Weights.Length / 4 && a.Motions.Count == 16, "models: meshes, weights and motions");
        a.Pose(null, 0, skin); check(skin.All(s => Near(Vector3.Transform(new Vector3(1, 2, 3), s), new Vector3(1, 2, 3))), "models: at rest no bone moves anything");
        // (the arm's bone turned a quarter about x: what was below it is behind it)
        var turn = new ReplayMotion(); turn.Bones[4] = new[] { new ReplayMotion.Place { Scale = Vector3.One, Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2), At = new Vector3(2.1f, 1.6f, 0) } };
        a.Pose(turn, 99, skin); var shoulder = new Vector3(2.1f, 10.2f, 0); check(Near(Vector3.Transform(shoulder - Vector3.UnitY, skin[4]), shoulder - Vector3.UnitZ) && Near(Vector3.Transform(shoulder - Vector3.UnitY, skin[5]), shoulder - Vector3.UnitZ) && Near(Vector3.Transform(shoulder, skin[2]), shoulder), "models: a bone takes the ones below it along, a frame past the end is the last one");
        Helpers(check, a.Model.Folder);
        var travel = new ReplayMotion(); travel.Bones[0] = new[] { new ReplayMotion.Place { Scale = Vector3.One, Turn = Quaternion.Identity, At = new Vector3(0, 0, 50) } }; a.Pose(travel, 0, skin); check(Near(Vector3.Transform(Vector3.Zero, skin[0]), Vector3.Zero), "models: the way a motion travels is left to the recorded place");
        var sword = a.Model.Meshes[2]; check(!ReplayActor.Shows(a.Model, sword, a.Motion(ReplayNames.Hash40("wait")), 3) && ReplayActor.Shows(a.Model, sword, a.Motion(ReplayNames.Hash40("attack_s4_s")), 3) && a.Motion(ReplayNames.Hash40("entry")) == null, "models: a motion shows and hides parts, an empty one is none");
        var all = File.ReadAllBytes(Path.Combine(build, "replay_assets", "red_c00_v5", "model.rvm")); int bad = 0; string cut = Path.Combine(dir, "cut"); Directory.CreateDirectory(cut);
        foreach (int n in new[] { 0, 3, 8, 200, all.Length / 2, all.Length - 1 }) { File.WriteAllBytes(Path.Combine(cut, "model.rvm"), all[..n]); try { ReplayModel.Read(cut); } catch (Exception e) when (e is IOException || e is InvalidDataException) { bad++; } }
        check(bad == 6, "models: one that is cut short is said to be damaged");
        Directory.Delete(Path.Combine(build, "replay_assets", "blue_m5"), true); check(ReplayModels.Made(build, match) == null, "models: a removed folder is made again");
    }

    // The elbow (6, on the chest) goes half as far as the head; a plate on the hip (8) points to the hand (5).
    static void Helpers(Action<bool, string> check, string folder)
    {
        string file = Path.Combine(folder, "helpers.txt"); var skin = new Matrix4x4[ReplayModel.Read(folder).Parent.Length];
        try
        {
            File.WriteAllLines(file, new[] { "orient 7 9 2 0.5 0.5 0.5 0 0 0 1 0 0 0 1", "orient 3 6 2 0.5 0.5 0.5 0 0 0 1 0 0 0 1", "orient 3 7 2 0.5 0.5 0.5 1 0 0 0 0 0 0 1", "aim 5 8 -1 0 0 1 0 1 0 0 0 0 1 0 0 0 1", "orient 3 99 2 1 1 1 0 0 0 1 0 0 0 1", "orient 3 3 2 1 1 1 0 0 0 1 0 0 0 1", "orient 3 6 2 1 1 1 0 0 0 0 0 0 0 1", "damaged" });
            var a = new ReplayActor { Model = ReplayModel.Read(folder) }; check(a.Model.Helpers.Select(h => h.Bone).SequenceEqual(new[] { 6, 7, 8, 9 }), "models: bones that go after others are read, damaged rows left out");
            foreach (float degrees in new[] { 0f, 60, -90, 170 })
            {
                var m = new ReplayMotion(); m.Bones[3] = new[] { new ReplayMotion.Place { Scale = Vector3.One, Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, degrees * MathF.PI / 180), At = a.Model.Rest[3].At } }; a.Pose(m, 0, skin);
                check(Near(Vector3.TransformNormal(Vector3.UnitZ, skin[6]), Vector3.TransformNormal(Vector3.UnitZ, Matrix4x4.CreateRotationX(degrees * MathF.PI / 360))), "models: a bone goes half as far as another, " + degrees + " degrees");
                check(Near(Vector3.TransformNormal(Vector3.UnitZ, skin[7]), Vector3.TransformNormal(Vector3.UnitZ, Matrix4x4.CreateRotationX(degrees * MathF.PI / 360))), "models: also with its middle on the other side, " + degrees + " degrees");
                check(Near(Vector3.TransformNormal(Vector3.UnitZ, skin[9]), Vector3.TransformNormal(Vector3.UnitZ, Matrix4x4.CreateRotationX(degrees * MathF.PI / 720))), "models: a bone that follows one that follows, " + degrees + " degrees");
                Matrix4x4.Invert(a.Model.Inverse[8], out var hip); Matrix4x4.Invert(a.Model.Inverse[5], out var hand); var at = Vector3.Transform(hip.Translation, skin[8]); var to = Vector3.Normalize(Vector3.Transform(hand.Translation, skin[5]) - at);
                check(Near(Vector3.TransformNormal(Vector3.UnitZ, skin[8]), to), "models: a bone points to another, " + degrees + " degrees");
            }
        }
        finally { File.Delete(file); }
        check(ReplayModel.Read(folder).Helpers.Length == 0, "models: made without them");
    }

    static void Places(Action<bool, string> check, string dir)
    {
        // a stage of four parts, and a match with three platforms and a floor
        string at = Path.Combine(dir, "stage"); ModelSample.Make(Path.Combine(dir, "s", "build"), "x.ssbv"); Directory.Move(Path.Combine(dir, "s", "build", "replay_assets", "stage3_battlefield"), at);
        ReplayFile Match(params (float X1, float Y1, float X2, float Y2, int Flags)[] lines)
        {
            var r = new ReplayFile(); foreach (var l in lines) r.Lines.Add(new ReplayLine { X1 = l.X1, Y1 = l.Y1, X2 = l.X2, Y2 = l.Y2, Flags = l.Flags });
            r.Frames.Add(new ReplayFrame { Number = 5000, Main = Array.Empty<ReplayBody>(), LinesOn = ulong.MaxValue, Lines = r.Lines.Select(l => new[] { l.X1, l.Y1, l.X2, l.Y2 }).ToArray() }); return r;
        }
        Vector2?[] Now(ReplayFile r) => ReplayStage.Read(at).Places(r, r.Frames[0]);
        var one = Match((-90, 0, 90, 0, 1), (-20, 30, 20, 30, 3)); check(Now(one).All(p => p == Vector2.Zero), "models: a stage stands where it is");
        File.WriteAllText(Path.Combine(at, "moving.txt"), "1 2 5.0 10.0"); one.Frames[0].Lines[1] = new[] { 20f, 31, 60, 31 }; var moved = Now(one); check(moved[0] == Vector2.Zero && moved[1] == new Vector2(35, 21) && moved[2] == moved[1] && moved[3] == Vector2.Zero, "models: a platform that moves goes with its line");
        one.Frames[0].LinesOn = 1; check(Now(one)[1] == null, "models: and is gone with it"); File.Delete(Path.Combine(at, "moving.txt"));
        File.WriteAllLines(Path.Combine(at, "platforms.txt"), new[] { "1.5", "village_L 1", "village_C 2", "city_R 3" }); var town = Match((-90, 0, 90, 0, 1), (-60, 30, -40, 30, 3), (-10, 50, 10, 50, 3)); var on = Now(town); check(on[1] == new Vector2(-50, 28.5f) && on[2] == new Vector2(0, 48.5f) && on[3] == null, "models: each platform on its own line"); File.Delete(Path.Combine(at, "platforms.txt"));
        File.WriteAllLines(Path.Combine(at, "forms.txt"), new[] { "normal 1", "ice 2", "ground 3" });
        bool[] Form(params (float, float, float, float, int)[] lines) => Now(Match(lines)).Select(p => p != null).ToArray(); const int later = 400 << 8;
        check(Form((-90, 0, 90, 0, 1), (-60, 25, -20, 25, 3)).SequenceEqual(new[] { true, true, false, false }) && Form((-90, 0, 90, 0, 1), (-95, 0, 95, 2, 1 | later)).SequenceEqual(new[] { true, false, true, false }) && Form((-90, 0, 90, 0, 1), (-15, 40, 15, 40, 3 | later)).SequenceEqual(new[] { true, false, false, true }) && Form((-90, 0, 90, 0, 1)).SequenceEqual(new[] { true, false, false, false }), "models: a stage's transformations by the lines that are there");
    }

    // A thing that hangs from a fighter's bone (a bow on the back): its bone lies on theirs, turned as theirs is.
    static void Hanging(Action<bool, string> check, string dir)
    {
        ReplayActor Of(string on, float turn, out Matrix4x4[] skin)
        {
            var a = new ReplayActor { Model = ReplayModel.Read(Path.Combine(dir, "replay_assets", "red_c00_v5")) }; a.Model.Names = a.Model.Parent.Select((_, i) => i == 1 ? on : "b" + i).ToArray();
            var m = new ReplayMotion(); m.Bones[1] = new[] { new ReplayMotion.Place { Scale = Vector3.One, Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, turn), At = new Vector3(1, 6, 2) } }; skin = new Matrix4x4[a.Model.Parent.Length]; a.Pose(m, 0, skin); return a;
        }
        static Matrix4x4 Bone(ReplayActor a, Matrix4x4[] skin) { Matrix4x4.Invert(a.Model.Inverse[1], out var rest); return rest * skin[1]; }
        var body = Of("Back", .7f, out var stands); var thing = Of("Have", -.4f, out var held); var to = body.Hung("Back", stands, thing, "Have", held);
        bool Same(Vector3 at) => Vector3.Distance(Vector3.Transform(at, Bone(thing, held) * to.Value), Vector3.Transform(at, Bone(body, stands))) < .001f;
        check(to != null && Same(Vector3.Zero) && Same(Vector3.UnitY) && Same(Vector3.UnitZ), "models: what hangs from a fighter lies on their bone and turns with it");
        var large = stands.ToArray(); large[1] = body.Model.Inverse[1] * Matrix4x4.CreateScale(4) * Bone(body, stands); var kept = body.Hung("Back", large, thing, "Have", held).Value;
        check(Vector3.Distance(Vector3.Transform(Vector3.UnitY, Bone(thing, held) * kept), Vector3.Transform(Vector3.UnitY, Bone(body, stands))) < .001f, "models: and keeps its size where a motion makes that bone larger");
        var link = body.Model; link.ShownNames = new[] { "link_tate", "link_tateb", "link_sayatuka" }; link.Meshes.Clear(); foreach (int i in new[] { 0, 1, 2 }) link.Meshes.Add(new ModelMesh { Shown = i });
        string Seen(bool hand, bool back, bool sheath) { (link.Meshes[0].Default, link.Meshes[1].Default, link.Meshes[2].Default) = (hand, back, sheath); return string.Concat(link.Meshes.Select(m => ReplayActor.Shows(link, m, null, 0) ? '1' : '0')); }
        check(Seen(true, true, true) == "101" && Seen(false, true, true) == "011" && Seen(true, false, true) == "101", "models: Link's shield is in the hand or on the back, not both");
        check(Seen(false, false, true) == "011" && Seen(false, false, false) == "000" && Seen(false, true, false) == "010", "models: on the back when it is nowhere, unless the sheath is gone too");
        check(body.Hung("Belt", stands, thing, "Have", held) == null && body.Hung("Back", stands, thing, "Hold", held) == null, "models: and is nowhere without that bone");
    }

    // What the game does between two motions, which the file does not say: one bone below the root that a motion turns, frame by frame.
    static void Between(Action<bool, string> check, string dir)
    {
        ulong Id(string name) => ReplayNames.Hash40(name) & 0xffffffffff;
        var actor = new ReplayActor { Model = ReplayModel.Read(Path.Combine(dir, "replay_assets", "red_c00_v5")), Scale = 2 };
        void Move(string name, float degrees, int flags, int blend, int frames = 40, float goes = 0)
        {
            var m = new ReplayMotion(); m.Bones[1] = Enumerable.Repeat(new ReplayMotion.Place { Scale = Vector3.One, Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, degrees * MathF.PI / 180), At = new Vector3(0, 6, 0) }, frames).ToArray();
            m.Bones[0] = Enumerable.Range(0, frames).Select(f => new ReplayMotion.Place { Scale = Vector3.One, Turn = Quaternion.Identity, At = new Vector3(0, 0, goes * f) }).ToArray(); actor.Motions[Id(name)] = m; actor.Rows[Id(name)] = (flags, blend);
        }
        Move("wait", 0, 2, 4); Move("attack_11", 40, 0, 4, 10, 1); Move("turn", 0, 0x481, 0); Move("dash", 80, 4, 4, 40, 1); Move("damage_n_1", 60, 0, 0); Move("walk_slow", 20, 6, 4); Move("fall", 0, 0, 0); Move("fall_f", 50, 0, 0); Move("fall_b", -50, 0, 0);
        // (each: motion, its frame, facing, status, x)
        (float Bend, float Way, float Swing, float Forward)[] Go(params (string Motion, float Frame, int Facing, int Status, float X)[] steps)
        {
            var r = new ReplayFile(); r.Players.Add(new ReplayPlayer());
            foreach (var q in steps) r.Frames.Add(new ReplayFrame { At = r.Frames.Count, Main = new[] { q.Motion == "" ? null : new ReplayBody { Motion = Id(q.Motion), MotionFrame = q.Frame, Facing = q.Facing, Status = q.Status, X = q.X, Hurts = Array.Empty<ReplayHurt>(), Hits = Array.Empty<ReplayHit>() } } });
            var poses = new ReplayPoses(actor, r, f => f.Main[0]); var skin = new Matrix4x4[actor.Model.Parent.Length];
            return r.Frames.Select(f =>
            {
                if (!poses.Pose(f.At, skin, out float way, out float swing)) return (float.NaN, 0f, 0f, 0f);
                var up = Vector3.TransformNormal(Vector3.UnitY, skin[1]); return (MathF.Round(MathF.Atan2(up.Z, up.Y) * 180 / MathF.PI, 1), way, MathF.Round(swing * 180 / MathF.PI), MathF.Round(skin[0].Translation.Z, 2));
            }).ToArray();
        }
        bool Bends(float[] want, params (string, float, int, int, float)[] steps) { var got = Go(steps); return got.Length == want.Length && got.Zip(want).All(p => Math.Abs(p.First.Bend - p.Second) < 1.2f || float.IsNaN(p.First.Bend) && float.IsNaN(p.Second)); }
        check(Bends(new float[] { 0, 0, 10, 20, 30, 40 }, ("wait", 5, 1, 0, 0), ("wait", 6, 1, 0, 0), ("attack_11", 0, 1, 0, 0), ("attack_11", 1, 1, 0, 0), ("attack_11", 2, 1, 0, 0), ("attack_11", 3, 1, 0, 0)), "poses: a motion comes in over its blend frames");
        check(Bends(new float[] { 40, 0, 0 }, ("attack_11", 9, 1, 0, 0), ("wait", 0, 1, 0, 0), ("wait", 1, 1, 0, 0)), "poses: not after one that had come to its end");
        check(Bends(new float[] { 40, 5, 10, 15, 20 }, ("attack_11", 9, 1, 0, 0), ("walk_slow", 0, 1, 0, 0), ("walk_slow", 1, 1, 0, 0), ("walk_slow", 2, 1, 0, 0), ("walk_slow", 3, 1, 0, 0)), "poses: but a walk after it begins from standing");
        check(Bends(new float[] { 0, float.NaN, 40 }, ("wait", 5, 1, 0, 0), ("", 0, 1, 0, 0), ("attack_11", 0, 1, 0, 0)), "poses: nothing goes on over a frame in which nobody was there");
        check(Bends(new float[] { 0, 0, 20, 40, 60 }, ("wait", 5, 1, 0, 0), ("damage_n_1", 0, 1, 71, 0), ("damage_n_1", 1, 1, 71, 0), ("damage_n_1", 2, 1, 71, 0), ("damage_n_1", 3, 1, 71, 0)), "poses: one who is hit on the ground goes over in three frames, from how they stood");
        check(Go(("wait", 0, 1, 0, 0), ("turn", 0, -1, 0, 0), ("turn", 1, -1, 0, 0), ("wait", 0, -1, 0, 0)).Select(p => (p.Way, p.Swing)).SequenceEqual(new[] { (1f, 0f), (1, 0), (1, 0), (-1, 0) }), "poses: a motion that turns the body keeps the facing from before it");
        check(Go(("wait", 0, 1, 0, 0), ("wait", 1, 1, 71, 0), ("damage_n_1", 0, -1, 71, 0), ("damage_n_1", 1, -1, 71, 0), ("damage_n_1", 2, -1, 71, 0), ("damage_n_1", 3, -1, 71, 0), ("damage_n_1", 4, -1, 71, 0)).Select(p => p.Swing).SequenceEqual(new float[] { 0, 0, 180, 180, 180, 180, 175 }), "poses: one who is hit from behind swings round");
        check(Go(("wait", 0, 1, 0, 0), ("attack_11", 0, -1, 0, 0), ("attack_11", 1, -1, 0, 0)).Select(p => p.Swing).SequenceEqual(new float[] { 0, 180, 0 }) && Go(("attack_11", 0, 1, 46, 0), ("attack_11", 1, -1, 46, 0), ("attack_11", 2, -1, 46, 0)).Select(p => p.Swing).SequenceEqual(new float[] { -36, 104, 66 }), "poses: any other new motion shows one frame of the old side, a smash attack swings");
        check(Go(("attack_11", 5, 1, 0, 0))[0].Forward == 5 && Go(("dash", 5, 1, 0, 0))[0].Forward == 0 && Go(("attack_11", 5.5f, 1, 0, 0))[0].Forward == 5.5f, "poses: a motion moves the body where the recorded place leaves that out, also between two frames");
        var falls = Enumerable.Range(0, 40).Select(i => ("fall", (float)i, 1, 0, i * i * .1f)).ToArray(); check(Go(falls)[39].Bend is > 45 and < 51 && Go(falls.Select(f => (f.Item1, f.Item2, -1, f.Item4, f.Item5)).ToArray())[39].Bend is < -45 and > -51, "poses: who falls leans the way they go");
        // a motion without an animation: the last pose stays, at the start the next one's
        check(Bends(new float[] { 40, 40, 40 }, ("attack_11", 5, 1, 0, 0), ("unheard_of", 0, 1, 0, 0), ("unheard_of", 1, 1, 0, 0)) && Bends(new float[] { 40, 40 }, ("unheard_of", 0, 1, 0, 0), ("attack_11", 9, 1, 0, 0)), "poses: a motion the game has no animation for does not make anybody disappear");
        {   // between two recorded frames
            var r = new ReplayFile(); r.Players.Add(new ReplayPlayer()); r.Lines.Add(new ReplayLine()); float[][] still = { new float[] { 0, 0, 10, 0 } }, moved = { new float[] { 4, 2, 14, 2 } };
            ReplayBody Body(float x, float frame, int status) => new ReplayBody { Motion = Id("dash"), X = x, Y = x / 2, MotionFrame = frame, Facing = 1, Status = status, Damage = x, Hurts = new[] { new ReplayHurt { X = x, X2 = x + 2, R = 1 } }, Hits = Array.Empty<ReplayHit>() };
            ReplayFrame Frame(int at, float x, float[][] lines, int status = 0) => new ReplayFrame { At = at, Lines = lines, Main = new[] { Body(x, at, status) }, Objects = new[] { new ReplayObject { Id = (uint)(at < 2 ? 7 : 8), X = x, Turn = at == 0 ? 170 : -170, Facing = 1, Scale = 1, Hits = Array.Empty<ReplayHit>() } } };
            r.Frames.AddRange(new[] { Frame(0, 0, still), Frame(1, 8, moved), Frame(2, 200, moved), Frame(3, 201, moved, 181) }); var half = ReplayFrame.Between(r.Frames[0], r.Frames[1], .25f); var b = half.Main[0];
            check(half.At == 0 && b.X == 2 && b.Y == 1 && b.Damage == 0 && b.Hurts[0].X2 == 4 && half.Lines[0][0] == 1 && half.Objects[0].X == 2 && half.Objects[0].Turn == 175 && r.Frames[0].Main[0].X == 0 && r.Frames[0].Main[0].Hurts[0].X == 0, "replays: a quarter of the way to the next frame everything has gone a quarter of its way");
            check(ReplayFrame.Between(r.Frames[1], r.Frames[2], .5f) is { } far && far.Main[0] == r.Frames[1].Main[0] && far.Objects[0].X == 8 && ReplayFrame.Between(r.Frames[2], r.Frames[3], .5f).Main[0].X == 200 && ReplayFrame.Between(r.Frames[0], r.Frames[1], 0) == r.Frames[0], "replays: nobody slides to where they were put, or out of the match");
            var poses = new ReplayPoses(actor, Mixed(), f => f.Main[0]); var skin = new Matrix4x4[actor.Model.Parent.Length]; float Bend(float part) { poses.Pose(0, part, skin, out _, out _); var up = Vector3.TransformNormal(Vector3.UnitY, skin[1]); return MathF.Atan2(up.Z, up.Y) * 180 / MathF.PI; }
            ReplayFile Mixed() { var m = new ReplayFile(); m.Players.Add(new ReplayPlayer()); foreach (var (name, frame) in new[] { ("wait", 39f), ("walk_slow", 9f) }) m.Frames.Add(new ReplayFrame { At = m.Frames.Count, Main = new[] { new ReplayBody { Motion = Id(name), MotionFrame = frame, Facing = 1, Hurts = Array.Empty<ReplayHurt>(), Hits = Array.Empty<ReplayHit>() } } }); return m; }
            float next = Bend(.999f), middle = Bend(.5f); check(Math.Abs(Bend(0)) < .1f && next > 1 && Math.Abs(middle - next / 2) < .5f, $"poses: and so does the body ({middle}, {next})");
        }
        {   // thrown: as the thrower's files say, facing as the thrower; a thrown motion of their own is not even needed
            ReplayMotion Bent(float degrees) { var m = new ReplayMotion(); m.Bones[1] = Enumerable.Range(0, 3).Select(f => new ReplayMotion.Place { Scale = Vector3.One, Turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, (degrees + 10 * f) * MathF.PI / 180), At = new Vector3(0, 6, 0) }).ToArray(); return m; }
            actor.Thrown["near_m5"] = new Dictionary<ulong, ReplayMotion> { [Id("thrown_hi")] = Bent(30) }; actor.Thrown["far_m5"] = new Dictionary<ulong, ReplayMotion> { [Id("thrown_hi")] = Bent(70) };
            ReplayBody One(string motion, float frame, int status, int facing, float x) => new ReplayBody { Motion = Id(motion), MotionFrame = frame, Status = status, Facing = facing, X = x, Hurts = Array.Empty<ReplayHurt>(), Hits = Array.Empty<ReplayHit>() };
            var r = new ReplayFile(); r.Players.Add(new ReplayPlayer());
            foreach (var (motion, frame, status, by) in new[] { ("wait", 0f, 0, 0), ("thrown_hi", 0, 70, 64), ("thrown_hi", 1.8f, 70, 64), ("thrown_hi", 9, 70, 0), ("wait", 0, 71, 0) })
                r.Frames.Add(new ReplayFrame { At = r.Frames.Count, Main = new[] { One(motion, frame, status, -1, 0), One("wait", 0, by, 1, 5), One("wait", 0, 64, -1, 50) } });
            (float Bend, float Way)[] Thrown(Func<ReplayFrame, IEnumerable<(ReplayBody, string)>> others)
            {
                var poses = new ReplayPoses(actor, r, f => f.Main[0], others); var skin = new Matrix4x4[actor.Model.Parent.Length];
                return r.Frames.Select(f => { poses.Pose(f.At, skin, out float way, out _); var up = Vector3.TransformNormal(Vector3.UnitY, skin[1]); return (MathF.Round(MathF.Atan2(up.Z, up.Y) * 180 / MathF.PI), way); }).ToArray();
            }
            var thrown = Thrown(f => new[] { (f.Main[2], "far_m5"), (f.Main[1], "near_m5") }); check(thrown.SequenceEqual(new[] { (0f, -1f), (30, 1), (40, 1), (50, 1), (0, -1) }), "poses: who is thrown moves as the nearest thrower's files say " + string.Join(' ', thrown));
            check(Thrown(null).All(p => p == (0, -1)) && Thrown(f => new[] { (f.Main[1], "unknown") }).All(p => p == (0, -1)), "poses: without the thrower's files as their own say"); actor.Thrown.Clear();
        }
        actor.Rows.Clear(); check(Bends(new float[] { 0, 40 }, ("wait", 5, 1, 0, 0), ("attack_11", 0, 1, 0, 0)) && Go(("attack_11", 5, 1, 0, 0))[0].Forward == 0, "poses: without the game's list each motion stands for itself");

        // (Steve's arm: swung by code, read from its hurt box. Here: hanging down at rest, recorded pointing forwards)
        actor.Model.Folder = "pickel_c00_o4"; actor.Model.Names = Enumerable.Range(0, actor.Model.Parent.Length).Select(i => i == 4 ? "ShoulderR" : i == 5 ? "ArmR" : "b" + i).ToArray(); var match = new ReplayFile(); match.Players.Add(new ReplayPlayer());
        var body = new ReplayBody { Motion = Id("wait"), Facing = -1, X = 7, Y = 3, Hits = Array.Empty<ReplayHit>(), Hurts = new[] { new ReplayHurt { Part = 4, X2 = 7 - 2 * 5, Y2 = 3 + 2 * 10.2f } } }; match.Frames.Add(new ReplayFrame { Main = new[] { body } });
        var bones = new Matrix4x4[actor.Model.Parent.Length]; new ReplayPoses(actor, match, f => f.Main[0]).Pose(0, bones, out _, out _); var shoulder = new Vector3(2.1f, 10.2f, 0); Matrix4x4.Invert(actor.Model.Inverse[5], out var hand);
        var end = Vector3.Transform(Vector3.Transform(new Vector3(1.6f, 0, 0), hand), bones[5]) - shoulder; check(Near(Vector3.Transform(shoulder, bones[4]), shoulder) && end.Z > 1 && Math.Abs(end.Y) < .01f && bones[6].IsIdentity, "poses: Steve's arm points to its hurt box");
    }

    static void Tool(Action<bool, string> check, string dir)
    {
        string install = Path.Combine(dir, "tool"), build = Path.Combine(install, "build"), home = Path.Combine(dir, "OpenSmash", "build"), match = Path.Combine(dir, "with space.ssbv"); ReplayChecks.Small(match); Directory.CreateDirectory(build);
        (ReplayModels Models, string Why) Load(CancellationToken stop = default, Action making = null) => ReplayModels.Load(install, home, match, making, stop).Result;
        check(ReplayModels.Tool(install, build, home, match) == null && Load().Why.Contains("not there"), "models: an install without the tool says so");
        string python = Path.Combine(install, "deps", "python", "python.exe"), script = Path.Combine(install, "tools", "replay", "replay_assets.py"), romfs = Path.Combine(dir, "game files", "romfs");
        foreach (string f in new[] { python, script, Path.Combine(romfs, "data.arcl") }) { Directory.CreateDirectory(Path.GetDirectoryName(f)); File.WriteAllText(f, ""); }
        check(ReplayModels.Tool(install, build, home, match) == null, "models: nor without the game's files");
        File.WriteAllText(Path.Combine(build, "state.json"), "{\"version\":1,\"dump\":{\"title\":\"x\",\"romfs\":" + System.Text.Json.JsonSerializer.Serialize(romfs) + "}}");
        var start = ReplayModels.Tool(install, build, home, match); check(start != null && start.FileName == python && start.WorkingDirectory == install && start.CreateNoWindow && start.ArgumentList.SequenceEqual(new[] { "-B", script, "--arc", Path.Combine(romfs, "data.arc"), "--out", Path.Combine(home, "replay_assets"), "--replay", match }), "models: the tool gets the game's files, also when they are only linked");
        // (SSBU Arena's folder is only read, by ours and by the way back to its own tool: the same files before and after)
        string[] Files() => Directory.EnumerateFileSystemEntries(install, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToArray(); var before = Files();
        void Same(string when) => check(Files().SequenceEqual(before), "models: nothing is written into SSBU Arena's folder, " + when + " " + string.Join(", ", Files().Except(before)));
        Load(); Same("with a tool that does not start"); check(File.Exists(Path.Combine(home, "replay_assets_opensmash", "arena_replay.py")), "models: what OpenSmash adds is put in its own folder");
        if (OperatingSystem.IsWindows()) return;
        void Says(string text) { File.WriteAllText(python, "#!/bin/sh\n" + text + "\n"); File.SetUnixFileMode(python, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        ModelSample.Make(Path.Combine(dir, "made"), match); bool told = false;
        Says("echo it broke >&2; exit 3"); var broke = Load(); check(broke.Models == null && broke.Why.Contains("exit code 3") && broke.Why.Contains("it broke"), "models: a tool that fails is quoted");
        Says("sleep 30"); using (var stop = new CancellationTokenSource(300)) { var t = System.Diagnostics.Stopwatch.StartNew(); bool left = false; try { Load(stop.Token); } catch (AggregateException e) when (e.InnerException is OperationCanceledException) { left = true; } check(left && t.ElapsedMilliseconds < 8000, "models: a replay that is left stops the tool"); }
        Says("cp -r '" + Path.Combine(dir, "made", "replay_assets") + "' \"$6\""); var made = Load(making: () => told = true); check(told && made.Why.Contains("with OpenSmash's additions") && made.Models.Fighters.Length == 2 && made.Models.Fighters[0].Model.Meshes[0].Look == ModelLook.Unknown, "models: made by the tool, then read; without what ours adds when only its own way works " + made.Why); Same("made by its own tool"); check(Directory.Exists(Path.Combine(home, "replay_assets")), "models: its own tool writes into OpenSmash's folder too");
        // (ours: a folder and a list of its own, and how each mesh is seen through)
        string ours = Path.Combine(dir, "ours"); Directory.Move(Path.Combine(dir, "made", "replay_assets"), ours); File.WriteAllLines(Path.Combine(ours, "red_c00_v5", "looks.txt"), new[] { "cut front", "blend both", "solid both", "blend front" });
        Directory.CreateDirectory(Path.Combine(ours, "red_m5", "blue_m5")); File.Copy(Directory.GetFiles(Path.Combine(ours, "red_m5"), "*.rva").OrderBy(f => f, StringComparer.Ordinal).First(), Path.Combine(ours, "red_m5", "blue_m5", "0000001234.rva"));
        Directory.Move(Path.Combine(ours, "replays5"), Path.Combine(ours, "replays7"));
        Says("test -s \"$2\" && test \"$OPENSMASH_ARENA_TOOLS\" = '" + Path.GetDirectoryName(script) + "' && cp -r '" + ours + "/.' \"$6\""); var better = Load(); var meshes = better.Models?.Fighters[0].Model.Meshes;
        check(better.Models?.Fighters[0] is { Kind: "red_m5" } red && red.ThrownBy("blue_m5", 0x1234) != null && red.Motion(0x1234) == null, "models: the motions a fighter is thrown with are read");
        check(better.Why == null && meshes != null && meshes.Select(m => (m.Look, m.BothSides)).SequenceEqual(new[] { (ModelLook.Cut, false), (ModelLook.Blend, true), (ModelLook.Solid, true), (ModelLook.Blend, false) }), "models: made by the tool with OpenSmash's additions " + better.Why); Same("made with ours");
        told = false; Load(making: () => told = true); check(!told, "models: the second time they are there");
    }
}
