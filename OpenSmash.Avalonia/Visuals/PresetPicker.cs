// Add mods, on a preset: the installed mods that are not in it yet, in a box over the page, each with a check box. Confirm ticks
// one, start (or the yellow answer) adds the ticked ones, back leaves without. Typing searches, as on Your mods.
#nullable disable
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    bool PresetPicking => _presetAsk == "add";
    const string PickRow = "ps:ask:pick:";
    const int PickMost = 8;
    readonly HashSet<string> _pickOn = [];          // (the ticked ones, by folder)
    List<(ModInfo Mod, string Title)> _pickAll = [], _pickShown = [];   // (all there is to add, and what the search leaves of it)
    string _pickFind = "", _pickFor = "";
    int _pickFirst, _pickRows = PickMost;
    PresetGlide _pickGlide;

    void PresetPick()
    {
        (_presetAsk, _pickFind, _pickFirst, _pickGlide) = ("add", "", 0, default); _pickOn.Clear();
        PickList(); if (_keys) _hover = "";
        UpdateNativeControls(); InvalidateVisual();
    }
    void PickList()
    {
        var had = _presets.Find(_presetEdit)?.Mods.ToHashSet() ?? [];
        _pickAll = ModTitles().Where(m => !had.Contains(m.Mod.Name)).ToList(); _pickFor = _modsAt + "|" + _mods.Count + "|" + _modsChecked;
        _pickOn.RemoveWhere(n => !_pickAll.Exists(m => m.Mod.Name == n));
        PickFilter();
    }
    void PickFilter()
    {
        bool Has(string text) => text?.Contains(_pickFind, StringComparison.CurrentCultureIgnoreCase) == true;
        _pickShown = _pickFind == "" ? _pickAll : _pickAll.Where(m => Has(m.Title) || Has(m.Mod.Author) || Has(m.Mod.Category)).ToList();
        _pickFirst = Math.Clamp(_pickFirst, 0, Math.Max(0, _pickShown.Count - _pickRows));
    }
    void PickSearch(string text)
    {
        text = text.TrimStart(); if (text.Length > 40) text = text[..40];
        if (text == _pickFind || !PickSearches) return;
        (_pickFind, _pickFirst) = (text, 0); PickFilter();
        if (_keys) _hover = _pickShown.Count > 0 ? PickRow + 0 : "";
        InvalidateVisual();
    }
    bool PickSearches => _pickAll.Count > PickMost;   // (all of a few are seen at once)
    int PickAt => PresetPicking && _hover.StartsWith(PickRow) && int.TryParse(_hover[PickRow.Length..], out int i) && i < _pickShown.Count ? i : -1;

    void ActivatePicker(string id)
    {
        if (id == "ps:ask:add") PickDone();
        else if (id == "ps:ask:find") { if (_padKey) PickFind(); }
        else if (id.StartsWith(PickRow) && int.TryParse(id[PickRow.Length..], out int i) && i < _pickShown.Count)
        {
            var mod = _pickShown[i].Mod;
            if (_pickOn.Remove(mod.Name)) { Sound(MenuSound.Off); return; }
            // (one mod's colors: only one of them can be on)
            if (mod.Pick) _pickOn.RemoveWhere(n => ModByName(n) is { Pick: true } other && other.Group == mod.Group);
            _pickOn.Add(mod.Name); Sound(MenuSound.On);
        }
    }
    void PickFind() { if (PickSearches) OpenBoard("Search", _pickFind, 40, false, text => PickSearch(text.Trim()), fresh: true); }   // (PadBoard.cs)
    void PickDone()
    {
        if (_pickOn.Count == 0) { Refuse(Key.Right); return; }
        if (_presets.Find(_presetEdit) is { } p) foreach (var m in _pickAll) if (_pickOn.Contains(m.Mod.Name)) PresetAddMod(p, m.Mod.Name);
        _presetFocus = "ps:add"; PresetAskClose(); PresetsSave(); UpdateNativeControls();
    }

    void PickTo(int row) { _hover = PickRow + row; _pickFirst = RowInView(_pickFirst, _pickRows, row); }
    void PickJump(int way)
    {
        _keys = true; int at = PickAt, n = _pickShown.Count, to = at < 0 ? _pickFirst : Math.Clamp(at + way * Math.Max(1, _pickRows - 1), 0, n - 1);
        if (n == 0 || to == at) Bump(way > 0 ? Key.Down : Key.Up); else PickTo(to);
        InvalidateVisual();
    }
    void PickWheel(double rows) { _pickFirst = Math.Clamp(_pickFirst - Math.Sign(rows) * 2, 0, Math.Max(0, _pickShown.Count - _pickRows)); InvalidateVisual(); }
    // All keys while it is open.
    void PickKey(Key key)
    {
        int at = PickAt, n = _pickShown.Count; bool shown = _keys;
        switch (key)
        {
            case Key.Escape: PresetAskClose(); return;
            case Key.Back: if (_pickFind != "") PickSearch(_pickFind[..^1]); return;
            case Key.F10: PickPress("ps:ask:add"); return;
            case Key.PageUp or Key.PageDown or Key.Home or Key.End:
                if (key is Key.Home or Key.End && n > 0) { _keys = true; PickTo(key == Key.Home ? 0 : n - 1); } else PickJump(key == Key.PageDown ? 1 : -1);
                return;
            case Key.Space when _pickFind != "": return;   // (it is typed)
            case Key.Enter or Key.Space:
                _keys = true;
                if (!shown || _hover == "") KeepFocus(); else if (at >= 0) Activate(_hover); else if (_hover == "ps:ask:find" && !_padKey) Bump(Key.Right); else if (_hover.StartsWith("ps:ask:")) PickPress(_hover);
                return;
        }
        if (key is not (Key.Up or Key.Down or Key.Left or Key.Right)) return;
        _keys = true;
        bool button = _hover is "ps:ask:add" or "ps:ask:cancel";
        if (!shown && !button && at < 0 || _hover == "") { _hover = ""; KeepFocus(); return; }
        if (button)
        {
            if (key == Key.Up && n > 0) PickTo(Math.Min(n - 1, _pickFirst + _pickRows - 1));
            else if (key == Key.Left && _hover == "ps:ask:add") _hover = "ps:ask:cancel";
            else if (key == Key.Right && _hover == "ps:ask:cancel" && _pickOn.Count > 0) _hover = "ps:ask:add";
            else Bump(key);
        }
        else if (at < 0) { if (n > 0) PickTo(_pickFirst); else _hover = "ps:ask:cancel"; }   // (from the search box)
        else if (key is Key.Left or Key.Right) Bump(key);
        else if (key == Key.Down && at == n - 1 && !_padKey) _hover = _pickOn.Count > 0 ? "ps:ask:add" : "ps:ask:cancel";   // (a controller has a button for each)
        else { int to = ListStep(at + (key == Key.Down ? 1 : -1), n); if (to == at) Bump(key); else PickTo(to); }   // (PadMenu.cs)
    }
    void PickPress(string id) { if (id == "ps:ask:add" && _pickOn.Count == 0) Refuse(Key.Right); else Activate(id); }

    void PaintPicker(Graphics g, int W, int H)
    {
        float s = _s; const float pitch = 45, tall = 38, find = 45;
        if (_pickFor != _modsAt + "|" + _mods.Count + "|" + _modsChecked) PickList();   // (one was installed or removed meanwhile)
        if (_pickAll.Count == 0)
        {
            string why = !_modsChecked ? "Loading\u2026" : HasMods ? "Every mod you have is in this preset." : "No mods yet. Get some in Browse mods.";
            Ask(g, W, H, new("preset:add", "Add mods", [(why, 19)], [new("ps:ask:cancel", "Close", true)], 600));
            return;
        }
        // (the help bar below stays in sight: it says what the buttons do)
        float top = PickSearches ? find : 0, room = H / s - 2 * (StatusH + 8) - AskHead - 26 - 30 - AskButton - 30 - top;
        _pickRows = Math.Clamp((int)((room + pitch - tall) / pitch), 1, Math.Min(PickMost, _pickAll.Count));
        _pickFirst = Math.Clamp(_pickFirst, 0, Math.Max(0, _pickShown.Count - _pickRows));
        int ticked = _pickOn.Count;
        Ask(g, W, H, new("preset:add", "Add mods", [], [new("ps:ask:cancel", "Cancel"), new("ps:ask:add", ticked == 0 ? UiLocaleText("Add") : UiLocale.Format("Add {0}", ticked), true, ticked > 0)],
            760, top + _pickRows * pitch - (pitch - tall), (d, x, y, w) =>
            {
                if (PickSearches) { PaintPickSearch(d, x, y, w, 36 * s); y += find * s; }
                var rows = new RectangleF(x, y, w, (_pickRows * pitch - (pitch - tall)) * s);
                if (_pickShown.Count == 0) { ArtworkTheme.Label(d, "No mods found", FB(18 * s, true), A(AskInk), x, y, 44 * s); return; }
                float shown = _pickGlide.To(_pickFirst, Now); bool bar = _pickShown.Count > _pickRows; if (bar) w -= 18 * s;
                var clip = d.Save(); d.SetClip(new RectangleF(x - 10 * s, y - 8 * s, w + 20 * s, rows.Height + 16 * s), CombineMode.Intersect);
                foreach (int i in Shown(shown, _pickRows, _pickShown.Count).OrderBy(i => _hover == PickRow + i))
                    PaintPickRow(d, i, x, MathF.Round(y + (i - shown) * pitch * s), w, tall * s, rows);
                d.Restore(clip);
                if (bar) PaintListBar(d, x + w + 13 * s, y, rows.Height, shown, _pickRows, _pickShown.Count);
            }));
    }

    void PaintPickRow(Graphics g, int i, float x, float y, float w, float h, RectangleF seen)
    {
        float s = _s; var (mod, title) = _pickShown[i]; string id = PickRow + i, kind = KindOf(mod);
        bool hot = _hover == id, on = _pickOn.Contains(mod.Name), down = Down(id);
        var row = new RectangleF(x, y, w, h); var held = PushDown(g, down, row, s);
        if (hot) SelectFrame(g, x, y, w, h);
        RowPlate(g, kind, x, y, w, h, hot, framed: true);
        KindBlock(g, kind, x, y, 54 * s, h, hot, true);
        Color ink = ModInk(kind, hot, true);
        // the check box at the right, and who made it before that
        float z = 24 * s, bx = x + w - z - 14 * s, by = y + (h - z) / 2, right = bx - 14 * s;
        (float X, float Y)[] box = [(bx, by), (bx + z, by), (bx + z, by + z), (bx, by + z)];
        void Fill((float X, float Y)[] at, Color c) { using var p = PolyPath(at); using var b = new SolidBrush(A(c)); g.FillPath(b, p); }
        Fill(Wider(box, 2.5f * s), Color.Black); Fill(box, on ? PillYellow : Color.White);
        if (on)
            using (var pen = new Pen(A(PillInk), 3.6f * s) { LineJoin = LineJoin.Miter })
                g.DrawLines(pen, new[] { new PointF(bx + z * .2f, by + z * .52f), new PointF(bx + z * .42f, by + z * .74f), new PointF(bx + z * .8f, by + z * .28f) });
        float left = x + 66 * s, wide = right - left;
        if (!string.IsNullOrEmpty(mod.Author) && w > 520 * s)
        {
            var f = FB(14 * s); float need = Math.Min(ArtworkTheme.TextWidth(g, mod.Author, f, 0, false) + 2 * s, wide * .34f);
            ArtworkTheme.DrawText(g, ArtworkTheme.FitText(g, mod.Author, f, 0, need), f, A(hot ? ink : ArtworkTheme.Muted), right - need, y + (h - 20 * s) / 2, need + 6 * s, 20 * s, localize: false);
            wide -= need + 16 * s;
        }
        ModName(g, title, left, y + h / 2, 18 * s, ink, hot && ink == Color.White ? 1 : 0, wide, true, 0, .86f);
        PopDown(g, held, down, row);
        Says(id, title, mod.Author ?? "", on);
        var at = RectangleF.Intersect(row, seen); if (at.Height > h / 2) AddHit(id, at.X, at.Y, at.Width, at.Height);
    }

    void PaintPickSearch(Graphics g, float x, float y, float w, float h)
    {
        float s = _s; bool hot = _hover == "ps:ask:find";
        SettingsBox(g, x, y, w, h, hot ? 1 : 0, _pickFind != "");
        float gx = x + 20 * s, gy = y + h / 2 - s, r = 5 * s;
        using (var pen = new Pen(A(ArtworkTheme.Muted), Math.Max(1.4f, 1.8f * s))) { g.DrawEllipse(pen, gx - r, gy - r, r * 2, r * 2); g.DrawLine(pen, gx + r * .75f, gy + r * .75f, gx + r * 1.8f, gy + r * 1.8f); }
        var f = FB(17 * s); float fx = x + 40 * s, room = w - 90 * s;
        if (_pickFind == "") ArtworkTheme.Label(g, "Search", f, A(ArtworkTheme.Muted), fx, y, h);
        else
        {
            float full = g.MeasureString(_pickFind, f).Width, shown = Math.Min(full, room);
            var clip = g.Save(); g.SetClip(new RectangleF(fx, y, room, h), CombineMode.Intersect);
            ArtworkTheme.DrawText(g, _pickFind, f, A(ArtworkTheme.Text), fx - (full - shown), y, full + 4 * s, h, localize: false);   // (a long one shows its end)
            g.Restore(clip);
            using var caret = new SolidBrush(A(ArtworkTheme.Accent)); g.FillRectangle(caret, fx + shown + s, y + 8 * s, Math.Max(1, 2 * s), h - 16 * s);
        }
        if (ByPad && SignFor(Key.F3) is { } sign) { float z = MathF.Round(25 * s); PaintSign(g, sign, x + w - SignWidth(sign, z) - 8 * s, y + h / 2, z); }   // (the button that searches: PadSigns.cs)
        Says("ps:ask:find", "Search", _pickFind); AddHit("ps:ask:find", x, y, w, h);
    }
}
