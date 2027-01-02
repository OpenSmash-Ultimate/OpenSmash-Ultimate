// The launcher with a controller: any connected pad moves through its pages as the keys do. The D-pad or the left stick is the
// arrows, the pad's own confirm and back buttons are Enter and Esc. On every page the shoulder buttons go from page to page, the
// triggers or the right stick jump inside it (PadJump), the upper button does something to what is chosen and the left one
// searches. Text is typed on a keyboard on the screen. The help bar shows the buttons of whatever was used last (PadSigns.cs). The pads are open only while no
// game runs or starts and nothing is being set up, so the game finds them free.
using System.Drawing;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    enum UsedLast { Mouse, Keys, Pad }
    UsedLast _used; PadDevice? _usedPad;
    SharedPads? _menuPads;
    IReadOnlyList<PadDevice> _menuList = [];
    DispatcherTimer? _menuTimer;
    int[] _menuMoved = []; HashSet<string> _menuHeld = [];
    readonly PadPushes _menuWay = new(), _menuFar = new();   // (the way the D-pad or the stick is held, and the right stick: PadPushes.cs)
    double _menuWayAt, _menuFarAt, _menuScanAt;              // (when each counts again)
    bool _menuSkip, _padKey, _padStill, _menuSetup;   // (_padStill: the way is still held from an earlier step. _menuSetup: opened for the setup pages, which read them another way on Windows)

    internal void StartMenuPads()
    {
        _menuTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _menuTimer.Tick += (_, _) =>
        {
            PollMenuPads(); if (_menuTimer == null) return;
            var next = TimeSpan.FromMilliseconds(MenuPadsWait()); if (_menuTimer.Interval != next) _menuTimer.Interval = next;
        };
        _menuTimer.Start();
    }
    // Milliseconds to the next reading: four a second look for a pad, or for the window to come back to the front; with one in
    // use every frame, and every other while the page rests (Pace.cs), which no press is too short for.
    internal int MenuPadsWait() => _menuPads == null || _menuList.Count == 0 || !PadsInFront ? 250
        : _remap == null && Now - _wokenAt > Living ? 32 : 16;
    // The keys go to the window in front, a controller is read by everyone: only what is in front may act on it. A window that asked
    // to come to the front and was refused by Windows (another program's was used meanwhile) still counts itself active.
    bool PadsInFront => TopLevel.GetTopLevel(this) is not Window window || window.IsActive && (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } || OursInFront());
    static bool OursInFront() => GetWindowThreadProcessId(GetForegroundWindow(), out uint process) != 0 && process == Environment.ProcessId;
    [DllImport("user32.dll", ExactSpelling = true)] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", ExactSpelling = true)] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    // (Ranked: SSBU Arena starts its game in its step "launch", and an adapter for GameCube controllers can only be open once)
    // (OpenSmash's own: once it is really started. What comes before, the mods above all, can take long, and back stops it)
    bool PadsTaken => GameIsUp && !GameUnseen && !(StartingGame && !StartRanked && !_padsGiven) || RoomGameRunning || StartRanked && StartingGame && Arena.State.Progress?.Phase == "launch";
    bool _padsGiven;
    /// <summary>the game's program starts now: the controllers are its own until it is over</summary>
    internal void GivePads() { _padsGiven = true; DropMenuPads(); InvalidateVisual(); }
    internal void TakePadsBack() => _padsGiven = false;
    internal void StopMenuPads() { _menuTimer?.Stop(); _menuTimer = null; DropMenuPads(); }
    void DropMenuPads() { _menuPads?.Dispose(); _menuPads = null; _menuList = []; _menuHeld = []; _menuWay.Clear(); _menuFar.Clear(); _padRests.Clear(); _scrollRests.Clear(); }
    SharedPads MenuPads(string root)
    {
        if (_menuPads == null) { _menuSetup = IsInstaller; _menuPads = new SharedPads(PadSourceFactory?.Invoke() ?? (IsInstaller && OperatingSystem.IsWindows() ? new XInputPadSource() : OperatingSystem.IsMacOS() ? PadSources.ForProject(root) : new PadThread(() => PadSources.ForProject(root)))); _menuScanAt = -1; _menuSkip = true; }
        return _menuPads;
    }

    /// <summary>nothing the game could be played with: the controllers were read, there is none, and the keyboard is no player</summary>
    internal bool NothingToPlayWith => _menuPads is { Opening: false, Problem: "" } && _menuScanAt >= 0 && _menuList.Count == 0 && GetSetting("keyboard_player") is "" or "0";

    // The controller that was used last is gone: the signs are those of the one that is still there, or the keyboard's. (Plugged
    // in again it can have another number: it is known by its name and kind.)
    void KeepUsedPad()
    {
        if (_used != UsedLast.Pad || _usedPad is not { } pad || _menuList.Contains(pad)) return;
        _usedPad = _menuList.FirstOrDefault(p => p.Guid == pad.Guid && p.Name == pad.Name) ?? _menuList.FirstOrDefault();
        if (_usedPad == null) _used = UsedLast.Keys;
        InvalidateVisual();
    }

    // One reading of the pads (the timer's; the tests call it with their own pads and clock).
    internal void PollMenuPads()
    {
        if (_menuPads != null && _menuSetup != IsInstaller) DropMenuPads();
        if (Project == null && !IsFirstRun || PadsTaken) {   // (a start still asks, and can be stopped, until the game takes them)
            if (_menuPads != null) DropMenuPads(); return; }
        bool active = FrozenTime != null || PadsInFront;
        if (_menuPads == null)
        {   // (opening them takes a moment: once the page has arrived)
            if (!active || FrozenTime == null && Now - Math.Max(_viewAt, _settingsPageAt) < .4) return;
            MenuPads(Project?.Root ?? AppContext.BaseDirectory);
        }
        if (_menuPads!.Opening) return;   // (PadThread.cs)
        if (_menuScanAt < 0 || Math.Abs(Now - _menuScanAt) >= 1)
        {   // (one that turns up with a button down, as when it was pressed to wake it: that is no press)
            var was = _menuList; _menuList = _menuPads!.Pads(); _menuScanAt = Now; KeepUsedPad();
            foreach (var pad in _menuList) if (!was.Any(p => p.Id == pad.Id)) PadComes(pad);   // (PadPushes.cs)
        }

        var held = new HashSet<string>(); var ways = new List<(PadDevice, string)>(); var fars = new List<(PadDevice, string)>(); var pressed = new List<(PadDevice Pad, string Control)>();
        foreach (var pad in _menuList)
        {
            var now = _menuPads!.Pressed(pad.Id); var (x, y) = MenuStick(pad, false); var (rx, ry) = MenuStick(pad, true);
            foreach (string c in now) { held.Add(pad.Id + ":" + c); if (!_menuHeld.Contains(pad.Id + ":" + c)) pressed.Add((pad, c)); }
            ways.Add((pad, PadWay(MenuCross(pad, now), x, y, _menuWay.Of(pad.Id))));
            fars.Add((pad, Math.Abs(ry) > (_menuFar.Of(pad.Id) == "" ? 22000 : 13000) && Math.Abs(ry) > Math.Abs(rx) ? ry < 0 ? "Up" : "Down" : ""));
        }
        pressed.RemoveAll(p => PressedTwice(p.Pad, p.Control, held));
        string wayWas = _menuWay.Way, farWas = _menuFar.Way; var from = _menuWay.Read(ways, Now); string way = _menuWay.Way;
        var farFrom = _menuFar.Read(fars, Now, MarketplaceOpen ? double.MaxValue : PadPushes.Longest); string far = _menuFar.Way;
        if (way != "" && way != wayWas) { _menuFar.OnlyFrom(from!.Id); if (farFrom != from) far = ""; }   // (the one that is being used, not another one's axis that lies at its end)
        if (_remap != null)
        {   // (the layout and the sticks page show what the pads do: they stay awake while something is pressed or moved)
            // (measured from where they were when that was last shown: a worn stick that trembles between two values does not count)
            int[] sticks = [.. _menuList.SelectMany(pad => { var (lx, ly) = _menuPads!.Stick(pad.Id, false); var (rx, ry) = _menuPads.Stick(pad.Id, true); return new[] { lx, ly, rx, ry }; })];
            bool moved = sticks.Length != _menuMoved.Length || sticks.Where((at, i) => Math.Abs(at - _menuMoved[i]) >= 1600).Any();
            if (moved) _menuMoved = sticks;
            if (moved || !held.SetEquals(_menuHeld)) InvalidateVisual();
        }
        // (Controls opened with the mouse: every button can be tried there, until a direction shows that the controller is to be used)
        _menuHeld = held; if (_padsTried && OnPadPage && way != "" && !PadsBusy) { _padsTried = _menuSkip = false; wayWas = ""; pressed.Clear(); }
        // (what is pressed for a button of the layout, or rolled for a calibration, is not a move in the menu)
        bool measuring = _sticks?.Measuring == true, taken = _remap?.Capturing != null || measuring || _padsTried && OnPadPage, skip = _menuSkip || taken || !active;
        _menuSkip = taken || !active;
        if (skip)
        {
            _menuWay.LetGoFirst(); _menuFar.LetGoFirst();
            if (measuring && active) foreach (var (pad, c) in pressed) if (PadMeaning(pad, c) == Key.Escape) { PadKey(pad, Key.Escape); break; }
            return;
        }
        // (any button of a controller, one the menus have no use for too, brings its signs into the help bar)
        if (pressed.Count > 0 && (_used != UsedLast.Pad || _usedPad != pressed[^1].Pad)) { (_used, _usedPad) = (UsedLast.Pad, pressed[^1].Pad); if (!_keys) { _keys = true; _hover = ""; } InvalidateVisual(); }
        bool button = pressed.RemoveAll(p => PadGoesTo(p.Pad, p.Control)) > 0;   // (Controls: ControllerArtwork.cs)
        // (one button at a time: the second would press what the first one opened, unseen. Back before all others, which loses nothing)
        foreach (var (pad, c) in pressed.Where(p => PadMeaning(p.Pad, p.Control) != null).OrderBy(p => PadMeaning(p.Pad, p.Control) != Key.Escape).Take(1).ToArray())
            if (PadMeaning(pad, c) is { } key) { button = true; PadKey(pad, key); if (_remap?.Capturing != null || _sticks?.Measuring == true) { _menuSkip = true; return; } }
        if (_view == "mods_browser" || _marketplaceStick != 0)
        {   // (Browse mods scrolls by it as far as it is pushed: Marketplace.cs)
            var by = MarketplaceOpen && PadJumps && _board == null ? _menuList.Select(p => (Pad: p, Y: ScrollPush(p))).OrderByDescending(p => Math.Abs(p.Y)).FirstOrDefault() : default;
            if (MarketplaceStick(by.Pad, by.Y)) InvalidateVisual();
            far = "";
        }
        if (far != "" && way == "" && _board == null && (far != farWas || Now >= _menuFarAt)) { _menuFarAt = Now + (far != farWas ? .4 : .2); PadKey(farFrom!, far == "Up" ? Key.Home : Key.End); }
        if (way == "") return;
        _padStill = way == wayWas;
        if (!_padStill) _menuWayAt = Now + .36;
        else if (button) { _menuWay.LetGoFirst(); _padStill = false; return; }   // (held through a confirm or a back: not carried on into what that opened or closed, until it is let go)
        else if (Now < _menuWayAt) return;
        else _menuWayAt = Now + .08;
        try { PadKey(from!, Enum.Parse<Key>(way)); } finally { _padStill = false; }
    }

    // The way a pad is held, after the way it was held before. A thumb on Right easily touches Up as well, and a stick is
    // seldom pushed quite straight: the way that was there first stays until it is let go or clearly left.
    internal static string PadWay(ISet<string> held, int x, int y, string was)
    {
        var cross = new[] { ("dpup", "Up"), ("dpdown", "Down"), ("dpleft", "Left"), ("dpright", "Right") }.Where(d => held.Contains(d.Item1)).Select(d => d.Item2).ToArray();
        if (cross.Length > 0) return cross.Contains(was) ? was : cross.Length == 1 ? cross[0] : "";   // (two at the same moment: neither, until one is left)
        int far = was == "" ? 20000 : 13000;   // (let go further in than it was taken: no flutter at the edge)
        int ax = Math.Abs(x), ay = Math.Abs(y);
        if (Math.Max(ax, ay) < far) return "";
        bool level = was is "Left" or "Right" ? ax * 3L > ay * 2L : was is "Up" or "Down" ? ax * 2L > ay * 3L : ax > ay;
        return level ? x < 0 ? "Left" : "Right" : y < 0 ? "Up" : "Down";
    }

    static bool IsGameCube(PadDevice pad) => pad.Type.Equals("gamecube", StringComparison.OrdinalIgnoreCase) || pad.Name.Contains("gamecube", StringComparison.OrdinalIgnoreCase);
    // The control that confirms and the one that goes back: where this kind of pad has its A and B (a PlayStation's cross and circle).
    static (string Yes, string Back) PadConfirm(PadDevice pad) => IsGameCube(pad) ? ("south", "west")
        : pad.Type.StartsWith("switch", StringComparison.OrdinalIgnoreCase) || pad.Type.StartsWith("joycon", StringComparison.OrdinalIgnoreCase) ? ("east", "south") : ("south", "east");
    static Key? PadMeaning(PadDevice pad, string control)
    {
        var (yes, back) = PadConfirm(pad);
        if (control == yes) return Key.Enter;
        if (control == back) return Key.Escape;
        return control switch { "leftshoulder" => Key.PageUp, "rightshoulder" => Key.PageDown, "start" => Key.F10, "north" => Key.Space,
            // (a GameCube controller has only its two triggers for the pages: it jumps with the C-stick)
            "lefttrigger" => IsGameCube(pad) ? Key.PageUp : Key.Home, "righttrigger" => IsGameCube(pad) ? Key.PageDown : Key.End, _ => control == PadSearch(pad) ? Key.F3 : null };
    }
    static string PadSearch(PadDevice pad) => IsGameCube(pad) ? "east" : "west";

    // Up and Down in a list by controller: pressed at an end it goes round to the other one, held it stops there.
    bool GoesRound => _padKey && !_padStill;
    int ListStep(int to, int count) => count > 0 && GoesRound && (to < 0 || to >= count) ? to < 0 ? count - 1 : 0 : Math.Clamp(to, 0, Math.Max(0, count - 1));

    void PadKey(PadDevice pad, Key key)
    {
        (_used, _usedPad) = (UsedLast.Pad, pad);
        if (SkipOpening()) return;   // (InstallerArtwork.cs)
        MarketplaceSigns();   // (Marketplace.cs)
        if (!_keys) { _keys = true; _hover = ""; }
        if (_modPart is "folder" or "remove") _modPart = "";   // (the pointer was on one of the mouse's own: ModParts)
        if (_modBar is "modfind" or "act:open") _modBar = _mods.Count > 0 ? "modshow:" + _modShow : "";
        if (_presetFocus == "ps:delete") _presetFocus = "";
        if (_editRow != null && key is Key.Home or Key.End or Key.PageUp or Key.PageDown) return;   // (a setting is being changed: SettingsEdit.cs)
        if (key is Key.Home or Key.End or Key.F3 or Key.F10 && PresetPicking && _modal == null && _board == null)
        {   // (PresetPicker.cs)
            _inputAt = Now; if (key == Key.F10) PickPress("ps:ask:add"); else if (key == Key.F3) PickFind(); else PickJump(key == Key.End ? 1 : -1);
            InvalidateVisual(); return;
        }
        if (key is Key.Home or Key.End)
        {
            if (_board == null && _folders == null && !HasPrompt && IsInstaller && SetupPage == "log") { JumpLog(key == Key.End ? 1 : -1); InvalidateVisual(); return; }   // (SetupMenu.cs)
            if (_board == null && _folders == null && !IsInstaller) { if (!HasPrompt && !StartingGame) PadJump(key == Key.End ? 1 : -1); InvalidateVisual(); return; }
            if (StepOffer(key == Key.End ? 1 : -1)) { InvalidateVisual(); return; }   // (PadBoard.cs)
            key = key == Key.Home ? Key.PageUp : Key.PageDown;   // (capitals, a list of files, the setup's pages)
        }
        if (key == Key.F3) { if (_board == null && _folders == null && !IsInstaller && !HasPrompt && !StartingGame) PadFind(); InvalidateVisual(); return; }
        // (out of a category of Settings too: only its own list and a text box keep them)
        if (key is Key.PageUp or Key.PageDown && _board == null && _folders == null && !IsInstaller && !HasPrompt && _view == "settings" && (InColumn || !OnPadPage) && _openDropdownKey == null)
        { _inputAt = Now; if (_settingEdit.IsFocused) { CommitEdit(); Focus(); } StepTopBar(key); InvalidateVisual(); return; }
        if (key == Key.F10 && _board == null && _folders == null && PadStart()) { InvalidateVisual(); return; }   // (PadSigns.cs: the yellow button)
        if (_board == null && _folders == null)
        {
            if (key is Key.F10 or Key.Space)   // (the board's own, PadBoard.cs, and a mod's)
            {
                if (_view == "mods" && !IsInstaller && !HasPrompt) { PadModKey(key); InvalidateVisual(); }
                else if (key == Key.Space && FirmwareToClear) { AskClearFirmware(); InvalidateVisual(); }   // (SetupMenu.cs)
                else if (MarketplaceOpen) MarketplacePress(key == Key.Space ? "act" : "start");   // (Marketplace.cs: the mod itself, the order of the list)
                else if (OnPadPage && !InColumn && !HasPrompt) { if (key == Key.Space) ResetFocused(); else if (!PadsBusy) AskReset(); InvalidateVisual(); }   // (ControllerArtwork.cs)
                else if (key == Key.Space && PresetToDelete is { Length: > 0 } preset) { PresetSelect(preset); Activate("ps:delete"); InvalidateVisual(); }   // (PresetsArtwork.cs)
                else if (key == Key.Space && PresetModPicked is >= 0 and var out_) { Activate("ps:out:" + out_); InvalidateVisual(); }
                else if (key == Key.Space && DownloadAct != "") { DownloadPress(); InvalidateVisual(); }   // (DownloadsArtwork.cs)
                else if (key == Key.Space && ProgressCancelAct != "") { ProgressCancelPress(); InvalidateVisual(); }   // (ProgressArtwork.cs)
                else if (key == Key.F10 && PresetToPlay is { } play) PresetPlay(play);   // (PresetsArtwork.cs)
                else if (key == Key.Space && ReplayToDelete is { } replay) { ReplayDelete(replay); InvalidateVisual(); }   // (ReplaysArtwork.cs)
                else if (_view == "replay" && !HasPrompt) { ReplayKey(key == Key.Space ? Key.H : key); InvalidateVisual(); }   // (ReplayArtwork.cs)
                else if (key == Key.F10 && PadQuits) AskQuit();
                return;
            }
        }
        if (_settingEdit.IsFocused || RoomFieldFocused) { CommitEdit(); Focus(); }
        _padKey = true;
        try { RaiseEvent(new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = key, Source = this }); }
        finally { _padKey = false; }
        InvalidateVisual();
    }

    // The window's own x is out of a pad's reach: Start on Play asks to close it. In setup, where Start is the yellow button, back does
    // on the pages that it does not lead on from (SetupMenu.cs).
    bool PadQuits => !HasPrompt && !StartingGame && !IsInstaller && _view == "play" && _playOpen == "";
    void AskQuit() => Confirm("Close OpenSmash?", "", () => ActionRequested?.Invoke("close"), "Close", main: true);   // (starts on Close: nothing is lost with it. A job that runs has a question of its own: MainWindow.cs)

    // The mod chosen: the pad's upper button removes it (it asks first), start opens the list of its variants.
    void PadModKey(Key key)
    {
        int row = _sel - ModActionCount;
        if (_modBar != "" || row < 0 || row >= _modLines.Count || Busy || _openDropdownKey != null) return;
        if (key == Key.Space) ActionRequested?.Invoke("act:remove");
        else if (_modLines[row].Pick) { Activate("modpick:dd:" + row); _dropdownHoverIndex = 0; }
    }

    // The left button: the search, wherever a page has one.
    bool PadFindHere => !IsInstaller && !HasPrompt && _openDropdownKey == null && (FighterSearchHere || _view == "mods" && _mods.Count > 0 || _view == "mods_browser" && _marketplaceReady && _marketplaceError == "");
    void PadFind()
    {
        if (!PadFindHere) return;
        if (_view == "profile") { SearchFighters(); Sound(MenuSound.Choose); }   // (ProfileArtwork.cs)
        else if (_view == "mods") { _padKey = true; try { Activate("modfind"); } finally { _padKey = false; } }
        else _ = MarketplaceScript("window.__osm&&window.__osm.find()");
    }

    // The triggers and the right stick: as far as the page shows of a long list, or to the part of the page after or before this one.
    bool PadJumps => !IsInstaller && _editRow == null && !HasPrompt && !StartingGame && _openDropdownKey == null && _view switch
    {
        "settings" => _settingsOpen && (InColumn || !OnPadPage || !SettingsSide),
        "mods" => _modLines.Count > 0, "presets" => _presets.Presets.Count > 0, DownloadsPage => _dlMost > 0, ProgressPage => ProgressPadJumps, "mods_browser" => _marketplaceReady && _marketplaceError == "",
        "news" => _news.Count > 1, "profile" => _fighterPickOpen || _profIds.Count(i => i.StartsWith("comp:tab:")) > 1, "replay" => ReplayReady, _ => false,
    };
    void PadJump(int way)
    {
        if (!PadJumps) return;
        _inputAt = Now; Key along = way > 0 ? Key.Down : Key.Up;
        switch (_view)
        {
            case "settings":
                StepSettingsPage(way);
                if (SettingsSide && OnPadPage) _sideColumn = true;   // (inside Controls the triggers light up on the drawing: past it from the column)
                break;
            case "mods": if (!JumpMods(way)) Bump(along); break;   // (ModsKeyboard.cs)
            case "presets": if (!JumpPresets(way)) Bump(along); break;   // (PresetsArtwork.cs)
            case DownloadsPage: if (!JumpDownloads(way)) Bump(along); break;   // (DownloadsArtwork.cs)
            case ProgressPage: if (!JumpProgress(way)) Bump(along); break;   // (ProgressArtwork.cs)
            case "mods_browser": _ = MarketplaceScript($"window.__osm&&window.__osm.jump({way})"); break;
            case "news":
                if (_newsOpen) { TurnNewsPost(way); break; }
                int to = Math.Clamp(_newsSel + way * NewsColumns * Math.Max(1, (int)(NewsRoom / (NewsCardSize.H + NewsGap))), 0, _news.Count - 1);
                if (to != _newsSel) SelectNews(to); else Bump(along);
                break;
            case "replay": ReplayStepKnockout(way); break;   // (ReplayArtwork.cs)
            case "profile" when _fighterPickOpen: FighterPickKey(way > 0 ? Key.Right : Key.Left); break;
            case "profile":
                var boards = _profIds.Where(i => i.StartsWith("comp:tab:")).ToArray(); int next = Array.IndexOf(boards, "comp:tab:" + _profTab) + way;
                if (next < 0 || next >= boards.Length) { Bump(way > 0 ? Key.Right : Key.Left); break; }
                SelectProfile(boards[next]); Activate(boards[next]); _fired = "";
                break;
        }
    }

    // The page after or before this one, in the order of the tiles.
    void StepSettingsPage(int way)
    {
        var pages = SettingsTiles().SelectMany(SettingsGroupMembers).ToArray(); int at = Array.IndexOf(pages, _settingsTab) + way;
        if (at < 0 || at >= pages.Length) { Bump(way < 0 ? Key.Up : Key.Down); return; }
        bool same = TabGroup(pages[at]) == TabGroup(_settingsTab);
        OpenSettingsPage(pages[at]); Sound(MenuSound.Page);
        if (!same) MoveSettings(way);
    }

    // ---- what the arrows can stand on: a prompt's buttons, and those of the pages that are not a list of rows ----
    List<(string Id, RectangleF R)> FocusItems()
    {
        string[] of = _board != null ? ["key:"] : _modal != null ? ["modal:"] : _pluginPrompt ? ["plugin_prompt:"] : _newModsPrompt ? ["newmods:"] : _rebuildPrompt ? ["rebuild_prompt:"] : _shaderPrompt ? ["shader_prompt:"]
            : _updatePrompt ? ["update_prompt:"] : _presetAsk != "" ? ["ps:ask:"] : _sharePrompt ? ["share_prompt:"] : _checkModsPrompt ? ["check_prompt:"] : HasPrompt ? [] : _view == "rooms" ? ["rooms:"] : _view == "settings" && _settingsOpen && !InColumn && _settingsTabs[_settingsTab].Name is "Update" or "DLC" or "Storage" ? ["update:", "dlc:", "storage:"] : _view == "profile" && !_fighterPickOpen ? ["comp:", "community:"] : [];
        return _hits.Where(h => of.Any(h.Id.StartsWith) && !h.Id.EndsWith(":block")).ToList();
    }
    // What is chosen first there, once the keys or a pad are used. (A box that could lose something starts on its way out; the others on their yellow answer.)
    void KeepFocus()
    {
        if (!_keys) return;
        if (OnPadPage && !InColumn && !HasPrompt && _used == UsedLast.Pad && _remapFocus == "")
        { _remapFocus = FirstPadItem(); _padReveal = true; if (_remapFocus != "") Dispatcher.UIThread.Post(InvalidateVisual); return; }
        if (_hover != "" && !HasPrompt || _board == null && PickAt >= 0) return;   // (PresetPicker.cs: a row that is still scrolling into sight)
        var items = FocusItems(); if (items.Count == 0 || items.Any(i => i.Id == _hover)) return;
        // (a box with four answers offers ways to go on: it starts on the main one, not on Cancel)
        string first = _modal is { Also: not "" } or { Main: true } && items.Any(i => i.Id == "modal:yes") ? "modal:yes" : new[] { _view == "profile" && !HasPrompt ? _profSel : "", _board is { Code: true } b ? b.Text.Length == CodeLetters ? "key:done" : "key:0" : "key:q", "modal:no", "newmods:build", "plugin_prompt:build", "shader_prompt:high", "rebuild_prompt:refresh", "update_prompt:update", "ps:ask:save", "ps:ask:name", PickRow + _pickFirst, _pickFind != "" && _pickShown.Count == 0 ? "ps:ask:find" : "", "ps:ask:cancel", "share_prompt:copy", "check_prompt:close", "community:signin", "comp:tab:" + (_boardTab == "" ? BoardTabs().FirstOrDefault() : _boardTab), "rooms:field:0", "rooms:connect", "dlc:files", "storage:save_disk", "update:apply" }.FirstOrDefault(id => items.Any(i => i.Id == id))
            ?? (items.Any(i => i.Id == "update:check") ? "update:check" : items[0].Id);
        // (not on one that cannot be pressed now, as long as there is another. One that was pressed and is at work stays chosen: it is on the page)
        if (!HasPrompt && _cant.ContainsKey(first)) first = items.FirstOrDefault(i => !_cant.ContainsKey(i.Id)).Id ?? first;
        _hover = first; Dispatcher.UIThread.Post(InvalidateVisual);
    }
    // Enter where nothing is marked yet (the mouse was used last): what it would press is shown first, as an arrow does.
    void ShowFocus() { _keys = true; _hover = ""; KeepFocus(); }
    bool HandleFocusKey(Key key)
    {
        if (key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter)) return false;
        var items = FocusItems(); if (items.Count == 0) return false;
        int at = items.FindIndex(i => i.Id == _hover);
        if (key == Key.Enter)
        {
            if (!_keys || at < 0) return false;
            string id = _hover; if (HasPrompt && _board == null && id != "update_prompt:dont") _hover = "";
            if (id == "storage:save_disk") StartTwoWay(id); else Activate(id);   // (SettingsEdit.cs)
            return true;
        }
        bool shown = _keys; _keys = true;
        if (at < 0 || !shown) { if (key is Key.Left or Key.Right && !HasPrompt) return false; _hover = ""; KeepFocus(); return true; }
        if (NextItem(items, at, key) is not { } to) { if (!HasPrompt && key is Key.Left or Key.Right) return false; Bump(key); return true; }   // (Feel.cs)
        _hover = to; return true;
    }
    // The item on that side (Moves.cs). Left and Right stay on their row; Up and Down go on to the nearest one in another
    // column where their own has nothing more.
    string? NextItem(List<(string Id, RectangleF R)> items, int at, Key key)
    {
        // (a small button that lies in a larger one, as a changed button's Default does: from the one to the other)
        var me = items[at]; bool sideways = key is Key.Left or Key.Right; int way = key is Key.Right or Key.Down ? 1 : -1;
        static PointF Middle(RectangleF r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
        string? to = !sideways ? null : items.Where(i => i.Id != me.Id && (me.R.Contains(Middle(i.R)) || i.R.Contains(Middle(me.R))) && (Middle(i.R).X - Middle(me.R).X) * way > 1).Select(i => i.Id).FirstOrDefault();
        to ??= WayBack(me.Id, key, id => items.Any(i => i.Id == id)) ?? Neighbour(items.Select(i => (i.Id, Corners(i.R))).ToList(), me.Id, key);
        if (to == null && !sideways)
        {
            var c = me.R;
            var on = items.Select(i => (i.Id, Along: Math.Max(0, key == Key.Up ? c.Top - i.R.Bottom : i.R.Top - c.Bottom), Past: (Middle(i.R).Y - Middle(c).Y) * way, Off: Math.Max(c.Left - i.R.Right, i.R.Left - c.Right))).Where(i => i.Id != me.Id && i.Past > 1).ToList();
            if (on.Count > 0) { float near = on.Min(i => i.Along) + 10 * _s; to = on.Where(i => i.Along <= near).MinBy(i => i.Off).Id; }
        }
        if (to != null) _lastMove = (me.Id, to, key);
        return to;
        static (float X, float Y)[] Corners(RectangleF r) => [(r.Left, r.Top), (r.Right, r.Top), (r.Right, r.Bottom), (r.Left, r.Bottom)];
    }
}
