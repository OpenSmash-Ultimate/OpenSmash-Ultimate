// SPDX-License-Identifier: GPL-3.0-or-later
// Launch presets (0.6.0): the MODDED card's list (PLAY page) and their editor (MODS > PRESETS). A preset is a name and the
// mods it turns on (plugin mods among them) and ARCropolis' code patches switch (OpenSmash.Core.LaunchPresets, kept in
// config\launch_presets.json). PLAY with one: its mods on and every other mod off in mods\mods.json (tools\os_mods.py switch),
// one apply (about 5 s with ARCropolis, shown as "PREPARING"), then the game. A preset whose mods are not all installed any
// more says which instead of starting with half of them. "All my mods" is the MODS page's own set, as Play Modded was.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    public partial class LauncherForm
    {
        LaunchPresets _presets = new LaunchPresets();
        string _presetSel = LaunchPresets.AllId;   // (the MODDED card's entry)
        bool _presetsOpen;          // the list open over the cards
        int _presetsHover, _presetsFirst;
        bool _presetNeedsApply;     // (a preset switched mods.json: PrepareModsForLaunch applies, whatever applied.json says)
        string _presetApplyLabel = "";
        const string CodePatches = ":code_patches";   // (tools/os_mods.py CODE)
        /// <summary>an apply with ARCropolis, measured (0.5.5 tools, 3 mods): 5 s</summary>
        const int PresetApplySeconds = 5;

        void PresetsReload()
        {
            _presets = LaunchPresets.Load(_repo);
            _presetSel = _presets.Selected;
        }

        void PresetsSave()
        {
            if (!_presets.Save(_repo) && _presets.Foreign)
                Updater.Log(_repo, "launch presets: config\\launch_presets.json is not one this launcher reads: left as it is");
        }

        /// <summary>the installed mods (folder -> on), without the code patches' switch</summary>
        Dictionary<string, bool> InstalledMods() => _mods.Where(m => m.Name != CodePatches).GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First().Enabled);

        /// <summary>the mods on now are exactly the preset's (its mods no longer installed left out)</summary>
        bool PresetIsOnNow(LaunchPreset p)
        {
            var installed = InstalledMods();
            var want = new HashSet<string>(p.Mods.Where(installed.ContainsKey), StringComparer.Ordinal);
            return want.SetEquals(installed.Where(kv => kv.Value).Select(kv => kv.Key));
        }

        /// <summary>mods.json's own code_patches (null: absent, as the game decides)</summary>
        bool? CodePatchesSetting()
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_modsDir, "mods.json")));
                return doc.RootElement.TryGetProperty("code_patches", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }

        /// <summary>(name, mods, plugin mods, mods missing) of an entry, for the box and the list</summary>
        (string Name, int Count, int Plugins, int Missing) PresetSummary(string id)
        {
            var installed = _mods.Where(m => m.Name != CodePatches).ToList();
            if (id == LaunchPresets.AllId || _presets.Find(id) is not { } p)
            {
                var names = _presets.Base?.Mods ?? installed.Where(m => m.Enabled).Select(m => m.Name).ToList();
                return (UiLocale.Text("All my mods"), names.Count, installed.Count(m => m.Plugin && names.Contains(m.Name)), 0);
            }
            int missing = _modsChecked ? p.Mods.Count(n => installed.All(m => m.Name != n)) : 0;
            string name = p.Name + (_presets.Default == p.Id ? "  ★" : "");
            return (name, p.Mods.Count, installed.Count(m => m.Plugin && p.Mods.Contains(m.Name)), missing);
        }

        // ---- PLAY with a preset ----------------------------------------------------------------------------------------

        /// <summary>mods.json switched to the entry's set (before StartPlayCore): false when it should not start</summary>
        async Task<bool> PresetPrepare(string id)
        {
            _presets = LaunchPresets.Load(_repo);
            if (!await RefreshMods() || !_modsChecked)   // (the switches as mods.json has them now)
            {
                UiLocale.Message("The mods could not be read. Open MODS, then try again.", "OpenSmash");
                return false;
            }
            var installed = InstalledMods();
            LaunchPreset? want;
            string name;
            if (id == LaunchPresets.AllId || _presets.Find(id) == null)
            {
                id = LaunchPresets.AllId;
                want = _presets.Base;   // (null: the MODS page's own set is on: nothing to switch)
                name = UiLocale.Text("All my mods");
            }
            else
            {
                want = _presets.Find(id)!;
                name = want.Name;
            }
            bool? codeSetting = CodePatchesSetting();
            PresetSwitch d = want == null ? new PresetSwitch() : LaunchPresets.Diff(want, installed, codeSetting);
            if (id != LaunchPresets.AllId && d.Missing.Count > 0)
            {
                UiLocale.Message(this, UiLocale.Format("\"{0}\" has mods that are no longer installed:", name) + "\n\n" + string.Join("\n", d.Missing.Take(12))
                    + (d.Missing.Count > 12 ? "\n..." : "") + "\n\n" + UiLocale.Text("Install them again, or take them out of the preset (MODS > PRESETS)."),
                    "OpenSmash", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            if (id != LaunchPresets.AllId && _presets.Base == null)   // (the MODS page's own set kept for All my mods)
                _presets.Base = new LaunchPreset { Mods = installed.Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(n => n, StringComparer.Ordinal).ToList(), CodePatches = codeSetting };
            // (a set without a code patches setting where mods.json has one: taken out, so the game decides again)
            bool clearCode = want != null && want.CodePatches == null && codeSetting != null && id == LaunchPresets.AllId;
            if (d.Changes || clearCode)
            {
                SetLoad(UiLocale.Format("PREPARING {0}  ·  ABOUT {1} S", name.ToUpperInvariant(), PresetApplySeconds), -1);
                string why = "";
                await Task.Run(() =>
                {
                    try
                    {
                        if (d.TurnOff.Count > 0) OsMods(new[] { "switch" }.Concat(d.TurnOff).Append("off").ToArray());
                        if (d.TurnOn.Count > 0) OsMods(new[] { "switch" }.Concat(d.TurnOn).Append("on").ToArray());
                        if (d.CodePatches is bool cp) OsMods(new[] { "switch", CodePatches, cp ? "on" : "off" });
                        else if (clearCode) ClearCodePatchesSetting();
                    }
                    catch (Exception e) { why = e.Message; }
                });
                if (why != "")
                {
                    ClearLoad();
                    UiLocale.Message(UiLocale.Text("The preset could not be switched on.\n\n") + why, "OpenSmash");
                    await RefreshMods();
                    return false;
                }
                _presetNeedsApply = true;
                _presetApplyLabel = UiLocale.Format("PREPARING {0}  ·  ABOUT {1} S", name.ToUpperInvariant(), PresetApplySeconds);
                await RefreshMods();   // (the plugins' build reasons for the new set: StartPlayCore asks about them)
                ClearLoad();
            }
            if (id == LaunchPresets.AllId) { _presets.Base = null; _presets.Applied = null; }
            else _presets.Applied = id;
            _presets.Last = id;
            _presetSel = id;
            PresetsSave();
            return true;
        }

        /// <summary>mods.json's code_patches taken out (the game decides again: on while a mod runs). os_mods.py has no
        /// command for it; the file is the mod manager's, rewritten the way tools/mods.py writes it (indent 2).</summary>
        void ClearCodePatchesSetting()
        {
            string path = Path.Combine(_modsDir, "mods.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("code_patches", out _)) return;
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject())
                    if (prop.Name != "code_patches") prop.WriteTo(w);
                w.WriteEndObject();
            }
            File.WriteAllBytes(path, ms.ToArray());
        }

        // ---- the list on the MODDED card ------------------------------------------------------------------------------

        /// <summary>the list's entries: the presets, then All my mods</summary>
        List<string> PresetEntries()
        {
            var list = _presets.Presets.Select(p => p.Id).ToList();
            list.Add(LaunchPresets.AllId);
            return list;
        }

        void PresetsToggle()
        {
            if (_presetsOpen) { _presetsOpen = false; Invalidate(); return; }
            PresetsReload();
            _presetsOpen = true;
            _presetsHover = Math.Max(0, PresetEntries().IndexOf(_presetSel));
            _presetsFirst = 0;
            if (_mods.Count == 0 || !_modsChecked) UpdateMods();
            Invalidate();
        }

        void PresetChoose(string id)
        {
            _presetSel = id;
            _presets.Last = id;
            PresetsSave();
            _presetsOpen = false;
            _playFocus = "play:mods";
            Invalidate();
        }

        bool ActivatePresetHit(string id)
        {
            if (id == "pdd:block") { _presetsOpen = false; Invalidate(); return true; }
            if (id == "pdd:panel") return true;
            if (id.StartsWith("pdd:item:", StringComparison.Ordinal))
            {
                var entries = PresetEntries();
                if (int.TryParse(id.Substring(9), out int i) && i >= 0 && i < entries.Count) PresetChoose(entries[i]);
                return true;
            }
            if (id == "pdd:save") { _presetsOpen = false; SaveCurrentAsPreset(); return true; }
            if (id == "pdd:edit") { _presetsOpen = false; OpenPresetEditor(_presetSel); return true; }
            return ActivatePresetEditorHit(id);
        }

        bool PresetsKey(KeyEventArgs e)
        {
            int n = PresetEntries().Count;   // (then n: Save, n + 1: Edit)
            if (e.KeyCode == Keys.Up) _presetsHover = _presetsHover >= n ? n - 1 : Math.Max(0, _presetsHover - 1);
            else if (e.KeyCode == Keys.Down) _presetsHover = _presetsHover < n ? _presetsHover + 1 : _presetsHover;
            else if (e.KeyCode == Keys.Left && _presetsHover == n + 1) _presetsHover = n;
            else if (e.KeyCode == Keys.Right && _presetsHover == n) _presetsHover = n + 1;
            else if (e.KeyCode == Keys.Enter)
                ActivateHit(_presetsHover < n ? "pdd:item:" + _presetsHover : _presetsHover == n ? "pdd:save" : "pdd:edit");
            else if (e.KeyCode is Keys.Escape or Keys.Back) _presetsOpen = false;
            else if (e.KeyCode is Keys.Left or Keys.Right) { }
            else return false;
            _keys = true;
            Invalidate();
            return true;
        }

        void PaintPresetList(Graphics g, int W, int H)
        {
            float s = _s;
            var entries = PresetEntries();
            int n = entries.Count;
            AddHit("pdd:block", 0, 0, W, H);   // (a click elsewhere closes it)
            float x = _presetSelRect.X - 20 * s, w = Math.Max(_presetSelRect.Width + 40 * s, 340 * s);
            if (x + w > W - 12 * s) x = W - 12 * s - w;
            float headH = 28 * s, rowH = 46 * s, footH = 36 * s;
            float below = H - StatusH * s - 8 * s - (_presetSelRect.Bottom + 4 * s), above = _presetSelRect.Top - 4 * s - (HeaderH + 8) * s;
            bool up = below < headH + footH + Math.Min(n, 3) * rowH && above > below;
            float room = up ? above : below;
            int shown = Math.Max(1, Math.Min(n, (int)((room - headH - footH) / rowH)));
            _presetsHover = Math.Clamp(_presetsHover, 0, n + 1);
            if (_presetsHover < n)
            {
                if (_presetsHover < _presetsFirst) _presetsFirst = _presetsHover;
                if (_presetsHover >= _presetsFirst + shown) _presetsFirst = _presetsHover - shown + 1;
            }
            _presetsFirst = Math.Clamp(_presetsFirst, 0, Math.Max(0, n - shown));
            float h = headH + shown * rowH + footH;
            float y = up ? _presetSelRect.Top - 4 * s - h : _presetSelRect.Bottom + 4 * s;

            using (var shadow = new SolidBrush(A(Color.FromArgb(150, 0, 0, 0)))) g.FillRectangle(shadow, x + 6 * s, y + 10 * s, w, h);
            using (var b = new SolidBrush(A(Theme.Mix(Theme.Bg2, Theme.Text, 0.04f)))) g.FillRectangle(b, x, y, w, h);
            using (var pen = new Pen(A(Theme.Mix(Theme.Bg2, Theme.Text, 0.42f)), Math.Max(1, s))) g.DrawRectangle(pen, x, y, w, h);
            AddHit("pdd:panel", x, y, w, h);   // (inside, between the rows: nothing)
            var mf = FM(10.5f * s);
            Theme.Label(g, "LAUNCH PRESETS", mf, A(Theme.Muted), x + 14 * s, y, headH, 1.4f * s);
            Theme.Label(g, "★ = DEFAULT", mf, A(Theme.Muted), x, y, headH, 1.4f * s, StringAlignment.Far, w - 14 * s);
            HLine(g, x, x + w, y + headH);
            float ry = y + headH;
            for (int i = _presetsFirst; i < Math.Min(n, _presetsFirst + shown); i++)
            {
                string id = "pdd:item:" + i;
                bool sel = entries[i] == _presetSel;
                bool hot = _hover == id || (_keys && _presetsHover == i);
                if (sel || hot)
                    using (var b = new SolidBrush(A(sel ? Theme.Mix(Theme.Bg2, Theme.Accent, 0.12f) : Theme.Mix(Theme.Bg2, Theme.Text, 0.07f)))) g.FillRectangle(b, x + 1, ry, w - 2, rowH);
                if (sel) using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x + 1, ry, 3 * s, rowH);
                if (hot && !sel) using (var b = new SolidBrush(A(Theme.Text))) g.FillRectangle(b, x + 1, ry, 2 * s, rowH);
                // the dot: full for the chosen one
                float d = 9 * s, dx = x + 16 * s, dy = ry + rowH / 2 - d / 2;
                using (var pen = new Pen(A(sel ? Theme.Accent : Theme.Dim), Math.Max(1, 1.4f * s))) g.DrawEllipse(pen, dx, dy, d, d);
                if (sel) using (var b = new SolidBrush(A(Theme.Accent))) g.FillEllipse(b, dx + 2 * s, dy + 2 * s, d - 4 * s, d - 4 * s);
                var (name, count, plugins, missing) = PresetSummary(entries[i]);
                string countText = UiLocale.Format(count == 1 ? "{0} MOD" : "{0} MODS", count);
                float cw = Theme.TextWidth(g, countText, FM(11 * s), 1.1f * s, localize: false);
                float tx = x + 38 * s, tw = w - 38 * s - 14 * s - cw - 12 * s;
                Theme.DrawText(g, name, FB(13.5f * s, true), A(Theme.Text), tx, ry + 6 * s, tw, 18 * s, localize: false);
                string sub = entries[i] == LaunchPresets.AllId ? UiLocale.Text("Your mods as the MODS page has them")
                    : missing > 0 ? UiLocale.Format(missing == 1 ? "{0} mod not installed any more" : "{0} mods not installed any more", missing)
                    : plugins > 0 ? UiLocale.Format(plugins == 1 ? "{0} plugin mod" : "{0} plugin mods", plugins) : UiLocale.Text("Mods only");
                Theme.DrawText(g, sub, FB(11.5f * s), A(missing > 0 ? Theme.Warn : Theme.Muted), tx, ry + 24 * s, tw, 16 * s, localize: false);
                Theme.Label(g, countText, FM(11 * s), A(Theme.Muted), x, ry, rowH, 1.1f * s, StringAlignment.Far, w - 14 * s);
                AddHit(id, x, ry, w, rowH);
                HLine(g, x + 1, x + w - 1, ry + rowH);
                ry += rowH;
            }
            if (n > shown)
            {   // (more above / below: a thin bar at the right)
                float th = shown * rowH * shown / n, tt = y + headH + shown * rowH * _presetsFirst / n;
                using (var b = new SolidBrush(A(Theme.Dim))) g.FillRectangle(b, x + w - 4 * s, tt, 2 * s, th);
            }
            // the footer: save the mods on now as a preset, the editor
            using (var b = new SolidBrush(A(Theme.Bg))) g.FillRectangle(b, x + 1, ry, w - 2, footH - 1);
            var lf = FB(12.5f * s, true);
            float fx = x + 14 * s;
            foreach (var (fid, text, idx) in new[] { ("pdd:save", "+ Save current mods as preset", n), ("pdd:edit", "Edit presets", n + 1) })
            {
                bool hot = _hover == fid || (_keys && _presetsHover == idx);
                float tw = Theme.Label(g, text, lf, A(hot ? Theme.Text : Theme.Muted), fx, ry, footH, 0.4f * s);
                if (hot) using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, fx, ry + footH - 8 * s, tw, 2 * s);
                AddHit(fid, fx - 6 * s, ry, tw + 12 * s, footH);
                fx += tw + 22 * s;
            }
        }

        void PresetsWheel(int delta)
        {
            _presetsFirst = Math.Max(0, _presetsFirst - Math.Sign(delta));
            Invalidate();
        }

        // ---- save the mods on now as a preset --------------------------------------------------------------------------

        void SaveCurrentAsPreset()
        {
            if (_presets.Foreign) { UiLocale.Message("config\\launch_presets.json is not one this launcher reads: presets cannot be saved.", "OpenSmash"); return; }
            if (_presets.Presets.Count >= LaunchPresets.MaxPresets) { UiLocale.Message(UiLocale.Format("{0} presets at most: delete one first.", LaunchPresets.MaxPresets), "OpenSmash"); return; }
            var on = InstalledMods().Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(n => n, StringComparer.Ordinal).ToList();
            if (on.Count == 0) { UiLocale.Message("No mod is turned on. Turn some on in MODS first.", "OpenSmash"); return; }
            string? name = AskName(UiLocale.Text("Save current mods as preset"), _presets.FreeName(UiLocale.Text("My preset")));
            if (name == null) return;
            var p = _presets.Add(name, on, CodePatchesSetting());
            if (_presets.Base == null) _presets.Applied = null;
            _presetSel = p.Id;
            _presets.Last = p.Id;
            PresetsSave();
            Invalidate();
        }

        /// <summary>a name typed in a small window (null: cancelled)</summary>
        string? AskName(string title, string start)
        {
            float k = DeviceDpi / 96f;
            using var f = new Form
            {
                Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, BackColor = Theme.Bg2, ForeColor = Theme.Text,
                ClientSize = new Size((int)(380 * k), (int)(116 * k)), Font = new Font("Segoe UI", 10f),
            };
            var box = new TextBox { Text = start, MaxLength = LaunchPresets.MaxName, Left = (int)(16 * k), Top = (int)(20 * k), Width = (int)(348 * k), BackColor = Theme.Bg, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle };
            var ok = new Button { Text = UiLocale.Text("Save"), DialogResult = DialogResult.OK, Left = (int)(184 * k), Top = (int)(68 * k), Width = (int)(84 * k), Height = (int)(30 * k), FlatStyle = FlatStyle.Flat, BackColor = Theme.Text, ForeColor = Theme.Bg };
            var no = new Button { Text = UiLocale.Text("Cancel"), DialogResult = DialogResult.Cancel, Left = (int)(280 * k), Top = (int)(68 * k), Width = (int)(84 * k), Height = (int)(30 * k), FlatStyle = FlatStyle.Flat, ForeColor = Theme.Text };
            f.Controls.AddRange(new Control[] { box, ok, no });
            f.AcceptButton = ok; f.CancelButton = no;
            box.SelectAll();
            if (f.ShowDialog(this) != DialogResult.OK) return null;
            string name = LaunchPresets.CleanName(box.Text);
            return name == "" ? null : name;
        }
    }
}
