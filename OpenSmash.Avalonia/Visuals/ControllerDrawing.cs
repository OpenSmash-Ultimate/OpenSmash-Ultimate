// The controllers of the Controls page (ControllerArtwork.cs), seen from the front: GameCube, Pro, Xbox and PlayStation, drawn
// after pictures of the real ones, in flat shapes on a sheet 600 wide. What is pressed lights up in the page's colour, the button in question
// keeps its colour and has a yellow line round it, and the sticks lean as they are pushed.
using System.Drawing;
using System.Globalization;
using static OpenSmash.Visuals.ClassicSurface.PadShapes;
namespace OpenSmash.Visuals;
internal enum PadKind { Pro, Cube, Xbox, Sony, SonyBlack }   // (SonyBlack: the PlayStation controllers before the white one)
public sealed partial class ClassicSurface
{
    // Height to width with the triggers, and how far those stand over the body.
    static float PadTall(PadKind kind) => kind switch { PadKind.Cube => 454, PadKind.Xbox => 464, PadKind.Pro => 450, _ => 474 } / 600f;
    static float PadAbove(PadKind kind) => kind switch { PadKind.Cube => 4, PadKind.Xbox => 40, PadKind.Pro => 32, _ => 46 };

    // An outline in the letters of an SVG path (M, L, C and Z, all absolute) as the points of a line.
    static (float X, float Y)[] Curve(string path)
    {
        var to = new List<(float X, float Y)>(); var t = path.Split(' ', StringSplitOptions.RemoveEmptyEntries); int i = 0;
        (float X, float Y) Next() => (float.Parse(t[i++], CultureInfo.InvariantCulture), float.Parse(t[i++], CultureInfo.InvariantCulture));
        string kind = "M";
        while (i < t.Length)
        {
            if (char.IsLetter(t[i][0])) { kind = t[i++]; if (kind == "Z") continue; }
            if (kind != "C") { to.Add(Next()); continue; }
            var (a, b, c, d) = (to[^1], Next(), Next(), Next());
            for (int k = 1; k <= 20; k++)
            {
                float q = k / 20f, p = 1 - q, w0 = p * p * p, w1 = 3 * p * p * q, w2 = 3 * p * q * q, w3 = q * q * q;
                to.Add((w0 * a.X + w1 * b.X + w2 * c.X + w3 * d.X, w0 * a.Y + w1 * b.Y + w2 * c.Y + w3 * d.Y));
            }
        }
        return [.. to];
    }
    static (float X, float Y)[] Mirrored((float X, float Y)[] at) => [.. at.Select(p => (600 - p.X, p.Y))];
    static (float X, float Y)[] Both((float X, float Y)[] half) => [.. half, .. Mirrored(half).Reverse()];   // (the left half, from the middle of the top to the middle of the bottom)
    // A smooth line through points given as "x y x y ...".
    static (float X, float Y)[] Through(string points)
    {
        var n = points.Split(' ').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray(); var at = Enumerable.Range(0, n.Length / 2).Select(i => (X: n[2 * i], Y: n[2 * i + 1])).ToArray();
        // (closed when it ends where it began; else its ends go straight on)
        bool round = at[0] == at[^1]; var to = new List<(float X, float Y)> { at[0] };
        for (int i = 0; i + 1 < at.Length; i++)
        {
            var (a, b, c, d) = (i > 0 ? at[i - 1] : round ? at[^2] : at[0], at[i], at[i + 1], i + 2 < at.Length ? at[i + 2] : round ? at[1] : at[^1]);
            float On(float p0, float p1, float p2, float p3, float q) => .5f * (2 * p1 + (p2 - p0) * q + (2 * p0 - 5 * p1 + 4 * p2 - p3) * q * q + (3 * p1 - p0 - 3 * p2 + p3) * q * q * q);
            for (int k = 1; k <= 8; k++) to.Add((On(a.X, b.X, c.X, d.X, k / 8f), On(a.Y, b.Y, c.Y, d.Y, k / 8f)));
        }
        return [.. to];
    }

    // A shoulder button or a trigger: a band along the left half of a body's top outline, from where it is `from` wide to where it is `to`,
    // standing `thick` out of it. A trigger swells to its middle, a bumper is even. With it, the middle of what shows.
    static ((float X, float Y)[] Shape, (float X, float Y) Middle) Shoulder((float X, float Y)[] body, float from, float to, float thick, bool swells)
    {
        int first = Array.FindIndex(body, p => p.X <= from), last = first; while (last + 1 < body.Length / 2 && body[last + 1].X >= to && body[last + 1].X <= body[last].X) last++;
        var outer = new List<(float X, float Y)>(); var inner = new List<(float X, float Y)>(); int n = last - first;
        for (int i = first; i <= last; i++)
        {
            var (a, b) = (body[Math.Max(first, i - 1)], body[Math.Min(last, i + 1)]); float tx = b.X - a.X, ty = b.Y - a.Y, len = MathF.Sqrt(tx * tx + ty * ty), nx = -ty / len, ny = tx / len;
            float at = (i - first) / (float)n, k = swells ? MathF.Pow(Math.Max(0, MathF.Sin(MathF.PI * at)), .55f) : MathF.Sqrt(Math.Clamp(Math.Min(at, 1 - at) / .1f, 0, 1));
            outer.Add((body[i].X + nx * thick * k, body[i].Y + ny * thick * k)); inner.Add((body[i].X - nx * 8, body[i].Y - ny * 8));
        }
        var mid = body[first + n / 2]; var top = outer[n / 2];
        inner.Reverse(); return ([.. outer, .. inner], ((mid.X + top.X) / 2, (mid.Y + top.Y) / 2));
    }

    // (in a class of their own: worked out when the first controller is drawn, not as the launcher starts)
    internal static class PadShapes
    {
        internal static readonly (float X, float Y)[] CubeBody = Both([.. Through("300 0 282.4 0.2 250.4 3.2 202.4 10.8 154.4 20.8 106.4 36.8 82.4 48 61.2 61.2 42.4 81.2 30.4 100 20 124 12.8 148 8 180 4.8 228 2.8 276 1.6 324 2.4 360 4.8 388 12.4 420 24.8 436 42.4 441.6 58.4 437.2 72 420 84.8 388 98.8 340 108 308 117.6 278"),
            .. Through("117.6 278 130.4 294.8 142.4 313.6 154.4 328.8 172.4 342.4 202.4 348.8 232.4 342.8 256 324 272 292 273.6 274 270.4 260 264.4 244 252.8 228 244 212 237.6 193.2"), .. Through("237.6 193.2 266.4 184.8 286.4 182.2 300 182")]);
        internal static readonly (float X, float Y)[] CubePlate = Through("122.4 47.6 146.4 51.2 178.4 66 202.4 86 218.4 112 225.2 144 230.4 172 237.6 193.2 244 212 252.8 228 264.4 244 270.4 260 273.6 274 272 292 256 324 232.4 342.8 202.4 348.8 172.4 342.4 154.4 328.8 142.4 313.6 130.4 294.8 117.6 278 102.4 262 66.4 236 42.4 214 28.4 184 20.8 148 22.4 120 32.4 94 52.4 72 82.4 54.8 122.4 47.6");
        internal static readonly (float X, float Y)[] CubeTrigger = [.. Through("60 64.8 62.4 40 70.4 22 86.4 8 110.4 2 126.4 5.6 143.2 24.8"), (120, 60)];
        internal static readonly (float X, float Y)[] CubeZ = [.. Through("450.4 20 466.4 14.6 490.4 20.2 510.4 29 530.4 41 543.2 60"), (500, 80), (450, 60)];
        internal static readonly (float X, float Y)[] ProBody = Both(Curve("M 300 11 C 250 11 206 13 168 20 C 118 29 82 48 63 80 C 50 102 43 118 37 138 C 19 204 6 260 3 320 C 0 376 18 414 55 414 C 88 414 104 390 116 358 C 128 324 135 300 141 286 C 147 272 155 267 168 267 L 300 267"));
        internal static readonly (float X, float Y)[] ProGrip = Curve("M 37 138 C 19 204 6 260 3 320 C 0 376 18 414 55 414 C 88 414 104 390 116 358 C 128 324 135 300 141 286 C 143 281 145 277 148 274 Z");
        internal static readonly (float X, float Y)[] XboxBody = Both(Curve("M 300 18 L 218 16 C 204 15 192 12 178 12 C 150 12 122 16 102 27 C 80 40 66 64 56 98 C 38 158 16 234 8 306 C 2 356 14 400 50 414 C 84 424 108 404 126 372 C 140 346 156 324 196 322 L 300 322"));
        internal static readonly (float X, float Y)[] SonyBody = Both(Curve("M 300 10 L 150 12 C 120 12 104 14 88 20 C 58 32 44 54 36 78 C 20 130 2 210 2 276 C 2 330 14 384 40 408 C 48 416 56 418 66 418 L 84 418 C 94 418 98 410 102 396 C 112 352 118 318 134 298 C 144 286 156 282 172 282 L 300 282"));
        // (bumper, then trigger: each kind's own outline carries them)
        internal static readonly ((float X, float Y)[] Shape, (float X, float Y) Middle) ProBumper = Shoulder(ProBody, 226, 60, 13, false), ProTrigger = Shoulder(ProBody, 206, 96, 34, true),
            XboxBumper = Shoulder(XboxBody, 222, 62, 13, false), XboxTrigger = Shoulder(XboxBody, 200, 96, 36, true), SonyBumper = Shoulder(SonyBody, 168, 44, 12, false), SonyTrigger = Shoulder(SonyBody, 156, 62, 32, true);
        internal static readonly (float X, float Y)[] SonyUnder = Curve("M 172 282 C 156 282 144 286 134 298 C 118 318 112 352 102 396 C 98 372 100 340 112 314 C 122 294 138 280 158 276 Z");
        internal static readonly (float X, float Y)[] SonyMiddle = Both(Curve("M 300 132 L 204 132 C 166 136 130 166 126 210 C 124 244 138 268 158 279 C 162 281 167 282 172 282 L 300 282"));
        internal static readonly (float X, float Y)[] SonyPlate = Both(Curve("M 300 8 L 176 9 C 169 9 166 13 167 20 L 181 118 C 184 138 194 148 212 149 L 300 150"));
    }

    // Where a part is on the sheet, and about how large: the line from its box on the page ends there (ControllerArtwork.cs).
    internal static (float X, float Y, float R)? PadSpot(PadKind kind, string b)
    {
        static (float, float, float)? Arm(string b, float cx, float cy, float o) => b switch { "UP" => (cx, cy - o, 15), "DOWN" => (cx, cy + o, 15), "LEFT" => (cx - o, cy, 15), "RIGHT" => (cx + o, cy, 15), _ => null };
        static (float, float, float)? Side(string b, (float X, float Y) l, (float X, float Y) z) => b switch { "L" => (l.X, l.Y, 4), "R" => (600 - l.X, l.Y, 4), "ZL" => (z.X, z.Y, 8), "ZR" => (600 - z.X, z.Y, 8), _ => null };
        return kind switch
        {
            PadKind.Cube => b switch { "LSTICK" => (122.4f, 151.2f, 44), "RSTICK" => (397.6f, 280.8f, 31), "A" => (477.6f, 151.2f, 39), "B" => (410, 184.8f, 25), "X" => (539.7f, 135.7f, 20), "Y" => (458.9f, 90, 20), "PLUS" => (300, 151.2f, 16), "L" => (100, 22, 14), "R" => (500, 22, 14), "ZR" => (496, 42, 12), _ => Arm(b, 202.4f, 280.8f, 25) },
            PadKind.Xbox => b switch { "LSTICK" => (122, 128, 41), "RSTICK" => (390, 246, 41), "X" => (478, 95, 26), "B" => (478, 187, 26), "Y" => (432, 141, 26), "A" => (524, 141, 26), "MINUS" => (249, 136, 17), "PLUS" => (351, 136, 17), _ => Arm(b, 210, 246, 32.5f) ?? Side(b, XboxBumper.Middle, XboxTrigger.Middle) },
            PadKind.Pro => b switch { "LSTICK" => (130, 108, 39), "RSTICK" => (376, 192, 39), "X" => (466, 63, 25), "B" => (466, 157, 25), "Y" => (419, 110, 25), "A" => (513, 110, 25), "MINUS" => (218, 62, 17), "PLUS" => (382, 62, 17), _ => Arm(b, 214, 192, 29) ?? Side(b, ProBumper.Middle, ProTrigger.Middle) },
            _ => b switch { "LSTICK" => (184, 212, 41), "RSTICK" => (416, 212, 41), "X" => (504, 78, 25), "B" => (504, 166, 25), "Y" => (460, 122, 25), "A" => (548, 122, 25), "MINUS" => (143, 46, 14), "PLUS" => (457, 46, 14), _ => Arm(b, 96, 122, 38) ?? Side(b, SonyBumper.Middle, SonyTrigger.Middle) },
        };
    }

    // Each part goes by the console's name for its place (ZL, X...). `printed`: what the controller itself has written there.
    // Flat shapes: a shell with a line of its own darker tone round it, the parts in it one or two tones off, and no more shading.
    void PaintController(Graphics g, float x, float y, float w, PadKind kind, Func<string, bool> asked, bool beat, Func<string, bool> down, Func<string, string> printed, (int X, int Y) left, (int X, int Y) right)
    {
        bool cube = kind == PadKind.Cube, sony = kind is PadKind.Sony or PadKind.SonyBlack, white = kind == PadKind.Sony, xbox = kind == PadKind.Xbox;
        float u = w / 600, glow = beat && !_calm ? .5f + .5f * MathF.Sin((float)(Now % 100) * 6) : 1; y += PadAbove(kind) * u;
        Color Lit(Color c, float k) => ArtworkTheme.Mix(c, Color.White, k);
        Color Dim(Color c, float k) => ArtworkTheme.Mix(c, Color.Black, k);
        Color shell = white ? Color.FromArgb(255, 236, 240, 244) : cube ? Color.FromArgb(255, 74, 84, 96) : Color.FromArgb(255, 60, 68, 78), edge = white ? Color.FromArgb(255, 122, 134, 147) : Color.FromArgb(255, 26, 31, 37);
        Color part = Color.FromArgb(255, 33, 39, 46), pit = Color.FromArgb(255, 22, 26, 31), pale = Color.FromArgb(255, 206, 212, 219), amber = Color.FromArgb(255, 250, 190, 36), yellow = Color.FromArgb(255, 255, 208, 40), lamp = Vivid(PageColor());
        // (a part's state in steps, so that every look of it can be kept as a picture)
        (int Down, int Asked) State(string b) => ((int)MathF.Round(Glide("pad:" + b, down(b) ? 1 : 0, 45) * 4), asked(b) ? beat ? 1 + (int)MathF.Round(glow * 4) : 5 : 0);
        Color Tone(string b, Color off) => ArtworkTheme.Mix(off, lamp, State(b).Down / 4f);
        Color Line(string b) => ArtworkTheme.Mix(edge, yellow, State(b).Asked / 5f);
        Color Letter(string b, Color off) => State(b).Down > 2 ? Color.White : off;

        void Fill(Graphics d, float ox, float oy, (float X, float Y)[] at, Color c, float line = 0, Color? of = null)
        {
            using var path = PolyPath(at.Select(p => (ox + p.X * u, oy + p.Y * u)).ToArray());
            if (line > 0) using (var pen = new Pen(of ?? edge, line * 2 * u) { LineJoin = LineJoin.Round }) d.DrawPath(pen, path);
            using var b = new SolidBrush(c); d.FillPath(b, path);
        }
        void Disc(Graphics d, float ox, float oy, float cx, float cy, float r, Color c) { using var b = new SolidBrush(c); d.FillEllipse(b, ox + (cx - r) * u, oy + (cy - r) * u, 2 * r * u, 2 * r * u); }
        void Say(Graphics d, float ox, float oy, string t, float cx, float cy, float px, Color c) => PaintName(d, t, ox + cx * u, oy + cy * u, px * u, c, 0, Color.Transparent);
        // (a shape with its corners rounded)
        (float X, float Y)[] Soft((float X, float Y)[] at, float r)
        {
            var to = new List<(float X, float Y)>();
            for (int i = 0; i < at.Length; i++)
            {
                var (a, b, c) = (at[(i + at.Length - 1) % at.Length], at[i], at[(i + 1) % at.Length]);
                (float X, float Y) Off((float X, float Y) p) { float dx = p.X - b.X, dy = p.Y - b.Y, n = MathF.Sqrt(dx * dx + dy * dy), k = Math.Min(r, n / 2) / n; return (b.X + dx * k, b.Y + dy * k); }
                var (f, l) = (Off(a), Off(c)); for (int k = 0; k <= 6; k++) { float q = k / 6f, p = 1 - q; to.Add((p * p * f.X + 2 * p * q * b.X + q * q * l.X, p * p * f.Y + 2 * p * q * b.Y + q * q * l.Y)); }
            }
            return [.. to];
        }
        (float X, float Y)[] Cross(float cx, float cy, float a, float z) => Soft([(cx - z, cy - a), (cx + z, cy - a), (cx + z, cy - z), (cx + a, cy - z), (cx + a, cy + z), (cx + z, cy + z), (cx + z, cy + a), (cx - z, cy + a), (cx - z, cy + z), (cx - a, cy + z), (cx - a, cy - z), (cx - z, cy - z)], 5);
        (float X, float Y)[] Box(float cx, float cy, float a, float b, float r) => Soft([(cx - a, cy - b), (cx + a, cy - b), (cx + a, cy + b), (cx - a, cy + b)], r);

        // Light from above, the same on all four: inside the outline a darker rim that is widest along the lower edges, and a thin light one along the upper.
        void Lighted(Graphics d, float ox, float oy, (float X, float Y)[] body)
        {
            var st = d.Save(); using (var clip = PolyPath(body.Select(p => (ox + p.X * u, oy + p.Y * u)).ToArray())) d.SetClip(clip, CombineMode.Intersect);
            using (var path = PolyPath(body.Select(p => (ox + p.X * u, oy + (p.Y - 6) * u)).ToArray())) using (var pen = new Pen(ArtworkTheme.Fade(Color.Black, white ? .1f : .2f), 12 * u) { LineJoin = LineJoin.Round }) d.DrawPath(pen, path);
            if (!white) using (var path = PolyPath(body.Select(p => (ox + p.X * u, oy + (p.Y + 2.5f) * u)).ToArray())) using (var pen = new Pen(ArtworkTheme.Fade(Color.White, .1f), 5 * u) { LineJoin = LineJoin.Round }) d.DrawPath(pen, path);
            d.Restore(st);
        }
        Color rim = white ? Color.FromArgb(255, 160, 171, 183) : edge;   // (round a part: on the white shell a grey line, not a black one)

        // ---- what stands still, as one picture
        void Behind(Graphics d, float ox, float oy, string b, (float X, float Y)[] at, Color off)
        {
            if (State(b).Asked > 0) Fill(d, ox, oy, at, Line(b), 9, Line(b));
            Fill(d, ox, oy, at, Tone(b, off), 3.5f);
        }
        void Pair(Graphics d, float ox, float oy, string l, string r, (float X, float Y)[] at, Color off) { Behind(d, ox, oy, l, at, off); Behind(d, ox, oy, r, Mirrored(at), off); }
        void Well(Graphics d, float ox, float oy, float cx, float cy, float r) { Disc(d, ox, oy, cx, cy, r + 5, white ? pit : Lit(shell, .13f)); Disc(d, ox, oy, cx, cy, r, pit); }
        string[] behind = cube ? ["L", "R", "ZR"] : ["L", "R", "ZL", "ZR"];
        float above = 64 * u;
        Still(g, $"padbody:{kind}:{string.Join(' ', behind.Select(State))}", x, y - above, w, above + 460 * u, 22 * u, (d, l, t) =>
        {
            t += above; var body = kind switch { PadKind.Cube => CubeBody, PadKind.Xbox => XboxBody, PadKind.Sony or PadKind.SonyBlack => SonyBody, _ => ProBody };
            // (its shadow on the page)
            for (int i = 5; i > 0; i--) using (var path = PolyPath(body.Select(p => (l + p.X * u, t + (p.Y + 8) * u)).ToArray())) using (var pen = new Pen(ArtworkTheme.Fade(Color.Black, .03f), i * 5 * u) { LineJoin = LineJoin.Round }) d.DrawPath(pen, path);
            if (cube) { Pair(d, l, t, "L", "R", CubeTrigger, pale); Behind(d, l, t, "ZR", CubeZ, Color.FromArgb(255, 84, 92, 214)); }
            else
            {
                Pair(d, l, t, "ZL", "ZR", (sony ? SonyTrigger : xbox ? XboxTrigger : ProTrigger).Shape, white ? Color.FromArgb(255, 52, 60, 69) : Dim(shell, .38f));
                Pair(d, l, t, "L", "R", (sony ? SonyBumper : xbox ? XboxBumper : ProBumper).Shape, white ? Dim(shell, .16f) : Lit(shell, .14f));
            }
            Fill(d, l, t, body, shell, 3.5f);
            if (cube)
            {
                // (the two raised ends, the round dishes in them and the eight-sided gates)
                Lighted(d, l, t, body);
                foreach (var plate in new[] { CubePlate, Mirrored(CubePlate) }) Fill(d, l, t, plate, Lit(shell, .1f), 1.8f, Dim(shell, .3f));
                foreach (var (cx, cy, r) in new[] { (122.4f, 151.2f, 74f), (477.6f, 151.2f, 0), (202.4f, 280.8f, 52) }) if (r > 0) { Disc(d, l, t, cx, cy, r + 2, Dim(shell, .16f)); Disc(d, l, t, cx, cy, r, shell); }
                Fill(d, l, t, ArcLine(122.4f, 151.2f, 50, 0, 360, 8), pit, 3, Dim(shell, .35f)); Fill(d, l, t, ArcLine(397.6f, 280.8f, 47, 0, 360, 8), amber, 3, Dim(shell, .35f));
                Fill(d, l, t, Cross(202.4f, 280.8f, 38, 12.5f), Dim(pale, .22f), 2.5f); Fill(d, l, t, Cross(202.4f, 279.3f, 36.5f, 11f), pale);
                DrawMark(d, "vanilla", (px, py) => new(l + (300 + (px - 24) * .62f) * u, t + (74 + (py - 24) * .62f) * u), Lit(shell, .34f));
            }
            else if (sony)
            {
                // (the shell is one colour down to the ends of the grips; the dark middle holds the sticks, the touch pad lies over its top)
                Fill(d, l, t, SonyMiddle, white ? part : Dim(shell, .3f)); foreach (var under in new[] { SonyUnder, Mirrored(SonyUnder) }) Fill(d, l, t, under, white ? part : Dim(shell, .3f));
                Lighted(d, l, t, body);
                if (!white) foreach (float cx in new[] { 96f, 504 }) { Disc(d, l, t, cx, 122, 66, Dim(shell, .2f)); Disc(d, l, t, cx, 122, 63.5f, Lit(shell, .07f)); }   // (the older ones: a round dish under the four at each side)
                Fill(d, l, t, SonyPlate, Lit(shell, white ? .4f : .08f), 3.5f, pit);
                foreach (float cx in new[] { 184f, 416 }) { Disc(d, l, t, cx, 212, 50, Lit(part, .1f)); Disc(d, l, t, cx, 212, 44, pit); }
                Fill(d, l, t, Box(300, 250, 17, 4.5f, 4), Lit(part, .3f));
                DrawMark(d, "vanilla", (px, py) => new(l + (300 + (px - 24) * .62f) * u, t + (208 + (py - 24) * .62f) * u), Color.FromArgb(255, 116, 127, 139));
            }
            else if (xbox)
            {
                Lighted(d, l, t, body);
                Well(d, l, t, 122, 128, 47); Well(d, l, t, 390, 246, 47);
                Disc(d, l, t, 210, 246, 56, edge); Disc(d, l, t, 210, 246, 53.5f, Lit(shell, .06f)); Fill(d, l, t, Cross(210, 246, 48, 17), Dim(part, .45f), 2.5f); Fill(d, l, t, Cross(210, 244.5f, 46.5f, 15.5f), part);
                Fill(d, l, t, Box(300, 176, 17, 9.5f, 9), part);   // (its Share: not one of the console's)
                Disc(d, l, t, 300, 66, 28, edge); Disc(d, l, t, 300, 66, 25, Color.White);
                DrawMark(d, "vanilla", (px, py) => new(l + (300 + (px - 24) * .62f) * u, t + (66 + (py - 24) * .62f) * u), shell);
            }
            else
            {
                foreach (var grip in new[] { ProGrip, Mirrored(ProGrip) }) Fill(d, l, t, grip, Dim(shell, .24f));
                Lighted(d, l, t, body);
                Well(d, l, t, 130, 108, 45); Well(d, l, t, 376, 192, 45);
                Fill(d, l, t, Cross(214, 192, 43, 15), Dim(part, .45f), 2.5f); Fill(d, l, t, Cross(214, 190.5f, 41.5f, 13.5f), part);
                Fill(d, l, t, Box(256, 108, 10, 10, 4), part); Disc(d, l, t, 344, 108, 12, part);   // (Capture and Home)
                DrawMark(d, "vanilla", (px, py) => new(l + (300 + (px - 24) * .8f) * u, t + (56 + (py - 24) * .8f) * u), Lit(shell, .26f));
            }
        });

        // ---- what moves or lights, each look of it a picture too
        void Button(string b, float cx, float cy, float r, Color off, Color letter, float px, string text, bool pill = false)
        {
            var (dn, lit) = State(b); float m = r * (pill ? 1.6f : 1) + 14;
            Still(g, $"padbutton:{kind}:{text}:{b}:{State(b)}", x + (cx - m) * u, y + (cy - m) * u, 2 * m * u, 2 * m * u, 2 * u, (d, l, t) =>
            {
                l += m * u; t += m * u; Color c = Tone(b, off);
                void Shape(float o, Color k, float up = 0) { if (pill) Fill(d, l, t, Box(0, -up, r * .62f + o, r * 1.6f + o, r * .62f + o), k); else Disc(d, l, t, 0, -up, r + o, k); }
                if (dn > 0) Shape(8, ArtworkTheme.Fade(lamp, .3f * dn / 4)); if (lit > 0) Shape(7, Line(b));
                // (it stands a little out of the shell, with its lower edge in shade, and goes flat as it is pressed)
                float lip = pill ? 0 : Math.Min(2, r * .09f) * (1 - dn / 4f); Shape(2.5f, rim); Shape(0, Dim(c, white ? .16f : .4f)); Shape(-lip, c, lip);
                if (text is "-" or "+") PlusMinus(d, text, l, t, r * .52f * u, Letter(b, letter)); else if (text != "") Say(d, l, t, text, 0, 0, px, Letter(b, letter));
            });
        }
        void Bean(string b, float from, Color off)
        {
            const float cx = 477.6f, cy = 151.2f, r = 64, wide = 30, sweep = 34; var (dn, lit) = State(b);
            (float X, float Y) End(float a) => (cx + r * MathF.Cos(a * MathF.PI / 180), cy + r * MathF.Sin(a * MathF.PI / 180));
            (float X, float Y)[] Shape(float w) { var (p, q) = (End(from), End(from + sweep)); return [.. ArcLine(cx, cy, r + w / 2, from, sweep, 20), .. ArcLine(q.X, q.Y, w / 2, from + sweep, 180, 14), .. ArcLine(cx, cy, r - w / 2, from + sweep, -sweep, 20), .. ArcLine(p.X, p.Y, w / 2, from + 180, 180, 14)]; }
            Still(g, $"padbean:{b}:{State(b)}", x + (cx - 100) * u, y + (cy - 100) * u, 200 * u, 200 * u, 2 * u, (d, l, t) =>
            {
                l -= (cx - 100) * u; t -= (cy - 100) * u;
                if (dn > 0) Fill(d, l, t, Shape(wide + 16), ArtworkTheme.Fade(lamp, .3f * dn / 4)); if (lit > 0) Fill(d, l, t, Shape(wide + 14), Line(b));
                Fill(d, l, t, Shape(wide + 5), edge); Fill(d, l, t, Shape(wide), Tone(b, off));
                var middle = End(from + sweep / 2); Say(d, l, t, b, middle.X, middle.Y, 22, Letter(b, OptInk));
            });
        }
        void Stick(string b, float cx, float cy, float r, float reach, (int X, int Y) at, Color cap, string letter = "")
        {
            float dx = (float)Math.Clamp(at.X / 32767.0, -1, 1), dy = (float)Math.Clamp(at.Y / 32767.0, -1, 1), far = MathF.Sqrt(dx * dx + dy * dy); if (far > 1) (dx, dy) = (dx / far, dy / far);
            var state = cube ? (0, 0) : State(b); float m = r + 12; int push = (int)MathF.Round(Math.Min(1, far) * 3);
            if (far > .2f)
            {   // (the rim lights toward where it is pushed, wider and brighter the further)
                float way = MathF.Atan2(dy, dx) * 180 / MathF.PI, half = 24 + 26 * Math.Min(1, far);
                Fill(g, x, y, [.. ArcLine(cx, cy, r + 20, way - half, 2 * half, 16), .. ArcLine(cx, cy, r + 12.5f, way + half, -2 * half, 16)], A(ArtworkTheme.Fade(lamp, .35f + .65f * Math.Min(1, far))));
            }
            // (the neck under it, then the cap, further along)
            Disc(g, x, y, cx + dx * reach * .45f, cy + dy * reach * .45f, r * .72f, A(letter != "" ? Dim(cap, .3f) : Dim(part, .2f)));
            Still(g, $"padstick:{kind}:{b}:{state}:{push}", x + (cx + dx * reach - m) * u, y + (cy + dy * reach - m) * u, 2 * m * u, 2 * m * u, 2 * u, (d, l, t) =>
            {
                Color c = ArtworkTheme.Mix(cube ? cap : Tone(b, cap), lamp, letter != "" ? 0 : push * .07f); l += m * u; t += m * u;
                if (state.Item2 > 0) Disc(d, l, t, 0, 0, r + 7, Line(b));
                Disc(d, l, t, 0, 0, r + 2.5f, cube ? Dim(cap, .55f) : edge); Disc(d, l, t, 0, 0, r, c);
                if (letter != "") { Say(d, l, t, letter, 0, 0, r * 1.05f, OptInk); return; }
                // (hollow in the middle; the GameCube's has rings)
                if (cube) foreach (float k in new[] { .74f, .5f, .26f }) { Disc(d, l, t, 0, 0, r * k + 1.2f, Dim(c, .2f)); Disc(d, l, t, 0, 0, r * k - 1.2f, c); }
                else { Disc(d, l, t, 0, 0, r * .78f, Dim(c, .3f)); Disc(d, l, t, 0, 0, r * .72f, Dim(c, .16f)); }
            });
        }
        // (the arms of a cross: only what is pressed or asked for is painted over it)
        void Arms(float cx, float cy, float a, float z)
        {
            foreach (var (b, dx, dy) in new[] { ("UP", 0f, -1f), ("DOWN", 0, 1), ("LEFT", -1, 0), ("RIGHT", 1, 0) })
            {
                var (dn, lit) = State(b); if (dn == 0 && lit == 0) continue;
                float m = (a + z) / 2, half = (a - z) / 2; var at = Box(cx + dx * m, cy + dy * m, dx != 0 ? half : z, dy != 0 ? half : z, 4);
                if (lit > 0) Fill(g, x, y, at, A(Line(b)), 4.5f, A(Line(b)));
                Fill(g, x, y, at, A(ArtworkTheme.Mix(cube ? pale : part, lamp, dn / 4f)));
            }
        }
        Color stick = Color.FromArgb(255, 78, 88, 100);
        if (cube)
        {
            Stick("LSTICK", 122.4f, 151.2f, 40, 12, left, pale); Stick("RSTICK", 397.6f, 280.8f, 27, 13, right, Lit(amber, .12f), "C");
            Arms(202.4f, 280.8f, 38, 12.5f);
            Button("PLUS", 300, 151.2f, 12, pale, OptInk, 0, "");
            Button("A", 477.6f, 151.2f, 35, Color.FromArgb(255, 24, 178, 148), Color.White, 38, "A"); Button("B", 410, 184.8f, 21.5f, Color.FromArgb(255, 228, 52, 62), Color.White, 25, "B");
            Bean("X", -31, pale); Bean("Y", -124, pale);
        }
        else if (sony)
        {
            Stick("LSTICK", 184, 212, 37, 11, left, stick); Stick("RSTICK", 416, 212, 37, 11, right, stick);
            // (four keys, each with its point toward the middle)
            foreach (var (b, dx, dy) in new[] { ("UP", 0f, -1f), ("DOWN", 0, 1), ("LEFT", -1, 0), ("RIGHT", 1, 0) })
            {
                (float X, float Y)[] key = Soft([.. new[] { (10f, 0f), (27, 16), (55, 16), (55, -16), (27, -16) }.Select(p => (96 + dx * p.Item1 - dy * p.Item2, 122 + dy * p.Item1 + dx * p.Item2))], 5);
                var lit = State(b).Asked > 0; if (lit) Fill(g, x, y, key, A(Line(b)), 6, A(Line(b)));
                Fill(g, x, y, key, A(Tone(b, white ? Color.White : part)), 2, A(white ? Color.FromArgb(255, 160, 171, 183) : edge));
                Poly(g, A(State(b).Down > 2 ? Color.White : Color.FromArgb(255, 140, 152, 165)), new[] { (47f, 0f), (38, 6), (38, -6) }.Select(p => (x + (96 + dx * p.Item1 - dy * p.Item2) * u, y + (122 + dy * p.Item1 + dx * p.Item2) * u)).ToArray());
            }
            foreach (var (b, px, py, c) in new[] { ("X", 504f, 78f, Color.FromArgb(255, 30, 160, 128)), ("B", 504, 166, Color.FromArgb(255, 70, 110, 205)), ("Y", 460, 122, Color.FromArgb(255, 206, 82, 154)), ("A", 548, 122, Color.FromArgb(255, 220, 62, 68)) }) Button(b, px, py, 21.5f, white ? Color.White : part, white ? c : Lit(c, .35f), 27, printed(b));
            Button("MINUS", 143, 46, 9, white ? Color.FromArgb(255, 176, 186, 197) : part, OptInk, 0, "", pill: true); Button("PLUS", 457, 46, 9, white ? Color.FromArgb(255, 176, 186, 197) : part, OptInk, 0, "", pill: true);
        }
        else if (xbox)
        {
            Stick("LSTICK", 122, 128, 37, 12, left, stick); Stick("RSTICK", 390, 246, 37, 12, right, stick);
            Arms(210, 246, 48, 17);
            foreach (var (b, px, py, c) in new[] { ("X", 478f, 95f, Color.FromArgb(255, 252, 204, 56)), ("B", 478, 187, Color.FromArgb(255, 122, 206, 88)), ("Y", 432, 141, Color.FromArgb(255, 96, 172, 250)), ("A", 524, 141, Color.FromArgb(255, 250, 98, 90)) }) Button(b, px, py, 22.5f, part, c, 28, printed(b));
            Button("MINUS", 249, 136, 13, part, Color.White, 0, ""); Button("PLUS", 351, 136, 13, part, Color.White, 0, "");
        }
        else
        {
            Stick("LSTICK", 130, 108, 35, 12, left, stick); Stick("RSTICK", 376, 192, 35, 12, right, stick);
            Arms(214, 192, 43, 15);
            foreach (var (b, px, py) in new[] { ("X", 466f, 63f), ("B", 466, 157), ("Y", 419, 110), ("A", 513, 110) }) Button(b, px, py, 21.5f, part, Color.White, 28, b);
            Button("MINUS", 218, 62, 13, part, Color.White, 0, "-"); Button("PLUS", 382, 62, 13, part, Color.White, 0, "+");
        }
    }
}
