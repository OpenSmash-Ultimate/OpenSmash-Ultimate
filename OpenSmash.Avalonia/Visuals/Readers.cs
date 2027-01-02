// What a screen reader is told. The pages are painted, so to one the window was a single empty picture. Now each thing that can be
// pressed has a small invisible control of its own over its place, with a name, a kind and whether it is on, and the chosen one has
// the keyboard: Narrator, NVDA, VoiceOver and Orca read these as they read any window's. The page's words are one more, read out
// when they change. None of it is made until the system asks what is in the window, which it only does for such programs.
using System.Drawing;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    WindowPeer? _reader; bool _readerLooks, _readerMoves;
    readonly Dictionary<string, Spot> _spots = []; List<Spot> _spotsInOrder = [];
    readonly Dictionary<string, string> _saysOf = [];   // (names that only the code that paints a button knows)
    TextBox? _readerBox;   // (the text box being typed in)
    const string Words = "words", Buttons = "buttons";   // (the page's words, and what the buttons in the help bar do)

    protected override AutomationPeer OnCreateAutomationPeer()
    {
        _reader = new WindowPeer(this);
        Dispatcher.UIThread.Post(() => { DropPictures(); InvalidateVisual(); });   // (everything is painted anew once: Says)
        return _reader;
    }

    /// <summary>what the button with this id says, for a screen reader; `value`: what it is set to, as it is to be read</summary>
    void Says(string id, string label, string value = "", bool on = false)
    {
        if (_reader == null) return;
        _saysOf[id] = Joined(UiLocaleText(label), value); if (on) _saysOn.Add(id); else _saysOn.Remove(id);
    }
    static string Sentences(IEnumerable<string> parts) => string.Join(" ", parts.Select(p => p.Trim()).Where(p => p != "").Select(p => p[^1] is '.' or '?' or '!' or ':' or '\u2026' or '\u3002' ? p : p + "."));
    static string Joined(params string[] parts) => string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    // After a frame, and never while one is painted: a new control in the window then ends the launcher. A few frames at once are one look.
    void ReaderLooks()
    {
        if (_reader == null || _readerLooks) return;
        _readerLooks = true;
        DispatcherTimer.RunOnce(() => { _readerLooks = false; if (_reader != null) TellReader(); }, TimeSpan.FromMilliseconds(40));
    }

    internal void TellReader()
    {
        var places = new Dictionary<string, RectangleF>();
        var told = new Dictionary<string, (string Name, AutomationControlType Kind, bool? On)>();
        // (what lies under a question is out of reach; and a slanted panel is many hits, which together are its place)
        foreach (var (id, r) in _hits.Skip(_hits.FindLastIndex(h => h.Id.EndsWith(":block")) + 1)) if (Spoken(id)) places[id] = places.TryGetValue(id, out var was) ? RectangleF.Union(was, r) : r;
        foreach (string id in places.Keys.ToArray())
        {   // (a mod's row and its switch do the same, but for a group's row, which opens it)
            bool twice = id.StartsWith("modtoggle:") ? !places.ContainsKey("modopen:" + id[10..]) && places.ContainsKey(ModRowId(id[10..])) : id.StartsWith("modrow:") && places.ContainsKey("modopen:" + ModRowOf(id));
            if (twice || (told[id] = Tell(id)).Name == "") places.Remove(id);
        }
        // (as one reads: the top bar, then a list at the side, then line by line)
        var order = places.OrderBy(p => p.Value.Y + p.Value.Height / 2 < HeaderH * _s ? 0 : p.Key.StartsWith("tab:") || p.Key is "ps:new" || p.Key.StartsWith("ps:sel:") ? 1 : 2).ThenBy(p => MathF.Round((p.Value.Y + p.Value.Height / 2) / (22 * _s))).ThenBy(p => p.Value.X).Select(p => p.Key).ToList();
        order.Insert(0, Words); places[Words] = new(0, HeaderH * _s, ClientSize.Width, Math.Max(1, ClientSize.Height - (HeaderH + StatusH) * _s));
        if (HintWords() != "") { order.Add(Buttons); places[Buttons] = new(0, ClientSize.Height - StatusH * _s, ClientSize.Width, StatusH * _s); }
        string at = ReaderAt(); if (at.StartsWith("modrow:") && places.ContainsKey("modopen:" + ModRowOf(at))) at = "modopen:" + ModRowOf(at); if (!places.ContainsKey(at)) at = "";
        bool ours = IsFocused || VisualChildren.OfType<Spot>().Any(p => p.IsFocused);

        void Box(TextBox? box, string name) { if (box is { IsVisible: true }) AutomationProperties.SetName(box, UiLocaleText(name)); }
        Box(_presetName, "Presets"); Box(_roomServer, "Server"); Box(_roomNick, "Nickname"); Box(_roomPassword, "Password");
        if (_editingKey is { } editing) Box(_settingEdit, _settings.FirstOrDefault(s => s.Key == editing)?.Label ?? "");

        var fresh = order.Where(id => !_spots.ContainsKey(id)).Select(id => new Spot(this, id)).ToArray();
        foreach (var spot in fresh) _spots[spot.Id] = spot;
        if (fresh.Length > 0) { LogicalChildren.AddRange(fresh); VisualChildren.AddRange(fresh); }
        foreach (string id in order)
        {
            var r = places[id]; var spot = _spots[id];
            var (name, kind, on) = id == Words ? (PageWords(), AutomationControlType.Text, null) : id == Buttons ? (HintWords(), AutomationControlType.Text, null) : told[id];
            bool off = !HasPrompt && _cant.ContainsKey(id); string why = off ? UiLocaleText(_cant[id]) : "";   // (grey: CantUse.cs)
            if (name != "") spot.Tell(name, kind, on, why != "" ? why : id == at ? _help : "", off);
            spot.Measure(Avalonia.Size.Infinity); spot.Arrange(new(r.X / _pixelScale, r.Y / _pixelScale, Math.Max(1, r.Width / _pixelScale), Math.Max(1, r.Height / _pixelScale)));
        }
        var gone = _spots.Values.Where(p => !places.ContainsKey(p.Id)).ToArray();
        foreach (var spot in gone) _spots.Remove(spot.Id);
        var line = order.Select(id => _spots[id]).ToList();
        var typing = VisualChildren.OfType<TextBox>().FirstOrDefault(b => b.IsFocused);
        if (typing != _readerBox || !line.SequenceEqual(_spotsInOrder)) { (_spotsInOrder, _readerBox) = (line, typing); _reader?.Changed(); }
        // the keyboard is where the frame is, unless a text box has it. (Once the new things are known there: a reader hears nothing of
        // others. And what is gone goes after that, or the whole window would be read out in between)
        if (gone.Length == 0 && (!ours || at == "" || _spots[at].IsFocused)) return;
        Dispatcher.UIThread.Post(() =>
        {
            _readerMoves = true;
            if (ours && typing == null && _spots.TryGetValue(at, out var to)) to.Focus(); else if (gone.Any(p => p.IsFocused)) Focus();
            _readerMoves = false;
            if (gone.Length > 0) { VisualChildren.RemoveAll(gone); LogicalChildren.RemoveAll(gone); }
        }, DispatcherPriority.Background);
    }
    // "A: Select. B: Back.": the signs of the help bar by their names (PadSigns.cs).
    string HintWords() => Sentences(Hints().Select(h => string.Join(", ", h.Signs.Select(SignName)) + ": " + UiLocaleText(h.What)));
    // (a list's own arrow, and Off and On beside each other, say again what their row says)
    internal bool Spoken(string id) => id.Split(':') is var of && !(of[0] == "set" && of.Length > 2 && int.TryParse(of[1], out int at) && (of[2] == "dd" || IsSwitch(_settings[at])))
        && id is not ("modscroll" or "setscroll" or "vol:volume" or "comp:fighter:panel" or "replay:field" or "replay:bar") && !id.StartsWith("comp:bar:");

    // (a mod's row counts the tiles over the list, as _sel does; its buttons don't)
    string ModRowId(string n) => "modrow:" + (ModActionCount + int.Parse(n, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture);
    int ModRowOf(string id) => int.Parse(id[7..], CultureInfo.InvariantCulture) - ModActionCount;

    // Pressed by the reader, as by a click.
    void ReaderPresses(string id) { _inputAt = Now; Activate(id); InvalidateVisual(); }
    // Gone to by the reader, as under the pointer.
    void ReaderPoints(string id) { if (_readerMoves || id is Words or Buttons) return; (_keys, _hover, _pointerAt) = (false, id, null); InvalidateVisual(); }

    /// <summary>the id of what is chosen now</summary>
    internal string ReaderAt()
    {
        if (_folders != null || HasPrompt) return _hover;
        if (StartingGame) return "play:stop";
        if (IsInstaller) return _setupSel;
        if (_openDropdownKey is { } open)
            return open.StartsWith("modpick:") ? "modpick:opt:" + _dropdownHoverIndex : $"set:{Array.FindIndex(_settings, s => s.Key == open)}:opt:{_dropdownHoverIndex}";
        if (!_keys && !InColumn && _cant.ContainsKey(_hover)) return _hover;   // (a grey row is never the selected one, but it can be gone to and read)
        switch (_view)
        {
            case "play" or ModsHome: return _playSel;
            case "news": return _newsOpen ? _hover is "news:before" or "news:after" ? _hover : _newsOk || !NewsHasButton ? "news:ok" : "news:open" : "news:" + _newsSel;
            case "presets": return _presetFocus;
            case DownloadsPage: return _dlFocus;
            case ProgressPage: return _progFocus;
            case "profile": return _fighterPickOpen ? _spots.Keys.FirstOrDefault(k => k == _hover && k.StartsWith("comp:pick:")) ?? "comp:pick:" + FighterEntries().ElementAtOrDefault(_fighterSel) : _profSel;
            case "replay": return _keys ? "replay:play" : _hover;
            case "setup_modding": return PluginActionIds[Math.Clamp(_sel, 0, PluginActionIds.Length - 1)];
            case "mods":
                if (_modBar != "") return _modBar;
                if (_sel < ModActionCount) return ModActionIds[Math.Clamp(_sel, 0, ModActionIds.Length - 1)];
                int row = _sel - ModActionCount;
                return _modPart switch { "remove" => "modremove:" + row, "folder" => "modfolder:" + row, "pick" => "modpick:dd:" + row, "open" => "modopen:" + row, _ => "modrow:" + _sel };
            case "settings":
                if (InColumn) return "tab:" + _settingsTab;
                if (!_settingsOpen) return _hover != "" ? _hover : TileId(SettingsTiles()[Math.Clamp(SettingsTileAt(), 0, SettingsTiles().Length - 1)]);
                if (OnPadPage) return _hover != "" ? _hover : _remapFocus;
                if (ButtonAt("update:", "dlc:", "storage:") is { Length: > 0 } button) return button;
                var rows = GetVisibleSettings();
                return _sel >= 0 && _sel < rows.Length ? "set:" + Array.IndexOf(_settings, rows[_sel]) : "";
            default: return _hover;
        }
    }

    /// <summary>a thing's name, what kind of thing it is, and whether it is on (null: it is no switch and no choice)</summary>
    internal (string Name, AutomationControlType Kind, bool? On) Tell(string id)
    {
        const AutomationControlType button = AutomationControlType.Button, tab = AutomationControlType.TabItem, tick = AutomationControlType.CheckBox, choice = AutomationControlType.RadioButton, list = AutomationControlType.ListItem;
        string T(string text) => UiLocaleText(text);
        string[] of = id.Split(':'); int n = int.TryParse(of[^1], out int number) ? number : -1;
        if (of[0] == "modrow") n -= ModActionCount;
        switch (id)
        {
            case "min": return (T("Minimize"), button, null);
            case "max": return (T(TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.Maximized } ? "Restore" : "Maximize"), button, null);
            case "close": return (T("Close"), button, null);
            case "nav:back" or "play:back": return (T("Back"), button, null);
            case "nav:profile": return (Joined(T("Profile"), Community.SignedIn ? Community.Me?.Username ?? "" : T("Sign in")), tab, _view is "profile" or "replay");
            case "brand": return ("OpenSmash", button, null);
            case "log" or "setup_log" or "prog:log": return (T("Log"), button, null);
            case "job:strip": return (_saysOf.GetValueOrDefault(id, T("Progress")), button, null);
            case "prog:copy": return (_saysOf.GetValueOrDefault(id, T("Copy log")), button, null);
            case "prog:openlog": return (_saysOf.GetValueOrDefault(id, T("Open log")), button, null);
            case "prog:stop": return (_saysOf.GetValueOrDefault(id, T("Stop")), button, null);
            case "modfind": return (Joined(T("Search"), _modFind), AutomationControlType.Edit, null);
            case "modfind:clear": return (T("Clear"), button, null);
            case "act:open": return (T("Open folder"), button, null);
            case "comp:fighter": return (Community.BoardFighter is { } fighter ? Mastery.FighterName(fighter) : T("All fighters"), AutomationControlType.ComboBox, null);
            case "community:shown": return (T("Show me on leaderboards"), tick, Community.Shown);
            case "storage:save_disk": return (T("Save disk space"), tick, SaveDiskOn);
            case "update_prompt:dont": return (T("Don't show this again"), tick, _updateDontShow);
            case "sticks:open": return (T("Sticks"), button, null);
            case "sticks:done": return (T("Done"), button, null);
            case "keys:player": return (Joined(T("Keyboard player"), _keyMap?.Player is { } who ? who == "0" ? T("None") : who : ""), AutomationControlType.Spinner, null);
            case "keys:less": return (Joined(T("Keyboard player"), "-"), button, null);
            case "ps:ask:name": return (T("Presets"), AutomationControlType.Edit, null);
            case "rooms:eden" or "rooms:legacy": return (id == "rooms:eden" ? "Eden" : "Yuzu", choice, _roomProfile == "eden" == (id == "rooms:eden"));
        }
        if (_folders != null && of[0] == "folder" && of[1] == "row" && n >= 0 && n < _folders.Rows.Count) return (_folders.Rows[n].Name, list, _folders.Files != null && _folders.Marked.Contains(_folders.Rows[n].Path) ? true : null);
        switch (of[0])
        {
            case "nav": string page = of[1]; return (T(page switch { "play" => "Play", "mods" => "Mods", "news" => "News", _ => "Settings" }), tab, page == SectionOf(_view));
            case "tab" when n >= 0 && n < _settingsTabs.Length: return (T(TabLabel(n)), tab, n == _settingsTab);
            case "tabg" when n >= 0 && n < _settingsTabs.Length: return (T(TabGroup(n)), button, null);
            case "news" when n >= 0 && n < _news.Count: return (Joined(_news[n].Title, _news[n].Subtitle), list, null);
            case "news" when id is "news:before" or "news:after": return (T(id == "news:before" ? "Previous" : "Next"), button, null);
            case "set" when of.Length > 1 && int.TryParse(of[1], out int at) && at >= 0 && at < _settings.Length:
                var s = _settings[at];
                if (of.Length > 3 && s.Labels != null && n >= 0 && n < s.Labels.Length) return (T(s.Labels[n]), choice, s.Values.Length > n && GetSetting(s.Key) == s.Values[n]);
                string value = s.Labels == null || s.Text || s.Slider ? ShownValue(s) : T(ShownValue(s));
                bool two = IsSwitch(s);
                return (Joined(T(s.Label), s.Slider ? value + "%" : two ? "" : value), s.Text ? AutomationControlType.Edit : s.Slider ? AutomationControlType.Slider : two ? tick : s.Values.Length > 0 ? AutomationControlType.ComboBox : button, two ? SwitchedOn(s) : null);
            case "modpick" when of[1] == "opt" && _modLines.FirstOrDefault(m => "modpick:" + m.GroupKey == _openDropdownKey) is { } picks && n >= 0 && n < picks.Variants.Length: return (picks.Variants[n], choice, n == picks.Active);
            case "modshow": int shown = Array.IndexOf(ModShowKeys, of[1]); return (Joined(T(ModShowNames[Math.Max(0, shown)]), shown >= 0 && shown < _modCounts.Length ? _modCounts[shown].ToString(CultureInfo.CurrentCulture) : ""), choice, _modShow == of[1]);
            case "modrow" or "modopen" or "modtoggle" or "modremove" or "modfolder" or "modpick" when n >= 0 && n < _modLines.Count:
                var m = _modLines[n];
                if (of[0] == "modremove") return (Joined(T("Remove"), m.Title), button, null);
                if (of[0] == "modfolder") return (Joined(T("Open folder"), m.Title), button, null);
                if (of[0] == "modpick") return (Joined(m.Title, m.Variants.Length > 0 ? m.Variants[Math.Clamp(m.Active, 0, m.Variants.Length - 1)] : ""), AutomationControlType.ComboBox, null);
                if (of[0] == "modopen") return (Joined(m.Title, m.Meta), AutomationControlType.TreeItem, null);
                return (Joined(m.Title, of[0] == "modrow" ? !string.IsNullOrEmpty(m.Sub) ? m.Sub : m.Meta : ""), tick, m.Enabled);
            case "ps" when of[1] == "sel" && _presets.Presets.FirstOrDefault(p => p.Id == of[2]) is { } preset: return (Joined(preset.Name, _presets.Default == preset.Id ? T("In use") : "", preset.Mods.Count == 1 ? T("1 mod") : UiLocale.Format("{0} mods", preset.Mods.Count)), list, preset.Id == _presetEdit);
            case "ps" when of[1] is "use" or "code" && _presets.Find(_presetEdit) is { } row:
                bool use = of[1] == "use"; var names = use ? UseNames : CodeNames;
                if (of.Length > 3 && n >= 0 && n < names.Length) return (Joined(T(use ? "Use this preset" : "Code patches"), T(names[n])), choice, PresetChoice("ps:" + of[1], row) == n);
                return (use ? T("Use this preset") : Joined(T("Code patches"), T(names[PresetChoice("ps:code", row)])), use ? tick : AutomationControlType.ComboBox, use ? _presets.Default == row.Id : null);
            case "comp" when of[1] == "replay" && n >= 0 && n < _replayList.Count: return (ReplayTold(n), list, null);
            case "comp" when of[1] == "rdel" && n >= 0 && n < _replayList.Count: return (Joined(T("Delete"), ReplayTold(n)), button, null);
            case "comp" when of[1] == "rshow": return (T(ReplayShowNames[Math.Max(0, Array.IndexOf(ReplayShows, of[2]))]), choice, _replayShow == of[2]);
            case "replay" when id is "replay:boxes" or "replay:stats": return (T(id == "replay:boxes" ? "Hitboxes" : "Stats"), tick, id == "replay:boxes" ? _replayBoxes : _replayNumbers);
            case "comp" when of[1] is "pick" or "mine": return (of[2] == "" ? T("All fighters") : Mastery.FighterName(of[2]), of[1] == "pick" ? list : button, of[1] == "pick" ? (Community.BoardFighter ?? "") == of[2] : null);
            case "community" when of[1] == "region" && n >= 0: return (n == 0 ? T("All") : RegionName(n), choice, Community.RankedRegion == n);
            case "rooms" when of[1] == "field" && n >= 0: EnsureRooms(); return (Joined(T(new[] { "Server", "Nickname", "Password", "Room format" }[Math.Min(n, 3)]), n is 0 or 1 ? (n == 0 ? _roomServer : _roomNick)!.Text ?? "" : ""), n < 3 ? AutomationControlType.Edit : button, null);
            case "remap" when of[1] is "pads": return (Joined(T("Controller"), OnKeyboard ? T("Keyboard") : _remap is { Selected: { } used } from ? PadNames.Of(used, from.Pads) : ""), AutomationControlType.ComboBox, null);
            case "remap" when id == "remap:pad:keyboard": return (T("Keyboard"), choice, OnKeyboard);
            case "remap" when of[1] == "pad" && n >= 0 && _remap is { } all && n < all.Pads.Count: return (PadNames.Of(all.Pads[n], all.Pads), choice, !OnKeyboard && ReferenceEquals(all.Pads[n], all.Selected));
            case "remap" or "keys" when of[1] == "clear": return (Joined(KeyMap.Called(of[2]), T("Default")), button, null);
            case "keys" when of[1] == "key" && n >= 0: return (Joined([KeyMap.Name(n), .. _keyMap?.On(n).Select(KeyMap.Called) ?? []]), button, null);
            case "sticks" when n is 0 or 1:
                string stick = T(n == 0 ? "Left stick" : "Right stick");
                return of[1] == "calibrate" ? (Joined(T("Calibrate"), stick), button, null) : (Joined(stick, T(of[1] == "dz" ? "Dead zone" : "Range"), ((of[1] == "dz" ? _sticks?.Deadzone[n] : _sticks?.Range[n]) ?? 0) + "%"), AutomationControlType.Slider, null);
            case "key": return (of[1] switch { "space" => T("Space bar"), "delete" => T("Delete"), "cancel" => T("Cancel"), "done" => T("Done"), "shift" => T("Capital letters"), "" => ":", var key => _board?.Shift == true ? key.ToUpperInvariant() : key }, button, null);
            case "opt" when id != "opt:jobs" && _saysOf.TryGetValue(id, out string? option): return (option, tick, SetupOption(id));
        }
        if (_view == "play" && !HasPrompt && PlayMenus() is var menus)
            foreach (var menu in _playOpen != "" && MenuOf(_playOpen, menus) is { } below ? menus.Append(below) : menus)
            {
                if (id == "play:open:" + menu.Id) return (Joined(T(menu.Title), T(menu.Help)), button, null);
                if (menu.Items.FirstOrDefault(i => i.Id == id) is { Id.Length: > 0 } item) return (T(item.Label), button, null);
            }
        if (HomeShown && !HasPrompt && ModsHomeMenu().Items.FirstOrDefault(i => i.Id == id) is { Id.Length: > 0 } way) return (T(way.Label), button, null);
        bool? on = id.StartsWith("comp:tab:") ? (_boardTab == "" ? _profTab : _boardTab) == of[2] : id.StartsWith("setup:tab:") ? n == _setupTab : null;
        if (id.StartsWith("ps:mod:") || id.StartsWith("dl:job:") || id.StartsWith("dl:done:") || id.StartsWith("prog:job:") || id.StartsWith("prog:mod")) return (_saysOf.GetValueOrDefault(id, ""), list, null);
        if (id.StartsWith(PickRow)) return (_saysOf.GetValueOrDefault(id, ""), tick, _saysOn.Contains(id));   // (PresetPicker.cs)
        return (_saysOf.GetValueOrDefault(id, ""), on != null ? tab : button, on);
    }
    readonly HashSet<string> _saysOn = [];

    // What stands on the page and can't be pressed: a question, how far work is, a post.
    string PageWords()
    {
        string T(string text) => UiLocaleText(text);
        if (_folders != null) return Joined(T(_folders.Title), _folders.At, T(_folders.Trouble));
        if (_board != null) return Joined(T(_board.Title), _board.Secret ? "" : _board.Text);
        if (HasPrompt) return Sentences(_asked.Values.SelectMany(a => new[] { T(a.Q.Title) }.Concat(a.Q.Words.Select(w => T(w.Text)))));
        string job = _job is { } going ? Joined(T(going.Detail), _jobLeft >= 0 && _jobDone ? T("Done") : going.Frac < 0 ? "" : (int)(going.Frac * 10) * 10 + "%") : "";   // (every tenth: not each step of the way)
        if (StartingGame) return T(_loadLabel);
        if (IsInstaller) return Joined(T(SetupWaits && _view == "build" ? "Preparing the shaders" : _view == "build" ? "Building the game" : "Set up the game"), Working ? (int)(Progress * 10) * 10 + "%" : _succeeded ? T("Done") : "", _errShown != "" ? T(_errShown) : _errMsg != "" ? T(_errMsg) : "");
        string page = _view switch
        {
            "play" when _playOpen != "" && MenuOf(_playOpen, PlayMenus()) is { } menu => Sentences([T(menu.Title), T(menu.Line), T(menu.Detail), menu.Percent >= 0 ? menu.Percent / 10 * 10 + "%" : "", RankCardOn(menu) ? RankCardRead() : ""]),
            "play" => T("Play"),
            "news" when NewsPost is { } post && _newsOpen => Sentences([post.Title, post.Subtitle, post.Text]),
            "news" => T("News"),
            "settings" when _settingsOpen => Joined(T("Settings"), T(TabLabel(_settingsTab)), T(_settingsTabs[_settingsTab].Name switch { "Update" => _updateMessage, "Storage" => _storageText, _ => "" })),
            "settings" => T("Settings"),
            "rooms" => Sentences([T("Yuzu room"), T(_roomStatus)]),
            "replay" when _replay is { Frames.Count: > 0 } r => Sentences([T("Replay"), Joined([.. r.Players.Select((p, i) => Joined(ReplayName(r, i), FighterOf(p)))]), OpenSmash.Core.Arena.ReplayNames.Stage(r.Stage), _replayPlays ? "" : ReplayLength(ReplayFrameNow) + " / " + ReplayLength(r.Frames.Count)]),
            "replay" => Sentences([T("Replay"), T(_replayTrouble)]),
            "presets" => T("Presets"), "mods_browser" => T("Browse mods"), "setup_modding" => T("Plugins"), DownloadsPage => T("Downloads"),
            ProgressPage => Sentences(SelectedProgressRow(out _) is { } cur ? [T("Progress"), cur.Snap.Name, T(StatusWords(cur.Snap)), cur.Snap.Attempts > 1 ? UiLocale.Format("Attempt {0}", cur.Snap.Attempts) : "", T(cur.Snap.Step), UiLocale.Message(cur.Snap.Error)] : [T("Progress"), T("No background tasks have run in this session yet.")]),
            ModsHome => T("Mods"),
            "mods" => Joined(T("Your mods"), _mods.Count == 1 ? T("1 mod") : UiLocale.Format("{0} mods", _mods.Count)),
            "profile" => Sentences(new[] { T("Profile"), Community.SignedIn ? Community.Me?.Username ?? "" : "", T(Community.Error) }.Concat(Leaders())),
            _ => "",
        };
        return job == "" ? page : Sentences([page, job]);
        IEnumerable<string> Leaders() => (_boardTab == "" ? _profTab : _boardTab) == "mastery"
            ? ((Community.BoardFighter != null ? Community.FighterRows : Community.TopMastery) ?? []).Take(10).Select(r => $"{r.Pos}, {r.Name}, {OpenSmash.Launcher.UiLocale.Number(r.Points)}")
            : [];
    }

    // The window itself, to a reader: its things in the order they are read, then the text box that is typed in (the
    // others are read by their rows).
    sealed class WindowPeer(ClassicSurface of) : ControlAutomationPeer(of)
    {
        internal void Changed() => InvalidateChildren();
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override string GetNameCore() => "OpenSmash";
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() =>
            [.. of._spotsInOrder.Where(p => p.Parent != null).Select(GetOrCreate), .. of.VisualChildren.OfType<Control>().Where(c => c is not Spot && c.IsVisible && c is not TextBox { IsFocused: false }).Select(GetOrCreate)];
    }

    // One thing, without a picture: the window under it has that, and the mouse.
    sealed class Spot : Control
    {
        readonly ClassicSurface _of; internal readonly string Id;
        internal string Name_ = "", Help = ""; internal AutomationControlType Kind; internal bool? On; internal bool Off;
        internal Spot(ClassicSurface of, string id) { (_of, Id) = (of, id); IsHitTestVisible = false; Focusable = id != Words; IsTabStop = false; FocusAdorner = null; }
        internal void Tell(string name, AutomationControlType kind, bool? on, string help, bool off = false)
        {
            var (was, wasOn, wasHelp) = (Name_, On, Help); (Name_, Kind, On, Help, Off) = (name, kind, on, help, off);
            if (ControlAutomationPeer.FromElement(this) is not SpotPeer peer) return;
            if (was != name) peer.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, was, name);
            if (wasHelp != help) peer.RaisePropertyChangedEvent(AutomationElementIdentifiers.HelpTextProperty, wasHelp, help);
            if (wasOn != on && on is { } now)
                if (peer.Ticks) peer.RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty, now ? ToggleState.Off : ToggleState.On, now ? ToggleState.On : ToggleState.Off);
                else peer.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, !now, now);
        }
        internal void Press() { if (Id != Words) _of.ReaderPresses(Id); }
        protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); _of.ReaderPoints(Id); }
        protected override AutomationPeer OnCreateAutomationPeer() => new SpotPeer(this);
    }

    sealed class SpotPeer(Spot of) : ControlAutomationPeer(of), IInvokeProvider, IToggleProvider, ISelectionItemProvider
    {
        internal bool Ticks => of.Kind == AutomationControlType.CheckBox;
        protected override string GetNameCore() => of.Name_;
        protected override string GetHelpTextCore() => of.Help;
        protected override bool IsEnabledCore() => !of.Off;   // (it can still be gone to, so that its reason is read)
        protected override AutomationControlType GetAutomationControlTypeCore() => of.Kind;
        protected override string GetAutomationIdCore() => of.Id;
        protected override AutomationLiveSetting GetLiveSettingCore() => of.Id == Words ? AutomationLiveSetting.Polite : AutomationLiveSetting.Off;
        protected override object? GetProviderCore(Type kind) =>
            kind == typeof(IToggleProvider) ? Ticks && of.On != null ? this : null : kind == typeof(ISelectionItemProvider) ? !Ticks && of.On != null ? this : null : kind == typeof(IInvokeProvider) ? of.Id != Words ? this : null : base.GetProviderCore(kind);
        public void Invoke() => of.Press();
        public void Toggle() => of.Press();
        public ToggleState ToggleState => of.On == true ? ToggleState.On : ToggleState.Off;
        public bool IsSelected => of.On == true;
        public ISelectionProvider? SelectionContainer => null;
        public void Select() => of.Press();
        public void AddToSelection() => of.Press();
        public void RemoveFromSelection() { }
    }
}
