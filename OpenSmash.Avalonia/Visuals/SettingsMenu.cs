// Settings as the game's Options: it opens on large tiles, one for each page, and a page is a list of rows with a mark, the
// name on a dark slanted end and the choices beside it, the current one yellow. What the pages are drawn with is here; the
// rows themselves are laid out in DetailsArtwork.cs PaintSettings.
using System.Drawing;
using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    bool _settingsOpen;         // (one of its pages is open; else the tiles are shown)
    double _settingsPageAt;     // (when the tiles or the page came up, and which way: 1 further in, -1 back out)
    int _settingsWay = 1;
    static readonly Color OptInk = Color.FromArgb(255, 45, 57, 66), OptSlate = Color.FromArgb(255, 47, 60, 69), OptPale = Color.FromArgb(255, 222, 229, 237), OptBlock = Color.FromArgb(255, 197, 209, 217);
    Color OptMark => ArtworkTheme.Mix(PageColor(), Color.Black, .38f);

    void OpenSettingsPage(int tab)
    {
        CommitEdit(); _hover = "";
        bool same = _settingsOpen && TabGroup(tab) == TabGroup(_settingsTab); int was = _settingsTab;
        if (same && tab == was) return;
        _settingsTab = tab; _settingsOpen = true; _settingsScroll = 0; _openDropdownKey = null; _sel = SettingsSide ? RowLast(tab) : SectionStart(tab); _rowReveal = SettingsSide && !_sideColumn;   // (SettingsRowLast.cs)
        MoveSettings(same ? Math.Sign(tab - was) : 1); FollowPadPage();   // (ControllerArtwork.cs)
    }
    void CloseSettingsPage()
    {
        CommitEdit(); StopWaiting();
        if (SettingsSide) { _sideColumn = true; _openDropdownKey = null; _hover = ""; return; }   // (SettingsColumn.cs)
        _settingsOpen = false; _openDropdownKey = null; _hover = "";
        MoveSettings(-1); FollowPadPage();
    }

    // From the tiles to a page and back: what was there leaves the way the rest goes, quickly, as the new one comes in.
    Bitmap? _settingsLeaving;
    void MoveSettings(int way)
    {
        _settingsLeaving?.Dispose();
        _settingsLeaving = SettingsSide || _calm || _frame == null || FrozenTime != null && !WipeWhenFrozen ? null : CopyFrame();
        (_settingsPageAt, _settingsWay) = (Now, way);
    }
    void PaintSettingsLeaving(Graphics g, int W, int H)
    {
        if (_settingsLeaving == null) return;
        float s = _s, t = (float)(Now - _settingsPageAt) / (IsInstaller ? .06f : .11f), top = (HeaderH + (IsInstaller ? 84 : 0)) * s, bottom = H - (StatusH + (SetupTabbed ? 112 : 0)) * s;
        if (t >= 1 || _settingsLeaving.Width != W || _settingsLeaving.Height != H) { _settingsLeaving.Dispose(); _settingsLeaving = null; return; }
        // (setup's large corner button stands in the bar too, which stays: it goes at once, not in half)
        float notch = IsInstaller && !SetupTabbed ? Math.Min(520 * s, W * .66f) : 0, low = bottom - 64 * s; using var seen = PolyPath((0, top), (W, top), (W, low), (W - notch, low), (W - notch, bottom), (0, bottom));
        var st = g.Save(); g.SetClip(seen, CombineMode.Intersect);
        g.DrawImage(_settingsLeaving, new RectangleF(-_settingsWay * 130 * s * t * t, 0, W, H), 1 - t);
        g.Restore(st);
    }

    // How far a part of the page has come in: as one piece in the game, in a sixth of a second, from the right on the way in and
    // from the left on the way back; here each part is a hair behind the one over it.
    // (in setup, where the page before is seen to leave, that has gone by then: never one over the other)
    float SettingsIn(int i) => ArtworkTheme.Ease(Clamp01((float)(Now - _settingsPageAt - (IsInstaller && !SettingsSide ? .045 : 0) - Math.Min(i, 9) * .006) / .17f));
    // (the chosen row or tile leans the way it was pushed and could not go: Feel.cs; by whole pixels, its letters stay sharp)
    void Lean(Graphics g) { var (dx, dy) = Nudge; if (_keys) g.TranslateTransform(MathF.Round(dx), MathF.Round(dy)); }
    // Held down, a button is drawn a little smaller, about its middle (as Feel.cs Pressable, for what is painted here). Until the caller restores.
    void Sink(Graphics g, string id, float x, float y, float w, float h, float k = .965f)
    {
        if (!Down(id)) return;
        g.TranslateTransform((x + w / 2) * (1 - k), (y + h / 2) * (1 - k)); g.ScaleTransform(k, k);
    }
    GraphicsState PushIn(Graphics g, int i)
    {
        float e = SettingsIn(i);
        var st = g.Save();
        g.TranslateTransform((SettingsSide ? 40 : _settingsWay * 150) * _s * (1 - e), 0);
        _alpha = Math.Min(1, e * 1.6f); if (SettingsSide) _alpha = .3f + .7f * _alpha;   // (never an empty side while the categories are gone through)
        return st;
    }

    // Since when the thing under the frame has had it: the frame grows out from it. (Not when a page comes up.)
    string _optId = ""; double _optAt = -10;
    float OptSince(string id)
    {
        if (id != _optId) { _optAt = Now - Math.Max(_settingsPageAt, _viewAt) < .3 || _optId == "" ? -10 : Now; _optId = id; }
        return (float)(Now - _optAt);
    }

    // The same for the buttons, which are not rows: they light up as the rows do when they are chosen, and blink when they are pressed.
    string _buttonOn = ""; bool _buttonSeen; double _buttonAt = -10;
    void ButtonsSeen() { if (!_buttonSeen) _buttonOn = ""; _buttonSeen = false; }   // (after each painting: by the frames, not by the time, as nothing is painted while the page rests)
    float ButtonLight(string id, bool chosen)
    {
        if (!chosen || !Lively) return Flash(id);
        if (id != _buttonOn) (_buttonOn, _buttonAt) = (id, Now - Math.Max(_settingsPageAt, _viewAt) < .3 ? -10 : Now);
        _buttonSeen = true;
        return Math.Max(Flash(id), .6f * (1 - Clamp01((float)(Now - _buttonAt) / .16f)));
    }

    // The frame of the selected row or tile: light runs along it, between yellow and orange. (The game's reaches an eighth of
    // a row's height out from it; round the low rows beside the categories it is as much thinner, clear of the rows and the
    // heading next to it.)
    void OptFrame(Graphics g, float x, float y, float w, float h, float since)
    {
        float s = _s * (SettingsSide && !IsInstaller && h < 50 * _s ? .74f : 1), o = (ArtworkTheme.Ease(Clamp01(since / .09f)) - 1) * 6 * s, wave = .5f + .5f * Life * MathF.Sin((float)(Now % 100) * 2.4f);
        Color gold = Color.FromArgb(255, 255, 232, 74), copper = Color.FromArgb(255, 206, 122, 34);
        for (int i = 4; i > 0; i--) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.Black, .045f)))) { float k = 12 * s + o + i * 1.6f * s; using var ring = Ring(x, y + 2 * s, w, h, k, 8 * s + o); g.FillPath(b, ring); }
        float d = 12 * s + o;
        using (var b = new LinearGradientBrush(new RectangleF(x - d, y - d, w + 2 * d, h + 2 * d), A(ArtworkTheme.Mix(copper, gold, wave)), A(ArtworkTheme.Mix(gold, copper, wave)), LinearGradientMode.Horizontal)) using (var ring = Ring(x, y, w, h, d, 4 * s)) g.FillPath(b, ring);
        using (var b = new SolidBrush(A(Color.Black))) using (var ring = Ring(x, y, w, h, 5 * s, -8 * s)) g.FillPath(b, ring);
    }
    void OptFlash(Graphics g, float x, float y, float w, float h, float since)
    {
        if (since >= .16f) return;
        using var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .6f * (1 - since / .16f)))); g.FillRectangle(b, x, y, w, h);
    }
    // The thin edge and the soft shade under what is not selected.
    void OptEdge(Graphics g, float x, float y, float w, float h, float k = 1)
    {
        float s = _s, e = 2 * s;
        for (int i = 3; i > 0; i--) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.Black, .05f * k)))) g.FillRectangle(b, x - e - i * s * .7f, y - e + 2 * s, w + 2 * e + 2 * i * s * .7f, h + 2 * e + i * s);
        using (var b = new SolidBrush(A(ArtworkTheme.Mix(ArtworkTheme.Bg, OptInk, k)))) g.FillRectangle(b, x - e, y - e, w + 2 * e, h + 2 * e);
    }
    void DrawMarkIn(Graphics g, string kind, float x, float y, float size, Color c) { float u = size / 48; DrawMark(g, kind, (px, py) => new(x + px * u, y + py * u), c); }

    // ---- the tiles ----
    string PageHelp(string page) => page switch
    {
        "Game" => "Language, volume and game files.",
        "Display & Graphics" => "Window and picture quality.",
        "Controls" => "Controllers, keyboard and sticks.",
        "Online" => "Servers, your name and input delay.",
        "Privacy" => "Choose which reports are sent.",
        ManageInstallGroup => "Update OpenSmash or move its files.",
        "Update" => "Get the newest OpenSmash.",
        "DLC" => "See and add your DLC.",
        "Storage" => "Where the game's files are.",
        ArenaTab => "Its version, settings and files.",
        _ => "",
    };
    int[] SettingsTiles() => SettingsGroupStarts();
    int SettingsTileAt() { var tiles = SettingsTiles(); int at = Array.FindIndex(tiles, t => TabGroup(t) == TabGroup(Math.Clamp(_settingsTab, 0, _settingsTabs.Length - 1))); return Math.Max(0, at); }
    string TileId(int t) => SettingsGroupMembers(t).Length > 1 ? $"tabg:{t}" : $"tab:{t}";
    int _settingsTileCols = 2;

    void PaintSettingsTiles(Graphics g, int W, int H)
    {
        float s = _s, wide = W / s;
        PaintSectionHead(g, "Settings");
        var tiles = SettingsTiles();
        int n = tiles.Length, cols = _settingsTileCols = wide < 900 ? 1 : 2, rows = (n + cols - 1) / cols;
        float top = 148, bottom = 720 - StatusH, colGap = 46, rowGap = cols == 1 ? 20 : rows > 3 ? 22 : 31;
        float w = cols == 1 ? Math.Min(620, wide - 84) : Math.Min(486, (wide - 2 * 60 - colGap) / 2), h = Math.Min(cols == 1 ? 72 : 132, (bottom - top - 56 - rowGap * (rows - 1)) / rows);
        float x0 = (wide - w * cols - colGap * (cols - 1)) / 2, y0 = top + (bottom - top - h * rows - rowGap * (rows - 1)) * .42f;
        int chosen = Array.FindIndex(tiles, t => TileId(t) == _hover); if (chosen < 0) chosen = SettingsTileAt(); else _settingsTab = tiles[chosen];
        float since = OptSince(TileId(tiles[chosen]));
        foreach (int i in Enumerable.Range(0, n).OrderBy(i => i == chosen))
        {
            string id = TileId(tiles[i]), name = TabGroup(tiles[i]);
            float x = (x0 + i % cols * (w + colGap)) * s, y = (y0 + i / cols * (h + rowGap)) * s;
            if (Later) continue;
            var st = PushIn(g, i); if (i == chosen) Lean(g);
            Sink(g, id, x, y, w * s, h * s); PaintSettingsTile(g, name, x, y, w * s, h * s, i == chosen, since);
            PopFade(g, st);
            if (i == chosen) _help = OpenSmash.Launcher.UiLocale.Text(PageHelp(name));
            AddHit(id, x, y, w * s, h * s);
        }
    }

    void PaintSettingsTile(Graphics g, string name, float x, float y, float w, float h, bool on, float since)
    {
        float s = _s;
        if (on) { float k = 5 * s; (x, y, w, h) = (MathF.Round(x - k), MathF.Round(y - k), MathF.Round(w + 2 * k), MathF.Round(h + 2 * k)); OptFrame(g, x, y, w, h, since); }
        Still(g, "tile:" + name + on, x, y, w, h, 8 * s, (d, l, t) => PaintSettingsTile(d, name, l, t, w, h, on));
        if (on) OptFlash(g, x, y, w, h, since);
    }
    void PaintSettingsTile(Graphics g, string name, float x, float y, float w, float h, bool on)
    {
        float s = _s;
        if (!on) OptEdge(g, x, y, w, h);
        Color body = on ? Vivid(PageColor()) : OptPale;
        using (var b = new SolidBrush(A(body))) g.FillRectangle(b, x, y, w, h);
        if (on) Hatch(g, x + h, y, w - h, h, .1f, 7);
        // (the block with the mark: its edge is the rim of a gear)
        float t = Math.Min(h, 132 * s);
        float[] ex = [1.03f, .94f, 1.02f, 1.16f, 1.16f, 1.02f, .94f, 1.03f], ey = [0, .215f, .335f, .36f, .64f, .665f, .785f, 1];
        var rim = new List<(float, float)> { (x, y) };
        for (int i = 0; i < 8; i++) rim.Add((x + ex[i] * t, y + ey[i] * h));
        rim.Add((x, y + h));
        var clip = g.Save(); g.SetClip(new RectangleF(x, y, w, h), CombineMode.Intersect);
        if (on) Hatch(g, x, y, w, h, .1f, 7);
        Poly(g, on ? Color.Black : OptBlock, rim.ToArray());
        g.Restore(clip);
        float z = t * .56f;
        DrawMarkIn(g, PageMark(name), x + t * .47f - z / 2, y + (h - z) / 2, z, on ? Color.White : OptMark);
        // the name, in the middle of what is left; on two lines when that is larger
        float left = x + 1.2f * t + 10 * s, room = w - 1.2f * t - 34 * s, px = Math.Min(46 * s, h * .42f);
        string label = UiLocaleText(name); string[] lines = [label];
        float one = Math.Min(px, px * room / Math.Max(1, NameWidth(label, px)));
        var words = label.Split(' ');
        if (one < px * .84f && words.Length > 1 && h > 90 * s)
        {
            var best = Enumerable.Range(1, words.Length - 1).Select(c => new[] { string.Join(' ', words[..c]), string.Join(' ', words[c..]) }).MinBy(l => l.Max(q => NameWidth(q, px)))!;
            float two = Math.Min(px * .84f, px * room / best.Max(q => NameWidth(q, px)));
            if (two > one) (lines, one) = (best, two);
        }
        for (int i = 0; i < lines.Length; i++)
            PaintName(g, lines[i], left + room / 2, y + h / 2 + (i - (lines.Length - 1) / 2f) * one * 1.1f, one, on ? Color.White : OptInk, on ? 1 : 0, Color.Transparent);
    }

    // The keys on the tiles.
    bool HandleSettingsTilesKey(Key key)
    {
        var tiles = SettingsTiles(); int n = tiles.Length, at = SettingsTileAt(), cols = _settingsTileCols;
        if (key == Key.Enter) { _keys = true; Activate(TileId(tiles[at])); return true; }
        int to = key switch { Key.Up => at - cols, Key.Down => at + cols, Key.Left => cols == 1 ? -1 : at % cols > 0 ? at - 1 : -1, Key.Right => cols == 1 ? -1 : at % cols < cols - 1 ? at + 1 : -1, _ => -99 };
        if (to == -99) return false;
        if (key == Key.Down && to >= n && at / cols < (n - 1) / cols) to = n - 1;
        _keys = true; _hover = "";
        if (to >= 0 && to < n) _settingsTab = tiles[to]; else Bump(key);
        return true;
    }

    // ---- the rows ----
    // One row: dark with its mark and name up to `split`, pale after it; the selected one in the page's colour, white, framed.
    // Returns nothing to lay out: the caller puts the choices on the pale end.
    void OptRow(Graphics g, float x, float y, float w, float h, float split, string mark, string[] names, float px, bool on, float since, bool enabled = true)
    {
        (x, y, split) = (MathF.Round(x), MathF.Round(y), split + MathF.Round(x) - x);
        if (on) OptFrame(g, x, y, w, h, since);
        float at = split - x;
        Still(g, $"row:{mark}:{string.Join('/', names)}:{px}:{at}:{on}:{enabled}", x, y, w, h, 8 * _s, (d, l, t) => OptRowBody(d, l, t, w, h, l + at, mark, names, px, on, enabled));
    }
    void OptRowBody(Graphics g, float x, float y, float w, float h, float split, string mark, string[] names, float px, bool on, bool enabled)
    {
        float s = _s, cut = h * .42f;
        if (!on) OptEdge(g, x, y, w, h, enabled ? 1 : .5f);
        using (var b = new SolidBrush(A(on ? Color.White : OptPale))) g.FillRectangle(b, x, y, w, h);
        Color dark = on ? Vivid(PageColor()) : enabled ? OptSlate : ArtworkTheme.Mix(OptSlate, OptPale, .45f);
        using (var p = PolyPath((x, y), (split + cut / 2, y), (split - cut / 2, y + h), (x, y + h)))
        {
            using (var b = new SolidBrush(A(dark))) g.FillPath(b, p);
            var st = g.Save(); g.SetClip(p, CombineMode.Intersect); Hatch(g, x, y, split - x + cut, h, on ? .1f : .055f, 7); g.Restore(st);
        }
        float left = x + h * .3f;
        if (mark != "")
        {
            float z = h * .6f;
            DrawMarkIn(g, mark, left, y + (h - z) / 2, z, on ? Color.White : ArtworkTheme.Fade(OptPale, enabled ? 1 : .7f));
            left += z + h * .34f;
        }
        for (int i = 0; i < names.Length; i++)
            PaintWord(g, names[i], left + WordWidth(names[i], px) / 2, y + h / 2 + (i - (names.Length - 1) / 2f) * px * 1.06f, px, on ? Color.White : ArtworkTheme.Fade(Color.FromArgb(255, 228, 234, 242), enabled ? 1 : .8f), on ? 1 : 0);
    }
    // The lettering of the rows and their choices: as the names (PlayArtwork.cs), a little wider apart, as in the game.
    readonly Dictionary<string, (GraphicsPath Path, float W)> _spaced = [];
    (GraphicsPath Path, float W) SpacedPath(string text)
    {
        text = UiLocaleText(text);
        string key = OpenSmash.Launcher.UiLocale.Language + text;
        if (_spaced.TryGetValue(key, out var known)) return known;
        return _spaced[key] = SpacedName(text, 4);   // (Lettering.cs)
    }
    float WordWidth(string text, float px) => SpacedPath(text).W * px / 100;
    void PaintWord(Graphics g, string text, float cx, float cy, float px, Color c, float line = 0)
    {
        var (path, w) = SpacedPath(text); var (_, _, top, cap) = NamePath(text); float k = px / 100;
        var st = g.Save(); g.TranslateTransform(cx - w * k / 2, cy - (top + cap / 2) * k); g.ScaleTransform(k, k);
        InkName(g, path, 100, c, line, Color.Transparent); g.Restore(st);
    }
    static float OptNameLeft(float h, bool mark) => h * (mark ? 1.24f : .3f);

    // A row's name in the room it has: smaller, then on two lines.
    (string[] Lines, float Px, float Width) OptName(string name, float px, float room)
    {
        string label = UiLocaleText(name); float w = WordWidth(label, px);
        if (w <= room) return ([label], px, w);
        float one = Math.Max(px * .74f, px * room / w);
        if (WordWidth(label, one) <= room + .5f) return ([label], one, WordWidth(label, one));
        var words = label.Split(' '); string[] lines = [label];
        if (words.Length > 1) lines = Enumerable.Range(1, words.Length - 1).Select(c => new[] { string.Join(' ', words[..c]), string.Join(' ', words[c..]) }).MinBy(l => l.Max(q => WordWidth(q, px)))!;
        float two = Math.Min(px * .74f, px * room / lines.Max(q => WordWidth(q, px)));
        return (lines, two, lines.Max(q => WordWidth(q, two)));
    }

    // A choice as the game draws it: yellow with a black edge when it is the current one, grey otherwise.
    void OptPill(Graphics g, string text, float x, float y, float w, float h, bool on, bool enabled = true, bool arrow = false, float over = 0, float px = 0, bool plain = false)
    {   // (`plain`: only the word)
        over = MathF.Round(over * 5) / 5;
        Still(g, $"pill:{text}:{on}:{enabled}:{arrow}:{over}:{px}:{plain}", x, y, w, h, 6 * _s, (d, l, t) => OptPillBody(d, text, l, t, w, h, on, enabled, arrow, over, px, plain));
    }
    void OptPillBody(Graphics g, string text, float x, float y, float w, float h, bool on, bool enabled, bool arrow, float over, float px, bool plain)
    {
        float s = _s, k = 3.5f * s, r = 5 * s, end = arrow ? 38 * s : 0;
        px = px > 0 ? px : 19 * s;
        Color fill = on ? enabled ? Color.FromArgb(255, 248, 202, 66) : Color.FromArgb(255, 205, 212, 217) : enabled ? ArtworkTheme.Mix(Color.FromArgb(255, 183, 194, 200), Color.White, .45f * over) : Color.FromArgb(255, 211, 218, 224);
        if (on && !plain) using (var p = ArtworkTheme.RoundRect(x - k, y - k, w + 2 * k, h + 2 * k, r + 2 * s)) using (var b = new SolidBrush(A(enabled ? Color.Black : Color.FromArgb(255, 120, 128, 134)))) g.FillPath(b, p);
        if (on && over > 0) fill = ArtworkTheme.Mix(fill, Color.White, .3f * over);
        if (!plain) using (var p = ArtworkTheme.RoundRect(x, y, w, h, r)) using (var b = new SolidBrush(A(fill))) g.FillPath(b, p);
        if (text == "") return;
        float room = w - 14 * s - end, tw = WordWidth(text, px); if (tw > room) px *= Math.Max(.5f, room / tw);
        string shown = UiLocaleText(text);
        for (int i = 0; i < 4 && WordWidth(shown, px) > room; i++) px *= .985f;   // (the width does not shrink quite as the size does)
        while (shown.Length > 1 && WordWidth(shown, px) > room) shown = shown.TrimEnd('\u2026')[..^1].TrimEnd() + "\u2026";
        PaintWord(g, shown, x + (w - end) / 2 + (arrow ? 6 * s : 0), y + h / 2, px, on ? enabled ? OptInk : ArtworkTheme.Fade(OptInk, .6f) : enabled ? Color.FromArgb(255, 72, 79, 85) : Color.FromArgb(255, 128, 137, 144));
        if (arrow) Poly(g, enabled ? OptInk : ArtworkTheme.Fade(OptInk, .5f), (x + w - 30 * s, y + h / 2 - 4 * s), (x + w - 14 * s, y + h / 2 - 4 * s), (x + w - 22 * s, y + h / 2 + 6 * s));
    }

    // A level between a quiet and a loud end: blue to purple to pink as far as it goes, then grey, with a yellow handle on it.
    void OptSlider(Graphics g, float x, float y, float w, float h, float at, bool on, bool enabled = true)
    {
        float s = _s, th = Math.Min(20 * s, h), top = y + (h - th) / 2, to = Math.Clamp(at, 0, 1) * w;
        using (var p = ArtworkTheme.RoundRect(x, top, w, th, 3 * s)) using (var b = new SolidBrush(A(Color.FromArgb(255, 178, 190, 197)))) g.FillPath(b, p);
        if (to > 1)
        {
            var st = g.Save(); g.SetClip(new RectangleF(x, top, to, th), CombineMode.Intersect);
            Color a = Color.FromArgb(255, 82, 158, 250), m = Color.FromArgb(255, 160, 100, 250), z = Color.FromArgb(255, 226, 76, 176);
            if (!enabled) (a, m, z) = (ArtworkTheme.Mix(a, OptPale, .6f), ArtworkTheme.Mix(m, OptPale, .6f), ArtworkTheme.Mix(z, OptPale, .6f));
            float half = w * .62f;
            using (var p = ArtworkTheme.RoundRect(x, top, w, th, 3 * s)) using (var b = new LinearGradientBrush(new RectangleF(x, top, half + 1, th), A(a), A(m), LinearGradientMode.Horizontal)) g.FillPath(b, p);
            using (var b = new LinearGradientBrush(new RectangleF(x + half, top, w - half + 1, th), A(m), A(z), LinearGradientMode.Horizontal)) if (to > half) g.FillRectangle(b, x + half, top, to - half, th);
            g.Restore(st);
        }
        float kw = (on ? 9 : 5) * s, kh = th + 18 * s, kx = x + to;
        using (var p = ArtworkTheme.RoundRect(kx - kw / 2 - 3 * s, y + (h - kh) / 2, kw + 6 * s, kh, 4 * s)) using (var b = new SolidBrush(A(enabled ? on ? Color.Black : OptInk : Color.FromArgb(255, 130, 140, 146)))) if (on) g.FillPath(b, p); else g.FillRectangle(b, kx - kw / 2, y + (h - kh) / 2, kw, kh);
        if (on) using (var b = new SolidBrush(A(Color.FromArgb(255, 252, 206, 70)))) g.FillRectangle(b, kx - kw / 2 + 1 * s, y + (h - kh) / 2 + 4 * s, kw - 2 * s, kh - 8 * s);
    }

    // The end of a row that opens something: dots, and dark cards thrown over them with what it is about, smaller and smaller.
    static string[] RowCards(string key) => key switch
    {
        "game_files" => ["opt:card", "get", "opt:key", "opt:drive", "opt:page"],
        _ => ["note", "opt:wrench", "opt:page", "retry", "pad"],
    };
    void OptCards(Graphics g, string key, float x, float y, float w, float h, bool on)
    {
        float s = _s, cut = h * .42f;
        // (kept as one picture: it does not move)
        var image = Drawn("cards:" + key + on + PageColor().ToArgb(), w + cut / 2, h, (d, W, h) =>
        {
            using var edge = PolyPath((cut, 0), (W, 0), (W, h), (0, h));
            d.SetClip(edge, CombineMode.Intersect);
            using (var b = new LinearGradientBrush(new RectangleF(0, 0, W, h), Color.FromArgb(255, 160, 168, 174), Color.FromArgb(255, 214, 220, 226), LinearGradientMode.Horizontal)) d.FillRectangle(b, 0, 0, W, h);
            float step = 9.5f * s;
            for (int c = 0; c * step < W; c++) for (int r = 0; r * step < h + step; r++)
            { float t = c * step / W, z = step * (.16f + .3f * t); using var b = new SolidBrush(ArtworkTheme.Fade(Color.White, .85f)); d.FillEllipse(b, c * step - z, r * step + (c % 2) * step / 2 - z, 2 * z, 2 * z); }
            float at = cut + w * .1f; var marks = RowCards(key); float[] turn = [-13, 9, -9, 14, -20], drop = [.02f, -.04f, .1f, -.12f, .1f];
            for (int i = 0; i < marks.Length; i++)
            {
                float z = h * (.98f - i * .15f), cx = at + z * .55f, cy = h * (.5f + drop[i]); at += z * 1.22f;
                if (cx + z * .5f > W) break;
                var st = d.Save(); d.TranslateTransform(cx, cy); d.RotateTransform(turn[i]);
                using (var b = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) d.FillRectangle(b, -z / 2 + 2 * s, -z / 2 + 4 * s, z, z);
                using (var b = new SolidBrush(on && i == 0 ? Vivid(PageColor()) : OptSlate)) d.FillRectangle(b, -z / 2, -z / 2, z, z);
                using (var pen = new Pen(Color.White, 2.4f * s)) d.DrawRectangle(pen, -z / 2, -z / 2, z, z);
                DrawMarkIn(d, marks[i], -z * .33f, -z * .33f, z * .66f, Color.FromArgb(255, 238, 242, 247));
                d.Restore(st);
            }
        });
        g.DrawImage(image, new RectangleF(x - cut / 2, y, image.Width, image.Height), _alpha);
    }

    // A tab that isn't open: white letters, dark ones once the pointer has turned it light.
    static Color TabInk(float hover) => hover < .5f ? Color.White : Color.FromArgb(255, 34, 36, 44);

    // ---- round the page ----
    // A group's own pages as tabs hanging in the band at the top, the open one joined to the page.
    const float TabsNarrow = 760;   // (a window narrower than this has them under the band, on a strip of its colour)
    void PaintSettingsTabs(Graphics g, int W, int active)
    {
        var members = SettingsGroupMembers(active);
        if (members.Length < 2) return;
        float s = _s, y = HeaderH * s, h = 60 * s, th = 46 * s, px = 19 * s;
        var widths = members.Select(m => Math.Max(132 * s, NameWidth(TabLabel(m), px) + 48 * s)).ToArray();
        float gap = 8 * s, x = W - 40 * s - widths.Sum() - gap * (members.Length - 1);
        if (x < 330 * s) { float k = (W - 370 * s) / (widths.Sum() + gap * (members.Length - 1)); if (W < TabsNarrow * s) { h += 46 * s; } else { widths = widths.Select(v => v * k).ToArray(); x = 330 * s; } }
        for (int i = 0; i < members.Length; i++)
        {
            int m = members[i]; bool on = m == active; string id = $"tab:{m}"; float w = widths[i], hv = ArtworkTheme.Ease(Hov(id, _hover == id));
            using (var p = new GraphicsPath())
            {
                p.AddPolygon([.. ArcLine(x + 18 * s, y + h - th + 16 * s, 16 * s, 186, 84, 10).Select(q => new PointF(q.X, q.Y)), .. ArcLine(x + w - 18 * s, y + h - th + 16 * s, 16 * s, 270, 84, 10).Select(q => new PointF(q.X, q.Y)), new(x + w + 4 * s, y + h), new(x - 4 * s, y + h)]);
                using var b = new SolidBrush(A(on ? ArtworkTheme.Bg : ArtworkTheme.Mix(Color.FromArgb(255, 104, 104, 116), Color.FromArgb(255, 190, 190, 200), hv))); g.FillPath(b, p);
            }
            PaintName(g, TabLabel(m), x + w / 2, y + h - th / 2 + 1 * s, Math.Min(px, px * (w - 24 * s) / NameWidth(TabLabel(m), px)), on ? OptInk : TabInk(hv), 0, Color.Transparent);
            AddHit(id, x, y + h - th, w, th);
            x += w + gap;
        }
    }

    // The page's one main action, in the bottom right corner over the help bar, as the game's OK.
    (string Id, string Label, string Mark, bool On)? _corner;
    float CornerWidth(int W) => _corner is { } c && !HasPrompt ? Within(NameWidth(c.Label, 30 * _s) + 190 * _s, 290 * _s, W * .62f) : 0;
    void PaintSettingsCorner(Graphics g, int W, int H)
    {
        _cornerPage = PageNow;
        if (_corner is not { } c) return;
        float s = _s, w = CornerWidth(W);
        if (w == 0) return;
        float px = 30 * s, tw = NameWidth(c.Label, px), h = 80 * s,
            e = SetupTabbed || !Lively ? 1 : ArtworkTheme.Ease(Clamp01(Math.Min((float)(Now - _viewAt - .1) / .22f, (float)(Now - _settingsPageAt) / .17f))), x = W - w + (1 - e) * (w + 20 * s), y = H - h, k = 16 * s;
        bool chosen = IsInstaller ? Sel(c.Id) : _keys && _hover == c.Id;   // (by the keys or a pad: in the page's colour, as every chosen thing)
        float hv = c.On ? ArtworkTheme.Ease(Hov(c.Id, _hover == c.Id)) : 0, black = 54 * s;
        px *= Math.Min(1, (w - 120 * s) / tw); float white = c.On ? ButtonLight(c.Id, chosen) : 0;
        var at = g.Save(); if (chosen) { Lean(g); (W, H) = (W + (int)(8 * s), H + (int)(8 * s)); }   // (pushed to the left or up, it still reaches the window's edge)
        if (chosen) Poly(g, PillYellow, (x + k - 13 * s, y - 12 * s), (W, y - 12 * s), (W, H), (x - 15 * s, H));
        Poly(g, chosen ? Color.Black : Color.White, (x + k - 5 * s, y - 5 * s), (W, y - 5 * s), (W, H), (x - 6 * s, H));
        Poly(g, Color.FromArgb(255, 34, 34, 36), (x + k, y), (W, y), (W, H), (x, H));
        Color yellow = chosen && c.On ? Vivid(PageColor()) : c.On ? ArtworkTheme.Mix(Color.FromArgb(255, 253, 233, 84), Color.White, .45f * hv) : Color.FromArgb(255, 190, 184, 140);
        Poly(g, yellow, (x + black + k, y + 6 * s), (W, y + 6 * s), (W, H), (x + black, H));
        // (with a controller, Start's sign instead of the mark: PadSigns.cs)
        if (!c.On || PaintStart(g, c.Id, x + (black + k) / 2, y + h / 2 + 2 * s, MathF.Round(38 * s), true) == 0) DrawMarkIn(g, c.Mark, x + (black + k) / 2 - 13 * s, y + h / 2 - 11 * s, 26 * s, c.On ? Color.FromArgb(255, 253, 233, 84) : Color.Gray);
        PaintName(g, c.Label, x + (black + k / 2 + w) / 2, y + h / 2 + 3 * s, px, chosen && c.On ? Color.White : c.On ? Color.FromArgb(255, 106, 72, 22) : Color.FromArgb(255, 120, 112, 80), 0, Color.Transparent);
        if (Press(c.Id) > 0) Poly(g, Color.FromArgb(40, 0, 0, 0), (x + black + k, y + 6 * s), (W, y + 6 * s), (W, H), (x + black, H));
        if (white > 0) Poly(g, ArtworkTheme.Fade(Color.White, white), (x + k, y), (W, y), (W, H), (x, H));
        g.Restore(at);
        Says(c.Id, c.Label); AddHit(c.Id, x, y, w, h);   // (one that cannot be pressed: CantUse.cs)
    }

    // How far in a button stands under a row or a card: their edges are 2 and 2.4 wide, so that both start on one line.
    const float EdgeIn = .4f;
    // A smaller button: pale with a dark end that holds its mark.
    void OptButton(Graphics g, string id, string label, string mark, float x, float y, float w, float h, bool enabled, bool focus = false, string beside = "")   // (beside: what the button next to it says; both in one size)
    {
        Says(id, label); focus |= _keys && _hover == id;
        float s = _s, hv = enabled ? ArtworkTheme.Ease(Hov(id, _hover == id)) : 0;
        hv = MathF.Round(hv * 6) / 6; bool down = Press(id) > 0;
        var st = g.Save(); if (focus && !IsInstaller) Lean(g); Sink(g, id, x, y, w, h, .94f);
        Still(g, $"button:{label}:{mark}:{enabled}:{focus}:{hv}:{down}:{beside}", x, y, w, h, 9 * s, (d, l, t) => OptButtonBody(d, label, mark, l, t, w, h, enabled, focus, hv, down, beside));
        if (enabled && ButtonLight(id, focus) is > 0 and var white) using (var p = ArtworkTheme.RoundRect(x, y, w, h, 8 * s)) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, white)))) g.FillPath(b, p);
        g.Restore(st);
        if (enabled) AddHit(id, x, y, w, h); else AddCant(id, WhyCant(id), x, y, w, h);   // (CantUse.cs)
    }
    void OptButtonBody(Graphics g, string label, string mark, float x, float y, float w, float h, bool enabled, bool focus, float hv, bool down, string beside)
    {
        float s = _s, r = 8 * s, end = h * .92f, k = 2.4f * s;
        bool on = focus || hv > 0;
        if (on) using (var p = ArtworkTheme.RoundRect(x - 7 * s, y - 7 * s, w + 14 * s, h + 14 * s, r + 5 * s)) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.FromArgb(255, 255, 214, 60), focus ? 1 : hv)))) g.FillPath(b, p);
        Color edge = enabled ? OptInk : ArtworkTheme.Mix(OptInk, OptPale, .5f);
        using (var p = ArtworkTheme.RoundRect(x - k, y - k, w + 2 * k, h + 2 * k, r + k)) using (var b = new SolidBrush(A(edge))) g.FillPath(b, p);
        using (var p = ArtworkTheme.RoundRect(x, y, w, h, r))
        {
            using (var b = new SolidBrush(A(ArtworkTheme.Mix(OptPale, Color.White, down ? 0 : .7f * hv)))) g.FillPath(b, p);
            var st = g.Save(); g.SetClip(p, CombineMode.Intersect); using (var b = new SolidBrush(A(edge))) g.FillRectangle(b, x, y, end, h); g.Restore(st);
        }
        float z = h * .52f; DrawMarkIn(g, mark, x + (end - z) / 2, y + (h - z) / 2, z, Color.FromArgb(255, 238, 242, 247));
        float px = 19 * s, room = w - end - 20 * s; px = Math.Min(px, px * room / Math.Max(NameWidth(label, px), NameWidth(beside, px)));
        PaintName(g, label, x + end + (w - end) / 2, y + h / 2, px, enabled ? OptInk : ArtworkTheme.Fade(OptInk, .55f), 0, Color.Transparent);
    }

    // A card with a black head: its title, a picture and lines of facts, as the game's save data card.
    void OptCard(Graphics g, float x, float y, float w, float h, string mark, string title, Color? tone = null)
    {
        float s = _s, head = 50 * s, k = 2.4f * s;
        var st = g.Save(); g.TranslateTransform(x + w / 2, y + h / 2); g.RotateTransform(-.8f);
        using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.Black, .13f)))) g.FillRectangle(b, -w / 2 - 4 * s, -h / 2 - 2 * s, w + 14 * s, h + 14 * s); g.Restore(st);
        using (var b = new SolidBrush(A(OptInk))) g.FillRectangle(b, x - k, y - k, w + 2 * k, h + 2 * k);
        using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillRectangle(b, x, y, w, h);
        float px = 23 * s, tw = Math.Min(NameWidth(title, px), Math.Min(w * .7f, w - 116 * s)), end = Math.Min(w - 12 * s, Math.Max(w * .42f, tw + 110 * s));
        using (var b = new SolidBrush(A(Vivid(tone ?? PageColor())))) g.FillRectangle(b, x, y, w, head);
        Hatch(g, x, y, w, head, .1f, 7);
        Poly(g, Color.Black, (x, y), (x + end, y), (x + end - 24 * s, y + head), (x, y + head));
        DrawMarkIn(g, mark, x + 22 * s, y + 11 * s, 28 * s, Color.White);
        PaintName(g, title, x + 66 * s + tw / 2, y + head / 2, Math.Min(px, px * tw / Math.Max(1, NameWidth(title, px))), Color.White, 0, Color.Transparent);
    }
    // "Label ....... value" with a thin line under it.
    void OptFact(Graphics g, string label, string value, float x, float y, float w, Color? ink = null)
    {
        float s = _s, h = 32 * s, vw = w * .66f;
        ArtworkTheme.Label(g, label, FB(16 * s), A(ArtworkTheme.Muted), x, y, h);
        float px = 19 * s, room = Math.Max(40 * s, w - ArtworkTheme.TextWidth(g, label, FB(16 * s)) - 24 * s), tw = NameWidth(value, px); if (tw > room) px *= Math.Max(.68f, room / tw);
        while (value.Length > 4 && NameWidth(value, px) > room) value = "\u2026" + value.TrimStart('\u2026')[1..];   // (a path keeps its end)
        PaintName(g, value, x + w - NameWidth(value, px) / 2, y + h / 2, px, ink ?? OptInk, 0, Color.Transparent);
        using var pen = new Pen(A(ArtworkTheme.Fade(OptInk, .25f)), Math.Max(1, 1.2f * s)); g.DrawLine(pen, x, y + h, x + w, y + h);
    }
}
