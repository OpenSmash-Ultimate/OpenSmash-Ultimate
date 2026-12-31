// What keeps Settings smooth: parts that stay the same are drawn once and kept as pictures, and what moves (a list being
// scrolled, a slider's handle, the yellow of a choice) glides to its place in about a tenth of a second, as in the game.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // A part of a page that looks the same from one frame to the next, painted at (x, y) into a picture with `room` round it.
    // `id` has to name everything its look depends on, apart from its size, the language and the page's colour.
    void Still(Graphics g, string id, float x, float y, float w, float h, float room, Action<Graphics, float, float> paint)
    {
        int m = (int)MathF.Ceiling(room);
        var image = Drawn($"still:{id}|{_s}|{PageColor().ToArgb()}|{ArtworkTheme.Bg.ToArgb()}|{OpenSmash.Launcher.UiLocale.Language}", w + 2 * m, h + 2 * m, (d, _, _) => paint(d, m, m));
        g.DrawImage(image, new RectangleF(MathF.Round(x) - m, MathF.Round(y) - m, image.Width, image.Height), _alpha);
    }

    // How long this frame has spent on new pictures. A page that comes in for the first time has many: its rows are then drawn a
    // few in each frame, and the ones further down follow, instead of all of them holding up the first frame.
    double _drawing; int _drawingIn;   // (pictures inside a picture belong to it)
    bool Later => _drawing > 5 && (_warming || Now - Math.Max(_settingsPageAt, _viewAt) < .6) && (FrozenTime == null || WipeWhenFrozen);

    // The pages one press away have their pictures drawn while nothing moves, a few in each frame, so that opening one does not
    // wait for them: the chosen tile's page, or the ones before and after the open page. (Not while a row is held: Controls lets go of it.)
    readonly HashSet<string> _warmed = [];
    bool _warming, _warmLeft; Bitmap? _nothing; string _warmFor = ""; double _warmFrom;
    void WarmSettings(Graphics g, int W, int H)
    {
        if (_view != "settings" || HasPrompt || _settingsTabs.Length == 0 || FrozenTime != null && !WipeWhenFrozen) return;
        string here = $"{_settingsOpen}:{_settingsTab}:{_sel}:{_hover}:{_openDropdownKey}:{_pressed}:{_editingKey}:{_settingsScroll}";
        if (here != _warmFor) { (_warmFor, _warmFrom) = (here, Now); return; }
        if (_pressed != "" || _openDropdownKey != null || _editingKey != null || _editRow != null || Now - Math.Max(_warmFrom, Math.Max(_viewAt, _settingsPageAt)) < .2) return;
        int[] pages = SettingsTiles().SelectMany(SettingsGroupMembers).ToArray(); int at = Array.IndexOf(pages, _settingsTab);
        int[] next = SettingsSide ? [.. pages.OrderBy(p => Math.Abs(Array.IndexOf(pages, p) - at))] : !_settingsOpen ? [_settingsTab] : [.. new[] { at + 1, at - 1 }.Where(i => i >= 0 && i < pages.Length).Select(i => pages[i])];
        string Name(int t) => $"{t}:{W}x{H}:{PageColor().ToArgb()}:{OpenSmash.Launcher.UiLocale.Language}";
        int tab = next.FirstOrDefault(t => !_warmed.Contains(Name(t)) && (_settingsTabs[t].Name != "Storage" || _storageText.Length > 0) && (!PadTab(t) || t != _settingsTab && _menuPads != null), -1);   // (Controls: with the pads there are)
        if (tab < 0) { WarmKeyboard(g, W, H); return; }
        // (the page is painted as it will be, into nothing; what it leaves behind, the frame that follows sets again)
        var was = (_settingsTab, _settingsOpen, _sel, _hover, _settingsScroll, _settingsMaxScroll, _settingsScrollScale, _optId, _optAt, _corner);
        (_settingsTab, _settingsOpen, _sel, _hover, _settingsScroll, _warming, _drawing) = (tab, true, SectionStart(tab), "", 0, true, 0);
        var st = g.Save(); g.SetClip(new RectangleF(0, 0, 0, 0));
        if (PadTab(tab)) EnterRemap();
        try { PaintSettings(g, W, H); if (_drawing == 0) { _settingsTab = was._settingsTab; _warmed.Add(Name(tab)); } }
        finally { g.Restore(st); _warming = false; if (PadTab(tab)) LeaveRemap(); (_settingsTab, _settingsOpen, _sel, _hover, _settingsScroll, _settingsMaxScroll, _settingsScrollScale, _optId, _optAt, _corner) = was; }
    }

    // The keyboard, one press away from a controller on Controls, the same way.
    void WarmKeyboard(Graphics g, int W, int H)
    {
        string name = $"keyboard:{W}x{H}:{OpenSmash.Launcher.UiLocale.Language}";
        if (!OnPadPage || OnKeyboard || PadsBusy || _remap == null || Now - _warmFrom < .5 || _warmed.Contains(name)) return;
        var was = (_help, _settingsScroll, _settingsMaxScroll, _remapFocus, _soundAt); var st = g.Save(); g.SetClip(new RectangleF(0, 0, 0, 0));
        (_keyboardPicked, _warming, _warmLeft, _drawing) = (true, true, false, 0);
        try { PaintSettings(g, W, H); if (!_warmLeft) _warmed.Add(name); }
        finally { _warming = _keyboardPicked = false; g.Restore(st); (_help, _settingsScroll, _settingsMaxScroll, _remapFocus, _soundAt) = was; }
    }

    // The first frame of a page can still take a moment. What moves on it starts with that frame, not while it is being drawn.
    double _viewShown = -10, _pageShown = -10;
    void StartMotions()
    {
        if (_viewAt != _viewShown) { if (Now - _viewAt is > 0 and < 1) _viewAt = Now; _viewShown = _viewAt; }
        if (_settingsPageAt != _pageShown) { if (Now - _settingsPageAt is > 0 and < 1) _settingsPageAt = Now; _pageShown = _settingsPageAt; }
    }

    // A value on its way to where it should be; there at once when it was not on the page a moment ago.
    readonly Dictionary<string, (float Value, double At)> _glides = [];
    float Glide(string id, float to, float speed = 26, bool now = false)
    {
        double at = Now;
        if (!_glides.TryGetValue(id, out var last) || now || at - last.At > .25 || at < last.At || _calm || FrozenTime != null && !WipeWhenFrozen) { _glides[id] = (to, at); return to; }
        float value = last.Value + (to - last.Value) * (1 - MathF.Exp(-(float)(at - last.At) * speed));
        if (MathF.Abs(to - value) < .002f * Math.Max(1, MathF.Abs(to))) value = to;
        _glides[id] = (value, at);
        return value;
    }

    // Where the pointer was last: a list that moves under it takes the row it now points at.
    PointF? _pointerAt;
    void HoverFollows() { if (_pointerAt is { } p && !_keys && _pressed == "" && !HasPrompt) _hover = _hits.LastOrDefault(h => h.R.Contains(p)).Id ?? ""; }

    // A row's level under the pointer: shown at once, written when it is let go, not for every step of the way.
    string _levelHeld = "";
    void DragLevel(float x)
    {
        string key = _pressed[4..];
        if (!_levelTracks.TryGetValue(key, out var track) || _settings.FirstOrDefault(r => r.Key == key) is not { } row) return;
        string value = LevelAt(row, row.Min + (x - track.X) / track.W * (row.Max - row.Min));
        if (value == _iniValues.GetValueOrDefault(key, "")) return;
        if (GameRunning && !IsArenaRow(key)) { ChangeSetting(key, value); return; }   // (says that the game has to be closed first)
        _iniValues[key] = value; _levelHeld = key;
    }
    static string LevelAt(Setting row, float value) => Math.Clamp(row.Min + (int)Math.Round((value - row.Min) / row.Step) * row.Step, row.Min, row.Max).ToString();
    void DropSliders()
    {
        if (_levelHeld is { Length: > 0 } key) { _levelHeld = ""; ChangeSetting(key, _iniValues[key]); }
        _sticks?.Drop();
    }

    // A frame round a box without the middle, which something else covers.
    static GraphicsPath Ring(float x, float y, float w, float h, float outer, float inner)
    {
        var p = new GraphicsPath(); p.Holes();
        p.AddRectangle(new RectangleF(x - outer, y - outer, w + 2 * outer, h + 2 * outer));
        if (w + 2 * inner > 1 && h + 2 * inner > 1) p.AddRectangle(new RectangleF(x - inner, y - inner, w + 2 * inner, h + 2 * inner));
        return p;
    }

    // Two answers that are not a row of Settings' own (Storage, Setup, Profile), Off at the left and On at the right as there. While
    // it is held (SettingsEdit.cs) the one the arrows chose is shown, with their marks. A click on the one it has changes nothing.
    readonly Dictionary<string, (RectangleF No, RectangleF Yes)> _twoWays = [];
    void OptTwo(Graphics g, string id, string no, string yes, float x, float y, float w, float h, float gap, float px = 0)
    {
        float s = _s, pw = (w - gap) / 2; bool on = _editRow == id ? _editValue == "on" : TwoWayOn(id);
        _twoWays[id] = (new(x, y, pw, h), new(x + pw + gap, y, pw, h));
        OptChoices(g, id, id, [no, yes], [0, 1], on ? 1 : 0, x, y, pw, h, gap, true, px);
        if (_editRow == id && x + _glides["pill:" + id].Value * (pw + gap) is var held) EditArrows(g, held - 4.5f * s, held + pw + 4.5f * s, y + h / 2, on, !on, .62f);
    }

    // What a row says at its end: the current choice of a list, yellow; or what pressing it does, a button with the row's dark
    // end as the game's Test: yellow is only ever a value.
    void OptValue(Graphics g, Setting set, string text, string id, float x, float y, float w, float h, bool on, bool enabled, float px)
    {
        float s = _s, over = MathF.Round(Hov(id + ":dd", enabled && _hover == id + ":dd") * 5) / 5;
        if (set.Action == null) { OptPill(g, text, x, y, w, h, true, enabled, true, over, px); ValueLands(g, set.Key, text, x, y, w, h); return; }
        OptDoes(g, text, x, y, w, h, on, enabled, over, px);
    }
    void OptDoes(Graphics g, string text, float x, float y, float w, float h, bool on, bool enabled = true, float over = 0, float px = 0, string mark = "")
    {
        float s = _s; px = px > 0 ? px : 19 * s;
        Still(g, $"does:{text}:{on}:{enabled}:{over}:{px}:{mark}", x, y, w, h, 6 * s, (d, l, t) =>
        {
            float k = 2.4f * s, r = 7 * s, end = h * 1.1f;
            Color edge = enabled ? OptInk : Color.FromArgb(255, 150, 159, 165);
            using (var p = ArtworkTheme.RoundRect(l - k, t - k, w + 2 * k, h + 2 * k, r + k)) using (var b = new SolidBrush(A(edge))) d.FillPath(b, p);
            using (var p = ArtworkTheme.RoundRect(l, t, w, h, r))
            {
                using (var b = new SolidBrush(A(ArtworkTheme.Mix(OptPale, Color.White, on ? 1 : .35f + .65f * over)))) d.FillPath(b, p);
                var st = d.Save(); d.SetClip(p, CombineMode.Intersect); using (var b = new SolidBrush(A(on ? Vivid(PageColor()) : edge))) d.FillRectangle(b, l, t, end, h); d.Restore(st);
            }
            float z = h * .3f, cx = l + end / 2 + z * .12f, cy = t + h / 2;
            if (mark != "") DrawMarkIn(d, mark, l + end / 2 - z, cy - z, 2 * z, Color.White);
            else Poly(d, Color.White, (cx - z * .6f, cy - z), (cx + z * .9f, cy), (cx - z * .6f, cy + z));
            float room = w - end - 16 * s, wide = WordWidth(text, px), size = px * Math.Min(1, room / Math.Max(1, wide));
            PaintWord(d, text, l + end + (w - end) / 2, cy, size, enabled ? OptInk : ArtworkTheme.Fade(OptInk, .6f));
        });
    }

    // A row's choices beside each other. The yellow one slides to the new choice.
    void OptChoices(Graphics g, string key, string id, string[] labels, int[] order, int current, float x, float y, float pw, float h, float gap, bool enabled, float px = 0)
    {
        float s = _s; int at = Array.IndexOf(order, current);
        px = Math.Min(px > 0 ? px : 19 * s, 100 * (pw - 16 * s) / Math.Max(1, labels.Max(l => WordWidth(l, 100))));   // (all in one size, the longest's)
        for (int n = 0; n < order.Length; n++)
        {
            string opt = $"{id}:opt:{order[n]}";
            bool over = _hover == opt || _hover == id && !_keys && _pointerAt is { } p && new RectangleF(x + n * (pw + gap), y, pw, h).Contains(p);
            OptPill(g, labels[order[n]], x + n * (pw + gap), y, pw, h, false, enabled, false, Hov(opt, enabled && over), px);
        }
        if (at < 0) { _glides.Remove("pill:" + key); return; }
        float to = Glide("pill:" + key, at, 38), left = x + to * (pw + gap);
        bool blinks = Blinks(key, labels[current]);
        if (MathF.Abs(to - at) < .004f && !blinks) { OptPill(g, labels[current], x + at * (pw + gap), y, pw, h, true, enabled, false, 0, px); return; }
        OptPill(g, "", left, y, pw, h, true, enabled); if (blinks) ValueLands(g, key, labels[current], left, y, pw, h);
        // (the words it passes over turn dark where it covers them)
        var st = g.Save(); g.SetClip(new RectangleF(left, y, pw, h), CombineMode.Intersect);
        for (int n = Math.Max(0, (int)to); n <= Math.Min(order.Length - 1, (int)to + 1); n++) OptPill(g, labels[order[n]], x + n * (pw + gap), y, pw, h, true, enabled, false, 0, px, plain: true);
        g.Restore(st);
    }
}
