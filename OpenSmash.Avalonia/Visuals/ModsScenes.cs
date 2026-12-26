// The big pictures on Mods, Plugins and Presets where there is no picture of the mod itself: one flat shape for what it is, on a
// plain field with a disc behind it, moving a little. In units of 100 to a side; the colors are the page's, black, white and yellow.
#nullable disable
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    /// <summary>which shape stands for a mod, by the category GameBanana has it in</summary>
    internal static string ModScene(string category)
    {
        string c = (category ?? "").ToLowerInvariant();
        bool Has(params string[] any) => any.Any(c.Contains);
        return Has("stage") ? "stages" : Has("skin", "costume") ? "skins" : Has("audio", "sound", "music", "voice") ? "audio" : Has("effect") ? "effects"
            : Has("moveset", "gameplay", "fighter") ? "moves" : c == "ui" || Has("hud", "interface", "menu") ? "ui" : "mods";
    }

    /// <summary>a mod's kind: what its files are, or else what its category says</summary>
    static string KindOf(ModInfo mod) => mod == null ? "mods" : mod.Kind != "" ? mod.Kind : ModScene(mod.Category);
    // (kept by name until the list changes: every row asks in every frame)
    readonly Dictionary<string, ModInfo> _modByName = []; (int, int) _modByNameFor = (-1, 0);
    int _modsAt;   // (counts how often the list of mods was put together)
    ModInfo ModByName(string name)
    {
        if (_modByNameFor != (_modsAt, _mods.Count)) { _modByName.Clear(); foreach (var m in _mods) _modByName.TryAdd(m.Name, m); _modByNameFor = (_modsAt, _mods.Count); }
        return _modByName.GetValueOrDefault(name);
    }
    internal bool ModIsOn(string name) => ModByName(name) is { Enabled: true };
    string KindOf(IEnumerable<string> names) => KindOf(names.Select(ModByName).FirstOrDefault(m => m != null));
    static string KindName(string kind) => kind switch
    {
        "skins" => UiLocaleText("Skins"), "stages" => UiLocaleText("Stages"), "audio" => UiLocaleText("Sounds"), "effects" => UiLocaleText("Effects"),
        "ui" => UiLocaleText("UI"), "moves" => UiLocaleText("Movesets"), _ => "",
    };

    /// <summary>its color: each kind has its own, as in ARCropolis' list</summary>
    static Color KindColor(string kind) => kind switch
    {
        "skins" => Color.FromArgb(255, 236, 61, 59), "stages" => Color.FromArgb(255, 44, 116, 232), "audio" => Color.FromArgb(255, 116, 72, 206), "effects" => Color.FromArgb(255, 240, 172, 24),
        "ui" => Color.FromArgb(255, 232, 70, 148), "moves" => Color.FromArgb(255, 244, 116, 32), _ => Color.FromArgb(255, 20, 150, 184),
    };
    // Its mark in one color, for the block at a row's start.
    void PaintKindMark(Graphics g, string kind, float x, float y, float z, Color c)
    {
        void Part(params (float X, float Y)[] at) => Poly(g, c, at.Select(p => (x + p.X * z / 100, y + p.Y * z / 100)).ToArray());
        switch (kind)
        {
            case "skins": Part((33, 12), (42, 21), (58, 21), (67, 12), (100, 32), (87, 55), (77, 49), (77, 90), (23, 90), (23, 49), (13, 55), (0, 32)); break;
            case "stages": Part((0, 50), (100, 50), (100, 62), (72, 84), (28, 84), (0, 62)); Part((10, 24), (42, 24), (42, 35), (10, 35)); Part((58, 24), (90, 24), (90, 35), (58, 35)); break;
            case "audio":
                Part((32, 14), (90, 4), (90, 24), (42, 32), (42, 80), (32, 80)); Part((80, 14), (90, 14), (90, 70), (80, 70));
                Part(ArcLine(27, 80, 15, 0, 360)); Part(ArcLine(75, 70, 15, 0, 360)); break;
            case "effects": Part((44, 4), (56, 40), (92, 54), (56, 66), (44, 100), (32, 66), (0, 54), (32, 40)); Part((84, 0), (89, 14), (100, 19), (89, 24), (84, 38), (79, 24), (68, 19), (79, 14)); break;
            case "ui": Part((0, 12), (100, 12), (100, 74), (0, 74)); Part((30, 82), (70, 82), (70, 92), (30, 92)); break;
            default: DrawMark(g, kind == "moves" ? "pad" : kind == "plugins" ? "plug" : kind == "presets" ? "presets" : "mods", (a, b) => new(x + a * z / 48, y + b * z / 48), c); break;
        }
    }

    void PaintModScene(Graphics g, string kind, float x, float y, float w, float h, float cx)
    {
        Color c = KindColor(kind), dark = ArtworkTheme.Mix(c, Color.FromArgb(255, 12, 14, 22), .62f), pale = ArtworkTheme.Mix(c, Color.White, .72f), yellow = Color.FromArgb(255, 255, 206, 48);
        using (var b = new SolidBrush(A(ArtworkTheme.Mix(c, Color.White, .88f)))) g.FillRectangle(b, x, y, w, h);
        // (slow and small: a rise and fall of about four seconds, everything else in step with it)
        double time = Now;
        float Wave(float seconds, float late = 0) => Life * (float)Math.Sin((time - late) * 2 * Math.PI / seconds);   // (Pace.cs: it comes to rest with the page)
        float unit = Math.Min(w * .8f, h) * .0068f, cy = y + h * .5f, lift = Wave(4) * 1.6f, turn = Wave(5.4f) * .022f;
        float disc = unit * (62 + Wave(4, .4f) * .8f);
        using (var b = new SolidBrush(A(pale))) g.FillEllipse(b, cx - disc, cy - disc, 2 * disc, 2 * disc);

        float lean = kind is "mods" or "plugins" ? -.21f : 0;
        float cos = MathF.Cos(lean + turn) * unit, sin = MathF.Sin(lean + turn) * unit;
        PointF At(float px, float py) => new(cx + (px - 50) * cos - (py - 50 + lift) * sin, cy + (px - 50) * sin + (py - 50 + lift) * cos);
        void Shape(Color color, params (float X, float Y)[][] lines)
        {
            using var p = new GraphicsPath(); p.Holes();
            foreach (var line in lines) p.AddPolygon(line.Select(q => At(q.X, q.Y)).ToArray());
            using var b = new SolidBrush(A(color)); g.FillPath(b, p);
        }
        (float, float)[] P(params (float, float)[] points) => points;
        (float, float)[] Box(float l, float t, float wide, float high) => [(l, t), (l + wide, t), (l + wide, t + high), (l, t + high)];
        (float, float)[] Dot(float px, float py, float r) => ArcLine(px, py, r, 0, 360);
        (float, float)[] Slab(float l, float t, float wide, float high, float r) =>
            [.. ArcLine(l + r, t + r, r, 180, 90), .. ArcLine(l + wide - r, t + r, r, 270, 90), .. ArcLine(l + wide - r, t + high - r, r, 0, 90), .. ArcLine(l + r, t + high - r, r, 90, 90)];
        (float, float)[] Spark(float px, float py, float r) => [.. Enumerable.Range(0, 8).Select(i => { float a = MathF.PI / 4 * i - MathF.PI / 2, q = i % 2 == 0 ? r : r * .3f; return (px + q * MathF.Cos(a), py + q * MathF.Sin(a)); })];

        switch (kind)
        {
            case "skins":
                Shape(c, P((33, 13), (41, 19), (50, 21), (59, 19), (67, 13), (76, 40), (76, 88), (24, 88), (24, 40)));
                Shape(dark, P((33, 13), (24, 46), (15, 51), (3, 30)));
                Shape(dark, P((67, 13), (76, 46), (85, 51), (97, 30)));
                Shape(yellow, P((24, 55), (76, 49), (76, 61), (24, 67)));
                break;
            case "stages":
                Shape(dark, P((12, 60), (88, 60), (68, 79), (52, 86), (32, 79)));
                Shape(c, Slab(4, 52, 92, 11, 3));
                Shape(yellow, Slab(15, 34 + Wave(3.4f) * 1.6f, 24, 6, 2));
                Shape(yellow, Slab(61, 34 + Wave(3.4f, .5f) * 1.6f, 24, 6, 2));
                Shape(yellow, Slab(38, 16 + Wave(3.4f, 1) * 1.6f, 24, 6, 2));
                break;
            case "audio":
                float beat = Wave(1.7f) * 1.4f;
                Shape(c, Box(35, 24 + beat, 7, 52)); Shape(c, Dot(29, 76 + beat, 13));
                Shape(c, Box(79, 16 - beat, 7, 52)); Shape(c, Dot(73, 68 - beat, 13));
                Shape(yellow, P((35, 20 + beat), (86, 11 - beat), (86, 26 - beat), (35, 35 + beat)));
                break;
            case "effects":
                Shape(c, Spark(46, 53, 42 + Wave(2.6f) * 1.6f));
                Shape(yellow, Spark(82, 22, 17 - Wave(2.6f) * 2));
                Shape(dark, Spark(84, 80, 11 + Wave(2.6f, .6f) * 1.6f));
                break;
            case "ui":
                Shape(dark, Slab(4, 12, 92, 62, 6), Slab(10, 18, 80, 50, 2)); Shape(Color.White, Slab(10, 18, 80, 50, 2));
                Shape(dark, Box(43, 74, 14, 9)); Shape(dark, Slab(29, 82, 42, 6, 3));
                Shape(pale, Box(17, 26, 28, 5), Box(17, 35, 20, 5));
                Shape(pale, Slab(17, 50, 30, 11, 2)); Shape(pale, Slab(53, 50, 30, 11, 2));
                Shape(c, Slab(17, 50, 24 + Wave(4) * 3, 11, 2)); Shape(yellow, Slab(53, 50, 16 - Wave(4) * 3, 11, 2));
                break;
            case "moves":
                Shape(c, Mark("pad")[0].Select(line => line.Select(q => (q.X * 2.05f + .8f, q.Y * 2.05f + 1)).ToArray()).ToArray());
                foreach (var (bx, by, n) in new[] { (35f, 18f, 0), (39, 22, 1), (35, 26, 2), (31, 22, 3) })   // (its buttons light up one after the other)
                    Shape(ArtworkTheme.Mix(yellow, Color.White, .8f * MathF.Max(0, Wave(4, n) * 4 - 3)), Dot(bx * 2.05f + .8f, by * 2.05f + 1, 4.9f));
                break;
            case "plugins":
                float apart = 5 + Wave(4, .4f) * 3;
                Shape(yellow, Box(35, 24 + apart, 8, 24), Box(57, 24 + apart, 8, 24));
                Shape(dark, Slab(20, 2, 60, 26, 6));
                Shape(c, P((22, 44 + apart), (78, 44 + apart), (78, 57 + apart), (62, 74 + apart), (38, 74 + apart), (22, 57 + apart)));
                Shape(dark, Slab(45, 74 + apart, 10, 26, 1));
                break;
            case "presets":
                float step = 15 + Wave(4, .4f) * 1.8f;
                foreach (var (color, i) in new[] { (dark, 1), (c, 0), (yellow, -1) })
                { float at = 50 + i * step; Shape(color, P((50, at - 25), (97, at), (50, at + 25), (3, at))); }
                break;
            default:   // two pieces that fit together
                float gap = 3.4f + Wave(4, .4f) * 2.2f;
                foreach (var (color, down) in new[] { (yellow, 32 + gap), (c, 0f) })
                    Shape(color, Mark("mods")[0].Select(line => line.Select(q => ((q.X - 24) * 1.16f + 50, (q.Y - 42 + down) * 1.16f + 50)).ToArray()).ToArray());
                break;
        }
    }
}
