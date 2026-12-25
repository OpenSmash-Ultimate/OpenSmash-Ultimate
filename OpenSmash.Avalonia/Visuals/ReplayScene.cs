// SPDX-License-Identifier: GPL-3.0-or-later
// The game's fighters, stage and items in one frame of a recorded match, painted by the processor: straight from the side, in
// the same scale as the hitboxes that lie over them, with four samples to a point for smooth edges. Without the graphics card,
// so that it is the same on every PC and beside a running game. Seen from so far away nothing changes its shape when the camera
// moves: the stage is painted once, large, and only drawn from then on; the fighters are painted anew. What is painted comes from ReplayModels.cs (OpenSmash.Core).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using OpenSmash.Core.Arena;
using SkiaSharp;
namespace OpenSmash.Visuals;

/// <summary>a picture in all its sizes, each half of the one before, so that a small fighter does not flicker</summary>
sealed class ModelTexture
{
    public readonly List<(int W, int H, uint[] Points)> Sizes = []; public readonly bool SeenThrough;

    public static ModelTexture? Read(string file)
    {
        if (!File.Exists(file)) return null;
        // (as it is stored: decoded the usual way, what has no alpha is black, and a solid skin may have none)
        using var stored = SKCodec.Create(file); if (stored == null) return null;
        using var read = SKBitmap.Decode(stored, new SKImageInfo(stored.Info.Width, stored.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul)); return read == null ? null : new(read);
    }
    // (a little lighter than they are stored: the game's own lights are stronger than the one here)
    static readonly byte[] Lift = [.. Enumerable.Range(0, 256).Select(i => (byte)MathF.Round(255 * (1 - MathF.Pow(1 - i / 255f, 1.22f))))];
    public ModelTexture(SKBitmap from)
    {
        // (not premultiplied: a cut-out's edge keeps its colour)
        int w = from.Width, h = from.Height; var points = new uint[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { uint c = (uint)from.GetPixel(x, y); points[y * w + x] = c = c & 0xff000000 | (uint)Lift[c >> 16 & 255] << 16 | (uint)Lift[c >> 8 & 255] << 8 | Lift[c & 255]; SeenThrough |= c >> 24 < 250; }
        Sizes.Add((w, h, points));
        while (w > 1 || h > 1)
        {
            int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2); var next = new uint[nw * nh];
            for (int y = 0; y < nh; y++)
                for (int x = 0; x < nw; x++)
                {
                    int x1 = Math.Min(w - 1, x * 2 + 1), y1 = Math.Min(h - 1, y * 2 + 1); uint a = points[y * 2 * w + x * 2], b = points[y * 2 * w + x1], c = points[y1 * w + x * 2], d = points[y1 * w + x1], all = 0;
                    for (int s = 0; s < 32; s += 8) all |= (((a >> s) & 255) + ((b >> s) & 255) + ((c >> s) & 255) + ((d >> s) & 255) + 2) / 4 << s;
                    next[y * nw + x] = all;
                }
            (w, h, points) = (nw, nh, next); Sizes.Add((w, h, points));
        }
    }

    /// <summary>the colour at u, v between its four nearest points; once: nothing outside of the picture, else it goes on and on</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint At(uint[] points, int w, int h, float u, float v, bool once)
    {
        if (once) { if (u < 0 || v < 0 || u > 1 || v > 1) return 0; } else { u -= MathF.Floor(u); v -= MathF.Floor(v); }
        int fx = (int)(u * w * 256) - 128, fy = (int)(v * h * 256) - 128, x = fx >> 8, y = fy >> 8; uint tx = (uint)(fx & 255), ty = (uint)(fy & 255); int x1 = x + 1, y1 = y + 1;
        if (once) { x = Math.Clamp(x, 0, w - 1); y = Math.Clamp(y, 0, h - 1); x1 = Math.Clamp(x1, 0, w - 1); y1 = Math.Clamp(y1, 0, h - 1); }
        else { if (x < 0) x += w; else if (x >= w) x -= w; if (y < 0) y += h; else if (y >= h) y -= h; if (x1 >= w) x1 -= w; if (y1 >= h) y1 -= h; }
        return Mix(Mix(points[y * w + x], points[y * w + x1], tx), Mix(points[y1 * w + x], points[y1 * w + x1], tx), ty);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Mix(uint a, uint b, uint t)
    {
        uint n = 256 - t;
        return (((a & 0xff00ff) * n + (b & 0xff00ff) * t) >> 8 & 0xff00ff) | (((a >> 8 & 0xff00ff) * n + (b >> 8 & 0xff00ff) * t) & 0xff00ff00);
    }
}

/// <summary>a part of the stage as a picture, and again at half and at a quarter of that size: where its upper left corner lies in the game</summary>
sealed class ReplaySheet(float left, float top) : IDisposable
{
    public int Of; readonly List<(SKImage Picture, float Fine)> _sizes = [];
    /// <summary>fine: how many points make one of the game's units</summary>
    public void Add(uint[] ink, int w, int h, float fine)
    {
        for (int i = 0; i < 3; i++)
        {
            _sizes.Add((SKImage.FromPixelCopy(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), System.Runtime.InteropServices.MemoryMarshal.AsBytes(ink.AsSpan(0, w * h))), fine)); if (w < 4 || h < 4) return;
            int half = w / 2, low = h / 2, from = w; var next = new uint[half * low];
            Parallel.For(0, low, y => { for (int x = 0; x < half; x++) next[y * half + x] = ModelTexture.Mix(ModelTexture.Mix(ink[y * 2 * from + x * 2], ink[y * 2 * from + x * 2 + 1], 128), ModelTexture.Mix(ink[(y * 2 + 1) * from + x * 2], ink[(y * 2 + 1) * from + x * 2 + 1], 128), 128); });
            (ink, w, h, fine) = (next, half, low, fine / 2);
        }
    }
    /// <summary>drawn where (x, y) of the game, once the part has moved, lies at (left + x * k, top - y * k)</summary>
    public void Draw(SKCanvas to, Vector2 moved, float k, float x, float y, SKPaint? paint)
    {
        // (never made smaller than by half in one step: that is as smooth as it gets without looking at the whole picture in every frame)
        var (picture, fine) = _sizes[^1]; for (int i = _sizes.Count - 1; i >= 0 && _sizes[i].Fine < k; i--) (picture, fine) = _sizes[Math.Max(0, i - 1)];
        x += (left + moved.X) * k; y -= (top + moved.Y) * k; float by = k / fine; to.DrawImage(picture, new SKRect(x, y, x + picture.Width * by, y + picture.Height * by), new SKSamplingOptions(SKFilterMode.Linear), paint);
    }
    public void Dispose() { foreach (var (picture, _) in _sizes) picture.Dispose(); _sizes.Clear(); }
}

sealed class ReplayScene : IDisposable
{
    readonly ReplayModels _models; readonly ReplayPoses?[] _poses; readonly Dictionary<int, ReplayPoses> _otherPoses = []; readonly Dictionary<(string, int), ModelTexture?> _textures = [];
    readonly ReplayPainter _painter = new(); readonly HashSet<uint> _objects = []; readonly bool[] _fighters; readonly HashSet<int> _others = [];
    readonly int[][] _parts; readonly object _baking = new(); ReplaySheet?[] _sheets = []; string _still = ""; string? _wanted; bool _gone;
    static readonly ParallelOptions Hands = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 6) };

    /// <summary>reads the pictures too: not on the window's thread</summary>
    public ReplayScene(ReplayModels models, ReplayFile r)
    {
        _models = models; _fighters = new bool[models.Fighters.Length];
        _poses = [.. models.Fighters.Select((a, i) => a == null || i >= r.Players.Count ? null : new ReplayPoses(a, r, fr => fr.Main[i], fr => models.Throwers(fr, i)))];
        foreach (var (slot, a) in models.Others) _otherPoses[slot] = new(a, r, fr => fr.Others?.FirstOrDefault(o => o.Body.Slot == slot).Body, fr => models.Throwers(fr, -1));
        foreach (var m in models.Fighters.Concat(models.Others.Values).Concat(models.Objects.Values).Select(a => a?.Model).Append(models.Stage?.Model).OfType<ReplayModel>().Distinct())
            for (int i = 0; i < m.Textures; i++) _textures.TryAdd((m.Folder, i), null);
        var read = new System.Collections.Concurrent.ConcurrentDictionary<(string, int), ModelTexture?>();
        Parallel.ForEach(_textures.Keys, Hands, k => read[k] = ModelTexture.Read(Path.Combine(k.Item1, "tex" + k.Item2 + ".png")));
        foreach (var (k, t) in read) _textures[k] = t;
        _parts = models.Stage?.Parts() ?? []; if (_parts.Length == 0 || r.Frames.Count == 0) return;
        var at = models.Stage!.Places(r, r.Frames[0]); var still = Still(at); _still = Key(still);
        _sheets = [.. _parts.Select((p, i) => Bake(i == 0 ? still : p, i))];
    }

    // ---- the stage
    int[] Still(Vector2?[] at) => [.. _parts[0].Where(i => at[i] != null)];
    static string Key(int[] meshes) => string.Join(' ', meshes);
    /// <summary>while the stage changes into another form that is still being painted</summary>
    public bool Changing { get { lock (_baking) return _wanted != null; } }

    /// <summary>the stage's pictures in this frame, and how far each one has moved. They are the scene's own: to be drawn now, not kept</summary>
    public IEnumerable<(ReplaySheet Sheet, Vector2 Moved)> Stage(ReplayFile r, ReplayFrame fr)
    {
        if (_models.Stage == null) yield break;
        var at = _models.Stage.Places(r, fr); var still = Still(at); string key = Key(still);
        lock (_baking)
            if (key != _still && _wanted == null && !_gone)
            {
                _wanted = key;
                Task.Run(() =>
                {
                    var made = Bake(still, 0); ReplaySheet? was;
                    lock (_baking) { if (_gone) was = made; else (was, _sheets[0], _still) = (_sheets[0], made, key); _wanted = null; }
                    if (was != null) Avalonia.Threading.Dispatcher.UIThread.Post(was.Dispose);   // (it may be drawn at this moment)
                });
            }
        ReplaySheet?[] now; lock (_baking) now = [.. _sheets];
        foreach (var sheet in now) if (sheet != null && (sheet.Of == 0 ? Vector2.Zero : at[_parts[sheet.Of][0]]) is { } moved) yield return (sheet, moved);
    }

    // (far enough out that the blast zones are inside; as fine as a large window needs it, but no larger than a graphics card takes)
    const float Wide = 280, High = 200, Finest = 12, Most = 3600;
    ReplaySheet? Bake(int[] meshes, int of)
    {
        var stage = _models.Stage!.Model; if (meshes.Length == 0) return null; var painter = new ReplayPainter();
        foreach (int i in meshes) { var p = painter.Next(stage.Meshes[i], _textures.GetValueOrDefault((stage.Folder, stage.Meshes[i].Texture))); p.Place = Matrix4x4.Identity; p.OneSide = !p.Of.BothSides; }
        // (measured first, then painted)
        painter.Turn(1, 0, 0); var (l, t, rr, b) = painter.Reach(); (l, t, rr, b) = (Math.Max(l, -Wide), Math.Max(t, -High), Math.Min(rr, Wide), Math.Min(b, High)); if (!(rr > l && b > t)) return null;
        float fine = Math.Min(Finest, Most / Math.Max(rr - l, b - t)); int w = (int)Math.Ceiling((rr - l) * fine) + 2, h = (int)Math.Ceiling((b - t) * fine) + 2; var ink = new uint[w * h];
        painter.Turn(fine, 1 - l * fine, 1 - t * fine); painter.Fill(ink, w, h);
        var sheet = new ReplaySheet(l - 1 / fine, -t + 1 / fine) { Of = of }; sheet.Add(ink, w, h, fine); return sheet;
    }

    public void Dispose() { lock (_baking) { _gone = true; foreach (var s in _sheets) s?.Dispose(); _sheets = []; } }

    // ---- the fighters and items

    public bool StageShown => _models.Stage != null;
    /// <summary>whether a model stood there in the frame that was painted last; without one (a motion the game has no animation for) the plain figure is drawn</summary>
    public bool Shown(int player) => player < _fighters.Length && _fighters[player];
    public bool OtherShown(int slot) => _others.Contains(slot);
    public bool ObjectShown(uint id) => _objects.Contains(id);
    /// <summary>what a kind of projectile is called, "" when nobody knows</summary>
    public string Called(ReplayObject o) => _models.Called.GetValueOrDefault((o.Category, o.Kind), "");

    bool Stand(ReplayActor actor, ReplayPoses? poses, ReplayFrame fr, ReplayBody b)
    {
        var skin = new Matrix4x4[actor.Model.Parent.Length]; if (poses?.Pose(fr.At, fr.Part, skin, out float facing, out float swing) != true) return false; var (motion, frame) = poses.Shown(fr.At);
        _stands[b.Slot] = (actor, skin, Matrix4x4.CreateRotationY(-swing), facing, Matrix4x4.CreateTranslation(b.X, b.Y, 0));
        return Stand(actor, actor.Motion(motion), frame, skin, Matrix4x4.CreateRotationY(-swing), facing, actor.Scale, Matrix4x4.CreateTranslation(b.X, b.Y, 0));
    }
    // The three Links' bows while they are not drawn: on the back, which the recording does not say (it has a place for them, but not
    // how they are turned). Drawn, they have another motion or a later frame of this one, and their place is in the hand.
    static readonly int[] Bows = [30, 194, 423]; static readonly ulong BowRests = ReplayNames.Hash40("n_start") & 0xffffffffff;
    readonly Dictionary<int, (ReplayActor Actor, Matrix4x4[] Skin, Matrix4x4 Swung, float Facing, Matrix4x4 To)> _stands = [];
    internal static bool OnTheBack(ReplayObject o) => o.Category == 1 && Bows.Contains(o.Kind) && (o.Motion & 0xffffffffff) == BowRests && o.MotionFrame <= 0;
    // (the arrow on its way from the quiver to the string: the game does not show it there, and it would lie level in the air)
    static readonly int[] Arrows = [31, 195, 424]; static readonly ulong ArrowHeld = ReplayNames.Hash40("haved") & 0xffffffffff;
    internal static bool OnItsWay(ReplayObject o) => o.Category == 1 && Arrows.Contains(o.Kind) && (o.Motion & 0xffffffffff) == ArrowHeld && o.MotionFrame < 11;
    bool Hang(ReplayActor bow, ReplayObject o)
    {
        if (!_stands.TryGetValue(o.Owner, out var by)) return false;
        var skin = new Matrix4x4[bow.Model.Parent.Length]; var motion = bow.Motion(o.Motion); bow.Pose(motion, o.MotionFrame, skin); if (by.Actor.Hung("BowB", by.Skin, bow, "Have", skin) is not { } to) return false;
        for (int i = 0; i < skin.Length; i++) skin[i] *= to; return Stand(bow, motion, o.MotionFrame, skin, by.Swung, by.Facing, by.Actor.Scale, by.To);
    }
    bool Stand(ReplayActor actor, ReplayObject o)
    {
        var skin = new Matrix4x4[actor.Model.Parent.Length]; var motion = actor.Motion(o.Motion); actor.Pose(motion, o.MotionFrame, skin);
        // (a drawn bow is always recorded as facing right: it faces as its archer does)
        float faces = o.Category == 1 && Bows.Contains(o.Kind) && _stands.TryGetValue(o.Owner, out var by) ? by.Facing : o.Facing < 0 ? -1 : 1;
        return Stand(actor, motion, o.MotionFrame, skin, Matrix4x4.Identity, faces, actor.Scale * (o.Scale > 0 ? o.Scale : 1), Matrix4x4.CreateRotationZ(o.Turn * MathF.PI / 180) * Matrix4x4.CreateTranslation(o.X, o.Y, 0));
    }
    bool Stand(ReplayActor actor, ReplayMotion? motion, float frame, Matrix4x4[] skin, Matrix4x4 swung, float lr, float k, Matrix4x4 to)
    {
        // (seen from the side: a model's front, +z, is where it faces)
        bool any = false; var place = swung * new Matrix4x4(0, 0, -k * lr, 0, 0, k, 0, 0, k * lr, 0, 0, 0, 0, 0, 0, 1) * to;
        foreach (var mesh in actor.Model.Meshes)
        {
            if (!ReplayActor.Shows(actor.Model, mesh, motion, frame)) continue; any = true;
            var p = _painter.Next(mesh, _textures.GetValueOrDefault((actor.Model.Folder, mesh.Texture))); p.OneSide = mesh.Look == ModelLook.Unknown || !mesh.BothSides; p.Skin = skin; p.Place = place;
            if (mesh.Eye && motion != null && motion.Eyes.TryGetValue(mesh.Material, out var eye) && eye.Length > 0) { var e = ReplayMotion.At(eye, frame); p.Eye = new(Math.Abs(e.X) < 1e-3f ? 1 : e.X, Math.Abs(e.Y) < 1e-3f ? 1 : e.Y, e.Z, e.W); }
        }
        return any;
    }

    /// <summary>one frame's fighters and items, as large as they are: (x, y) of the game lies at (left + x * k, top - y * k) of a
    /// picture of w * h points, and what is returned is the part of it that is in to (premultiplied BGRA, seen through where nothing is)</summary>
    public (int X, int Y, int W, int H) Paint(ReplayFile r, ReplayFrame fr, ref uint[] to, int w, int h, float k, float left, float top)
    {
        _painter.Clear(); _objects.Clear(); _others.Clear(); _stands.Clear(); Array.Clear(_fighters);
        for (int i = 0; i < _fighters.Length && i < fr.Main.Length; i++)
            if (_models.Fighters[i] is { } a && fr.Main[i] is { Out: false } b) _fighters[i] = Stand(a, _poses[i], fr, b);
        if (fr.Others != null)
            foreach (var (_, b) in fr.Others) if (!b.Out && _models.Others.GetValueOrDefault(b.Slot) is { } a && Stand(a, _otherPoses.GetValueOrDefault(b.Slot), fr, b)) _others.Add(b.Slot);
        foreach (var o in fr.Objects)
            if (_models.Objects.GetValueOrDefault((o.Category, o.Kind)) is { } a && (OnItsWay(o) || (OnTheBack(o) ? Hang(a, o) || true : Stand(a, o)))) _objects.Add(o.Id);   // (one that cannot be hung up is not drawn)
        _painter.Turn(k, left, top); var (l, t, rr, under) = _painter.Reach(); if (!(rr > 0 && under > 0 && l < w && t < h)) return default;
        int x = Math.Max(0, (int)l), y = Math.Max(0, (int)t), wide = Math.Min(w, (int)rr + 1) - x, high = Math.Min(h, (int)under + 1) - y; if (wide <= 0 || high <= 0) return default;
        if (to.Length < wide * high) to = new uint[Math.Max(wide * high, Math.Min(w * h, wide * high * 3 / 2))];
        _painter.Move(-x, -y); _painter.Fill(to, wide, high); return (x, y, wide, high);
    }
}

// One picture's meshes, from their corners to its points.
sealed class ReplayPainter
{
    public struct Corner { public float X, Y, Z, U, V, Light, Back; }
    // (one mesh as it stands in this frame)
    public sealed class Piece { public ModelMesh Of = null!; public ModelTexture? Texture; public Corner[] Corners = []; public Matrix4x4[]? Skin; public Matrix4x4 Place; public Vector4 Eye; public ModelLook Look; public bool OneSide; public float Depth; public (float L, float T, float R, float B) Reach; }

    readonly List<Piece> _pieces = [], _spare = [];
    static readonly Vector3 Sun = Vector3.Normalize(new(.35f, .6f, .75f)), Sky = Vector3.Normalize(new(-.5f, -.2f, .6f));
    static readonly ParallelOptions Hands = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 6) };

    public void Clear() { _spare.AddRange(_pieces); _pieces.Clear(); }
    public Piece Next(ModelMesh mesh, ModelTexture? texture)
    {
        Piece p; if (_spare.Count > 0) { p = _spare[^1]; _spare.RemoveAt(_spare.Count - 1); } else p = new();
        (p.Of, p.Texture, p.Skin, p.Eye, p.OneSide) = (mesh, texture, null, new(1, 1, 0, 0), false);
        // (what an older list says nothing about: as its picture is)
        p.Look = mesh.Layer ? ModelLook.Blend : mesh.Look != ModelLook.Unknown ? mesh.Look : texture?.SeenThrough == true ? ModelLook.Unknown : ModelLook.Solid;
        if (p.Corners.Length < mesh.Points.Length) p.Corners = new Corner[mesh.Points.Length]; _pieces.Add(p); return p;
    }

    /// <summary>every corner to its place; what is seen through comes after the rest, from the back to the front</summary>
    public void Turn(float k, float left, float top)
    {
        Parallel.ForEach(_pieces, Hands, p => Turn(p, k, left, top));
        var order = _pieces.OrderBy(p => p.Of.Layer ? 1 : p.Look == ModelLook.Blend ? 2 : 0).ThenBy(p => p.Look == ModelLook.Blend && !p.Of.Layer ? p.Depth : 0).ToArray(); _pieces.Clear(); _pieces.AddRange(order);
    }
    public (float L, float T, float R, float B) Reach() => _pieces.Count == 0 ? default : (_pieces.Min(p => p.Reach.L), _pieces.Min(p => p.Reach.T), _pieces.Max(p => p.Reach.R), _pieces.Max(p => p.Reach.B));
    public void Move(float x, float y) => Parallel.ForEach(_pieces, Hands, p => { for (int i = 0; i < p.Of.Points.Length; i++) { ref var c = ref p.Corners[i]; c.X += x; c.Y += y; } });

    // Every corner to its place in the picture, and the light on it. What lies behind the fighters is a little higher, what lies
    // before them lower, as from a camera above the stage; at the fighters' own depth nothing moves, so the hitboxes still fit.
    const float Lean = .16f;
    // (from the sun, from the sky on the other side, and round the outline, which the game lights so that a fighter stands out)
    static float Lit(float sun, float sky, float facing) { float rim = 1 - Math.Min(1, facing); return Math.Min(1, .54f + .5f * Math.Max(0, sun) + .16f * Math.Max(0, sky) + .2f * rim * rim * rim); }
    static void Turn(Piece p, float k, float left, float top)
    {
        var mesh = p.Of; var to = p.Corners; bool bones = p.Skin != null; float l = float.MaxValue, t = float.MaxValue, r = float.MinValue, b = float.MinValue, deep = 0;
        for (int i = 0; i < mesh.Points.Length; i++)
        {
            Vector4 at = new(mesh.Points[i], 1), way = new(mesh.Normals[i], 0);
            if (bones)
            {
                Vector4 a = default, n = default;
                for (int j = i * 4; j < i * 4 + 4; j++)
                {
                    float weight = mesh.Weights[j]; if (weight <= 0) continue; ref var m = ref p.Skin![mesh.Bones[j]];
                    a += weight * Vector4.Transform(at, m); n += weight * Vector4.Transform(way, m);
                }
                (at, way) = (a, n); at.W = 1; way.W = 0;
            }
            at = Vector4.Transform(at, p.Place); way = Vector4.Transform(way, p.Place);
            var normal = new Vector3(way.X, way.Y, way.Z); float far = normal.Length(); if (far > 0) normal /= far;
            float sun = Vector3.Dot(normal, Sun), sky = Vector3.Dot(normal, Sky);
            to[i] = new() { X = left + at.X * k, Y = top - (at.Y - Lean * at.Z) * k, Z = at.Z, U = mesh.Uv[i].X * p.Eye.X + p.Eye.Z, V = mesh.Uv[i].Y * p.Eye.Y + p.Eye.W,
Light = Lit(sun, sky, Math.Abs(normal.Z)), Back = Lit(-sun, -sky, Math.Abs(normal.Z)) };
            float x = to[i].X, y = to[i].Y; if (x < l) l = x; if (x > r) r = x; if (y < t) t = y; if (y > b) b = y; deep += at.Z;
        }
        p.Reach = (l, t, r, b); p.Depth = mesh.Points.Length > 0 ? deep / mesh.Points.Length : 0;
    }

    // ---- the triangles, in strips of 32 rows that fit a core's own memory
    const int Rows = 32, Block = 64;
    (int Piece, int At)[] _order = []; int[] _starts = [];
    sealed class Strip { public bool[] Used = []; public Vector128<float>[] Deep = []; public Vector128<uint>[] Ink = []; }
    readonly System.Collections.Concurrent.ConcurrentBag<Strip> _strips = [];

    public void Fill(uint[] to, int w, int h)
    {
        int strips = (h + Rows - 1) / Rows; if (_starts.Length < strips + 1) _starts = new int[strips + 1]; Array.Clear(_starts);
        // (counted, then written down: every strip's triangles in their order)
        for (int pass = 0; pass < 2; pass++)
        {
            for (int p = 0; p < _pieces.Count; p++)
            {
                var c = _pieces[p].Corners; var index = _pieces[p].Of.Index;
                for (int i = 0; i + 2 < index.Length; i += 3)
                {
                    ref Corner a = ref c[index[i]], b = ref c[index[i + 1]], d = ref c[index[i + 2]];
                    float low = Math.Min(a.Y, Math.Min(b.Y, d.Y)), high = Math.Max(a.Y, Math.Max(b.Y, d.Y));
                    if (!(high > 0 && low < h) || Math.Max(a.X, Math.Max(b.X, d.X)) <= 0 || Math.Min(a.X, Math.Min(b.X, d.X)) >= w) continue;
                    for (int s = Math.Max(0, (int)low / Rows), last = Math.Min(strips - 1, (int)high / Rows); s <= last; s++) if (pass == 0) _starts[s + 1]++; else _order[_starts[s]++] = (p, i);
                }
            }
            if (pass == 0) { for (int s = 0; s < strips; s++) _starts[s + 1] += _starts[s]; if (_order.Length < _starts[strips]) _order = new (int, int)[_starts[strips] * 5 / 4]; }
        }
        // (writing moved each start to the next one's)
        Parallel.For(0, strips, Hands, s =>
        {
            if (!_strips.TryTake(out var strip)) strip = new();
            int size = w * Rows, y0 = s * Rows, y1 = Math.Min(h, y0 + Rows), from = s == 0 ? 0 : _starts[s - 1], end = _starts[s];
            if (from == end) { Array.Clear(to, y0 * w, (y1 - y0) * w); _strips.Add(strip); return; }
            if (strip.Deep.Length < size) (strip.Deep, strip.Ink) = (new Vector128<float>[size], new Vector128<uint>[size]);
            // (only where there is something in it: two fighters at both ends of the stage have nothing between them)
            int blocks = (w + Block - 1) / Block; if (strip.Used.Length < blocks) strip.Used = new bool[blocks]; Array.Clear(strip.Used);
            for (int i = from; i < end; i++)
            {
                var (p, at) = _order[i]; var index = _pieces[p].Of.Index; var c = _pieces[p].Corners; float a = c[index[at]].X, b = c[index[at + 1]].X, d = c[index[at + 2]].X;
                for (int n = (int)Math.Max(0, Math.Min(a, Math.Min(b, d))) / Block, last = (int)Math.Min(w - 1, Math.Max(a, Math.Max(b, d))) / Block; n <= last; n++) strip.Used[n] = true;
            }
            for (int n = 0; n < blocks; n++)
                if (strip.Used[n]) for (int y = 0; y < y1 - y0; y++) { int x = n * Block, wide = Math.Min(Block, w - x); Array.Fill(strip.Deep, Vector128.Create(float.MinValue), y * w + x, wide); Array.Clear(strip.Ink, y * w + x, wide); }
            for (int i = from; i < end; i++) { var (p, at) = _order[i]; Triangle(_pieces[p], at, strip, w, y0, y1); }
            for (int y = y0; y < y1; y++)
                for (int n = 0; n < blocks; n++)
                {
                    int x0 = n * Block, x1 = Math.Min(w, x0 + Block); if (!strip.Used[n]) { Array.Clear(to, y * w + x0, x1 - x0); continue; }
                    for (int x = x0; x < x1; x++)
                    {
                        var ink = strip.Ink[(y - y0) * w + x]; uint one = ink.ToScalar();
                        if (Vector128.EqualsAll(ink, Vector128.Create(one))) { to[y * w + x] = one; continue; }
                        // (the samples are premultiplied, and so is what lies between them)
                        var even = ink & Vector128.Create(0xff00ffu); var odd = Vector128.ShiftRightLogical(ink, 8) & Vector128.Create(0xff00ffu);
                        uint a = Vector128.Sum(even) + 0x20002, b = Vector128.Sum(odd) + 0x20002; to[y * w + x] = (a >> 2 & 0xff00ff) | (b << 6 & 0xff00ff00);
                    }
                }
            _strips.Add(strip);
        });
    }

    // (where in a point its four samples lie)
    static readonly Vector128<float> SampleX = Vector128.Create(-.125f, .375f, -.375f, .125f), SampleY = Vector128.Create(-.375f, -.125f, .125f, .375f);

    const float Behind = .4f;
    static void Triangle(Piece p, int at, Strip strip, int w, int y0, int y1)
    {
        var index = p.Of.Index; Corner a = p.Corners[index[at]], b = p.Corners[index[at + 1]], c = p.Corners[index[at + 2]];
        float area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X); if (!(Math.Abs(area) > 1e-6f)) return;   // (also what is no number)
        bool back = area > 0; bool layer = p.Of.Layer; if (back && (layer || p.OneSide && p.Look == ModelLook.Blend)) return;
        // (the game leaves back sides out; here they stay, a little further back: they close a gap in a head of hair, and no longer shine through the cloth they line)
        if (back && p.OneSide) (a.Z, b.Z, c.Z) = (a.Z - Behind, b.Z - Behind, c.Z - Behind);
        int top = Math.Max(y0, (int)MathF.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)))), bottom = Math.Min(y1 - 1, (int)MathF.Floor(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
        int left = Math.Max(0, (int)MathF.Floor(Math.Min(a.X, Math.Min(b.X, c.X)))), right = Math.Min(w - 1, (int)MathF.Floor(Math.Max(a.X, Math.Max(b.X, c.X)))); if (top > bottom || left > right) return;
        // how much of b and of c there is in a point, and how that changes from one to the next
        float over = 1 / area, bx = (c.Y - a.Y) * over, by = -(c.X - a.X) * over, cx = -(b.Y - a.Y) * over, cy = (b.X - a.X) * over;
        float zb = b.Z - a.Z, zc = c.Z - a.Z, ub = b.U - a.U, uc = c.U - a.U, vb = b.V - a.V, vc = c.V - a.V, la = back ? a.Back : a.Light, lb = (back ? b.Back : b.Light) - la, lc = (back ? c.Back : c.Light) - la;
        uint[]? points = null; int tw = 0, th = 0; bool through = false, deepens = p.Look != ModelLook.Blend || layer;
        if (p.Texture is { } picture)
        {
            var full = picture.Sizes[0]; float ux = (ub * bx + uc * cx) * full.W, uy = (ub * by + uc * cy) * full.W, vx = (vb * bx + vc * cx) * full.H, vy = (vb * by + vc * cy) * full.H, most = Math.Max(ux * ux + vx * vx, uy * uy + vy * vy);
            int size = most > 1 && float.IsFinite(most) ? Math.Min(picture.Sizes.Count - 1, (int)(.5f * MathF.Log2(most) + .35f)) : 0; (tw, th, points) = picture.Sizes[size]; through = p.Look != ModelLook.Solid;
        }
        var bs = SampleX * bx + SampleY * by; var cs = SampleX * cx + SampleY * cy; var zs = bs * zb + cs * zc; var one = Vector128<float>.One; var none = Vector128<float>.Zero; 
        // (a see-through piece often lies right on the solid one it belongs to, as the fur on Donkey Kong's back does: it counts as a little nearer)
        float nearer = p.Look == ModelLook.Blend && !layer ? .03f : 0;
        // (each edge's own reach, for where a row begins and ends)
        float bPad = .375f * (Math.Abs(bx) + Math.Abs(by)), cPad = .375f * (Math.Abs(cx) + Math.Abs(cy)), sx = bx + cx, sPad = bPad + cPad;
        for (int y = top; y <= bottom; y++)
        {
            float py = y + .5f - a.Y, b0 = by * py - bx * (a.X - .5f), c0 = cy * py - cx * (a.X - .5f), from = left, to = right;
            void Edge(float start, float step) { if (step > 1e-12f) from = Math.Max(from, -start / step); else if (step < -1e-12f) to = Math.Min(to, -start / step); else if (start < 0) to = -1; }
            Edge(b0 + bPad, bx); Edge(c0 + cPad, cx); Edge(1 - b0 - c0 + sPad, -sx);
            int x = (int)from, end = Math.Min(right, (int)to); if (x < left) x = left;
            int row = (y - y0) * w; ref var deep = ref strip.Deep[row]; ref var inks = ref strip.Ink[row];
            for (; x <= end; x++)
            {
                float pb = b0 + bx * x, pc = c0 + cx * x; var vb4 = Vector128.Create(pb) + bs; var vc4 = Vector128.Create(pc) + cs;
                var inside = Vector128.GreaterThanOrEqual(vb4, none) & Vector128.GreaterThanOrEqual(vc4, none) & Vector128.LessThanOrEqual(vb4 + vc4, one); if (inside == none) continue;
                float z = a.Z + pb * zb + pc * zc + nearer; var z4 = Vector128.Create(z) + zs; ref var was = ref Unsafe.Add(ref deep, x);
                inside &= Vector128.GreaterThan(z4, was); if (inside.AsUInt32() == Vector128<uint>.Zero) continue;
                uint colour = points == null ? 0xffb0b0b0 : ModelTexture.At(points, tw, th, a.U + pb * ub + pc * uc, a.V + pb * vb + pc * vc, layer);
                uint alpha = colour >> 24; if (through || layer) { if (alpha < 8) continue; } else alpha = 255; if (p.Look == ModelLook.Cut) { if (alpha < 128) continue; alpha = 255; }
                uint light = (uint)Math.Clamp((la + pb * lb + pc * lc) * 256, 0, 256);
                if (alpha < 250)
                {
                    uint seen = light * (alpha + (alpha >> 7)) >> 8, left4 = 256 - (alpha + (alpha >> 7)); uint add = Dim(colour, seen) & 0xffffff | alpha << 24; ref var under = ref Unsafe.Add(ref inks, x);
                    var even = (under & Vector128.Create(0xff00ffu)) * Vector128.Create(left4); var odd = (Vector128.ShiftRightLogical(under, 8) & Vector128.Create(0xff00ffu)) * Vector128.Create(left4);
                    var mixed = (Vector128.ShiftRightLogical(even, 8) & Vector128.Create(0xff00ffu) | odd & Vector128.Create(0xff00ff00u)) + Vector128.Create(add);
                    under = Vector128.ConditionalSelect(inside.AsUInt32(), mixed, under); if (deepens && alpha >= 128) was = Vector128.ConditionalSelect(inside, z4, was); continue;
                }
                was = Vector128.ConditionalSelect(inside, z4, was); ref var ink = ref Unsafe.Add(ref inks, x); ink = Vector128.ConditionalSelect(inside.AsUInt32(), Vector128.Create(Dim(colour, light) | 0xff000000), ink);
            }
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Dim(uint c, uint light) => ((c & 0xff00ff) * light >> 8 & 0xff00ff) | ((c & 0xff00) * light >> 8 & 0xff00);
}
