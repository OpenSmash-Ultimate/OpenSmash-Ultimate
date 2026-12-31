// SPDX-License-Identifier: GPL-3.0-or-later
// MODS > PRESETS (0.6.0): the launch presets' editor (LauncherForm.Presets.cs). The presets on the left (and a new one, empty
// or from the mods on now); on the right the chosen one: rename, default (the MODDED card starts on it), delete, ARCropolis'
// code patches (as the game decides / on / off) and its mods ticked, plugin mods marked. A mod of the preset that is no
// longer installed is listed too, marked, to be taken out. Every change is saved at once; it counts the next time the
// preset is played (mods.json is not touched here).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    public partial class LauncherForm
    {
        string _presetEdit = "";   // (the preset shown on the right)
        int _peScroll;             // (the mods list's first row)
        int _peRows = 1;           // (rows the list shows)

        void OpenPresetEditor(string id)
        {
            PresetsReload();
            _presetEdit = _presets.Find(id) != null ? id : _presets.Presets.FirstOrDefault()?.Id ?? "";
            _peScroll = 0;
            _playFocus = "";
            GoView("presets");
            UpdateMods();
        }

        /// <summary>the right column's mods: installed (by title), then the preset's that are not installed any more</summary>
        List<(string Name, string Title, bool Plugin, bool Missing)> PresetEditorMods(LaunchPreset? p)
        {
            var list = _mods.Where(m => m.Name != CodePatches).GroupBy(m => m.Name).Select(g => g.First())
                .OrderBy(m => string.IsNullOrEmpty(m.Title) ? m.Name : m.Title, StringComparer.OrdinalIgnoreCase)
                .Select(m => (m.Name, string.IsNullOrEmpty(m.Title) ? m.Name : m.Title, m.Plugin, false)).ToList();
            // (0.6.0 e2e: HDR's three folders all say "HewDraw Remix": a title more than one mod has gets its folder beside it)
            var shared = list.GroupBy(m => m.Item2, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
                if (shared.Contains(list[i].Item2) && !string.Equals(list[i].Item1, list[i].Item2, StringComparison.OrdinalIgnoreCase))
                    list[i] = (list[i].Item1, list[i].Item2 + "  (" + list[i].Item1 + ")", list[i].Item3, list[i].Item4);
            if (p != null && _modsChecked)
                foreach (var n in p.Mods.Where(n => list.All(x => x.Item1 != n))) list.Add((n, n, false, true));
            return list;
        }

        bool ActivatePresetEditorHit(string id)
        {
            if (!id.StartsWith("pe:", StringComparison.Ordinal)) return false;
            var p = _presets.Find(_presetEdit);
            if (id.StartsWith("pe:sel:", StringComparison.Ordinal)) { _presetEdit = id.Substring(7); _peScroll = 0; }
            else if (id == "pe:new" || id == "pe:fromcur")
            {
                if (_presets.Foreign) { UiLocale.Message("config\\launch_presets.json is not one this launcher reads: presets cannot be saved.", "OpenSmash"); return true; }
                if (_presets.Presets.Count >= LaunchPresets.MaxPresets) { UiLocale.Message(UiLocale.Format("{0} presets at most: delete one first.", LaunchPresets.MaxPresets), "OpenSmash"); return true; }
                string? name = AskName(UiLocale.Text(id == "pe:new" ? "New preset" : "Save current mods as preset"), _presets.FreeName(UiLocale.Text("My preset")));
                if (name == null) return true;
                var mods = id == "pe:new" ? new List<string>() : InstalledMods().Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(n => n, StringComparer.Ordinal).ToList();
                var np = _presets.Add(name, mods, id == "pe:new" ? null : CodePatchesSetting());
                _presetEdit = np.Id;
                _peScroll = 0;
                PresetsSave();
            }
            else if (p == null) return true;
            else if (id == "pe:rename")
            {
                string? name = AskName(UiLocale.Text("Rename preset"), p.Name);
                if (name != null && name != p.Name) { p.Name = name; PresetsSave(); }
            }
            else if (id == "pe:default") { _presets.Default = _presets.Default == p.Id ? null : p.Id; PresetsSave(); }
            else if (id == "pe:delete")
            {
                if (UiLocale.Message(this, UiLocale.Format("Delete the preset \"{0}\"? Its mods stay installed.", p.Name), "OpenSmash", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return true;
                int at = _presets.Presets.IndexOf(p);
                _presets.Remove(p.Id);
                if (_presetSel == p.Id) _presetSel = _presets.Selected;
                _presetEdit = _presets.Presets.Count == 0 ? "" : _presets.Presets[Math.Clamp(at, 0, _presets.Presets.Count - 1)].Id;
                _playFocus = "";
                PresetsSave();
            }
            else if (id == "pe:code") { p.CodePatches = p.CodePatches switch { null => true, true => false, false => null }; PresetsSave(); }
            else if (id.StartsWith("pe:mod:", StringComparison.Ordinal) && int.TryParse(id.Substring(7), out int i))
            {
                var mods = PresetEditorMods(p);
                if (i >= 0 && i < mods.Count)
                {
                    string n = mods[i].Name;
                    if (!p.Mods.Remove(n)) p.Mods.Add(n);
                    PresetsSave();
                }
            }
            Invalidate();
            return true;
        }

        bool PresetEditorKey(KeyEventArgs e)
        {
            if (e.KeyCode is Keys.Escape or Keys.Back) { GoBack(); return true; }
            if (e.KeyCode == Keys.Enter)
            {
                string id = _hover != "" && _playFocusables.Any(f => f.Id == _hover) ? _hover : _playFocus;
                if (_playFocusables.Any(f => f.Id == id)) { _playFocus = id; ActivateHit(id); }
                Invalidate();
                return true;
            }
            if (e.KeyCode is not (Keys.Up or Keys.Down or Keys.Left or Keys.Right)) return false;
            if (_playFocusables.Count == 0) return true;
            if (_playFocus == "" || !_playFocusables.Any(f => f.Id == _playFocus)) { _playFocus = _playFocusables[0].Id; Invalidate(); return true; }
            // (the mods list scrolls under the focus: Up / Down past its ends moves it a row)
            if (_playFocus.StartsWith("pe:mod:", StringComparison.Ordinal) && int.TryParse(_playFocus.Substring(7), out int i) && e.KeyCode is Keys.Up or Keys.Down)
            {
                int n = PresetEditorMods(_presets.Find(_presetEdit)).Count;
                int next = i + (e.KeyCode == Keys.Down ? 1 : -1);
                if (next >= 0 && next < n)
                {
                    if (next < _peScroll) _peScroll = next;
                    if (next >= _peScroll + _peRows) _peScroll = next - _peRows + 1;
                    _playFocus = "pe:mod:" + next;
                    Invalidate();
                    return true;
                }
                if (next >= n) return true;
            }
            _playFocus = FocusStep(_playFocusables, _playFocus, e.KeyCode);
            Invalidate();
            return true;
        }

        void PresetEditorWheel(int delta)
        {
            int n = PresetEditorMods(_presets.Find(_presetEdit)).Count;
            _peScroll = Math.Clamp(_peScroll - Math.Sign(delta) * 2, 0, Math.Max(0, n - _peRows));
            Invalidate();
        }

        void PaintPresetEditor(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = W - 2 * x;
            _playFocusables.Clear();
            PaintSectionHead(g, "03 / MODS", "PRESETS");
            AddFocus("nav:back", x, 78 * s, 140 * s, 32 * s);   // (the "MODS" link above the title)
            float top = (ContentTop + 30) * s, bottom = H - StatusH * s - 20 * s;
            float lw = Math.Min(300 * s, cw * 0.32f), rx = x + lw + 28 * s, rw = x + cw - rx;
            bool Hot(string id) => _hover == id || (_keys && _playFocus == id);

            // the presets
            {
                var st = PushReveal(g, 0);
                Theme.Label(g, UiLocale.Format("LAUNCH PRESETS  ({0})", _presets.Presets.Count), FM(11 * s), A(Theme.Dim), x, top - 26 * s, 20 * s, 11 * s * 0.16f);
                HLine(g, x, x + lw, top);
                float rowH = 44 * s, ry = top;
                foreach (var p in _presets.Presets)
                {
                    if (ry + rowH > bottom - 2 * rowH) break;
                    string id = "pe:sel:" + p.Id;
                    bool sel = p.Id == _presetEdit;
                    float e = Theme.Ease(Math.Max(Hov(id, Hot(id)), sel ? 1 : 0));
                    RowWash(g, x, ry, lw, rowH, e, sel ? 0.2f : 0.14f);
                    if (sel) using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x, ry, 3 * s, rowH);
                    var (_, count, _, missing) = PresetSummary(p.Id);
                    string right = missing > 0 ? UiLocale.Format("{0} MISSING", missing) : UiLocale.Format(count == 1 ? "{0} MOD" : "{0} MODS", count);
                    float rwid = Theme.TextWidth(g, right, FM(11 * s), 1.1f * s, localize: false);
                    Theme.DrawText(g, p.Name + (_presets.Default == p.Id ? "  ★" : ""), FB(14 * s, true), A(Theme.Text), x + 14 * s, ry, lw - 28 * s - rwid, rowH, localize: false);
                    Theme.Label(g, right, FM(11 * s), A(missing > 0 ? Theme.Warn : Theme.Muted), x, ry, rowH, 1.1f * s, StringAlignment.Far, lw - 10 * s);
                    HLine(g, x, x + lw, ry + rowH);
                    AddHit(id, x, ry, lw, rowH);
                    AddFocus(id, x, ry, lw, rowH);
                    ry += rowH;
                }
                foreach (var (id, text) in new[] { ("pe:new", "+ NEW PRESET"), ("pe:fromcur", "+ FROM THE MODS ON NOW") })
                {
                    float hv = Hov(id, Hot(id));
                    RowWash(g, x, ry, lw, rowH, Theme.Ease(hv));
                    Theme.Label(g, text, FM(12 * s, true), A(Theme.Mix(Theme.Muted, Theme.Accent, hv)), x + 14 * s, ry, rowH, 12 * s * 0.1f);
                    AddHit(id, x, ry, lw, rowH);
                    AddFocus(id, x, ry, lw, rowH);
                    ry += rowH;
                }
                PopFade(g, st);
            }

            // the chosen preset
            var cur = _presets.Find(_presetEdit);
            var st2 = PushReveal(g, 1);
            if (cur == null)
            {
                Theme.Label(g, "NO PRESETS YET.", FD(34 * s), A(Theme.Text), rx, top + 4 * s, 40 * s, 0.3f * s);
                Theme.DrawWrapped(g, "A preset is a list of mods to play with: PLAY on the MODDED card turns its mods on and the others off. Your mods stay installed. Make one from the mods on now, or a new one to tick.",
                    FB(14 * s), A(Theme.Muted), rx, top + 56 * s, Math.Min(rw, 560 * s), 80 * s);
                PopFade(g, st2);
                return;
            }
            float bh = 32 * s, by = top + 2 * s;
            {   // RENAME, DEFAULT, DELETE at the right; the name as big as fits at the left
                var buttons = new List<(string Id, string Label)> { ("pe:rename", "RENAME"), ("pe:default", _presets.Default == cur.Id ? "★ DEFAULT" : "SET AS DEFAULT"), ("pe:delete", "DELETE") };
                var bf = 12 * s;
                float bx = rx + rw;
                for (int i = buttons.Count - 1; i >= 0; i--)
                {
                    float bw = ButtonWidth(g, buttons[i].Label, bf, 96 * s);
                    bx -= bw;
                    bool primary = buttons[i].Id == "pe:default" && _presets.Default == cur.Id;
                    float bhv = Hov(buttons[i].Id, Hot(buttons[i].Id));
                    Theme.ButtonAnimated(g, buttons[i].Label, bx, by, bw, bh, s, primary, 0, true, bf, _alpha, press: Press(buttons[i].Id));
                    if (bhv > 0.01f) PaintFocusRing(g, bx, by, bw, bh, Math.Min(12 * s, bh * 0.24f), bhv);
                    AddHit(buttons[i].Id, bx, by, bw, bh);
                    AddFocus(buttons[i].Id, bx, by, bw, bh);
                    bx -= 10 * s;
                }
                float nw = bx - rx - 16 * s, px = 34 * s;
                while (px > 18 * s && Theme.TextWidth(g, cur.Name, FD(px), 0.3f * s, localize: false) > nw) px -= 1 * s;
                Theme.DrawText(g, cur.Name, FD(px), A(Theme.Text), rx, by - 4 * s, nw, 40 * s, localize: false);
            }
            Theme.DrawText(g, "Changes are saved at once. They count the next time you play this preset.", FB(12.5f * s), A(Theme.Muted), rx, top + 44 * s, rw, 18 * s);

            // ARCropolis' code patches
            float cy = top + 74 * s, crh = 38 * s;
            {
                const string id = "pe:code";
                float hv = Hov(id, Hot(id));
                RowWash(g, rx, cy, rw, crh, Theme.Ease(hv));
                Theme.Label(g, "ARCROPOLIS CODE PATCHES", FM(11.5f * s, true), A(Theme.Text), rx + 12 * s, cy, crh, 11.5f * s * 0.12f);
                string v = cur.CodePatches switch { true => "ON", false => "OFF", _ => "AUTO (ON WITH MODS)" };
                float vw = Theme.TextWidth(g, v, FM(11 * s, true), 1.1f * s) + 24 * s;
                using (var path = Theme.Para(rx + rw - vw - 8 * s, cy + 7 * s, vw, crh - 14 * s, 5 * s))
                {
                    using (var b = new SolidBrush(A(cur.CodePatches == null ? Theme.Bg3 : Theme.Mix(Theme.Bg3, Theme.Accent, cur.CodePatches == true ? 0.7f : 0.15f)))) g.FillPath(b, path);
                    using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, path);
                }
                Theme.Label(g, v, FM(11 * s, true), A(Theme.Text), rx + rw - vw - 8 * s, cy + 7 * s, crh - 14 * s, 1.1f * s, StringAlignment.Center, vw);
                HLine(g, rx, rx + rw, cy + crh);
                AddHit(id, rx, cy, rw, crh);
                AddFocus(id, rx, cy, rw, crh);
            }

            // its mods, ticked
            var mods = PresetEditorMods(cur);
            float lt = cy + crh + 36 * s, rowH2 = 36 * s;
            int on = mods.Count(m => cur.Mods.Contains(m.Name));
            Theme.Label(g, UiLocale.Format("MODS IN THIS PRESET  ({0} OF {1})", on, mods.Count(m => !m.Missing)), FM(11 * s), A(Theme.Dim), rx, lt - 24 * s, 20 * s, 11 * s * 0.16f);
            HLine(g, rx, rx + rw, lt);
            _peRows = Math.Max(1, (int)((bottom - lt) / rowH2));
            _peScroll = Math.Clamp(_peScroll, 0, Math.Max(0, mods.Count - _peRows));
            if (mods.Count == 0)
                Theme.Label(g, _modsChecked ? "No mods installed. Browse GameBanana on the MODS page." : "Loading...", FB(14 * s), A(Theme.Muted), rx, lt + 8 * s, 24 * s);
            for (int k = 0; k < _peRows && _peScroll + k < mods.Count; k++)
            {
                int i = _peScroll + k;
                var m = mods[i];
                string id = "pe:mod:" + i;
                float ry = lt + k * rowH2;
                bool tick = cur.Mods.Contains(m.Name);
                float e = Theme.Ease(Hov(id, Hot(id)));
                RowWash(g, rx, ry, rw, rowH2, e);
                float bs = 16 * s, bxx = rx + 12 * s, byy = ry + (rowH2 - bs) / 2;
                using (var pen = new Pen(A(tick ? Theme.Accent : Theme.Dim), Math.Max(1, 1.5f * s))) g.DrawRectangle(pen, bxx, byy, bs, bs);
                if (tick)
                {
                    using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, bxx, byy, bs, bs);
                    using var pen = new Pen(A(Color.White), Math.Max(1.5f, 2 * s));
                    g.DrawLines(pen, new[] { new PointF(bxx + 3.5f * s, byy + 8 * s), new PointF(bxx + 7 * s, byy + 11.5f * s), new PointF(bxx + 12.5f * s, byy + 4.5f * s) });
                }
                float chipW = 0;
                string chip = m.Missing ? "NOT INSTALLED" : m.Plugin ? "PLUGIN" : "";
                if (chip != "")
                {
                    var cf = FM(10 * s, true);
                    chipW = Theme.TextWidth(g, chip, cf, 1.1f * s) + 18 * s;
                    float chx = rx + rw - chipW - 8 * s;
                    using (var path = Theme.Para(chx, ry + 9 * s, chipW, rowH2 - 18 * s, 4 * s))
                    using (var pen = new Pen(A(m.Missing ? Theme.Warn : Theme.Dim), Math.Max(1, s))) g.DrawPath(pen, path);
                    Theme.Label(g, chip, cf, A(m.Missing ? Theme.Warn : Theme.Muted), chx, ry + 9 * s, rowH2 - 18 * s, 1.1f * s, StringAlignment.Center, chipW);
                }
                Theme.DrawText(g, m.Title, FB(14 * s, tick), A(m.Missing ? Theme.Warn : tick ? Theme.Text : Theme.Muted), bxx + bs + 14 * s, ry, rw - (bs + 40 * s) - chipW - 16 * s, rowH2, localize: false);
                HLine(g, rx, rx + rw, ry + rowH2);
                AddHit(id, rx, ry, rw, rowH2);
                AddFocus(id, rx, ry, rw, rowH2);
            }
            if (mods.Count > _peRows)
            {
                float trackH = _peRows * rowH2, th = trackH * _peRows / mods.Count, tt = lt + trackH * _peScroll / mods.Count;
                using (var b = new SolidBrush(A(Theme.Dim))) g.FillRectangle(b, rx + rw + 6 * s, tt, 2 * s, th);
            }
            PopFade(g, st2);
        }
    }
}
