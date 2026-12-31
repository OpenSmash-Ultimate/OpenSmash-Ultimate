// Mods > Presets, the launch presets' page: a preset is a name, the mods to play with and ARCropolis' code patches switch
// (OpenSmash.Core.LaunchPresets, kept in config/launch_presets.json). It starts empty and mods are added to it (PresetPicker.cs).
// Modded on the Play page plays the one in use, or the player's own mods when none is. Your mods stays as it is either way:
// mods.json is the preset's only while the game runs (MainWindow.Presets.cs). Changes here are saved at once.
#nullable disable
using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    LaunchPresets _presets = new();
    string _presetEdit = "";                        // (the preset shown at the right)
    int _presetFirst, _presetRows = 1;              // (the presets' list: its first row, and how many show)
    int _presetModFirst, _presetModRows = 1;        // (the same for the chosen preset's mods)
    string _presetFocus = "";                       // (the control chosen with the keys)
    float _presetSplit;                             // (where the right column starts: which list the wheel moves)
    readonly List<(string Id, RectangleF R)> _presetFocusables = [];
    string _presetAsk = "";                         // ("new" or "rename": the box that asks for a name; "add": the mods to add, PresetPicker.cs)
    TextBox _presetName;
    Rect _presetNameRect;

    /// <summary>the presets as the file has them now</summary>
    internal LaunchPresets PresetsReload()
    {
        _presets = Project == null ? new LaunchPresets() : LaunchPresets.Load(Project.Root);
        // (HDR's folders could be picked while they were listed as mods, and it never runs with others: such a preset played nothing)
        if (HdrFiles is { } hdr) foreach (var preset in _presets.Presets) preset.Mods.RemoveAll(hdr.OwnsFolder);
        return _presets;
    }

    /// <summary>the installed mods (folder -> on), without the code patches' switch</summary>
    internal Dictionary<string, bool> InstalledMods() => RealMods.GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First().Enabled);
    /// <summary>a mod is installed (the code patches' switch is none)</summary>
    internal bool HasMods => RealMods.Any();
    /// <summary>the list was read, and none is</summary>
    internal bool NoModsYet => _modsChecked && !HasMods;
    IEnumerable<ModInfo> RealMods => _mods.Where(m => m.Name != LaunchPresets.CodePatchesName);

    // Called from Navigate.
    void PresetsEnter(string view)
    {
        _presetAsk = ""; if (_editRow?.StartsWith("ps:") == true) _editRow = null;
        if (view is not ("play" or "mods" or "presets")) return;
        PresetsReload();
        _presetFocus = ""; _presetFramed = ""; _presetHover = _hover;
        if (view == "presets" && _presets.Find(_presetEdit) == null) PresetSelect(_presets.Default ?? _presets.Presets.FirstOrDefault()?.Id ?? "");
    }

    bool PresetsFromPlay => _playWay?.View == "presets";   // (opened from Modded's menu on Play: back goes there again, PlayReturn.cs)
    // Back from what is in a preset is on that preset in the list; from the list it leaves the page.
    bool PresetsStepOut()
    {
        if (_view == "presets" && !HasPrompt && _editRow?.StartsWith("ps:") == true) { EndEdit(false); InvalidateVisual(); return true; }   // (the value it had)
        if (_view != "presets" || HasPrompt || _used == UsedLast.Mouse || _presetFocus is "" or "ps:new" || _presetFocus.StartsWith("ps:sel:") || _presets.Find(_presetEdit) == null) return false;
        (_presetFocus, _keys, _hover, _presetHover) = ("ps:sel:" + _presetEdit, true, "", "");
        _presetFirst = RowInView(_presetFirst, _presetRows, _presets.Presets.FindIndex(x => x.Id == _presetEdit));
        InvalidateVisual(); return true;
    }

    // The preset a controller's start button plays: the one that is shown. It is the one in use from then on, as Modded's Play starts no other.
    LaunchPreset PresetToPlay => _view != "presets" || IsInstaller || HasPrompt || Busy || !_built || _editRow != null || (_presetFocus == "" ? _presetFramed : _presetFocus) == "ps:new" ? null : _presets.Find(_presetEdit);
    void PresetPlay(LaunchPreset p)
    {
        if (StartShut()) return;   // (ShaderProgress.cs)
        var missing = _modsChecked ? p.Mods.Where(m => ModByName(m) == null).ToList() : [];
        if (missing.Count > 0) { ShowPresetMissing(p.Id, missing); return; }
        if (_presets.Default != p.Id) { _presets.Default = p.Id; PresetsSave(); if (HasPrompt) return; }   // (it could not be saved)
        SetLaunchMode("mods"); ActionRequested?.Invoke("play");
    }

    void PresetSelect(string id) { if (id != _presetEdit) { _presetSelAt = Now; _presetModGlide = default; _presetModFirst = 0; _presetOutAt = -9; } _presetEdit = id; }

    // Where a list is scrolled to, in rows: it goes to its first row in a tenth of a second.
    struct PresetGlide
    {
        float _at; double _seen;
        public float To(float target, double now)
        {
            float left = target - _at, dt = (float)(now - _seen); _seen = now;
            return _at = Math.Abs(left) < .01f || dt is > .1f or < 0 ? target : _at + left * (1 - MathF.Exp(-dt / .03f));
        }
    }
    PresetGlide _presetGlide, _presetModGlide;
    static IEnumerable<int> Shown(float first, int rows, int count) => Enumerable.Range(0, count).Where(i => i > first - 1 && i < first + rows);

    void PresetsSave()
    {
        if (Project != null && !_presets.Save(Project.Root)) Alert("Could not save", "The presets could not be written to config/launch_presets.json.");
    }

    internal void ShowPresetMissing(string id, List<string> missing)
    {
        string names = string.Join(", ", missing.Take(8)) + (missing.Count > 8 ? UiLocale.Format(" and {0} more", missing.Count - 8) : "");
        _modal = new Prompt
        {
            Title = "Mods missing", Main = true, Yes = "Open preset", No = "Cancel",
            Body = UiLocale.Format("\"{0}\" has mods that are no longer installed: {1}. Install them again, or take them out of the preset.", _presets.Find(id)?.Name, names),
            OnYes = () =>
            {
                _presetEdit = id; void Open() { Navigate("presets"); PresetSelect(id); (_presetFocus, _presetModFirst) = ("ps:mod:0", 0); }   // (they stand first)
               
                if (_view == "play" && PanelOf(_playOpen) == "mods") OpenFromPlay("mods", "play:mods", "presets", Open); else Open();
            }
        };
        UpdateNativeControls(); InvalidateVisual();
    }

    // The Modded card's line: what its Play starts.
    string ModdedLine()
    {
        if (_presets.Find(_presets.Default) is { } preset) return UiLocale.Format("Preset \"{0}\"", preset.Name);
        var installed = InstalledMods();
        int on = _presets.Base?.Mods.Count(installed.ContainsKey) ?? installed.Count(m => m.Value);   // (Base: the player's own set, put back by this Play)
        return installed.Count == 0 ? _modsChecked ? "No mods yet" : ""   // (not said before the list was read)
             : on == 1 ? "1 mod on" : UiLocale.Format("{0} mods on", on);
    }

    // The Mods page's line about a preset: the one that is played, whose mods are the ones on for as long, or the one Modded plays.
    // `shorter`: where there is no room for all of it.
    string PresetNote(bool shorter = false)
    {
        if (_presets.Base != null)
        {
            if (OwnModsStuck) return UiLocale.Text("Your own mods are not back yet.");
            if (_presets.Find(_presets.Applied) is not { } on) return UiLocale.Text("Your own mods come back when the game closes.");
            return UiLocale.Format(shorter ? "Preset \"{0}\"" : "Playing the preset \"{0}\". Your own mods come back when the game closes.", on.Name);
        }
        return _presets.Find(_presets.Default) is { } used ? UiLocale.Format(shorter ? "Preset \"{0}\"" : "Modded plays the preset \"{0}\".", used.Name) : "";
    }
    /// <summary>putting the player's own mods back did not work (MainWindow.Presets.cs)</summary>
    internal bool OwnModsStuck;
    /// <summary>a preset's mods are the ones on: what is switched in Your mods now would be lost when the player's own come back</summary>
    bool ModsHeld => _presets.Base != null;
    /// <summary>the preset that is played and has this mod in it, or null</summary>
    internal string PresetPlayedWith(string mod) => _presets.Base != null && _presets.Find(_presets.Applied) is { } p && p.Mods.Contains(mod) ? p.Id : null;
    /// <summary>told at once, or after what is told or asked now</summary>
    /// <summary>asked at once, or after what is told or asked now</summary>
    internal void AskAfter(string title, string words, string yes, string no, Action onYes)
    {
        var ask = new Prompt { Title = title, Body = words, Yes = yes, No = no, OnYes = onYes, Main = true };
        if (_modal != null) { _toldLate.Enqueue(ask); return; }
        _modal = ask; UpdateNativeControls(); InvalidateVisual();
    }
    internal void TellAfter(string title, string words) { if (_modal == null) Alert(title, words); else _toldLate.Enqueue(new Prompt { Title = title, Body = words }); }

    // The preset's mods: the ones that are not installed any more first (they keep it from being played), then by title.
    // (kept until the installed mods or the preset's change: the page asks in every frame)
    List<(string Name, string Title, bool Plugin, bool Missing)> _presetMods = []; (int, int, bool, object, int) _presetModsFor;
    List<(string Name, string Title, bool Plugin, bool Missing)> PresetMods(LaunchPreset p)
    {
        int names = p.Mods.Aggregate(17, (h, n) => h * 31 + n.GetHashCode());
        var now = (_modsAt, _mods.Count, _modsChecked, (object)p, names);
        if (now != _presetModsFor) (_presetMods, _presetModsFor) = (PresetModsNow(p), now);
        return _presetMods;
    }
    List<(string Name, string Title, bool Plugin, bool Missing)> PresetModsNow(LaunchPreset p)
    {
        var installed = ModTitles().ToDictionary(m => m.Mod.Name);
        return p.Mods.Select(n => installed.TryGetValue(n, out var m) ? (n, m.Title, m.Mod.Plugin, false) : (n, n, false, _modsChecked))
            .OrderBy(m => !m.Item4).ThenBy(m => m.Item2, StringComparer.OrdinalIgnoreCase).ToList();
    }
    // The installed mods by title. (parts of one mod share its title: the folder's name tells them apart)
    List<(ModInfo Mod, string Title)> ModTitles()
    {
        var mods = RealMods.GroupBy(m => m.Name).Select(g => (Mod: g.First(), Title: string.IsNullOrEmpty(g.First().Title) ? g.Key : g.First().Title)).ToList();
        var shared = mods.GroupBy(m => m.Title, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return mods.Select(m => (m.Mod, shared.Contains(m.Title) && !m.Title.Equals(m.Mod.Name, StringComparison.OrdinalIgnoreCase) ? $"{m.Title} ({m.Mod.Name})" : m.Title))
            .OrderBy(m => m.Item2, StringComparer.OrdinalIgnoreCase).ToList();
    }

    void PresetAddMod(LaunchPreset p, string name)
    {
        if (p.Mods.Contains(name)) return;
        // (a mod with colors to pick from runs one of them: another part of it goes out)
        if (ModByName(name) is { Pick: true } mod) p.Mods.RemoveAll(n => ModByName(n) is { Pick: true } other && other.Group == mod.Group);
        p.Mods.Add(name);
    }
    int _presetOutFrom; double _presetOutAt = -9;   // (the row that was taken out, and when: the ones under it move up)
    void PresetTakeOut(LaunchPreset p, int row)
    {
        var mods = PresetMods(p); if (row < 0 || row >= mods.Count) return;
        p.Mods.Remove(mods[row].Name); PresetsSave(); Sound(MenuSound.Delete);
        (_presetOutFrom, _presetOutAt) = (row, Now);
        _presetFocus = mods.Count == 1 ? "ps:add" : "ps:mod:" + Math.Min(row, mods.Count - 2);
    }
    // The mod that a controller's upper button (Delete on the keyboard) takes out of the preset: the one picked, or -1.
    int PresetModPicked => _view != "presets" || IsInstaller || HasPrompt || _editRow != null || !_presetFocus.StartsWith("ps:mod:") || _presets.Find(_presetEdit) is not { } p || !int.TryParse(_presetFocus[7..], out int i) || i >= PresetMods(p).Count ? -1 : i;

    bool ActivatePresets(string id)
    {
        if (_presetAsk != "")
        {
            if (id is "close" or "min" or "max") return false;
            if (id == "ps:ask:cancel") PresetAskClose();
            else if (PresetPicking) ActivatePicker(id);   // (PresetPicker.cs)
            else if (id == "ps:ask:save") PresetAskDone();
            else if (id == "ps:ask:name") { if (_padKey) OpenBoard(_presetAsk == "rename" ? "Rename preset" : "New preset", _presetName!.Text ?? "", LaunchPresets.MaxName, false, v => { _presetName.Text = v; _hover = PresetNamed ? "ps:ask:save" : "ps:ask:name"; }, fresh: _presetAsk != "rename"); else _presetName!.Focus(); }   // (PadBoard.cs)
            return true;
        }
        if (ModsHeld && (id.StartsWith("modtoggle:") || id.StartsWith("modrow:") || id.StartsWith("modpick:"))) { Refuse(Avalonia.Input.Key.Right); return true; }   // (PresetNote says why)
        if (id == "act:presets") { Navigate("presets"); return true; }
        if (!id.StartsWith("ps:")) return false;
        var p = _presets.Find(_presetEdit);
        if (id.StartsWith("ps:sel:")) { PresetSelect(id[7..]); _presetFocus = id; }
        else if (id == "ps:new")
        {
            if (_presets.Foreign) Alert("Could not save", "config/launch_presets.json is from another version or damaged, so presets cannot be saved.");
            else if (_presets.Presets.Count >= LaunchPresets.MaxPresets) Alert("Too many presets", UiLocale.Format("{0} presets at most: delete one first.", LaunchPresets.MaxPresets));
            else PresetAskOpen("new", _presets.FreeName(UiLocale.Text("My preset")));
        }
        else if (p == null) return true;
        else if (id == "ps:rename") PresetAskOpen("rename", p.Name);
        else if (id == "ps:add") PresetPick();
        else if (id == "ps:use" || id.StartsWith("ps:use:opt:")) PresetSet("ps:use", id == "ps:use" ? _presets.Default == p.Id ? 0 : 1 : id[^1] - '0');
        else if (id == "ps:code" || id.StartsWith("ps:code:opt:")) PresetSet("ps:code", id == "ps:code" ? (CodeChoice(p) + 1) % 3 : id[^1] - '0');
        else if (id.StartsWith("ps:mod:")) _presetFocus = id;
        else if (id.StartsWith("ps:out:") && int.TryParse(id[7..], out int i)) PresetTakeOut(p, i);
        else if (id == "ps:delete")
            _modal = new Prompt { Title = "Delete preset", Body = UiLocale.Format("Delete \"{0}\"? Its mods stay installed.", p.Name), Yes = "Delete", No = "Cancel", OnYes = () => PresetDelete(p) };
        return true;
    }

    // The two rows with a choice in them: Use this preset (Off, On) and Code patches (Auto, Off, On).
    static readonly string[] UseNames = ["Off", "On"], CodeNames = ["Auto", "Off", "On"];
    static int CodeChoice(LaunchPreset p) => p.CodePatches switch { null => 0, false => 1, _ => 2 };
    int PresetChoice(string row, LaunchPreset p) => row == "ps:use" ? _presets.Default == p.Id ? 1 : 0 : CodeChoice(p);
    void PresetSet(string row, int to)
    {
        if (_presets.Find(_presetEdit) is not { } p || to == PresetChoice(row, p)) return;
        if (row == "ps:use") _presets.Default = to == 1 ? p.Id : null; else p.CodePatches = to switch { 0 => null, 1 => false, _ => true };
        _presetFocus = row; _optAt = Now; PresetsSave();
    }
    // While one of them is held (SettingsEdit.cs): Left and Right change it, confirm keeps it. Back is in PresetsStepOut.
    bool PresetHeldKey(Key key)
    {
        string row = _editRow; int at = int.Parse(_editValue), last = row == "ps:use" ? 1 : 2;
        if (_presetFocus != row || _presets.Find(_presetEdit) is not { } p) { _editRow = null; return false; }
        if (key is Key.Left or Key.Right)
        {
            int to = Math.Clamp(at + (key == Key.Left ? -1 : 1), 0, last);
            if (to == at) Bump(key); else { _editValue = to.ToString(); Sound(MenuSound.Step); }
        }
        else if (key is Key.Enter or Key.Space) { if (at == PresetChoice(row, p)) EndEdit(true); else { _editRow = null; Activate(row + ":opt:" + at); } }
        else if (key is Key.Up or Key.Down) Bump(key);
        return true;
    }

    // The preset a controller's upper button deletes: the one picked in the list. Not from its mods, where it would look like the mod's.
    string PresetToDelete => _view != "presets" || IsInstaller || HasPrompt || _editRow != null ? "" : _presetFocus == "" ? _presets.Find(_presetEdit)?.Id ?? "" : _presetFocus.StartsWith("ps:sel:") ? _presets.Find(_presetFocus[7..])?.Id ?? "" : "";
    void PresetDelete(LaunchPreset p)
    {
        int at = _presets.Presets.IndexOf(p);
        _presets.Remove(p.Id);
        PresetSelect(_presets.Presets.Count == 0 ? "" : _presets.Presets[Math.Clamp(at, 0, _presets.Presets.Count - 1)].Id);
        _presetFocus = "";
        (_presetGoneFrom, _presetGoneAt) = (at, Now);   // (the ones under it move up)
        PresetsSave();
    }

    // ---- the box that asks for a name ----

    void PresetAskOpen(string kind, string name)
    {
        if (_presetName == null)
        {
            _presetName = new TextBox { MaxLength = LaunchPresets.MaxName, IsVisible = false, FontFamily = new("avares://OpenSmash.Avalonia/Assets/MPLUS1p-Medium.ttf#M PLUS 1p"),
                Background = Avalonia.Media.Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
                Padding = new Thickness(1, 0), MinHeight = 0, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            // (the theme's own field, drawn inside ours while it has the focus or the pointer)
            foreach (string state in new[] { "PointerOver", "Focused" })
            {
                _presetName.Resources["TextControlBackground" + state] = Avalonia.Media.Brushes.Transparent;
                _presetName.Resources["TextControlBorderBrush" + state] = Avalonia.Media.Brushes.Transparent;
            }
            _presetName.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Escape) { PresetAskKey(e.Key); e.Handled = true; } };
            _presetName.TextChanged += (_, _) => InvalidateVisual();   // (Save is grey as long as there is no name)
            _presetName.SelectionBrush = Avalonia.Media.Brush.Parse(Hex(PillYellow));   // (as the other boxes: Look.cs)
            LogicalChildren.Add(_presetName); VisualChildren.Add(_presetName);
        }
        _presetAsk = kind;
        _presetName.Foreground = Avalonia.Media.Brush.Parse(Hex(ArtworkTheme.Text));
        _presetName.Text = name;
        UpdateNativeControls(); InvalidateVisual();
        if (_used != UsedLast.Pad) Dispatcher.UIThread.Post(() => { if (_presetAsk != "") { _presetName.Focus(); _presetName.SelectAll(); } });
    }
    void PresetAskClose() { _presetAsk = ""; if (_keys) _hover = ""; Focus(); UpdateNativeControls(); InvalidateVisual(); }
    void PresetAskKey(Key key)
    {
        if (key == Key.Escape) PresetAskClose();
        else if (key == Key.Enter) PresetAskDone();
    }
    bool PresetNamed => LaunchPresets.CleanName(_presetName?.Text) != "";
    void PresetAskDone()
    {
        string name = LaunchPresets.CleanName(_presetName.Text);
        if (name == "") return;
        if (_presetAsk == "rename") { if (_presets.Find(_presetEdit) is { } p) p.Name = name; }
        else
        {
            PresetSelect(_presets.Add(name, [], null).Id);
            _presetFocus = "ps:add";   // (what comes next)
            _presetFirst = _presets.Presets.Count;   // (scrolled to it: the painting clamps this)
        }
        PresetAskClose();
        PresetsSave();
    }

    // Called from UpdateNativeControls and ArrangeOverride.
    void UpdatePresetControls() { if (_presetName != null) _presetName.IsVisible = _presetAsk is "new" or "rename" && _modal == null && _board == null; }
    void ArrangePresets()
    {
        if (_presetName == null) return;
        _presetName.Measure(_presetNameRect.Size); _presetName.Arrange(_presetNameRect);
    }

    void PaintPresetAsk(Graphics g, int W, int H)
    {
        AddHit("ps:ask:block", 0, 0, W, H);
        if (PresetPicking) { PaintPicker(g, W, H); return; }   // (PresetPicker.cs)
        bool rename = _presetAsk == "rename";
        Ask(g, W, H, new("preset:" + _presetAsk, rename ? "Rename preset" : "New preset", [],
            [new("ps:ask:cancel", "Cancel"), new("ps:ask:save", "Save", true, PresetNamed)], 600, 50, (d, x, y, w) =>
            {
                if (_presetName == null) return;
                float s = _s;
                SettingsBox(d, x, y, w, 50 * s, 0, _used == UsedLast.Pad ? _hover == "ps:ask:name" : _presetName.IsFocused || _keys && _hover == "ps:ask:name");
                AddHit("ps:ask:name", x, y, w, 50 * s);   // (PadMenu.cs: the on-screen keyboard)
                var r = new Rect((x + 16 * s) / _pixelScale, (y + 10 * s) / _pixelScale, Math.Max(1, (w - 32 * s) / _pixelScale), 30 * s / _pixelScale);
                double font = 18 * s / _pixelScale;
                if (r != _presetNameRect || Math.Abs(_presetName.FontSize - font) > .01)
                { _presetNameRect = r; Dispatcher.UIThread.Post(() => { _presetName.FontSize = font; InvalidateArrange(); }); }
            }, true));
    }

    // ---- keys and wheel ----

    bool HandlePresetsKey(Key key)
    {
        string before = _presetFocus == "" ? _presetFramed : _presetFocus;
        if (!PresetsKey(key)) return false;
        if (key is Key.Up or Key.Down or Key.Left or Key.Right && _editRow == null && _presetFocus == before) Bump(key);   // (nothing further that way: Feel.cs)
        return true;
    }
    // As many rows further as the page shows, in the presets or in the mods of one.
    bool JumpPresets(int way)
    {
        string on = _presetFocus == "" ? _presetFramed : _presetFocus; (_keys, _hover, _presetHover) = (true, "", "");
        if (_presets.Find(_presetEdit) is not { } p) return false;
        if (on.StartsWith("ps:sel:") || on == "ps:new")
        {
            int at = on == "ps:new" ? -1 : _presets.Presets.IndexOf(p), next = Math.Clamp(at + way * Math.Max(1, _presetRows - 1), 0, _presets.Presets.Count - 1);
            if (next == at || at < 0 && way < 0) return false;
            _presetFirst = RowInView(_presetFirst, _presetRows, next); PresetSelect(_presets.Presets[next].Id); _presetFocus = "ps:sel:" + _presetEdit; return true;
        }
        var rows = PanelRows(p); int was = Math.Max(0, rows.IndexOf(on)), to = Math.Clamp(was + way * Math.Max(1, _presetModRows - 1), 0, rows.Count - 1);
        if (to == was) return false;
        PresetGo(rows[to]); return true;
    }
    // What is at the right, from top to bottom.
    List<string> PanelRows(LaunchPreset p) => ["ps:use", "ps:add", .. Enumerable.Range(0, PresetMods(p).Count).Select(i => "ps:mod:" + i), "ps:code"];
    void PresetGo(string to)
    {
        _presetFocus = to; if (to.StartsWith("ps:mod:")) _presetModFirst = RowInView(_presetModFirst, _presetModRows, int.Parse(to[7..]));
    }
    // Into the chosen preset: its first row, or where mods are added while it has none.
    string PanelStart(LaunchPreset p) => p.Mods.Count == 0 ? "ps:add" : "ps:use";
    // (with the row after it in view too, as in the list of mods; the painting clamps the end)
    static int RowInView(int first, int rows, int row)
    {
        int more = rows > 2 ? 1 : 0;
        return row - more < first ? Math.Max(0, row - more) : row + more >= first + rows ? row + more - rows + 1 : first;
    }
    bool PresetsKey(Key key)
    {
        if (_editRow?.StartsWith("ps:") == true && PresetHeldKey(key)) return true;
        if (key == Key.Delete && PresetModPicked is >= 0 and var out_) { _keys = true; Activate("ps:out:" + out_); return true; }
        if (key == Key.Delete && PresetToDelete is { Length: > 0 } gone) { _keys = true; PresetSelect(gone); Activate("ps:delete"); return true; }
        if (key == Key.Enter)
        {
            string on = _presetFocus == "" ? _presetFramed : _presetFocus;
            if (on.StartsWith("ps:mod:")) return true;   // (nothing to confirm on a mod)
            if (on is "ps:use" or "ps:code" && _presets.Find(_presetEdit) is { } held) { _presetFocus = on; StartEdit(on, PresetChoice(on, held).ToString()); return true; }
            if (on == "ps:add") _keys = true;   // (its box starts on the first mod)
            if (on != "") Activate(on);
            if (on == "ps:sel:" + _presetEdit && _presets.Find(_presetEdit) is { } into) (_presetFocus, _keys, _hover, _presetHover) = (PanelStart(into), true, "", "");   // (on into it)
            return true;
        }
        if (key is not (Key.Up or Key.Down or Key.Left or Key.Right) || _presetFocusables.Count == 0) return false;
        _keys = true; _hover = _presetHover = "";
        var cur = _presets.Find(_presetEdit); var panel = cur == null ? [] : PanelRows(cur);
        if (cur != null && _presetFocus.StartsWith("ps:mod:") && !panel.Contains(_presetFocus)) _presetFocus = panel[^1];   // (fewer mods than before)
        if (panel.IndexOf(_presetFocus) is >= 0 and var row)
        {
            if (key == Key.Right) return true;
            if (key == Key.Left) { (_presetFocus, _presetFirst) = ("ps:sel:" + _presetEdit, RowInView(_presetFirst, _presetRows, _presets.Presets.IndexOf(cur))); return true; }
            if (row == 0 && key == Key.Up) { _presetFocus = "ps:rename"; return true; }
            if (row > 0 || key == Key.Down) { PresetGo(panel[ListStep(row + (key == Key.Down ? 1 : -1), panel.Count)]); return true; }   // (PadMenu.cs)
        }
        else if (cur != null && (key == Key.Right && (_presetFocus is "" or "ps:new" || _presetFocus.StartsWith("ps:sel:")) || key == Key.Down && _presetFocus is "ps:rename" or "ps:delete")) { PresetGo(key == Key.Down ? "ps:use" : PanelStart(cur)); return true; }
        if (!_presetFocusables.Any(f => f.Id == _presetFocus))
        {   // (from the preset that has the frame; scrolled out of sight, it comes back first)
            _presetFocus = _presetFocusables.FirstOrDefault(f => f.Id == "ps:sel:" + _presetEdit).Id ?? "";
            if (_presetFocus == "") { _presetFocus = _presetFocusables[0].Id; return true; }
        }
        if (key is Key.Up or Key.Down)
        {
            // (a list scrolls under the focus: Up and Down go through its rows, the ones out of sight too)
            int step = key == Key.Down ? 1 : -1;
            if (_presetFocus.StartsWith("ps:sel:"))
            {
                int next = _presets.Presets.FindIndex(x => x.Id == _presetFocus[7..]) + step;
                if (next >= _presets.Presets.Count && (next = ListStep(next, _presets.Presets.Count)) != 0) return true;   // (not over into the mods beside the list)
                if (next >= 0) { _presetFirst = RowInView(_presetFirst, _presetRows, next); _presetFocus = "ps:sel:" + _presets.Presets[next].Id; PresetSelect(_presets.Presets[next].Id); return true; }
            }
        }
        string from = _presetFocus;
        _presetFocus = WayBack(from, key, id => _presetFocusables.Any(f => f.Id == id)) ?? Neighbour(_presetFocusables.Select(f => (f.Id, new[] { (f.R.Left, f.R.Top), (f.R.Right, f.R.Top), (f.R.Right, f.R.Bottom), (f.R.Left, f.R.Bottom) })).ToList(), from, key) ?? FocusStep(_presetFocusables, from, key);   // (Moves.cs; else whatever is further that way)
        if (_presetFocus != from) _lastMove = (from, _presetFocus, key);
        // (the keys show what is in each preset they come to; from the right they go back to the one that is shown)
        if (_presetFocus.StartsWith("ps:sel:"))
        {
            if (key != Key.Left) PresetSelect(_presetFocus[7..]);
            else (_presetFocus, _presetFirst) = ("ps:sel:" + _presetEdit, RowInView(_presetFirst, _presetRows, _presets.Presets.FindIndex(x => x.Id == _presetEdit)));
        }
        return true;
    }

    // The control drawn next in a direction: the closest that way, the gap to the side counting double.
    static string FocusStep(List<(string Id, RectangleF R)> all, string from, Key key)
    {
        var cur = all.First(f => f.Id == from).R;
        string best = from;
        float bestScore = float.MaxValue;
        foreach (var (id, r) in all)
        {
            if (id == from) continue;
            float dx = r.X + r.Width / 2 - (cur.X + cur.Width / 2), dy = r.Y + r.Height / 2 - (cur.Y + cur.Height / 2);
            bool level = key is Key.Left or Key.Right;
            bool there = key switch { Key.Left => r.Right <= cur.Left + 1, Key.Right => r.Left >= cur.Right - 1, Key.Up => r.Bottom <= cur.Top + 1, _ => r.Top >= cur.Bottom - 1 };
            if (!there) continue;
            float side = level ? Gap(r.Top, r.Bottom, cur.Top, cur.Bottom) + 0.1f * Math.Abs(dy) : Gap(r.Left, r.Right, cur.Left, cur.Right) + 0.1f * Math.Abs(dx);
            float score = Math.Abs(level ? dx : dy) + 2 * side;
            if (score < bestScore) { bestScore = score; best = id; }
        }
        return best;
        static float Gap(float a0, float a1, float b0, float b1) => Math.Max(0, Math.Max(a0 - b1, b0 - a1));
    }

    void PresetsWheel(double delta, double x)
    {
        int step = -Math.Sign(delta) * 2;
        if (x * _pixelScale < _presetSplit) _presetFirst += step; else _presetModFirst += step;   // (the painting clamps them)
    }

    // ---- the page ----
    // As the game's list of rulesets: at the left the yellow bar that makes a new one over the presets, at the right what is in
    // the chosen one. One thing at a time has the frame: what the pointer or the keys are on, else the chosen preset.

    int _presetGoneFrom; double _presetGoneAt = -9;
    string _presetFramed = "", _presetFramedWas = "", _presetHover = ""; double _presetFramedAt = -9, _presetSelAt = -9;
    string _presetSlides = "";   // (the framed row, when its name slides)

    void PaintPresets(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s, cw = W - 2 * x, top = (ContentTop - 8) * s, bottom = H - (StatusH + 22) * s;
        FitPills(g);
        _presetFocusables.Clear();
        void Focusable(string id, float fx, float fy, float fw, float fh) { AddHit(id, fx, fy, fw, fh); _presetFocusables.Add((id, new RectangleF(fx, fy, fw, fh))); }
        // (the pointer moves the same selection as the keys, and it stays where the pointer left it)
        if (_hover != _presetHover)
        {
            _presetHover = _hover;
            if (_hover.StartsWith("ps:") && !HasPrompt && _editRow == null)
                _presetFocus = _hover.StartsWith("ps:out:") ? "ps:mod:" + _hover[7..] : _hover.IndexOf(":opt:") is > 0 and var opt ? _hover[..opt] : _hover;
        }
        void Button(string id, string label, float bx, float by, float bw, float bh, bool primary, float px)
        {
            Says(id, label); if (id == _presetFramed) CloseIn(g, bx, by, bw, bh, (float)(Now - _presetFramedAt));
            Color second = ArtworkTheme.Second; ArtworkTheme.Second = PageColor();
            ArtworkTheme.ButtonAnimated(g, label, bx, by, bw, bh, s, primary, Hov(id, _presetFramed == id), true, px, _alpha, press: Press(id));
            ArtworkTheme.Second = second;
            Focusable(id, bx, by, bw, bh);
        }
        PaintBand(g, W, "Presets", PresetsFromPlay ? "Modded" : "Mods", (float)(Now - _viewAt)); PaintBack(g);
        if (_presets.Presets.Count == 0) { if (_keys && _presetFocus == "") _presetFocus = _presetFramed = "ps:new"; PaintNoPresets(g, W, x, cw, top, bottom, Button); return; }

        string framed = _presetFocus != "" ? _presetFocus : "ps:sel:" + _presetEdit;
        if (framed != _presetFramed) (_presetFramedWas, _presetFramed, _presetFramedAt) = (_presetFramed, framed, _presetFramed == "" ? -9 : Now);
        _soundAt = framed;   // (MenuSounds.cs)
        float flash = 1 - Clamp01((float)(Now - _presetFramedAt) / .16f);
        void Flash(string id, float fx, float fy, float fw, float fh) { if (id == framed && flash > 0) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .6f * flash)))) g.FillRectangle(b, fx, fy, fw, fh); }
        // (the columns come in from the page's edges, a row after the other)
        GraphicsState Enter(int i, float from)
        {
            float e = ArtworkTheme.Ease(Clamp01(((float)(Now - _viewAt) - Math.Min(i, 8) * .018f) / .2f));
            var st = PushFade(g, e, 0); g.TranslateTransform(from * s * (1 - e), 0); return st;
        }

        float lw = Math.Clamp(cw * 0.3f, 194 * s, 310 * s), gap = Math.Clamp(cw * 0.05f, 24 * s, 48 * s), rx = x + lw + gap, rw = x + cw - rx;
        _presetSplit = rx - gap / 2;
        string About(LaunchPreset p)
        {
            int missing = _modsChecked ? p.Mods.Count(m => ModByName(m) == null) : 0;
            return missing > 0 ? UiLocale.Format("{0} missing", missing) : p.Mods.Count == 1 ? UiLocale.Text("1 mod") : UiLocale.Format("{0} mods", p.Mods.Count);
        }

        // A bar with a mark on a block at its left: the ones that make or add something, and the presets.
        // (at rest its plate, mark and words are a picture; the frame, which breathes, lies under it)
        void Bar(string id, string look, float x, float y, float lw, float h, float block, Color fill, Color corner, string mark, Color markInk, Action<Graphics, float> words)
        {
            bool on = id == framed; float at = (float)(Now - _presetFramedAt);
            if (on) { CloseIn(g, x, y, lw, h, at); SelectFrame(g, x, y, lw, h); }
            look = $"{look}|{on}|{id == "ps:sel:" + _presetEdit}";
            if (Down(id) || on && (at < .2f || _presetSlides == look)) { _nameCut = false; Paint(g); if (on) _presetSlides = _nameCut ? look : ""; }
            else Kept(g, look, x, y, lw, h, Paint);
            Flash(id, x, y, lw, h);
            Focusable(id, x, y, lw, h);
            void Paint(Graphics g)
            {
                if (!on) PlateEdge(g, SlateEdge, x, y, lw, h, 1.5f * s);
                using (var b = new SolidBrush(A(fill))) g.FillRectangle(b, x, y, lw, h);
                if (id == "ps:sel:" + _presetEdit) Hatch(g, x + block, y, lw - block, h, .06f);
                Poly(g, corner, (x, y), (x + block, y), (x + block - 12 * s, y + h), (x, y + h));
                float z = Math.Min(28 * s, block - 18 * s);
                DrawMark(g, mark, new Turn(z / 48, 0, x + (block - 6 * s - z) / 2, y + (h - z) / 2).At, markInk);
                words(g, on ? at : 0);
            }
        }
        // (the yellow ones)
        void MakeBar(string id, string label, float x, float y, float lw, float h, float block, float px)
        {
            Color ink = Color.FromArgb(255, 34, 30, 20), yellow = Color.FromArgb(255, 253, 220, 62);
            var bar = new RectangleF(x, y, lw, h); bool down = Down(id); var held = PushDown(g, down, bar, s); Says(id, label);
            Bar(id, "preset:" + label, x, y, lw, h, block, yellow, ink, "plus", yellow, (g, _) => RowText(g, label, px, ink, x + block + 8 * s, y, lw - block - 20 * s, h));
            PopDown(g, held, down, bar);
        }

        // the bar for a new preset, and the presets under it
        {
            float rowGap = 12 * s, itemH = 58 * s, rowH = itemH + rowGap, newH = 48 * s, block = (lw < 230 * s ? 40 : 54) * s;
            int n = _presets.Presets.Count;
            var st = Enter(0, -90); MakeBar("ps:new", "New preset", x, top, lw, newH, block, 21 * s); PopFade(g, st);
            float from = top + newH + rowGap + 4 * s;
            _presetRows = Math.Max(1, Math.Min(n, (int)((bottom - from + rowGap) / rowH)));
            _presetFirst = Math.Clamp(_presetFirst, 0, n - _presetRows);
            // (every name in one size, the one that the longest of them needs; what is far too long is cut, and slides once picked)
            float nameX = x + block + 8 * s, nameRoom = lw - block - 20 * s, namePx = 21 * s;
            float Needs(string name) => name.All(k => k < 0x180) ? RowName(name, false).W * .21f * s : ArtworkTheme.TextWidth(g, name, FH(21 * s), 0, false);
            foreach (var p in _presets.Presets)
                if (Needs(p.Name) is var need && need > nameRoom && nameRoom >= need * .6f) namePx = Math.Min(namePx, 21 * s * nameRoom / need * .99f);
            float shown = _presetGlide.To(_presetFirst, Now), gone = 1 - ArtworkTheme.Ease(Clamp01((float)(Now - _presetGoneAt) / .13f));
            var list = g.Save(); g.SetClip(new RectangleF(0, from - 9 * s, x + lw + 20 * s, _presetRows * rowH - rowGap + 18 * s), CombineMode.Intersect);
            // (the framed one last: its frame lies over the rows beside it)
            foreach (int i in Shown(shown, _presetRows, n).OrderBy(i => "ps:sel:" + _presets.Presets[i].Id == framed))
            {
                var p = _presets.Presets[i];
                string id = "ps:sel:" + p.Id;
                bool sel = p.Id == _presetEdit;
                float ry = MathF.Round(from + (i - shown + (i >= _presetGoneFrom ? gone : 0)) * rowH);
                st = Enter(i - (int)shown + 1, -90); var bar = new RectangleF(x, ry, lw, itemH); bool down = Down(id); var held = PushDown(g, down, bar, s);
                Color ink = sel ? Color.White : ModInkOn;
                float tx = nameX, tw = nameRoom;
                string about = About(p); bool missing = _modsChecked && p.Mods.Any(m => ModByName(m) == null);
                bool used = _presets.Default == p.Id;
                Bar(id, $"preset:{p.Name}|{namePx:0.0}|{about}|{missing}|{used}", x, ry, lw, itemH, block, sel ? PageColor() : Color.White, sel ? ModEdge : PageColor(), "presets", Color.White, (g, since) =>
                {
                    RowText(g, p.Name, namePx, ink, tx, ry + 6 * s, tw, 26 * s, localize: false, since: since, smaller: false);
                    float tag = used ? ArtworkTheme.TextWidth(g, "In use", FB(11.5f * s, true)) + 20 * s : 0, need = ArtworkTheme.TextWidth(g, about, FB(14 * s, true), 0, false), small = Math.Clamp((tw - tag) / Math.Max(1, need), .7f, 1);
                    ArtworkTheme.DrawText(g, ArtworkTheme.FitText(g, about, FB(14 * small * s, true), 0, tw - tag + 2 * s), FB(14 * small * s, true), A(sel ? ink : missing ? ArtworkTheme.Warn : ArtworkTheme.Mix(ink, Color.White, .2f)), tx - 2 * s, ry + 34.5f * s, tw + 4 * s, 18 * s, localize: false);
                    if (used) Badge(g, "In use", x + lw - ArtworkTheme.TextWidth(g, "In use", FB(11.5f * s, true)) - 22 * s, ry + 33 * s, PillYellow, PillInk);
                });
                PopDown(g, held, down, bar); PopFade(g, st);
            }
            g.Restore(list);
            if (Now - _viewAt > .3) PaintListBar(g, x + lw + 10 * s, from, _presetRows * rowH - rowGap, shown, _presetRows, n);
        }

        if (_presets.Find(_presetEdit) is not { } cur) return;
        bool isUsed = _presets.Default == cur.Id;
        var mods = PresetMods(cur);
        // (another preset: what is in it slides in, as the picture does in Play's menus)
        float change = ArtworkTheme.Ease(Clamp01((float)(Now - _presetSelAt) / .13f));
        var whole = PushFade(g, .3f + .7f * change, 0); g.TranslateTransform((1 - change) * 26 * s, 0);

        // its name and what is in it, with its buttons at the right, or under them where the column is narrow
        float y = top;
        {
            var st = Enter(0, 90);
            var buttons = new[] { ("ps:delete", "Delete"), ("ps:rename", "Rename") };
            if (ByPad) buttons = buttons[1..];   // (it has a button of its own for that: PadMenu.cs)
            float px = 17 * s, bh = 42 * s, bgap = 14 * s;
            var widths = buttons.Select(b => ArtworkTheme.TextWidth(g, b.Item2, FB(px, true)) + 34 * s).ToArray();
            float all = widths.Sum() + bgap * (widths.Length - 1);
            bool beside = all + 220 * s <= rw;
            if (all > rw)
            {
                // (smaller words in a narrower button, rather than words cut short)
                float pads = 28 * s * widths.Length, words = widths.Sum() - 34 * s * widths.Length, fit = (rw - 2 * s - bgap * (widths.Length - 1) - pads) / words;
                px *= fit * .98f;
                for (int i = 0; i < widths.Length; i++) widths[i] = (widths[i] - 34 * s) * fit + 28 * s;
            }
            float nameW = beside ? rw - all - 24 * s : rw;
            RowText(g, cur.Name, 32 * s, ArtworkTheme.Text, rx, y - 2 * s, nameW, 32 * s, localize: false);
            int gone = mods.Count(m => m.Missing);
            string line = mods.Count == 1 ? UiLocale.Text("1 mod") : UiLocale.Format("{0} mods", mods.Count);
            if (gone > 0) line += "  \u00B7  " + UiLocale.Format("{0} missing", gone);
            ArtworkTheme.DrawText(g, line, FB(15 * s), A(gone > 0 ? ArtworkTheme.Warn : ArtworkTheme.Muted), rx - 2 * s, y + 34 * s, nameW + 4 * s, 22 * s, localize: false);
            float bx = beside ? rx + rw - all : rx + 2 * s, by = beside ? y + 6 * s : y + 68 * s;
            for (int i = 0; i < buttons.Length; i++)
            {
                Button(buttons[i].Item1, buttons[i].Item2, bx, by, widths[i], bh, false, px);
                bx += widths[i] + bgap;
            }
            y += (beside ? 72 : 126) * s;
            PopFade(g, st);
        }

        // Two rows have a choice in them, under its name where the column is narrow: Use this preset, over the mods, and Code patches under
        // them. The picked one comes last, over the shade that lies on the page while it is held (SettingsEdit.cs).
        const float rowPitch = 53, rowTall = 44;
        bool narrow = rw < 430 * s;
        float choiceH = (narrow ? 82 : rowTall) * s, choiceStep = choiceH + (rowPitch - rowTall) * s;
        float pillW = narrow ? 0 : Within(UseNames.Concat(CodeNames).Max(n => ArtworkTheme.TextWidth(g, n, FB(15.5f * s, true))) + 12 * s, 76 * s, 116 * s);
        void ChoiceRow(string id, string label, string[] names, float y, int order)
        {
            var st = Enter(order, 90);
            bool on = id == framed, held = _editRow == id; int at = PresetChoice(id, cur), shows = held ? int.Parse(_editValue) : at, n = names.Length;
            float gap = 8 * s, pw = narrow ? (rw - 28 * s - gap * 2) / 3 : pillW, all = n * pw + (n - 1) * gap, px = narrow ? rx + 14 * s : rx + rw - 14 * s - all, py = narrow ? y + 47 * s : y + 7 * s, ph = 30 * s;
            Says(id, label, UiLocaleText(names[at]), at == n - 1);
            if (on) { CloseIn(g, rx, y, rw, choiceH, (float)(Now - _presetFramedAt)); SelectFrame(g, rx, y, rw, choiceH); }
            RowPlate(g, "presets", rx, y, rw, choiceH, on, framed: true);
            RowText(g, label, 20 * s, ModInk("presets", on, true), rx + 16 * s, y, rw - (narrow ? 32 * s : all + 48 * s), (narrow ? 40 : rowTall) * s);
            Flash(id, rx, y, rw, choiceH);
            Focusable(id, rx, y, rw, choiceH);
            string key = id + ":" + cur.Id;
            OptChoices(g, key, id, names, [.. Enumerable.Range(0, n)], shows, px, py, pw, ph, gap, true, 16.5f * s);
            for (int i = 0; i < n; i++) AddHit($"{id}:opt:{i}", px + i * (pw + gap) - 4 * s, py - 6 * s, pw + gap, ph + 12 * s);
            if (held && _glides.TryGetValue("pill:" + key, out var pill)) { float left = px + pill.Value * (pw + gap); EditArrows(g, left - 3 * s, left + pw + 3 * s, py + ph / 2, shows > 0, shows < n - 1, .62f); }
            PopFade(g, st);
        }
        float useY = y; y += choiceStep;
        if (framed != "ps:use") ChoiceRow("ps:use", "Use this preset", UseNames, useY, 1);
        {
            var st = Enter(2, 90); MakeBar("ps:add", "Add mods", rx, y, rw, rowTall * s, (rw <= 400 * s ? 42 : 58) * s, 20 * s); PopFade(g, st);
            y += rowPitch * s;
        }

        // its mods, each with its picture; the pointer finds an x on the one it is on, a controller has a button for that
        float modH = rowPitch * s, barH = rowTall * s, codeH = choiceH + 8 * s;
        _presetModRows = Math.Max(1, (int)((bottom - codeH - y) / modH + .3f));
        // (the rows end over the last one, at the bottom of the page: a little closer together or further apart)
        if (mods.Count >= _presetModRows) { float fit = Math.Clamp((bottom - codeH - y) / _presetModRows / modH, .8f, 1.12f); modH *= fit; barH = Math.Min(barH * 1.05f, modH - 8 * s); }
        if (mods.Count == 0) PaintEmptyRows(g, rx, y, rw, barH, modH, 1, "No mods in it yet", false);
        _presetModFirst = Math.Clamp(_presetModFirst, 0, Math.Max(0, mods.Count - _presetModRows));
        float modsShown = _presetModGlide.To(_presetModFirst, Now), left_ = 1 - ArtworkTheme.Ease(Clamp01((float)(Now - _presetOutAt) / .13f));   // (one was taken out: the rest moves up)
        int rows = Math.Min(Math.Max(1, mods.Count), _presetModRows);
        float codeY = y + (rows + (mods.Count > 0 && mods.Count < _presetModRows ? left_ : 0)) * modH + 8 * s;
        var modList = g.Save(); if (mods.Count > 0) g.SetClip(new RectangleF(rx - 20 * s, y - 8 * s, rw + 60 * s, _presetModRows * modH - (modH - barH) + 16 * s), CombineMode.Intersect);
        foreach (int i in Shown(modsShown, _presetModRows, mods.Count).OrderBy(i => "ps:mod:" + i == framed))
        {
            var m = mods[i];
            string id = "ps:mod:" + i, takeOut = "ps:out:" + i; Says(id, m.Title, m.Missing ? UiLocaleText("Not installed") : "");
            bool on = !m.Missing, hot = id == framed, cross = hot && !ByPad;
            bool under = m.Missing && rw <= 400 * s;   // "Not installed" under the name, where there is no room beside it
            float ry = MathF.Round(y + (i - modsShown + (i >= _presetOutFrom ? left_ : 0)) * modH), crossW = 40 * s, right = rx + rw - (ByPad ? 10 * s : crossW), pic = (rw <= 400 * s ? 42 : 58) * s;
            var st = Enter(i - (int)modsShown + 3, 90); var row = new RectangleF(rx, ry, rw, barH); bool down = Down(id); var held = PushDown(g, down, row, s);
            float at = (float)(Now - _presetFramedAt);
            string kind = KindOf(ModByName(m.Name)), look = $"pmod:{m.Title}|{kind}|{on}|{hot}|{m.Plugin}|{under}|{ByPad}";
            if (hot) { CloseIn(g, rx, ry, rw, barH, at); SelectFrame(g, rx, ry, rw, barH); }
            if (down || hot && (at < .2f || _presetSlides == look)) { _nameCut = false; Row(g); if (hot) _presetSlides = _nameCut ? look : ""; }
            else Kept(g, look, rx, ry, rw, barH, Row);
            void Row(Graphics g)
            {
            RowPlate(g, kind, rx, ry, rw, barH, hot, on, framed: true);
            KindBlock(g, kind, rx, ry, pic, barH, hot, on);
            using (new Scheme(ArtworkTheme, ModFill(kind, hot, on), ModInk(kind, hot, on), Slate))
            {
                if (under)
                    RowText(g, "Not installed", 13 * s, hot ? ArtworkTheme.Text : SetupRed, rx + pic + 10 * s, ry + barH - 18 * s, right - rx - pic - 12 * s, 14 * s);
                else if (m.Missing)
                {
                    right -= ArtworkTheme.TextWidth(g, "Not installed", FB(11.5f * s, true)) + 16 * s;
                    Badge(g, "Not installed", right, ry + (barH - 20 * s) / 2, SetupRed, Color.White);
                    right -= 10 * s;
                }
                else if (m.Plugin && rw > 400 * s)
                    right -= ArtworkTheme.Label(g, "Plugin", FB(14 * s, true), A(ArtworkTheme.Muted), rx, ry, barH, 0, StringAlignment.Far, right - rx) + 12 * s;
                ModName(g, m.Title, rx + pic + 12 * s, ry + (under ? 14 * s : barH / 2), (under ? 15 : rw > 400 * s ? 18.5f : 16) * s, hot ? Color.White : ArtworkTheme.Text, hot ? 1 : 0, right - rx - pic - 14 * s, rw > 400 * s, hot ? (float)(Now - _presetFramedAt) : 0, rw > 400 * s ? .88f : .8f);   // (little room: closer together and smaller, before it is cut)
            }
            }
            Flash(id, rx, ry, rw, barH);
            Focusable(id, rx, ry, rw, barH);
            if (cross)
            {
                var r = new RectangleF(rx + rw - crossW, ry + 4 * s, crossW - 4 * s, barH - 8 * s); bool over = _hover == takeOut, gone = Down(takeOut); var pushed = PushDown(g, gone, r, 2 * s);
                if (over) using (var b = new SolidBrush(A(SetupRed))) g.FillRectangle(b, r);
                float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2, a = 5 * s;
                using (var pen = new Pen(A(over ? Color.White : ModInk(kind, true, true)), Math.Max(1.6f, 2.2f * s))) { g.DrawLine(pen, cx - a, cy - a, cx + a, cy + a); g.DrawLine(pen, cx - a, cy + a, cx + a, cy - a); }
                PopDown(g, pushed, gone, r);
                Says(takeOut, "Take out", m.Title); AddHit(takeOut, rx + rw - crossW, ry, crossW, barH);
            }
            PopDown(g, held, down, row); PopFade(g, st);
        }
        g.Restore(modList);
        if (Now - _viewAt > .3) PaintListBar(g, rx + rw + 11 * s, y, _presetModRows * modH - (modH - barH), modsShown, _presetModRows, mods.Count);
        if (framed != "ps:code") ChoiceRow("ps:code", "Code patches", CodeNames, codeY, rows + 3);
        HeldShade(g, W, H, _editRow == framed && _editRow != null);   // (SettingsEdit.cs)
        if (framed == "ps:use") ChoiceRow("ps:use", "Use this preset", UseNames, useY, 1);
        else if (framed == "ps:code") ChoiceRow("ps:code", "Code patches", CodeNames, codeY, rows + 3);
        PopFade(g, whole);

        _help = framed switch
        {
            "ps:new" => UiLocale.Text("Make a new set of mods to play with."),
            "ps:use" => UiLocale.Text("Modded plays this preset's mods instead of the ones turned on in Your mods."),
            "ps:add" => UiLocale.Text("Choose mods to put in this preset."),
            "ps:rename" => UiLocale.Text("Give this preset another name."),
            "ps:delete" => UiLocale.Text("Delete this preset. Its mods stay installed."),
            "ps:code" => UiLocale.Text((_editRow == framed ? int.Parse(_editValue) : CodeChoice(cur)) switch { 0 => "Code patches are on while a mod is on.", 1 => "Code patches are always off with this preset.", _ => "Code patches are always on with this preset." }),
            _ when framed.StartsWith("ps:mod:") && int.TryParse(framed[7..], out int i) && i < mods.Count =>
                UiLocale.Text(mods[i].Missing ? "This mod is no longer installed. Take it out to play the preset." : _hover == "ps:out:" + i ? "Take this mod out of the preset. It stays installed." : "This mod is on when you play this preset."),
            _ when framed == "ps:sel:" + _presetEdit => isUsed ? UiLocale.Text(mods.Count == 0 ? "Modded plays this preset. It has no mods yet." : "Modded plays this preset.") : UiLocale.Text("Open this preset to use it or change its mods."),
            _ when framed.StartsWith("ps:sel:") => UiLocale.Text("Open this preset to use it or change its mods."),
            _ => "",
        };
    }

    // The page before the first preset: what one is, and a picture beside it.
    void PaintNoPresets(Graphics g, int W, float x, float cw, float top, float bottom, Action<string, string, float, float, float, float, bool, float> button)
    {
        float s = _s, e = ArtworkTheme.Ease(Clamp01((float)(Now - _viewAt) / .25f));
        bool wide = cw > 760 * s;
        float tw = wide ? cw * .46f : cw;
        string about = UiLocale.Text("A preset is a set of mods to play with. Make one, then add mods to it.");
        float ah = g.MeasureString(about, FB(17 * s), (int)tw).Height, all = 44 * s + 16 * s + ah + 30 * s + 50 * s, y = wide ? top + (bottom - top - all) / 2 : top + 20 * s;
        var st = PushFade(g, e, 0);
        RowText(g, "No presets yet", 40 * s, ArtworkTheme.Text, x, y, tw, 44 * s);
        ArtworkTheme.DrawWrapped(g, about, FB(17 * s), A(ArtworkTheme.Muted), x - 5 * s, y + 60 * s, tw + 4 * s, ah + 4 * s);
        button("ps:new", "New preset", x + 2 * s, y + 90 * s + ah, 190 * s, 50 * s, true, 18 * s);
        _help = UiLocale.Text("Make a new set of mods to play with.");
        if (wide)
        {
            float l = x + tw + 60 * s, h = bottom - top - 10 * s, w = W - l + 20 * s, lean = 70 * s;
            g.TranslateTransform(120 * s * (1 - e), 0);
            (float X, float Y)[] shape = [(l + lean, top), (l + w, top), (l + w, top + h), (l, top + h)];
            using (var b = new SolidBrush(A(Color.Black))) using (var p = PolyPath(Wider(shape, 5 * s))) g.FillPath(b, p);
            using var path = PolyPath(shape);
            var clip = g.Save(); g.SetClip(path, CombineMode.Intersect);
            PaintModScene(g, "presets", l, top, w, h, l + w * .5f + lean * .2f);
            g.Restore(clip);
        }
        PopFade(g, st);
    }

    // A name in the heavy face, its capitals in the middle of the row: smaller where it is too long, then cut.
    void RowText(Graphics g, string text, float px, Color c, float x, float y, float w, float h, bool localize = true, float since = 0, bool smaller = true)
    {
        if (localize) text = UiLocale.Text(text);
        if (w <= 0 || text == "") return;
        bool heavy = text.All(k => k < 0x180 || k == '\u2026');
        bool apart = heavy && px < 30 * _s && RowName(text, true).W * px / 100 <= w;   // (a little closer together before it gets smaller)
        float tw = heavy ? RowName(text, apart).W * px / 100 : ArtworkTheme.TextWidth(g, text, FH(px), 0, false);
        if (tw > w && smaller) px *= Math.Max(localize ? .6f : .7f, w / tw * .99f);   // (our own words rather small than cut)
        if (heavy) { ModName(g, text, x, y + h / 2, px, c, 0, w, apart, since); return; }   // (each letter pair spaced by its shape, as on Mods)
        var f = FH(px);
        if (ArtworkTheme.TextWidth(g, text, f, 0, false) > w)
        {
            int n = text.Length;
            while (n > 1 && ArtworkTheme.TextWidth(g, text[..n].TrimEnd() + "...", f, 0, false) > w) n--;
            text = text[..n].TrimEnd() + "...";   // (the heavy face has its ellipsis at half height)
        }
        var (cap, up) = ArtworkTheme.Caps(f);
        using var b = new SolidBrush(A(c));
        g.DrawString(text, f, b, x, y + (h - cap) / 2 - up, ArtworkTheme.Typo);
    }

    // How far a list is scrolled: a thin bar beside it.
    void PaintListBar(Graphics g, float x, float y, float h, float first, int rows, int count)
    {
        if (count <= rows) return;
        using (var b = new SolidBrush(A(ArtworkTheme.Bg3))) g.FillRectangle(b, x, y, 5 * _s, h);
        using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, x, y + h * first / count, 5 * _s, h * rows / count);
    }
}
