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

        /// <summary>(2026-12-20) MODDED plays the default preset (MODS > PRESETS, SET AS DEFAULT), else All my mods: the
        /// card no longer has a list to pick from</summary>
        string ModdedPreset() => _presets.Find(_presets.Default) != null ? _presets.Default! : LaunchPresets.AllId;

        bool ActivatePresetHit(string id) => ActivatePresetEditorHit(id);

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
