// The marks and the pictures of the Play page: every mark is a list of outlines in a 48 x 48 box, so that it can be drawn at
// any size, turned with the tile it lies on, and grown over the whole page when a menu opens. The pictures are drawn from
// the marks; none of the game's own art is used.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    /// <summary>a move, turn and even scale: from a mark's box to the page, or from one page to another</summary>
    readonly record struct Turn(float A, float B, float X, float Y)
    {
        public PointF At(float x, float y) => new(A * x - B * y + X, B * x + A * y + Y);
        public float Scale => MathF.Sqrt(A * A + B * B);
        /// <summary>the one that puts p on q and p2 on q2</summary>
        public static Turn Between((float X, float Y) p, (float X, float Y) p2, PointF q, PointF q2)
        {
            float px = p2.X - p.X, py = p2.Y - p.Y, qx = q2.X - q.X, qy = q2.Y - q.Y, d = px * px + py * py, a = (qx * px + qy * py) / d, b = (qy * px - qx * py) / d;
            return new(a, b, q.X - a * p.X + b * p.Y, q.Y - b * p.X - a * p.Y);
        }
        /// <summary>this one first, then the other</summary>
        public Turn Then(Turn o) { var at = o.At(X, Y); return new(o.A * A - o.B * B, o.B * A + o.A * B, at.X, at.Y); }
        public Turn Back { get { float d = A * A + B * B, a = A / d, b = -B / d; return new(a, b, -a * X + b * Y, -b * X - a * Y); } }
        public Matrix Matrix => new(A, B, -B, A, X, Y);
    }

    // (96 steps: a disc as high as a 4K window is still round, a third of a pixel off; with 48 its corners were seen)
    static (float X, float Y)[] ArcLine(float cx, float cy, float r, float from, float sweep, int steps = 96) =>
        Enumerable.Range(0, steps + 1).Select(i => { float a = (from + sweep * i / steps) * MathF.PI / 180; return (cx + r * MathF.Cos(a), cy + r * MathF.Sin(a)); }).ToArray();
    static (float X, float Y)[] ArcBand(float cx, float cy, float r, float w, float from, float sweep) => [.. ArcLine(cx, cy, r + w / 2, from, sweep), .. ArcLine(cx, cy, r - w / 2, from + sweep, -sweep)];

    // A mark's parts; the outlines of one part are filled together, one inside another being a hole.
    static readonly Dictionary<string, (float X, float Y)[][][]> Marks = [];
    static (float X, float Y)[][][] Mark(string kind)
    {
        if (Marks.TryGetValue(kind, out var known)) return known;
        (float X, float Y)[] P(params (float X, float Y)[] at) => at;
        (float X, float Y)[] Box(float l, float t, float w, float h) => [(l, t), (l + w, t), (l + w, t + h), (l, t + h)];
        (float X, float Y)[] Dot(float x, float y, float r) => ArcLine(x, y, r, 0, 352);
        (float X, float Y)[][] Person(float cx, float cy, float k) => [Dot(cx, cy, 7 * k), [.. ArcLine(cx, cy + 20.5f * k, 12 * k, 180, 180), (cx + 12 * k, cy + 25 * k), (cx - 12 * k, cy + 25 * k)]];
        // (OpenSmash's own emblem, without its cross: drawn from a 700 x 700 outline)
        (float X, float Y)[] E(params (float X, float Y)[] at) => at.Select(p => ((p.X - 20) * .0672f + 2, (p.Y - 65) * .0672f + 5)).ToArray();
        // (a curve through a corner of it, fine enough to stay round at the mark's largest)
        (float X, float Y)[] Bend(float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3) => Enumerable.Range(0, 25).Select(i =>
        {
            float t = i / 24f, u = 1 - t, a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
            return (a * x0 + b * x1 + c * x2 + d * x3, a * y0 + b * y1 + c * y2 + d * y3);
        }).ToArray();
        (float X, float Y)[][][] parts = kind switch
        {
            "vanilla" => [[E([(207, 326), (92, 331), .. Bend(124, 172, 131, 133, 155, 97, 200, 78)]), E([(275, 70), (672, 70), (622, 306), (458, 313), (484, 190), .. Bend(300, 190, 286, 190, 280, 204, 270, 222)]),
                E((75, 404), (210, 413), (217, 628), (28, 628)), E([(266, 509), .. Bend(398, 509, 413, 509, 417, 502, 419, 492), (431, 431), (594, 443), .. Bend(574, 536, 562, 594, 518, 628, 450, 628), (264, 628)])]],
            "mods" => [[[(3, 15), (14, 15), .. ArcLine(19.5f, 10, 6.5f, 129.7f, 280.6f), (36, 15), (36, 26), .. ArcLine(41, 31.5f, 6.5f, 230.3f, 259.4f), (36, 47), (25, 47), .. ArcLine(19.5f, 42, 6.5f, 50.3f, -280.6f), (3, 47)]]],
            "mods:page" => [[[(3, 15), (14, 15), .. ArcLine(19.5f, 10, 6.5f, 129.7f, 280.6f), (36, 15), (36, 47), (25, 47), .. ArcLine(19.5f, 42, 6.5f, 50.3f, -280.6f), (3, 47)]]],   // (the piece without the knob that would lie under the tiles: ModsMenu.cs)
            "hdr:page" => [[HdrBolt()]],   // (PlayHdr.cs)
            "hdr" => [[P((30, 0), (7, 27), (20.5f, 27), (15, 48), (41, 18.5f), (27.5f, 18.5f))]],
            "arena" => [[Trophy(), TrophyHandle(1), TrophyHandle(-1)]],   // (PlayRanked.cs)
            "folder" => [[P((3, 7), (19, 7), (23, 12), (45, 12), (45, 17), (3, 17)), P((3, 20), (45, 20), (45, 42), (3, 42))]],
            "send" => [[P((3, 22), (46, 3), (18, 28)), P((21, 30), (46, 5), (36, 43)), P((15, 29), (24, 36), (15, 45))]],
            "play" => [[P((10, 3), (45, 24), (10, 45))]],
            "room" => [Person(13.5f, 17, .95f), Person(35, 17, .95f), [P((24.2f, 0), (25.6f, 5), (30, 3), (27.6f, 7), (32, 9), (27, 10), (24.2f, 15), (21.6f, 10), (16.6f, 9), (21, 7), (18.6f, 3), (23, 5))]],
            "host" => [[P((24, 2), (47, 22), (41, 22), (41, 46), (30, 46), (30, 30), (18, 30), (18, 46), (7, 46), (7, 22), (1, 22))]],
            "paste" => [[P((8, 7), (16, 7), (16, 13), (32, 13), (32, 7), (40, 7), (40, 46), (8, 46)), P((14, 20), (34, 20), (34, 24), (14, 24)), P((14, 28), (34, 28), (34, 32), (14, 32)), P((14, 36), (27, 36), (27, 40), (14, 40))], [P((19, 2), (29, 2), (29, 10), (19, 10))]],
            "join" => [[P((21, 4), (44, 4), (44, 44), (21, 44), (21, 35), (27, 35), (27, 38), (38, 38), (38, 10), (27, 10), (27, 13), (21, 13)), P((2, 20), (17, 20), (17, 11), (32, 24), (17, 37), (17, 28), (2, 28))]],
            "pad" => [[[(13, 11), (19, 11), (21, 14), (27, 14), (29, 11), (35, 11), .. ArcLine(37, 20, 9, -90, 80), (48, 33), .. ArcLine(43, 34.5f, 4.6f, -10, 130), (34, 32), (14, 32), .. ArcLine(5, 34.5f, 4.6f, 60, 130), (2, 20), .. ArcLine(11, 20, 9, 190, 80)],
                P((11, 17), (14.6f, 17), (14.6f, 20.2f), (17.8f, 20.2f), (17.8f, 23.8f), (14.6f, 23.8f), (14.6f, 27), (11, 27), (11, 23.8f), (7.8f, 23.8f), (7.8f, 20.2f), (11, 20.2f)), Dot(35, 18, 2.2f), Dot(35, 26, 2.2f), Dot(31, 22, 2.2f), Dot(39, 22, 2.2f)]],
            "list" => [[.. new[] { 6, 19.5f, 33 }.SelectMany(y => new[] { Box(4, y, 9, 9), Box(17, y, 27, 9) })]],
            "presets" => [[P((24, 2), (46, 13.5f), (24, 25), (2, 13.5f))], [P((8.6f, 20.4f), (24, 28.4f), (39.4f, 20.4f), (46, 23.8f), (24, 35.3f), (2, 23.8f))], [P((8.6f, 30.8f), (24, 38.8f), (39.4f, 30.8f), (46, 34.2f), (24, 45.7f), (2, 34.2f))]],   // (a stack)
            "plus" => [[P((18, 4), (30, 4), (30, 18), (44, 18), (44, 30), (30, 30), (30, 44), (18, 44), (18, 30), (4, 30), (4, 18), (18, 18))]],
            "board" => [[Box(3, 27, 12, 18), Box(18, 6, 12, 39), Box(33, 17, 12, 28)]],
            "get" => [[P((19, 3), (29, 3), (29, 18), (38, 18), (24, 34), (10, 18), (19, 18)), P((4, 30), (10, 30), (10, 39), (38, 39), (38, 30), (44, 30), (44, 45), (4, 45))]],
            "bin" => [[Box(18, 2, 12, 4), Box(7, 8, 34, 5), P((10, 16), (38, 16), (35, 46), (13, 46)), Box(18, 21, 3.4f, 20), Box(26.6f, 21, 3.4f, 20)]],
            "cancel" => [[P((9, 3), (24, 18), (39, 3), (45, 9), (30, 24), (45, 39), (39, 45), (24, 30), (9, 45), (3, 39), (18, 24), (3, 9))]],
            "skip" => [[P((3, 7), (21, 24), (3, 41)), P((21, 7), (39, 24), (21, 41)), Box(40, 7, 5, 34)]],
            "pause" => [[Box(8, 4, 12, 40), Box(28, 4, 12, 40)]],
            "replays" => [[[.. ArcBand(24, 25, 18.5f, 5, -35, 292)]], [P((29, 12), (46, 6), (43, 24))], [P((18.5f, 16), (33, 25), (18.5f, 34))]],   // (an arrow back round a play sign)
            "hitbox" => [[Dot(24, 24, 22), Dot(24, 24, 15.5f)], [Dot(24, 24, 8.5f)]],
            "wind:before" => [[P((24, 8), (2, 24), (24, 40)), P((46, 8), (24, 24), (46, 40))]], "wind:after" => [[P((2, 8), (24, 24), (2, 40)), P((24, 8), (46, 24), (24, 40))]],
            "step:before" => [[P((35, 8), (13, 24), (35, 40))]], "step:after" => [[P((13, 8), (35, 24), (13, 40))]],
            "ko:before" => [[P((44, 5), (16, 24), (44, 43)), Box(5, 5, 7, 38)]], "ko:after" => [[P((4, 5), (32, 24), (4, 43)), Box(36, 5, 7, 38)]],
            "retry" => [[[.. ArcBand(24, 25, 16, 6.5f, -30, 280)]], [P((28, 14), (47, 5), (46, 24))]],
            "screen" => [[Box(2, 5, 44, 30), Box(6, 9, 36, 22)], [Box(19, 35, 10, 5), Box(11, 40, 26, 5)]],
            "person" => Person(24, 14, 1.45f) is var one ? [one] : [],
            "news" => [[P((3.4f, 8.5f), (44.6f, 8.5f), (24, 25.6f)), P((1, 10.4f), (17, 23.7f), (1, 37.6f)), P((47, 10.4f), (31, 23.7f), (47, 37.6f)), P((19.2f, 25.6f), (24, 29.6f), (28.8f, 25.6f), (44.8f, 39.5f), (3.2f, 39.5f))]],   // (an envelope)
            "gear" => [[[.. Enumerable.Range(0, 8).SelectMany(i => new[] { (-15f, 16.2f), (-9.5f, 22.5f), (9.5f, 22.5f), (15f, 16.2f) }.Select(q => { float a = (i * 45 + q.Item1) * MathF.PI / 180; return (24 + q.Item2 * MathF.Cos(a), 24 + q.Item2 * MathF.Sin(a)); }))], Dot(24, 24, 7.5f)]],
            "medal" => [[Dot(24, 24, 22), [.. Enumerable.Range(0, 10).Select(i => { float r = i % 2 == 0 ? 16 : 6.8f, a = MathF.PI / 5 * i - MathF.PI / 2; return (24 + r * MathF.Cos(a), 24.6f + r * MathF.Sin(a)); })]]],
            "leave" => [[P((4, 4), (27, 4), (27, 13), (21, 13), (21, 10), (10, 10), (10, 38), (21, 38), (21, 35), (27, 35), (27, 44), (4, 44))], [P((16, 20), (31, 20), (31, 11), (46, 24), (31, 37), (31, 28), (16, 28))]],
            "about" => [[Dot(24, 24, 22), P((21, 20), (27, 20), (27, 37), (21, 37)), Dot(24, 13.5f, 3.6f)]],
            "find" => [[Dot(20, 20, 18), Dot(20, 20, 11)], [P((31, 35), (35, 31), (47, 43), (43, 47))]],
            "add" => [[P((18, 3), (30, 3), (30, 18), (45, 18), (45, 30), (30, 30), (30, 45), (18, 45), (18, 30), (3, 30), (3, 18), (18, 18))]],
            "check" => [[P((2, 26), (10, 18), (19, 27), (39, 6), (46, 13), (19, 42))]],
            "plug" => [[Box(12, 2, 6, 13), Box(30, 2, 6, 13), P((5, 17), (43, 17), (43, 24), (33, 35), (15, 35), (5, 24)), Box(20, 37, 8, 10)]],
            "build" => [[P((4, 14), (12, 6), (28, 3), (36, 11), (30, 17), (25, 22), (19, 16), (13, 23))], [P((22, 25), (28, 19), (46, 39), (39, 46))]],
            "share" => [[Dot(38, 10, 8), Dot(10, 24, 8), Dot(38, 38, 8)], [P((17.5f, 17), (28, 11.7f), (30, 15.7f), (19.5f, 21))], [P((19.5f, 27), (30, 32.3f), (28, 36.3f), (17.5f, 31))]],
            _ => SettingsMark(kind) ?? [[Box(8, 3, 32, 6), Box(8, 15, 32, 6), Box(8, 27, 32, 6), Box(8, 39, 20, 6)]],   // (SettingsMarks.cs)
        };
        return Marks[kind] = parts;
    }

    // What a mark fills of its box.
    static RectangleF MarkBox(string kind)
    {
        var at = Mark(kind).SelectMany(part => part).SelectMany(line => line).ToArray();
        float l = at.Min(p => p.X), t = at.Min(p => p.Y);
        return new(l, t, at.Max(p => p.X) - l, at.Max(p => p.Y) - t);
    }

    // The mark of a choice in a menu.
    static string ItemMark(PlayItem item) => (item.Icon ?? item.Id) is var id ? id[(id.IndexOf(':') + 1)..] switch
    {
        "vanilla" or "mods" or "play" or "arena" => "play",
        "vanilla:room" or "mods:room" or "room" => "room",
        "room:host" => "host", "room:join" or "room:go" => "join", "room:paste" => "paste", "room:code" => "room",
        "vanilla:pad" => "pad", "mods:list" => "list", "mods:presets" => "presets", "mods:get" => "get", "arena:board" => "board",
        "install" or "update" => "get", "uninstall" => "bin", "cancel" => "cancel", "skip" => "skip",
        "retry" or "fix" => "retry", "offline" => "screen", "signin" => "person", "about" => "about",
        "folder" => "folder", "logs" => "send", "settings" or "arena:settings" => "gear", "setup" or "verify" => "retry", "origmenu" => "play", var own and ("find" or "plug" or "share" or "list" or "presets") => own, _ => "note",
    } : "";

    static IEnumerable<GraphicsPath> MarkPaths(string kind, Func<float, float, PointF> at)
    {
        foreach (var part in Mark(kind))
        {
            var p = new GraphicsPath(); p.Holes();
            foreach (var line in part) p.AddPolygon(line.Select(q => at(q.X, q.Y)).ToArray());
            yield return p;
        }
    }
    // A mark's parts as triangles, and their outlines. For the graphics card: an outline with corners that turn inwards is painted by the
    // processor and sent over, several MB for a mark as large as the window, and again for every frame in which it moves.
    static readonly Dictionary<string, ((float X, float Y)[] Triangles, (float X, float Y)[] Edges)> Solid = [];
    internal static ((float X, float Y)[] Triangles, (float X, float Y)[] Edges) SolidMark(string kind)
    {
        if (Solid.TryGetValue(kind, out var known)) return known;
        var triangles = new List<(float X, float Y)>(); var edges = new List<(float X, float Y)>();
        foreach (var part in Mark(kind))
        {
            var lines = part.SelectMany(line => line.Select((p, i) => (A: p, B: line[(i + 1) % line.Length]))).Where(l => l.A != l.B).ToArray();
            foreach (var (a, b) in lines) { edges.Add(a); edges.Add(b); }
            // (in strips from one corner's height to the next: in each, every second space between two lines is inside)
            var heights = lines.Select(l => l.A.Y).Distinct().Order().ToArray();
            for (int i = 1; i < heights.Length; i++)
            {
                float up = heights[i - 1], down = heights[i], mid = (up + down) / 2;
                static float X(((float X, float Y) A, (float X, float Y) B) l, float y) => l.A.X + (y - l.A.Y) / (l.B.Y - l.A.Y) * (l.B.X - l.A.X);
                var across = lines.Where(l => Math.Min(l.A.Y, l.B.Y) < mid && Math.Max(l.A.Y, l.B.Y) > mid).OrderBy(l => X(l, mid)).ToArray();
                for (int k = 0; k + 1 < across.Length; k += 2)
                {
                    var (l, r) = (across[k], across[k + 1]);
                    triangles.AddRange([(X(l, up), up), (X(r, up), up), (X(r, down), down), (X(l, up), up), (X(r, down), down), (X(l, down), down)]);
                }
            }
        }
        return Solid[kind] = ([.. triangles], [.. edges]);
    }
    void DrawMark(Graphics g, string kind, Func<float, float, PointF> at, Color c)
    {
        if (g.EveryFrame && A(c).A == 255 && at(48, 0) is var far && at(0, 0) is var near && MathF.Abs(far.X - near.X) + MathF.Abs(far.Y - near.Y) > 300)
        {
            var (triangles, edges) = SolidMark(kind);
            g.FillSolid(A(c), triangles.Select(p => at(p.X, p.Y)).ToArray(), edges.Select(p => at(p.X, p.Y)).ToArray()); return;
        }
        using var b = new SolidBrush(A(c));
        foreach (var p in MarkPaths(kind, at)) using (p) g.FillPath(b, p);
    }
    // Light round a shape: the same outline drawn wide and faint, several times.
    void Glow(Graphics g, GraphicsPath p, Color c, float reach, float strength)
    {
        const int steps = 12;   // (closer together near the shape, so that the light falls off softly)
        for (int i = steps; i > 0; i--) using (var pen = new Pen(A(ArtworkTheme.Fade(c, strength / steps)), reach * 2 * i * i / (steps * steps)) { LineJoin = LineJoin.Round }) g.DrawPath(pen, p);
    }

    // ---- pictures, drawn once for each size ----
    readonly Dictionary<(string, int, int), (Bitmap Image, long Used)> _scenes = [];
    long _sceneUse; List<Bitmap>? _shown;   // (_shown: the pictures something is painted with, in their order, while that is wanted: SendMenu in PlayArtwork.cs)
    Bitmap Drawn(string id, float w, float h, Action<Graphics, float, float> paint)
    {
        var key = (id, Math.Max(1, (int)MathF.Ceiling(w)), Math.Max(1, (int)MathF.Ceiling(h)));
        if (_scenes.TryGetValue(key, out var ready)) { _scenes[key] = (ready.Image, ++_sceneUse); if (_drawingIn == 0) _shown?.Add(ready.Image); return ready.Image; }
        // (a page being warmed, SettingsMotion.cs: what is too much for this frame waits for the next one)
        if (_warming && _drawing > 5 && _drawingIn == 0) { _warmLeft = true; return _nothing ??= new Bitmap(1, 1); }
        // (the ones not used for longest make room: the window was resized, or another menu is open)
        long size = (long)key.Item2 * key.Item3, room = Math.Max(SceneRoom, size);
        while (_scenes.Count > 0 && _scenes.Values.Sum(v => (long)v.Image.Width * v.Image.Height) + size > room)
        { var old = _scenes.MinBy(v => (v.Key.Item1 == _playKept.Panels || v.Key.Item1 == _playKept.Alone, v.Value.Used)); old.Value.Image.Dispose(); _scenes.Remove(old.Key); }
        if (!_early.TryRemove(key, out var image))
        {
            float alpha = _alpha; _alpha = 1; long from = System.Diagnostics.Stopwatch.GetTimestamp();
            _drawingIn++;
            try
            {
                if (WindowFrame.OnCard) image = Bitmap.ForCard(key.Item2, key.Item3, g => paint(g, key.Item2, key.Item3));
                else { image = new Bitmap(key.Item2, key.Item3); using var g = Graphics.FromImage(image); paint(g, key.Item2, key.Item3); }
            }
            finally { _drawingIn--; }
            _alpha = alpha; _drawing += System.Diagnostics.Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        }
        _scenes[key] = (image, ++_sceneUse); _madeAt = Now; FrameLog.Note?.Invoke("made " + id);
        if (_drawingIn == 0) { if (_shown != null) _shown.Add(image); else if (_warming) CardPictures.Want(image); }
        return image;
    }
    // (by the window's size: ten pages in a 4K one, where a page takes a quarter of a second to make)
    // (with a graphics card they are only written down here, a few KB each: what the card itself holds of them has its own limit, Program.cs)
    long SceneRoom => WindowFrame.OnCard ? Math.Max(60_000_000, WindowPoints * 40) : LittleMemory ? Math.Max(8_000_000, WindowPoints * 12) : Math.Max(36_000_000, WindowPoints * 10);   // (LittleMemory: Memory.cs)
    long WindowPoints => _frame == null ? 0 : (long)_frame.PixelSize.Width * _frame.PixelSize.Height;
    // (what coming back to Play begins with goes last)
    (string Panels, string Alone) _playKept = ("", "");
    /// <summary>whether so many more of Play's pictures fit beside the ones there are: in a very large window, making them ahead of time
    /// would push out others of its own, which would then be made again, without an end</summary>
    bool PlayRoom(int W, float h, int more)
    {
        long size = (long)W * (long)MathF.Ceiling(h);
        return _scenes.Where(v => v.Key.Item1.StartsWith("panels:") || v.Key.Item1.StartsWith("page:") || v.Key.Item1.StartsWith("field:")).Sum(v => (long)v.Value.Image.Width * v.Value.Image.Height) + more * size <= SceneRoom;
    }
    // (and each of them once a visit: one that was pushed out again is not made anew while nothing asks for it)
    readonly HashSet<string> _warmOnce = []; (double, double, int, int) _warmOnceFor;
    bool WarmOnce(string key)
    {
        var now = (_viewAt, _playOpenAt, (int)Bounds.Width, (int)Bounds.Height); if (now != _warmOnceFor) { _warmOnceFor = now; _warmOnce.Clear(); }
        return _warmOnce.Add(key);
    }
    Bitmap PageImage(string id, int W, float top, float bottom, Action<Graphics> paint)
    {
        float h = bottom - top;
        if (!_halfSize) return Drawn(id, W, h, (g, _, _) => { g.TranslateTransform(0, -top); paint(g); });
        // (for a flight in a very large window, PlayArtwork.cs: from the picture itself where there is one)
        return Drawn(id + "+half", (W + 1) / 2, h / 2, (g, w, half) =>
        {
            if (_scenes.TryGetValue((id, W, (int)MathF.Ceiling(h)), out var whole)) { g.Moving = true; g.DrawImage(whole.Image, new RectangleF(0, 0, w, half)); return; }
            _halfSize = false; g.ScaleTransform(.5f, .5f); g.TranslateTransform(0, -top); paint(g); _halfSize = true;
        });
    }
    bool _halfSize;

    // The large colour fields take longest: Play has them painted beside the window's own thread as soon as it opens, so that
    // nothing stops when a menu is first opened. (They use none of the page's state.)
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int, int), Bitmap> _early = [];
    string _earlyFor = "";
    void FieldsEarly(IEnumerable<(string Id, Color C, float W, float H, int Seed, float Dark)> fields, string state)
    {
        if (WindowFrame.OnCard || _earlyFor == state || FrozenTime != null && !WipeWhenFrozen) return;
        _earlyFor = state;
        var all = fields.Select(f => (f, Key: ("field:" + f.Id + f.C.ToArgb(), Math.Max(1, (int)MathF.Ceiling(f.W)), Math.Max(1, (int)MathF.Ceiling(f.H))))).Where(f => !_scenes.ContainsKey(f.Key)).ToArray();
        foreach (var old in _early.Keys) if (_early.TryRemove(old, out var image)) image.Dispose();   // (the window had another size)
        Task.Run(() =>
        {
            foreach (var (f, key) in all)
            {
                if (_earlyFor != state) return;
                var image = new Bitmap(key.Item2, key.Item3);
                using (var g = Graphics.FromImage(image)) PaintField(g, key.Item2, key.Item3, f.C, f.Seed, f.Dark);
                _early[key] = image;
            }
        });
    }
    /// <summary>nothing is kept while the game has the computer to itself</summary>
    void DropPictures()
    {
        foreach (var one in _scenes.Values) one.Image.Dispose();
        _scenes.Clear(); foreach (var old in _early.Keys) if (_early.TryRemove(old, out var image)) image.Dispose();
        (_earlyFor, _warm, _givenBack) = ("", "", -9); _warmOnce.Clear();   // (made ahead again once the page is seen)
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);   // (Memory.cs)
    }

    // A colour field with shafts of light and shade across it, as behind the game's menus.
    Bitmap FieldImage(string id, Color c, float w, float h, int seed, float dark) => Drawn("field:" + id + c.ToArgb(), w, h, (g, w, h) => PaintField(g, w, h, c, seed, dark));
    void PaintField(Graphics g, float w, float h, Color c, int seed, float dark)
    {
        bool calm = dark < .2f;   // (a panel nobody has selected: broad soft light, hardly any shade)
        Color near = Lit(c), low = calm ? ArtworkTheme.Mix(c, Color.Black, .06f) : ArtworkTheme.Mix(c, Color.Black, dark), high = calm ? near : ArtworkTheme.Mix(c, Color.Black, dark * .45f), light = calm ? ArtworkTheme.Mix(near, Color.White, .3f) : ArtworkTheme.Mix(near, Color.White, dark > .45f ? .02f : .1f), shade = ArtworkTheme.Mix(c, Color.Black, .75f);
        using (var b = new LinearGradientBrush(new RectangleF(0, 0, w, h), low, high, calm ? LinearGradientMode.Horizontal : LinearGradientMode.Vertical)) g.FillRectangle(b, 0, 0, w, h);
        var rnd = new Random(seed);
        float R(float a, float b) => a + (b - a) * (float)rnd.NextDouble();
        float d = MathF.Sqrt(w * w + h * h);
        for (int i = 0; i < (calm ? 13 : 30); i++)
        {   // (long thin splinters: bright at one long side, gone at the other)
            float x = R(-.1f, 1.1f) * w, y = R(-.1f, 1.1f) * h, a = R(0, 6.28f), len = d * (calm ? R(.7f, 1.2f) : R(.25f, .8f)), wide = len * (calm ? R(.12f, .3f) : R(.08f, .3f));
            float dx = MathF.Cos(a), dy = MathF.Sin(a);
            PointF[] at = [new(x, y), new(x + dx * len, y + dy * len), new(x + dx * len * .45f - dy * wide, y + dy * len * .45f + dx * wide)];
            float l = at.Min(p => p.X), r = at.Max(p => p.X), t = at.Min(p => p.Y), u = at.Max(p => p.Y);
            bool across = r - l > u - t, flip = i % 4 < 2;
            Color on = ArtworkTheme.Fade(i % 3 == 0 ? shade : light, (i % 3 == 0 ? R(.1f, .26f) : R(.14f, .4f)) * (calm ? i % 3 == 0 ? .3f : .6f : 1)), off = ArtworkTheme.Fade(i % 3 == 0 ? shade : light, 0);
            using var b = new LinearGradientBrush(new RectangleF(l - 1, t - 1, r - l + 2, u - t + 2), flip ? on : off, flip ? off : on, across ? LinearGradientMode.Horizontal : LinearGradientMode.Vertical);
            g.FillPolygon(b, at);
        }
    }

    // A colour towards its own light: red to orange, blue to sky, green to spring, orange to gold.
    static Color Lit(Color c) => c == PlayRed ? Color.FromArgb(255, 232, 58, 30) : c == ModdedBlue ? Color.FromArgb(255, 54, 156, 232) : c == HdrGreen ? Color.FromArgb(255, 86, 184, 70) : c == PlayOrange ? Color.FromArgb(255, 242, 178, 56) : Vivid(c);

    // The picture beside a menu: the launcher's mark, large and flat, as if printed on paper in the page's colour.
    Bitmap SceneImage(Color c, float w, float h, float middle = .5f, float big = .86f, bool mark = true) => Drawn((mark ? "scene:" : "paper:") + c.ToArgb() + middle + big, w, h, (g, w, h) =>
    {
        float cx = w * middle, unit = Math.Min(w, h), size = unit * big;
        using (var b = new LinearGradientBrush(new RectangleF(0, 0, w, h), Color.White, ArtworkTheme.Mix(c, Color.White, .84f), LinearGradientMode.Vertical)) g.FillRectangle(b, 0, 0, w, h);
        // a broad slanted stripe behind the mark
        float sx = cx - size * .1f, half = size * .31f, over = h * .32f;
        using (var b = new SolidBrush(ArtworkTheme.Mix(c, Color.White, .68f))) g.FillPolygon(b, [new(sx - half + over, 0), new(sx + half + over, 0), new(sx + half - over, h), new(sx - half - over, h)]);
        // dots that get smaller upwards
        float step = unit * .034f, high = h * .62f;
        using (var b = new SolidBrush(ArtworkTheme.Fade(c, .42f)))
            for (int j = 0; j * step < high; j++)
            {
                float y = h - j * step, z = step * .46f * (1 - j * step / high);
                if (z > .4f) for (int i = -1; i * step < w + step; i++) g.FillEllipse(b, i * step + j % 2 * step / 2 - z, y - z, 2 * z, 2 * z);
            }
        if (mark) SceneMark(g, c, 0, 0, w, h, middle, big, 0);
    });
    // The mark on that paper. `drift` lifts it off its shadow, from -1 to 1: where the picture is seen for a while it floats a little.
    void SceneMark(Graphics g, Color c, float x0, float y0, float w, float h, float middle, float big, float drift, int only = 0)
    {
        float cx = x0 + w * middle, cy = y0 + h * (w < h ? .46f : .5f), size = Math.Min(w, h) * big, lean = -.2f + .012f * drift, u = size / 48, up = size * .016f * drift;
        Func<float, float, PointF> On(float o, float dy) => (x, y) => { float px = (x - 24) * u, py = (y - 24) * u; return new(cx + o + px * MathF.Cos(lean) - py * MathF.Sin(lean), cy + o + dy + px * MathF.Sin(lean) + py * MathF.Cos(lean)); };
        if (only != 2) DrawMark(g, "vanilla", On(size * .035f, up * .3f), ArtworkTheme.Mix(c, Color.FromArgb(255, 8, 4, 20), .8f));
        if (only == 1) return;   // (the shadow alone: 1, the mark alone: 2)
        using var ink = new LinearGradientBrush(new RectangleF(x0, cy - size * .6f, w, size * 1.2f), Lit(c), c, LinearGradientMode.Vertical);
        foreach (var p in MarkPaths("vanilla", On(0, -up))) using (p) g.FillPath(ink, p);
    }
    // The same floating, for the graphics card: the mark and its shadow as two kept pictures that are only moved. (A large curved shape
    // that changes in every frame is worked out by the processor and sent to the card each time.)
    void FloatingMark(Graphics g, Color c, float x0, float y0, float w, float h, float middle, float big, float drift)
    {
        if (!g.OnCard) { SceneMark(g, c, x0, y0, w, h, middle, big, drift); return; }
        float cx = x0 + w * middle, cy = y0 + h * (w < h ? .46f : .5f), size = Math.Min(w, h) * big, up = size * .016f * drift;
        float side = MathF.Ceiling(size * 1.4f), left = MathF.Floor(cx - side / 2), over = MathF.Floor(cy - side / 2);
        Bitmap Part(bool shadow) => Drawn((shadow ? "markshadow:" : "mark:") + c.ToArgb() + (left - x0) + "/" + (over - y0) + "/" + w + "x" + h + big, side, side, (to, _, _) =>
        {
            to.TranslateTransform(x0 - left, y0 - over); SceneMark(to, c, 0, 0, w, h, middle, big, 0, shadow ? 1 : 2);
        });
        void Place(bool shadow, float dy)
        {
            var st = g.Save(); g.TranslateTransform(cx, cy + dy); g.RotateTransform(.012f * drift * 180 / MathF.PI); g.TranslateTransform(-cx, -cy);
            g.Moving = true; g.DrawImage(Part(shadow), new RectangleF(left, over, side, side), _alpha); g.Moving = false; g.Restore(st);
        }
        Place(true, up * .3f); Place(false, -up);
    }
    // How far it has floated, `since` seconds after the page came to rest: it starts from where the kept pictures have it.
    float Drift(float since) => Lively && since > 0 ? MathF.Sin(since * MathF.Tau / 4.2f) * Clamp01(since / 1.5f) * Life : 0;
}
