// Settings: every category in a column at the left, and the options of the one that is pointed at beside it, in low rows, so
// that many of them are on the screen. The version that opens with tiles, one for each category (SettingsMenu.cs), is kept as
// it was and shows with OPENSMASH_SETTINGS=tiles.
using System.Drawing;
using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    internal static bool SettingsSide = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS") != "tiles";
    bool _sideColumn = true;                         // (the column is what the arrows move in; else the options)
    string _sideOver = ""; double _sideOverAt;       // (the category the pointer is on, and since when)
    internal bool InColumn => SettingsSide && _sideColumn;
    int[] SideTabs() => SettingsTiles().SelectMany(SettingsGroupMembers).ToArray();

    // One grid for both sides: a category and an option have the same height and the same step, both start on one line, and the
    // window's edges are as far from the one as from the other. A narrow window has only the categories' marks.
    const float SideRow = 45, SideStep = 58, SideHead = 38;
    (float X, float W, float OptX, float OptW) SideLayout(int W)
    {
        float s = _s, edge = (W < 900 * s ? 28 : W < 1100 * s ? 40 : 68) * s, all = Math.Min(W - 2 * edge, 1240 * s), x = (W - all) / 2, w = (W < 900 * s ? 56 : W < 1100 * s ? Math.Clamp(SideName(17.2f * s) / s + 73, 212, 240) : Math.Clamp(SideName(19 * s) / s + 74, 250, 300)) * s, gap = (W < 900 * s ? 28 : W < 1100 * s ? 36 : 54) * s;
        return (x, w, x + w + gap, all - w - gap);
    }
    // (the longest name of a category: in some languages the column is a little wider for it)
    float SideName(float px) => SideTabs().Max(t => WordWidth(UiLocaleText(_settingsTabs[t].Name), px));
    // Every option's choices take the same width, so that they line up, one under the other.
    float SideChoices(float optW) => Math.Min(400 * _s, optW * .49f);
    const float SideValue = 17.5f;   // (a value's letters: a little smaller than the names, 20)

    float SideTop(int W) => (W < 900 * _s ? 174 : 160) * _s;   // (the band at the top reaches further down where the window is narrow)

    // The pointer on a category shows its options at once, but not on the way past it to another place, nor while a name is
    // typed. Never while the page is painted: opening a page closes the text field, which ended the launcher there.
    void SideFollowPointer()
    {
        if (!SettingsSide || IsInstaller || _view != "settings" || _settingsTabs.Length == 0) return;
        if (_keys || HasPrompt || PadsBusy || _editRow != null || _openDropdownKey != null || _editingKey != null || _pressed != "") { _sideOver = ""; return; }
        if (_hover.StartsWith("set:") || _hover.StartsWith("vol:") || _hover.StartsWith("update:") || _hover.StartsWith("dlc:") || _hover.StartsWith("storage:") || OnPadPage && RemapFocusable(_hover)) { _sideColumn = false; _sideOver = ""; return; }
        if (!_hover.StartsWith("tab:") || !int.TryParse(_hover[4..], out int tab)) { _sideOver = ""; return; }
        if (_hover != _sideOver) (_sideOver, _sideOverAt) = (_hover, Now);
        if (tab == _settingsTab) { _sideColumn = true; return; }
        if (Now - _sideOverAt < .06 && FrozenTime == null) return;
        SideShow(tab); _sideColumn = true;
    }
    void SideShow(int tab) { string hover = _hover; OpenSettingsPage(tab); _hover = hover; }

    void PaintSettingsColumn(Graphics g, int W, int H)
    {
        float s = _s; var (x, w, _, _) = SideLayout(W); int[] tabs = SideTabs();
        float top = SideTop(W), pitch = Math.Min(SideStep * s, (H - StatusH * s - 14 * s - top) / tabs.Length), h = Math.Min(SideRow * s, pitch - 8 * s);
        bool marks = w < 100 * s; int at = Array.IndexOf(tabs, _settingsTab);
        // (all names in one size: the longest's, unless that is much too long)
        float room = w - 72 * s, px = Math.Clamp(21 * s * room / SideName(21 * s), 17 * s, 21 * s);
        float since = OptSinceIn("column:" + _settingsTab);
        foreach (int i in Enumerable.Range(0, tabs.Length).OrderBy(i => i == at))   // (the chosen one last: its frame lies over its neighbours)
        {
            string name = _settingsTabs[tabs[i]].Name; bool on = i == at, here = on && _sideColumn && _openDropdownKey == null && _editingKey == null;
            float y = MathF.Round(top + i * pitch), hover = on ? 0 : MathF.Round(Hov("tab:" + tabs[i], _hover == "tab:" + tabs[i]) * 5) / 5;
            var st = g.Save(); Sink(g, "tab:" + tabs[i], x, y, w, h); if (here) { Lean(g); OptFrame(g, x, y, w, h, since); }
            Still(g, $"category:{name}:{on}:{here}:{hover}:{marks}:{px}", x, y, w, h, 20 * s, (d, l, t) => PaintCategory(d, name, l, t, w, h, on, here, hover, marks, px));
            if (here) OptFlash(g, x, y, w, h, since);
            g.Restore(st);
            AddHit("tab:" + tabs[i], x - 6 * s, top + i * pitch - (pitch - h) / 2, w + 12 * s, pitch - .1f);
        }
        if (_sideColumn && at >= 0 && (W >= 1200 * s || _settingsTabs[tabs[at]].Name is not ("Update" or "DLC" or "Storage"))) _help = OpenSmash.Launcher.UiLocale.Text(PageHelp(_settingsTabs[tabs[at]].Name));
    }
    // (its own clock: the options' frame has the other one)
    string _sideId = ""; double _sideAt = -10;
    float OptSinceIn(string id) { if (id != _sideId && !_warming) (_sideId, _sideAt) = (id, _sideId == "" ? -10 : Now); return (float)(Now - _sideAt); }

    // Only the chosen one is a bar; the others are a mark and a name.
    void PaintCategory(Graphics g, string name, float x, float y, float w, float h, bool on, bool here, float hover, bool marks, float px)
    {
        float s = _s, z = 27 * s, mid = marks ? w / 2 : 29 * s;
        if (on || hover > 0)
        {
            using (var b = new SolidBrush(A(here ? Vivid(PageColor()) : on ? OptSlate : ArtworkTheme.Fade(OptBlock, .7f * hover)))) g.FillRectangle(b, x, y, w, h);
            if (on) Hatch(g, x, y, w, h, .1f, 7);
        }
        DrawMarkIn(g, PageMark(name), x + mid - z / 2, y + (h - z) / 2, z, on ? Color.White : OptMark);
        if (marks) return;
        var (lines, size, _) = OptName(name, px, w - 70 * s);
        for (int i = 0; i < lines.Length; i++)
            PaintWord(g, lines[i], x + 60 * s + WordWidth(lines[i], size) / 2, y + h / 2 + (i - (lines.Length - 1) / 2f) * size * 1.1f, size, on ? Color.White : OptInk, 0);
    }

    // The arrows: up and down through the categories, right or Enter into the options, left or Back out of them again.
    // null: as on every page of options.
    bool? HandleColumnKey(Key key)
    {
        if (_openDropdownKey != null || key is Key.PageUp or Key.PageDown && !_sideColumn) return null;   // (from the column they go along the top bar, as on every page)
        int[] tabs = SideTabs(); int at = Array.IndexOf(tabs, _settingsTab);
        if (_sideColumn)
        {
            if (key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter)) return false;
            _keys = true; _hover = "";
            if (key is Key.Right or Key.Enter) { _sideColumn = false; _sel = RowLast(_settingsTab); _settingsScroll = 0; _rowReveal = true; _remapFocus = FirstPadItem(); _padReveal = true; return true; }
            int to = key == Key.Up ? at - 1 : key == Key.Down ? at + 1 : -1;
            if (GoesRound && key is Key.Up or Key.Down) to = ListStep(to, tabs.Length);   // (PadMenu.cs)
            if (to < 0 || to >= tabs.Length) Bump(key); else SideShow(tabs[to]);
            return true;
        }
        if (key == Key.Escape) { if (!BackToPlay()) CloseSettingsPage(); return true; }   // (PlayReturn.cs)
        if (key != Key.Left) return null;
        if (HandleFocusKey(key)) return true;   // (Update and Storage: their buttons)
        _keys = true; CloseSettingsPage(); return true;
    }
}
