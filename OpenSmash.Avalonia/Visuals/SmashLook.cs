// The look taken from the game's menus: slanted colour panels, a black help bar along the bottom, a colour band with the
// page's name at the top, slate rows, and a yellow and orange frame round what is selected. All of it is drawn here; none of
// the game's own pictures are used.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    static readonly Color Slate = Color.FromArgb(255, 46, 58, 66), SlateEdge = Color.FromArgb(255, 24, 31, 36), Pale = Color.FromArgb(255, 220, 227, 234);
    internal static readonly Color FrameYellow = Color.FromArgb(255, 255, 226, 60), FrameOrange = Color.FromArgb(255, 240, 128, 34);
    static readonly Color PlayRed = Color.FromArgb(255, 208, 38, 26), ModdedBlue = Color.FromArgb(255, 34, 98, 222), HdrGreen = Color.FromArgb(255, 42, 152, 62), PlayOrange = Color.FromArgb(255, 228, 146, 30);

    /// <summary>each page's own colour, as the game's menus have</summary>
    Color PageColor() => PageColor(_view);
    Color PageColor(string view) => view switch
    {
        ModsHome or "mods" or "mods_browser" or "setup_modding" or "presets" or DownloadsPage => ModsTeal,
        "news" => NewsYellow,
        "profile" or "replay" => Color.FromArgb(255, 214, 52, 110),
        "settings" or "rooms" => Color.FromArgb(255, 124, 36, 226),
        "friends" => PanelColor(_friendsPanel != "" ? _friendsPanel : "mods"),
        "play" => PanelColor(_playOpen != "" ? _playOpen : _playPanel != "" ? _playPanel : PlayMenus()[0].Id),
        _ => Color.FromArgb(255, 36, 106, 212),
    };

    // Colours for one part of a page (white on a panel's colour, white on the black bars), and the page's again after it.
    readonly struct Scheme : IDisposable
    {
        readonly ArtworkTheme _t; readonly Color _bg, _bg2, _bg3, _text, _muted, _dim, _button, _ready, _bad, _warn;
        public Scheme(ArtworkTheme t, Color bg, Color text, Color button)
        {
            _t = t; (_bg, _bg2, _bg3, _text, _muted, _dim, _button) = (t.Bg, t.Bg2, t.Bg3, t.Text, t.Muted, t.Dim, t.Second);
            t.Bg = bg; t.Bg2 = t.Mix(bg, text, .06f); t.Bg3 = t.Mix(bg, text, .12f); t.Text = text; t.Muted = t.Mix(bg, text, .86f); t.Dim = t.Mix(bg, text, .6f); t.Second = button;
            (_ready, _bad, _warn) = (t.Ready, t.Bad, t.Warn);
            if (ArtworkTheme.Luminance(text) > .5f) (t.Ready, t.Bad, t.Warn) = (Color.FromArgb(255, 70, 236, 130), Color.FromArgb(255, 255, 138, 128), Color.FromArgb(255, 255, 204, 64));
        }
        public void Dispose() { (_t.Bg, _t.Bg2, _t.Bg3, _t.Text, _t.Muted, _t.Dim, _t.Second) = (_bg, _bg2, _bg3, _text, _muted, _dim, _button); (_t.Ready, _t.Bad, _t.Warn) = (_ready, _bad, _warn); }
    }
    Scheme OnBlack() => new(ArtworkTheme, Color.Black, Color.White, Slate);

    void Poly(Graphics g, Color c, params (float X, float Y)[] at)
    {
        using var b = new SolidBrush(A(c));
        g.FillPolygon(b, at.Select(p => new PointF(p.X, p.Y)).ToArray());
    }
    static GraphicsPath PolyPath(params (float X, float Y)[] at)
    {
        var p = new GraphicsPath(); p.AddPolygon(at.Select(q => new PointF(q.X, q.Y)).ToArray()); return p;
    }

    // Thin slanted lines over a dark surface, as on the game's rows and bars.
    void Hatch(Graphics g, float x, float y, float w, float h, float alpha, float every = 6)
    {
        float s = _s, step = every * s;
        using var pen = new Pen(A(ArtworkTheme.Fade(Color.White, alpha)), Math.Max(1, 1.5f * s));
        for (float at = x - h; at < x + w; at += step)
        {   // (each line ends at the sides)
            float from = Math.Max(0, x - at), to = Math.Min(h, x + w - at);
            if (to > from) g.DrawLine(pen, at + from, y + h - from, at + to, y + h - to);
        }
    }

    // The light page behind everything but Play: two wide soft curves at the sides.
    void PaintBackdrop(Graphics g, int W, int H)
    {
        if (!IsInstaller && _view is "play" or ModsHome) return;   // (they cover all of it: PaintPlayPage, PaintModsHome)
        PaintBackdropOnce(g, W, H);   // (Skia is quicker at the large curves than at copying a kept picture of them)
    }
    void PaintBackdropOnce(Graphics g, int W, int H)
    {
        float s = _s, r = H * 1.5f;
        using var side = new SolidBrush(Color.FromArgb(255, 226, 228, 232));
        g.FillRectangle(side, 0, 0, W, H);
        using var mid = new SolidBrush(ArtworkTheme.Bg);
        float inset = 34 * s;
        var st = g.Save();
        g.SetClip(new RectangleF(0, 0, W / 2f + 1, H)); g.FillEllipse(mid, inset, H * .55f - r, 2 * r, 2 * r); g.Restore(st);
        st = g.Save();
        g.SetClip(new RectangleF(W / 2f, 0, W / 2f + 1, H)); g.FillEllipse(mid, W - inset - 2 * r, H * .55f - r, 2 * r, 2 * r); g.Restore(st);
    }

    // The yellow and orange frame of the selected row or button, round (x, y, w, h).
    void SelectFrame(Graphics g, float x, float y, float w, float h, float e = 1)
    {
        if (e <= 0) return;
        float s = _s, o = 7 * s, k = 3 * s;
        var (dx, dy) = ReferenceEquals(g, _screen) ? Nudge : (0, 0); (x, y) = (x + dx, y + dy);   // (Feel.cs; a kept picture stays at rest)
        using (var b = new LinearGradientBrush(new RectangleF(x - o, y - o, w + 2 * o, h + 2 * o), A(ArtworkTheme.Fade(FrameYellow, e)), A(ArtworkTheme.Fade(FrameOrange, e)), LinearGradientMode.Horizontal))
            g.FillRectangle(b, x - o, y - o, w + 2 * o, h + 2 * o);
        if (ReferenceEquals(g, _screen) && Breath is > .02f and var light) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .5f * light * e)))) g.FillRectangle(b, x - o, y - o, w + 2 * o, h + 2 * o);
        using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.Black, e)))) g.FillRectangle(b, x - k, y - k, w + 2 * k, h + 2 * k);
    }

    // The way back, in the page's corner.
    float BackWidth => Math.Max(Gutter - 18, 46) * _s;
    void PaintBack(Graphics g)
    {
        float s = _s, y = HeaderH * s + 1, w = BackWidth, h = 46 * s, hv = ArtworkTheme.Ease(Hov("nav:back", _hover == "nav:back"));
        Poly(g, ArtworkTheme.Mix(PageColor(), Color.White, .1f + .25f * hv), (0, y), (w, y), (w - 14 * s, y + h), (0, y + h - 8 * s));
        PaintBackArrow(g, (w - 14 * s) / 2, y + h / 2 - 1 * s);
        AddHit("nav:back", 0, y, w, h);
    }

    // A page's mark and name in a black corner, as the game's menus have it; with a colour, the way back before them
    // (`over`: how far it is lit up under the pointer).
    float CornerWidth(string title, bool back) => (back ? 58 + 24 : 40) * _s + (26 + 11 + 42) * _s + NameWidth(title, 23 * _s);
    void PaintCorner(Graphics g, string title, string mark, float top, Color? back = null, float over = 0)
    {
        float s = _s, h = 46 * s, z = 26 * s, px = 23 * s, w = CornerWidth(title, back != null), x = (back != null ? 58 + 24 : 40) * s;
        Poly(g, Color.FromArgb(255, 10, 8, 10), (0, top), (w, top), (w - 14 * s, top + h), (0, top + h));
        if (back is { } c)
        {
            Poly(g, ArtworkTheme.Mix(ArtworkTheme.Mix(c, Color.Black, .1f), Color.White, .3f * ArtworkTheme.Ease(over)), (0, top), (66 * s, top), (52 * s, top + h), (0, top + h));
            PaintBackArrow(g, 26 * s, top + h / 2);
        }
        DrawMark(g, mark, new Turn(z / 48, 0, x, top + (h - z) / 2).At, Color.White);
        PaintName(g, title, x + z + 11 * s + NameWidth(title, px) / 2, top + h / 2, px, Color.White, 0, Color.Transparent);
    }

    void PaintBackArrow(Graphics g, float cx, float cy)
    {
        float s = _s;
        foreach (string id in new[] { "nav:back", "play:back" })   // (it pulls to the left under the pointer, further while it is held down)
            if (_hov.TryGetValue(id, out float over)) cx -= (4 * ArtworkTheme.Ease(over) + (Down(id) ? 4 : 0)) * s;
        using (var pen = new Pen(A(Color.White), 4 * s))
        using (var p = new GraphicsPath()) { p.AddArc(cx - 4 * s, cy - 6 * s, 14 * s, 14 * s, -90, 180); g.DrawPath(pen, p); g.DrawLine(pen, cx - 5 * s, cy - 6 * s, cx + 4 * s, cy - 6 * s); }
        Poly(g, Color.White, (cx - 14 * s, cy - 6 * s), (cx - 4 * s, cy - 14 * s), (cx - 4 * s, cy + 2 * s));
    }

    float _bandEnd = 40;   // (how deep the band is at its right end: deeper where tabs hang in it, SettingsMenu.cs)
    // The black corner with the page's name and the page's colour running out to the right.
    void PaintBand(Graphics g, int W, string title, string? parent, float t)
    {   // (it changes only while its colour runs out to the right: one picture from then on)
        float top = MathF.Floor(HeaderH * _s) - 2;
        if (t < .35f) PaintBandOnce(g, W, title, parent, t);
        else g.DrawImage(Drawn($"band:{_view}:{title}:{parent}:{_bandEnd}:{_s}:{PageColor().ToArgb()}:{OpenSmash.Launcher.UiLocale.Language}", W, 90 * _s, (d, _, _) => { d.TranslateTransform(0, -top); PaintBandOnce(d, W, title, parent, 1); }), new RectangleF(0, top, W, MathF.Ceiling(90 * _s)), _alpha);
    }
    void PaintBandOnce(Graphics g, int W, string title, string? parent, float t)
    {
        float s = _s, y = HeaderH * s - 1, px = 25 * s;
        if (parent != null)   // (a long name in a narrow window: smaller, so that it keeps clear of the edge)
        { float all = ArtworkTheme.TextWidth(g, parent, FH(px)) + ArtworkTheme.TextWidth(g, title, FH(px)), room = W - Math.Max(Gutter * s, BackWidth + 12 * s) - 66 * s; if (all > room) px *= Math.Max(.6f, room / all); }
        // (a page of its own has its mark before its name; one under another has the way back in the corner)
        string mark = parent != null ? "" : _view == "settings" ? "gear" : IsInstaller ? "opt:wrench" : "";
        float x = mark != "" ? 40 * s : Math.Max(Gutter * s, BackWidth + 12 * s), z = mark == "" ? 0 : 28 * s;
        Color c = PageColor(), light = ArtworkTheme.Mix(c, Color.White, .45f);
        var f = FH(px);
        float pw = parent == null ? mark == "" ? 0 : z + 12 * s : ArtworkTheme.TextWidth(g, parent, f) + 34 * s, w = pw + ArtworkTheme.TextWidth(g, title, f);
        float end = Math.Max(x + w + 40 * s, 300 * s), grow = ArtworkTheme.Ease(Clamp01(t / .35f));
        // (the band: darker by the corner, with a few flat pieces that catch the light, as if it were folded)
        float low = _bandEnd * s, far = Math.Max(1, W * grow);
        (float X, float Y)[] band = [(0, y), (W, y), (W, y + low), (0, y + 60 * s)];
        using (var path = PolyPath(band)) using (var b = new LinearGradientBrush(new RectangleF(0, y, W, 62 * s), A(ArtworkTheme.Mix(c, Color.Black, .3f)), A(ArtworkTheme.Mix(c, Color.White, .06f)), LinearGradientMode.Horizontal)) g.FillPath(b, path);
        using (var path = PolyPath(band))
        {
            var st = g.Save(); g.SetClip(path, CombineMode.Intersect);
            float from = end + 40 * s, room = far - from; Color shine = ArtworkTheme.Mix(Vivid(c), Color.White, .22f);
            void Fold(float a, float b, float c2, float d, float k) => Poly(g, ArtworkTheme.Fade(shine, k), (from + room * a, y), (from + room * b, y), (from + room * c2, y + 62 * s), (from + room * d, y + 62 * s));
            Fold(0, .3f, .02f, -.12f, .34f); Fold(.3f, .62f, .5f, .02f, .16f); Fold(.74f, .8f, .52f, .5f, .5f); Fold(.8f, 1.02f, 1.02f, .9f, .26f);
            g.Restore(st);
        }
        Poly(g, Color.Black, (0, y), (end + 74 * s, y), (end, y + 52 * s), (0, y + 82 * s));
        float ty = y + 8 * s, th = 38 * s;
        if (parent != null)
        {
            ArtworkTheme.Label(g, parent, f, A(light), x, ty, th);
            Poly(g, ArtworkTheme.Fade(Color.White, .7f), (x + pw - 23 * s, ty + th / 2 - 6 * s), (x + pw - 13 * s, ty + th / 2), (x + pw - 23 * s, ty + th / 2 + 6 * s));
        }
        if (mark != "") DrawMark(g, mark, (px2, py) => new(x + px2 * z / 48, ty + (th - z) / 2 + py * z / 48), Color.White);
        ArtworkTheme.Label(g, title, f, A(Color.White), x + pw, ty, th);
    }

    // The black top of a question's box, with the page's colour cut in at its right.
    void PromptHead(Graphics g, string title, float x, float y, float w, float s, float high = 60)
    {
        float h = high * s;
        using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, x, y, w, h);
        Poly(g, ArtworkTheme.Accent, (x + w * .74f, y), (x + w, y), (x + w, y + h), (x + w * .74f - 26 * s, y + h));
        var st = g.Save(); g.SetClip(new RectangleF(x, y, w * .7f, h), CombineMode.Intersect); Hatch(g, x, y, w * .7f, h, .06f); g.Restore(st);
        float px = 25 * s, room = w * .7f - 40 * s; string text = UiLocaleText(title); px *= Math.Clamp(room / Math.Max(1, WordWidth(text, px)), .6f, 1);
        while (text.Length > 1 && WordWidth(text, px) > room * 1.02f) text = text.TrimEnd('\u2026')[..^1].TrimEnd() + "\u2026";
        PaintWord(g, text, x + 34 * s + WordWidth(text, px) / 2, y + h / 2, px, Color.White);
    }

    string _help = "";
    // The line about what is selected, along the bottom of every page; who is online at its right end on Play.
    void PaintHelpBar(Graphics g, int W, int H)
    {
        float s = _s, h = StatusH * s, y = H - h * (1 - BarAway);   // (Feel.cs)
        using var _ = OnBlack(); CantHelp();   // (CantUse.cs)
        g.DrawImage(Drawn("helpbar:" + s, W, h, (d, w, h) => { using (var b = new SolidBrush(Color.Black)) d.FillRectangle(b, 0, 0, w, h); Hatch(d, 0, 0, w, h, .07f); }), new RectangleF(0, MathF.Round(y), W, MathF.Ceiling(h)), 1);
        if (_view == "play" && _playOpen == "" && ShadersFailed) _help = "The shaders could not be prepared.";   // (said before a panel is opened; its Try again is on the next page: ShaderProgress.cs)
        if (_folders != null || _board != null || HasPrompt) _help = "";   // (FolderBoard.cs, PadBoard.cs, Questions.cs: only their buttons, not a line about the page under them)
        // (one line goes, then the next comes, over a tenth of a second: never one over the other)
        if (_help != _helpShown) (_helpWas, _helpShown, _helpAt) = (_helpShown, _help, Now);
        float fade = Clamp01((float)(Now - _helpAt) / .1f); if (fade < 0 || FrozenTime != null && !WipeWhenFrozen) fade = 1;
        // (all the room there is while no line stands beside them; else enough of it is left for that line, in two rows, in a narrow window)
        // (a job's ring at the bar's end takes its part first: in a narrow window the least needed button gives way, not the line)
        float free = W - CornerWidth(W) - 40 * s - _ringWide, most = _help == "" || _view == "replay" ? free - (_view == "play" && W > 1050 * s ? 620 * s : 0) : Math.Min((OnPadPage ? 620 : 460) * s, free - (IsInstaller ? 0 : 200 * s));
        if (IsInstaller) most = Math.Min(most, W - CornerWidth(W) - 60 * s - ArtworkTheme.TextWidth(g, _help, FB(21 * s * .8f)));   // (setup's narrow windows: what to do goes before the keys)
        float hints = PaintHints(g, 28 * s, y + h / 2, most);   // (PadSigns.cs)
        if (fade < .3f) PaintHelpLine(g, _helpWas, W, y, h, 1 - fade / .3f, hints);
        else PaintHelpLine(g, _help, W, y, h, (fade - .3f) / .7f, hints);
        if (_view == "play" && W > 1050 * s && _jobUp < 1)   // (work that goes on takes its place: Feel.cs)
        {
            float was = _alpha; _alpha *= 1 - _jobUp; PaintOnlineLine(g, W - 28 * s, y, h); _alpha = was;
        }
    }
    string _helpShown = "", _helpWas = ""; double _helpAt = -1;
    void PaintHelpLine(Graphics g, string help, int W, float y, float h, float alpha, float after = 0)
    {
        float s = _s;
        if (help != "")
        {
            bool online = _view == "play" && W > 1050 * s;
            float corner = CornerWidth(W) + _ringWide, room = W - corner - Math.Max(0, after - 28 * s) - 56 * s - (online ? 620 * s : 0);   // (SettingsMenu.cs)
            var (f, text) = FitNav(g, help, 21 * s, room, false);
            foreach (float less in new[] { 17.5f, 14.5f }) if (text != help) (f, text) = FitNav(g, help, less * s, room, false);   // (all of it, a little smaller, before any of it is cut off)
            if (text != help && PaintHelpLines(g, UiLocaleText(help), room, W - corner - (online ? 620 * s : 0) - room / 2 - 28 * s, y, h, alpha)) return;
            // (in the middle of the bar, moved over only as far as the buttons at the left need: it stays about where it was when
            // these change with the controller)
            float wide = ArtworkTheme.TextWidth(g, text, f), from = after > 0 ? Math.Clamp(2 * (after + 14 * s) + wide - (W - corner), 0, Math.Max(0, W - corner - wide - 8 * s)) : 0;
            if (!PaintHelpWithKey(g, text, f, ArtworkTheme.Fade(Color.White, alpha), from, y, h, W - corner - from))   // (PadSigns.cs)
                ArtworkTheme.Label(g, text, f, ArtworkTheme.Fade(Color.White, alpha), from, y, h, 0, StringAlignment.Center, W - corner - from);
        }
    }

    // A help text too long for one line even when small: two of about the same length, in the middle of the room it has.
    bool PaintHelpLines(Graphics g, string help, float room, float middle, float y, float h, float alpha)
    {
        static bool Wide(char c) => c >= 0x2e80 && c is not ('\u3001' or '\u3002' or '\u30fc' or '\uff01' or '\uff09' or '\uff0c' or '\uff1a' or '\uff1f' or '\u300d');
        foreach (float px in new[] { 15f, 13.5f, 12f, 11f })
        {
            var f = FB(px * _s); float best = room; (string First, string Then)? lines = null;
            for (int i = 1; i < help.Length; i++)
            {   // (at a space, or before a sign of a language that has none)
                if (help[i] != ' ' && !(Wide(help[i]) && help[i - 1] >= 0x2e80)) continue;
                string first = help[..i].TrimEnd(), then = help[i..].TrimStart();
                float wide = Math.Max(ArtworkTheme.TextWidth(g, first, f, 0, false), ArtworkTheme.TextWidth(g, then, f, 0, false));
                if (wide <= best) { best = wide; lines = (first, then); }
            }
            if (lines is not var (one, two)) continue;
            Color ink = ArtworkTheme.Fade(Color.White, alpha); float line = px * 1.25f * _s, top = y + h / 2 - line;
            ArtworkTheme.Label(g, one, f, ink, middle - room / 2, top, line, 0, StringAlignment.Center, room);
            ArtworkTheme.Label(g, two, f, ink, middle - room / 2, top + line, line, 0, StringAlignment.Center, room);
            return true;
        }
        return false;
    }

    // One row of a list as the game draws it: dark, with a slanted pale end that is `end` wide; framed when it is selected.
    void RowBar(Graphics g, float x, float y, float w, float h, bool on, float end = 0, float hover = 0, Color? dark = null)
    {
        float s = _s, cut = Math.Min(h * .4f, 18 * s), split = x + w - end;
        if (on) SelectFrame(g, x, y, w, h);
        else using (var b = new SolidBrush(A(SlateEdge))) g.FillRectangle(b, x - 1.5f * s, y - 1.5f * s, w + 3 * s, h + 3 * s);
        if (end > 0) using (var b = new SolidBrush(A(on ? Color.White : Pale))) g.FillRectangle(b, x, y, w, h);
        using var p = end > 0 ? PolyPath((x, y), (split + cut / 2, y), (split - cut / 2, y + h), (x, y + h)) : PolyPath((x, y), (x + w, y), (x + w, y + h), (x, y + h));
        using (var b = new SolidBrush(A(dark ?? (on ? ArtworkTheme.Accent : ArtworkTheme.Mix(Slate, Color.White, .12f * hover))))) g.FillPath(b, p);
        var st = g.Save(); g.SetClip(p, CombineMode.Intersect); Hatch(g, x, y, w - end + cut, h, .06f); g.Restore(st);
    }

    // An open list over the page: a black edge, the current line yellow and the one under the pointer pale.
    static readonly Color PillYellow = Color.FromArgb(255, 255, 204, 64), PillInk = Color.FromArgb(255, 34, 30, 20);
    void ListBox(Graphics g, float x, float y, float w, float h)
    {
        float k = 2.5f * _s;
        using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, x - k, y - k, w + 2 * k, h + 2 * k);
        using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillRectangle(b, x, y, w, h);
    }
    void ListLine(Graphics g, float x, float y, float w, float h, bool current, bool hot)
    {
        if (!current && !hot) return;
        using var b = new SolidBrush(A(current ? PillYellow : Pale));
        g.FillRectangle(b, x + 4 * _s, y, w - 8 * _s, h);
    }

    // (round corners and heavy words, as Settings' choices have: OptPill)
    void PaintPill(Graphics g, string name, float x, float y, float w, float h, bool on, bool enabled, bool arrow = false)
    {
        float s = _s, k = enabled ? 1 : .45f, end = arrow ? 26 * s : 0;
        if (on) PillPlate(g, ArtworkTheme.Fade(Color.Black, k), x, y, w, h, 2.5f * s);
        PillPlate(g, on ? ArtworkTheme.Fade(PillYellow, enabled ? 1 : .6f) : Color.FromArgb(255, 176, 184, 190), x, y, w, h);
        PillWord(g, name, x + (arrow ? 4 * s : 0), y, w - end, h, on ? PillInk : Color.FromArgb(255, 66, 73, 78));
        if (arrow) Poly(g, Color.FromArgb(255, 34, 30, 20), (x + w - 24 * s, y + h / 2 - 3.5f * s), (x + w - 12 * s, y + h / 2 - 3.5f * s), (x + w - 18 * s, y + h / 2 + 4 * s));
    }
    void PillPlate(Graphics g, Color c, float x, float y, float w, float h, float wider = 0)
    {
        using var p = ArtworkTheme.RoundRect(x - wider, y - wider, w + 2 * wider, h + 2 * wider, 4 * _s + wider * .6f);
        using var b = new SolidBrush(A(c)); g.FillPath(b, p);
    }
    void PillWord(Graphics g, string name, float x, float y, float w, float h, Color ink)
    {
        if (name == "") return;
        float px = 16 * _s, room = w - 12 * _s, tw = WordWidth(name, px);
        if (tw > room) px *= Math.Max(.62f, room / tw);   // (smaller before it is cut: "Désactivé" in a switch)
        string text = UiLocaleText(name);
        while (text.Length > 1 && WordWidth(text, px) > room * 1.02f) text = text.TrimEnd('…')[..^1].TrimEnd() + "…";
        PaintWord(g, text, x + w / 2, y + h / 2, px, ink);
    }
}
