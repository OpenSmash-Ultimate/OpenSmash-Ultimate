// Settings > Controls: everything about one controller, there as soon as Controls is. The controller in the middle shows what
// is pressed as the game would take it; around it, the button for each of the console's buttons (press one, then the pad's
// button for it) and each stick's dead zone, range and calibration; under it, what is about all controllers. What it changes: RemapState (RemapArtwork.cs) and
// StickState (StickArtwork.cs), both reading the one pad opened here while the page is shown.
using System.Drawing;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

// The pads, opened once for all who read them (this page's two states, the menu: PadMenu.cs) and closed when the last is done.
internal sealed class SharedPads(IPadSource pads) : IPadSource
{
    int left = 1;
    public SharedPads Share() { left++; return this; }
    public string Problem => pads.Problem;
    public bool Opening => pads is PadThread { Opening: true };
    public IReadOnlyList<PadDevice> Pads() => pads.Pads();
    public ISet<string> Pressed(uint id) => pads.Pressed(id);
    public (int X, int Y) Stick(uint id, bool right) => pads.Stick(id, right);
    public void Dispose() { if (--left == 0) pads.Dispose(); }
}

// controllers.ini as it is now, read again only when it has changed. The page asks for it about 1,200 times a frame, so while a
// frame is painted the file is looked at once; what writes it, between frames, always looks.
internal sealed class PadFile(string path)
{
    static int frame; static bool painting; int seen = -1;
    internal static int Looked;   // (tests/desktop/PaceChecks.cs)
    public static void InOneFrame(Action paint) { frame++; painting = true; try { paint(); } finally { painting = false; } }

    (DateTime At, long Size) read; string text = ""; bool unread;
    public string Text()
    {
        if (painting && seen == frame) return text;
        seen = frame; Looked++;
        try
        {
            var file = new FileInfo(path);
            unread = false;
            if (!file.Exists) { read = default; return text = ""; }
            var now = (file.LastWriteTimeUtc, file.Length);
            if (now != read) { text = File.ReadAllText(path); read = now; }
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unread = true; return text; }   // (another program holds it: as it was)
    }
    // Written whole beside it, then put in its place. Not while it can't be read: what else is in it would be lost.
    public void Write(string now)
    {
        if (unread) throw new IOException(UiLocale.Text("Another program is using this file."));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string half = path + ".tmp"; File.WriteAllText(half, now, new System.Text.UTF8Encoding(false)); File.Move(half, path, true); read = default;
    }
}

// What each of the console's buttons is on a pad, as the game works it out (runtime/hle_pad.c dev_configure).
internal sealed class PadLayout
{
    public readonly bool GameCube;   // (it plays as a GameCube controller: L and R are its triggers, Z the console's ZR)
    readonly bool gameCubePad; readonly string type;
    readonly Dictionary<string, (string[] Controls, string From, bool Own)> buttons = [];

    public PadLayout(string ini, PadDevice pad)
    {
        type = pad.Type.ToLowerInvariant();
        gameCubePad = type == "gamecube" || pad.Name.Contains("gamecube", StringComparison.OrdinalIgnoreCase);
        var layers = PadProfile.Layers(ini, pad.Guid, pad.Name, pad.Type);
        string Last(string key) => layers.Select(l => l.Keys.GetValueOrDefault(key)).LastOrDefault(v => v != null)?.ToLowerInvariant() ?? "";
        GameCube = Last("style") is var style && (style == "gamecube" || style != "pro" && gameCubePad);
        bool letters = gameCubePad || Last("layout") == "labels" && type.StartsWith("xbox");
        foreach (string b in PadProfile.Buttons)
        {
            string value = PadProfile.Positional[b], from = "";
            if (letters) value = (b, gameCubePad) switch { ("A", _) => "south", ("X", true) or ("B", false) => "east", ("B", true) or ("X", false) => "west", ("Y", _) => "north", _ => value };
            if (GameCube) value = b switch { "L" => "lefttrigger", "R" => "righttrigger", "ZR" => gameCubePad ? "rightshoulder" : "rightshoulder, leftshoulder", "ZL" => "none", _ => value };
            foreach (var (section, keys) in layers) if (keys.TryGetValue(b, out var v)) (value, from) = (v, section);
            buttons[b] = (value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), from, from.Equals(PadProfile.SectionFor(pad.Guid), StringComparison.OrdinalIgnoreCase));
        }
    }

    public PadKind Kind => GameCube ? PadKind.Cube : type.StartsWith("xbox") ? PadKind.Xbox : type == "ps5" ? PadKind.Sony : type.StartsWith("ps") ? PadKind.SonyBlack : PadKind.Pro;
    public bool Itself => !GameCube && (Kind != PadKind.Pro || type == "switchpro");   // (the drawing is of this very controller)
    public bool Has(string button, string control) => buttons[button].Controls.Contains(control);
    public bool Changed(string button) => buttons[button].Own;
    public string From(string button) => buttons[button].From;
    public bool Pressed(string button, ISet<string> held) => buttons[button].Controls.Any(held.Contains);
    public string Shown(string button) => buttons[button].Controls is [var only] && only.StartsWith("dp") ? only : string.Join(" / ", buttons[button].Controls.Select(Name));   // ("dpup" alone: drawn, not written)

    /// <summary>one of the four buttons under the thumb of a controller of no known make, that have no letters to go by: it is drawn, as in the help bar. "": any other</summary>
    public string Face(string button) => buttons[button].Controls is [("south" or "east" or "west" or "north") and var only] && PrintedOn(type, gameCubePad, only) == null ? only : "";

    // A control by what is printed on this kind of pad.
    public string Name(string control) => PrintedOn(type, gameCubePad, control) ?? UiLocale.Text(PadProfile.SourceLabel(control));
    internal static string? PrintedOn(PadDevice pad, string control) => PrintedOn(pad.Type.ToLowerInvariant(), pad.Type.Equals("gamecube", StringComparison.OrdinalIgnoreCase) || pad.Name.Contains("gamecube", StringComparison.OrdinalIgnoreCase), control);
    static string? PrintedOn(string type, bool gameCubePad, string control)
    {
        string? n = null;
        if (gameCubePad) n = control switch { "south" => "A", "east" => "X", "west" => "B", "north" => "Y", "lefttrigger" => "L", "righttrigger" => "R", "rightshoulder" => "Z", "start" => "Start", _ => null };
        else if (type.StartsWith("xbox")) n = control switch { "south" => "A", "east" => "B", "west" => "X", "north" => "Y", "leftshoulder" => "LB", "rightshoulder" => "RB", "lefttrigger" => "LT", "righttrigger" => "RT", "back" => "View", "start" => "Menu", "leftstick" => "LS", "rightstick" => "RS", _ => null };
        else if (type.StartsWith("ps")) n = control switch { "south" => "\u00d7", "east" => "\u25cb", "west" => "\u25a1", "north" => "\u25b3", "leftshoulder" => "L1", "rightshoulder" => "R1", "lefttrigger" => "L2", "righttrigger" => "R2", "back" => type == "ps5" ? "Create" : "Share", "start" => "Options", _ => null };
        else if (type.StartsWith("switch") || type.StartsWith("joycon")) n = control switch { "south" => "B", "east" => "A", "west" => "Y", "north" => "X", "leftshoulder" => "L", "rightshoulder" => "R", "lefttrigger" => "ZL", "righttrigger" => "ZR", "back" => "-", "start" => "+", _ => null };
        return n ?? control switch { "leftstick" => "L3", "rightstick" => "R3", _ => null };
    }
}

public sealed partial class ClassicSurface
{
    RemapState? _remap; StickState? _sticks;
    DispatcherTimer? _remapTimer;
    bool _padsOpen;            // (the list of controllers)
    string _padSays = "";      // (the last thing either of the two had to say)
    (string Ini, PadDevice Pad, string Language, PadLayout Layout)? _padLayout;
    internal Func<IPadSource>? PadSourceFactory { get; set; }   // (tests: simulated pads; null: the game's SDL)
    internal RemapState? Remap => _remap;
    internal StickState? Sticks => _sticks;

    // Controls is open, beside its category or (OPENSMASH_SETTINGS=tiles) by itself. The pads are read while it is.
    internal bool OnPadPage => _view == "settings" && !IsInstaller && _settingsOpen && PadTab(_settingsTab);
    bool PadTab(int tab) => tab >= 0 && tab < _settingsTabs.Length && _settingsTabs[tab].Name == "Controls";
    bool PadsBusy => OnPadPage && (_padsOpen || _editRow != null || _remap?.Capturing != null || _keyMap?.Capturing != null || _sticks?.Measuring == true);
    bool PadsFree => !GameRunning && !StartingGame && !RoomGameRunning;   // (a running game has them: PadMenu.cs)
    bool _padsWereFree, _padsTried;   // (_padsTried: opened with the mouse or the keyboard, the controller only shows what it does and moves nothing: every button can be tried)
    void FollowPadPage()
    {
        if (_warming || Project == null) return;
        bool on = OnPadPage;
        if (_remap != null && (!on || _padsWereFree != PadsFree)) LeaveRemap();
        if (on && _remap == null) EnterRemap();
    }
    // What other pages open: Controls, with the controller itself chosen.
    void OpenPads()
    {
        _settingsTab = Math.Max(0, Array.FindIndex(_settingsTabs, t => t.Name == "Controls")); _settingsOpen = true; _sideColumn = false; _settingsScroll = 0; _sel = SectionStart(_settingsTab);
    }
    sealed class PadsInGame : IPadSource
    {
        public string Problem => "Close the game before changing its settings.";
        public IReadOnlyList<PadDevice> Pads() => []; public ISet<string> Pressed(uint id) => new HashSet<string>(); public (int X, int Y) Stick(uint id, bool right) => default; public void Dispose() { }
    }

    void EnterRemap()
    {
        _padShown = ("", -9); _sticksOpen = _padPinned = false; _editRow = null; _remapFocus = _padSays = _heardButtons = _heardSticks = ""; _padLeft = _padLast; _padsOpen = false; _padLayout = null;
        if (Project == null) return;
        string root = Project.Root, ini = Project.ConfigFile("controllers.ini");
        _padsWereFree = PadsFree; _padsTried = _used != UsedLast.Pad;
        IPadSource Open() => _padsWereFree ? MenuPads(root).Share() : new PadsInGame();
        _remap = new RemapState(ini, Open) { Printed = c => Layout()?.Name(c), Known = b => b is "ZR" or "PLUS" && Layout()?.GameCube == true ? ConsoleName(b, true) : null }; _sticks = new StickState(ini, Open);
        _remap.Start(); _sticks.Start();
        _keyMap = new KeyMap(ini); _keysHeld.Clear();   // (KeyboardArtwork.cs)
        if (_used == UsedLast.Pad && _usedPad != null) { int own = _remap.Pads.ToList().FindIndex(p => p.Id == _usedPad.Id); _remap.Choose(own); _sticks.Choose(own); }   // (opened with a pad: that one)
        // (read once for every frame while the window draws; the timer is for when it does not)
        _remapTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _remapTimer.Tick += (_, _) => PollPads();
        _remapTimer.Start();
    }

    void LeaveRemap()
    {
        if (!_warming && _remap != null && (_remapFocus != "" ? _remapFocus : _padLeft) is { Length: > 0 } focus && !focus.StartsWith("keys:key:") && !focus.StartsWith("remap:pad:")) _padLast = focus;
        _remapTimer?.Stop(); _remapTimer = null;
        _sticks?.Drop();
        _remap?.Stop(); _remap = null; _sticks?.Stop(); _sticks = null;
        _padsOpen = false; _keyMap = null; _keyboardPicked = false;
    }

    long _padsPolled;
    void PollPads()
    {
        if (_remap is not { } r || _sticks is not { } st) return;
        if (FrozenTime == null && System.Diagnostics.Stopwatch.GetElapsedTime(_padsPolled).TotalMilliseconds < 3) return;
        _padsPolled = System.Diagnostics.Stopwatch.GetTimestamp();
        Said(() => { r.Poll(); st.Poll(); });
        if (r.Selected != null && st.Selected != r.Selected) st.Choose(st.Pads.ToList().IndexOf(r.Selected));   // (one unplugged: both on the same next one)
    }
    // Does something with the pad and keeps what came of it for the help line.
    void Said(Action what) { what(); Heard(); }
    string _heardButtons = "", _heardSticks = "";
    void Heard()
    {
        if (_remap?.Status is { } a && a != _heardButtons) _padSays = _heardButtons = a;
        if (_sticks?.Status is { } b && b != _heardSticks) _padSays = _heardSticks = b;
    }

    PadLayout? Layout()
    {
        if (_remap?.Selected is not { } pad) return null;
        string ini = _remap.IniText();
        if (_padLayout is not { } l || l.Ini != ini || l.Pad != pad || l.Language != UiLocale.Language) _padLayout = l = (ini, pad, UiLocale.Language, new PadLayout(ini, pad));
        return l.Layout;
    }

    bool ActivateRemap(string id)
    {
        if (_remap is not { } r || _sticks is not { } st) return false;
        if (RemapFocusable(id)) _sideColumn = false;   // (SettingsColumn.cs)
        if (ActivateKeyboard(id)) return true;
        bool wasOpen = _padsOpen, known = true;
        _padsOpen = false;
        Said(() =>
        {
            if (id == "remap:pads")
            {
                _padsOpen = !wasOpen && !st.Measuring && r.Pads.Count > 0;
                if (_padsOpen && _keys) _remapFocus = "remap:pad:" + (OnKeyboard ? "keyboard" : r.Pads.ToList().IndexOf(r.Selected!));   // (starts on the one that is used)
            }
            else if (id == "remap:pad:keyboard") { r.CancelCapture(); _keyboardPicked = _padPinned = true; _padSays = ""; _remapFocus = _keys ? "remap:pads" : ""; }
            else if (id.StartsWith("remap:pad:") && int.TryParse(id[10..], out int pad)) { r.Choose(pad); st.Choose(pad); _keyboardPicked = false; _padPinned = true; _keyMap?.Cancel(); _padSays = ""; _remapFocus = _keys ? "remap:pads" : ""; }
            else if (id.StartsWith("remap:set:")) { st.Cancel(); r.BeginCapture(id[10..], byPad: _padKey); }
            else if (id.StartsWith("remap:clear:")) { r.Write(id[12..], null); _remapFocus = _keys ? "remap:set:" + id[12..] : ""; }
            else if (id == "remap:reset") AskReset();
            else if (id is "sticks:calibrate:0" or "sticks:calibrate:1") { r.CancelCapture(); st.Calibrate(id[^1] - '0'); _padSays = ""; }
            else if (id == "sticks:open") { r.CancelCapture(); _padSays = ""; _sticksOpen = true; _remapFocus = _keys ? "sticks:dz:0" : ""; }   // (on the dead zone: what the card is mostly opened for)
            else if (id == "sticks:done") CloseSticks();
            else known = StickSliderOf(id) != null;   // (a press sets a slider: DragStickSlider)
        });
        return known;
    }

    // Arrows move between the page's parts by position (none is focused until the first arrow), Enter presses one, Left and
    // Right move a slider. Esc closes the list, then stops waiting for a button or a calibration, then goes back.
    string _remapFocus = "";
    internal string RemapFocus => _remapFocus;
    static bool RemapFocusable(string id) => !id.Contains(":clear:") && (id.StartsWith("remap:") || id.StartsWith("sticks:") || id == "settings:pads" || id.StartsWith("keys:") && !id.StartsWith("keys:key:") && id != "keys:less");   // (the small Default on a changed one is the mouse's: here a button of the controller or Delete does it)

    // What the arrows are on goes back to its default: Delete, or the pad's upper button (PadMenu.cs).
    bool CanReset => OnPadPage && !InColumn && !HasPrompt && !PadsBusy && _keys && (_remapFocus.StartsWith("remap:set:") || _remapFocus.StartsWith("keys:set:") || StickSliderOf(_remapFocus) != null) && (OnKeyboard || _remap?.Ready == true);
    void ResetFocused()
    {
        if (!CanReset) return;
        string b = _remapFocus[(_remapFocus.LastIndexOf(':') + 1)..];
        if (StickSliderOf(_remapFocus) is { } sl) { if (_sticks!.IsDefault(sl.Dz, sl.Stick)) Refuse(Key.Right); else { Said(() => _sticks.Default(sl.Dz, sl.Stick)); Sound(MenuSound.Reset); } }
        else if (OnKeyboard ? !_keyMap!.Changed(b) : Layout()?.Changed(b) != true) Refuse(Key.Right);   // (it is there already: the nudge)
        else Activate(_remapFocus.Replace(":set:", ":clear:"));
    }
    // All of this controller, or of the keyboard: asked first.
    void AskReset()
    {
        if (OnKeyboard) Confirm("Reset the keyboard?", "Every key goes back to default.", () => { Said(_keyMap!.Reset); InvalidateVisual(); }, "Reset");
        else if (_remap?.Ready == true) Confirm("Reset this controller?", "Every button and stick setting of this controller goes back to default.", () => { Said(() => { _sticks?.Reset(); _remap?.ResetPad(); }); InvalidateVisual(); }, "Reset");
    }

    // The sticks are one part of the page until they are opened, and a slider there moves only once it was pressed.
    bool _sticksOpen;
    void CloseSticks() { _sticks?.Cancel(); _sticksOpen = false; _editRow = null; _padSays = ""; _remapFocus = _keys ? "sticks:open" : ""; }

    bool HandleRemapKey(Key key)
    {
        if (key == Key.Delete && CanReset) { ResetFocused(); return true; }
        if (InColumn && !PadsBusy) { if (OnKeyboard && !_padKey) _keysHeld.Add(KeyCode(key)); return false; }   // (the arrows are on the categories: SettingsColumn.cs)
        if (HandlePadEdit(key) is bool held) return held;   // (SettingsEdit.cs)
        if (OnKeyboard && KeyboardKey(key)) return true;   // (KeyboardArtwork.cs)
        if (key is Key.PageUp or Key.PageDown) return _padKey && SettingsSide || PadsBusy;   // (the shoulders are tried out here: they do not change the page)
        if (key == Key.Escape)
        {
            bool stopped = false;
            if (_padsOpen) { _padsOpen = false; _remapFocus = _keys ? "remap:pads" : ""; return true; }
            Said(() => stopped = _remap?.CancelCapture() == true || _sticks?.Cancel() == true);
            if (!stopped) { if (_sticksOpen) CloseSticks(); else if (!BackToPlay()) LeavePads(); }
            return true;
        }
        var items = PadItems();
        int at = items.FindIndex(h => h.Id == _remapFocus);
        if (key == Key.Enter)
        {
            if (_keys && at >= 0 && !StartPadEdit()) Activate(_remapFocus);
            return true;
        }
        if (key is not (Key.Up or Key.Down or Key.Left or Key.Right)) return false;
        bool shown = _keys;
        _keys = true; _hover = "";
        if (items.Count == 0) return true;
        if (at < 0 || !shown) { _remapFocus = items[Math.Max(at, 0)].Id; _padReveal = true; return true; }
        // (between the four of the D-pad as on the cross itself; every other step is the nearest item, PadMenu.cs)
        // (the keyboard page has three such crosses, two with the stick's click in the middle)
        string on = _remapFocus, arm = new[] { "UP", "DOWN", "LEFT", "RIGHT" }.FirstOrDefault(a => on.EndsWith(":" + a) || on.EndsWith("_" + a)) ?? "", stem = on[..^arm.Length];
        bool hub = stem.EndsWith("STICK_"), letter = on.Length == 11 && on.StartsWith("remap:set:") && on[^1] is 'X' or 'Y' or 'A' or 'B' && Layout()?.GameCube != true;   // (the four letters stand as a cross too)
        if (letter) (arm, stem) = (on[^1] switch { 'X' => "UP", 'Y' => "LEFT", 'A' => "RIGHT", _ => "DOWN" }, "remap:set:");
        string? to = (arm, key) switch
        {
            ("UP" or "DOWN", Key.Left) => stem + "LEFT",
            ("UP" or "DOWN", Key.Right) => stem + "RIGHT",
            ("UP", Key.Down) or ("DOWN", Key.Up) when hub => stem[..^1],
            ("UP" or "LEFT" or "RIGHT", Key.Down) => stem + "DOWN",
            ("DOWN" or "LEFT" or "RIGHT", Key.Up) => stem + "UP",
            _ => null
        };
        if (letter && to != null) to = "remap:set:" + to[10..] switch { "UP" => "X", "LEFT" => "Y", "RIGHT" => "A", _ => "B" };
        if ((to == null || !items.Exists(h => h.Id == to)) && key is Key.Left or Key.Right && at >= 0 && !_padsOpen && !_sticksOpen && !OnKeyboard)
        {   // (left and right stay at their height, across the drawing: ZL to ZR, the D-pad to the sticks to the buttons)
            var from = items[at].R; to = items.Where(h => h.Id != "remap:pads" && h.R.Top < from.Bottom && h.R.Bottom > from.Top && (key == Key.Left ? h.R.Right <= from.Left + 1 : h.R.Left >= from.Right - 1))
                .OrderBy(h => key == Key.Left ? from.Left - h.R.Right : h.R.Left - from.Right).ThenBy(h => Math.Abs(h.R.Top + h.R.Height / 2 - from.Top - from.Height / 2)).FirstOrDefault().Id;
        }
        if (to == null || !items.Exists(h => h.Id == to))
        {   // (up and down keep to what is right over or under it: the columns stand close together)
            var from = items[at]; var column = key is Key.Up or Key.Down ? items.Where(h => h.Id == from.Id || h.R.Left < from.R.Right && h.R.Right > from.R.Left).ToList() : items;
            var clear = key is Key.Up or Key.Down ? items.Where(h => h.Id == from.Id || (key == Key.Up ? h.R.Bottom <= from.R.Top + 4 : h.R.Top >= from.R.Bottom - 4)).ToList() : items;   // (else anything wholly over or under it)
            to = NextItem(column, column.FindIndex(h => h.Id == from.Id), key) ?? NextItem(clear, clear.FindIndex(h => h.Id == from.Id), key);
        }
        // (the list of controllers stands above everything beside it: from there to the nearest of the column at that side)
        if (to == null && _remapFocus == "remap:pads" && !_padsOpen && key is Key.Left or Key.Right)
        {
            var from = items[at].R; to = items.Where(h => key == Key.Left ? h.R.Right <= from.Left : h.R.Left >= from.Right).OrderBy(h => h.R.Top).ThenBy(h => key == Key.Left ? from.Left - h.R.Right : h.R.Left - from.Right).FirstOrDefault().Id;
        }
        if (to == null && _padsOpen && GoesRound && key is Key.Up or Key.Down)
        {   // (the open list goes round at its ends: PadMenu.cs)
            var lines = items.Where(h => h.Id.StartsWith("remap:pad:")).OrderBy(h => h.R.Top).ToList(); to = lines.Count < 2 ? null : (key == Key.Down ? lines[0] : lines[^1]).Id;
        }
        if (to != null) { _remapFocus = to; _padSays = ""; _padReveal = true; } else if (key == Key.Left && SettingsSide && !_padsOpen) LeavePads(); else Bump(key);   // (Feel.cs)
        return true;
    }

    // A button of the controller that moves nothing in the menus (a shoulder, a trigger, a stick's click, the small left one, the
    // left of the four) brings the frame to the box it presses. Another controller's button shows that one, unless one was picked from the list.
    bool _padPinned;
    internal bool PadGoesTo(PadDevice pad, string control)
    {
        if (!OnPadPage || InColumn || HasPrompt || PadsBusy || OnKeyboard || _remap is not { Ready: true } r) return false;
        if (pad != r.Selected)
        {
            int other = r.Pads.ToList().IndexOf(pad); if (_padPinned || other < 0) return false;
            r.Choose(other); _sticks?.Choose(other); _padSays = ""; (_used, _usedPad, _keys, _hover) = (UsedLast.Pad, pad, true, ""); InvalidateVisual(); return true;   // (that press only shows it)
        }
        if (control.StartsWith("dp") || PadMeaning(pad, control) is var does && (does is Key.Enter or Key.Escape or Key.Space or Key.F10 || does is Key.Home or Key.End && PadJumps) || Layout() is not { } layout) return false;   // (as tiles, the triggers go from category to category)
        string? to = control is "leftstick" or "rightstick" && !_sticksOpen ? "sticks:open" : PadProfile.Buttons.Where(b => layout.Has(b, control)).Select(b => "remap:set:" + b).FirstOrDefault(id => PadItems().Exists(i => i.Id == id));
        if (to == null || !PadItems().Exists(i => i.Id == to)) return false;
        (_used, _usedPad, _keys, _hover) = (UsedLast.Pad, pad, true, ""); _inputAt = Now;   // (heard as a move, like the arrows)
        if (_remapFocus != to) { _remapFocus = to; _padSays = ""; _padReveal = true; }
        InvalidateVisual(); return true;
    }

    void StopWaiting() { _padsOpen = _sticksOpen = false; _editRow = null; _remap?.CancelCapture(); _keyMap?.Cancel(); _sticks?.Cancel(); }
    void LeavePads() { string was = _remapFocus; _remapFocus = ""; CloseSettingsPage(); _padLeft = was; }   // (to the categories: SettingsMenu.cs; Right comes back to where it was)
    string _padLeft = "", _padLast = "";   // (_padLast: the same after Controls was left, until the launcher closes)
    string FirstPadItem() { var items = PadItems(); if (_padLeft != "" && items.Exists(i => i.Id == _padLeft)) return _padLeft; return items.FirstOrDefault(i => i.Id.StartsWith("remap:set:")).Id ?? (items.Exists(i => i.Id == "remap:pads") ? "remap:pads" : items.FirstOrDefault().Id ?? ""); }   // (the first box at the left: the list of controllers is one step up)
    // What the arrows can stand on, also where it is scrolled out of sight.
    // With a controller the buttons under the page are no stops: Start resets all, back closes the sticks, and the file is the mouse's.
    List<(string Id, RectangleF R)> PadItems() => _padParts.Where(h => RemapFocusable(h.Id) && (!_padsOpen || h.Id.StartsWith("remap:pad")) && !(_used == UsedLast.Pad && h.Id is "remap:reset" or "keys:reset" or "settings:pads" or "sticks:done")).ToList();
    readonly List<(string Id, RectangleF R)> _padParts = []; bool _padReveal;

    // ---- the page ----
    const float PadWide = 700;   // (with less than this the controller stands over the two columns, not between them, and the page scrolls)

    // The page in the room beside the categories, from `at` on and `room` wide.
    void PaintPadPage(Graphics g, int W, int H, float at, float room)
    {
        float s = _s, top = SettingsSide ? SideTop(W) : 148 * s, bottom = H - (StatusH + 16) * s; int from = _hits.Count;
        _soundAt = _remapFocus;   // (MenuSounds.cs)
        if (_sticksOpen && _remap?.Selected == null) (_sticksOpen, _editRow) = (false, null);   // (unplugged)
        if (_editRow != null && StickSliderOf(_editRow) != null && _sticks?.Selected?.Id != _editPad) _editRow = null;   // (and another one is shown: SettingsEdit.cs)
        bool scrolls = room < PadWide * s; float scrolled = scrolls ? MathF.Round(Glide("scroll:pads", _settingsScroll, 24, _pressed == "setscroll")) : 0;
        var whole = g.Save(); g.SetClip(new RectangleF(0, HeaderH * s, W, H - HeaderH * s));
        var st = PushIn(g, 0);
        float end = PaintPads(g, W, at / s, room / s, top / s - scrolled / s, bottom / s);
        PopFade(g, st); g.Restore(whole);
        _padParts.Clear(); _padParts.AddRange(_hits.Skip(from));
        (_settingsViewTop, _settingsViewH) = (top, bottom - top); _settingsMaxScroll = scrolls ? Math.Max(0, end * s + scrolled - bottom) : 0; _settingsScroll = Math.Clamp(_settingsScroll, 0, _settingsMaxScroll);
        if (!scrolls) return;
        // (what is out of sight is not pressed; what the arrows went to is brought into sight)
        for (int i = _hits.Count - 1; i >= from; i--)
        {
            var r = _hits[i].R; float t = Math.Max(r.Top, HeaderH * s + 60 * s), b = Math.Min(r.Bottom, bottom + 12 * s);
            if (b - t < 4 * s) _hits.RemoveAt(i); else _hits[i] = (_hits[i].Id, new(r.X, t, r.Width, b - t));
        }
        if (_padReveal && _padParts.FirstOrDefault(p => p.Id == _remapFocus) is { Id: not null } on)
        {
            float t = on.R.Top + scrolled - 60 * s, b = on.R.Bottom + scrolled + 40 * s;
            if (t - _settingsScroll < top) _settingsScroll = Math.Clamp(t - top, 0, _settingsMaxScroll); else if (b - _settingsScroll > bottom) _settingsScroll = Math.Clamp(b - bottom, 0, _settingsMaxScroll);
        }
        _padReveal = false;
    }

    // Another controller than the one shown before slides up to where that was: units under its place.
    (string What, double At) _padShown = ("", -9);
    float ComesUp(string what)
    {
        if (_warming) return 0;   // (SettingsMotion.cs)
        if (what != _padShown.What) _padShown = (what, _padShown.What == "" ? -9 : Now);   // (the first one comes with the page)
        float left = 1 - Clamp01((float)((Now - _padShown.At) / .22)); return 12 * left * left * left;
    }

    // Everything in units; returns where it ends.
    float PaintPads(Graphics g, int W, float left, float wide, float top, float bottom)
    {
        Heard();
        float s = _s; bool roomy = wide >= PadWide;
        var r = _remap; var st = _sticks; var sel = r?.Selected; var pads = r?.Pads ?? []; var layout = Layout();
        bool ready = r?.Ready == true, measuring = st?.Measuring == true, keys = OnKeyboard || r == null;
        bool At(string id) => _hover == id || _hover == "" && _keys && !InColumn && _remapFocus == id;
        var held = r?.Held ?? new HashSet<string>();
        bool Down(string b) => layout?.Pressed(b, held) == true;
        bool cube = layout?.GameCube ?? false;
        var kind = layout?.Kind ?? PadKind.Pro;
        // (a drawing of the controller in their hands lights up where it is pressed; any other shows what the console gets)
        bool Lights(string b) => layout?.Itself == true ? held.Contains(PadProfile.Positional[b]) : Down(b);
        string focus = r?.Capturing ?? "";   // (the button the page is about: waited for, pointed at, or reached by the keys)
        foreach (string b in PadProfile.Buttons) if (focus == "" && (At("remap:set:" + b) || At("remap:clear:" + b))) focus = b;

        // three columns: what is at the controller's left, the controller, what is at its right
        float between = roomy ? 18 : 14, side = roomy ? Math.Clamp(wide * .262f, 200, 270) : (wide - between) / 2, right = left + wide - side;
        float midX = roomy ? left + side + between : left, midW = roomy ? wide - 2 * (side + between) : wide;
        float stripH = 40, pickH = 38; bool twoLines = !roomy;

        // which controller
        if (sel == null && !keys) OptPill(g, "No controller connected", midX * s, top * s, midW * s, pickH * s, false, false);
        else
        {
            bool many = pads.Count > 0 && !measuring && !_sticksOpen; var pickAt = g.Save(); Sink(g, "remap:pads", midX * s, top * s, midW * s, pickH * s);
            if (many && (_padsOpen || At("remap:pads"))) CellFrame(g, midX * s, top * s, midW * s, pickH * s);
            OptPill(g, keys ? "Keyboard" : PadNames.Of(sel!, pads), midX * s, top * s, midW * s, pickH * s, true, true, arrow: many, Hov("remap:pads", many && _hover == "remap:pads")); g.Restore(pickAt);
            if (many) AddHit("remap:pads", midX * s, top * s, midW * s, pickH * s);
        }

        var later = new List<Action>(); float end = bottom, strip = bottom - stripH;
        if (keys)
        {
            if (!roomy) strip = top + pickH + 14 + 2 * 132 + 10 + 16 + wide / 18.35f * 5 + 28 + 14;
            PaintKeyboardPage(g, left, wide, top + pickH + 14, strip - 14);
            if (_keyMap?.Capturing != null) _help = UiLocaleText(_keyMap.Status);
            else if (_help == "" && _keyMap != null) _help = OpenSmash.Launcher.UiLocale.Message(_keyMap.Status != "" ? _keyMap.Status : r?.Status is { Length: > 0 } wrong && wrong != StickState.NoPads ? wrong : _keyMap.Player == "0" ? "Choose a player to play with the keyboard." : "Changes apply the next time the game starts.");
            Strip(); PadList(); return end;
        }

        // the console's buttons: a name beside what presses it, the one under the frame last
        RectangleF chosen = default; var boxes = new List<Action>();   // (the boxes after their cards: the line to the drawing runs between the two)
        void Cell(string b, string label, float x, float y, float w, float h, bool beside)
        {
            void Paint() => PadCell(g, b, label, x * s, y * s, w * s, h * s, beside, layout, ready && !measuring, focus == b, Down(b));
            if (focus == b) { later.Add(Paint); chosen = new(x * s, y * s, w * s, h * s); } else boxes.Add(Paint);
        }
        const float title = 28, inset = 13;
        bool Asked(string b) => focus != "" && (layout?.Itself == true ? layout.Has(focus, PadProfile.Positional[b]) : focus == b);
        if (_sticksOpen && ready) { Sticks(); foreach (var paint in boxes.Concat(later)) paint(); Say(); return end; }

        // at each side what is on it there: the shoulders with the small button, and the four under the thumb; between them the controller, both sticks under it
        string[] lefts = cube ? ["L", "PLUS"] : ["ZL", "L", "MINUS"], rights = cube ? ["R", "ZR"] : ["ZR", "R", "PLUS"];
        float space = 16, rowH = roomy ? 46 : 40, rowGp = 10, topH = title + 24 + 3 * rowH + 2 * rowGp, stickH = title + 84, colTop = top, padTop = top + pickH + 14, padW = midW, foursH = bottom - top - topH - space, stickY = strip - 14 - stickH;
        if (roomy)
        {
            float room = stickY - 14 - padTop; padW = Math.Min(padW, room / PadTall(kind)); padTop += (room - padW * PadTall(kind)) * .5f;
        }
        else { padW = Math.Min(padW, 340); colTop = padTop + padW * PadTall(kind) + 18; foursH = 192; stickY = colTop + topH + space + foursH + space; strip = stickY + stickH + space; }
        float padX = (midX + (midW - padW) / 2) * s, padY = (padTop + ComesUp($"{sel?.Id} {sel?.Name} {kind}")) * s;
        PaintController(g, padX, padY, padW * s, kind, Asked, r?.Capturing != null, Lights, b => layout?.Name(PadProfile.Positional[b]) ?? "", st?.Left ?? default, st?.Right ?? default);
        void Shoulders(float x, string[] of)
        {
            PadGroup(g, "Shoulders", x * s, colTop * s, side * s, topH * s, title * s, false);
            float y = colTop + title + (topH - title - of.Length * rowH - (of.Length - 1) * rowGp) / 2;
            foreach (string b in of) { Cell(b, ConsoleName(b, cube), x + inset, y, side - 2 * inset, rowH, true); y += rowH + rowGp; }
        }
        // (four buttons where they are on it, each with its sign and what presses it)
        void Cross(string head, float x, params (string Button, string Label, int Col, int Row)[] four)
        {
            float y = colTop + topH + space; PadGroup(g, head, x * s, y * s, side * s, foursH * s, title * s, false);
            float gp = 12, ch = Math.Min(50, (foursH - title - 24 - 2 * gp) / 3), cw = Math.Min(116, (side - 2 * inset - gp) / 2), cx = x + (side - 2 * cw - gp) / 2, cy = y + title + (foursH - title - 3 * ch - 2 * gp) / 2;
            foreach (var (b, label, col, row) in four) Cell(b, label, cx + col * (cw + gp) / 2, cy + row * (ch + gp), cw, ch, true);
        }
        Shoulders(left, lefts); Shoulders(right, rights);
        Cross("D-pad", left, ("UP", "dpup", 1, 0), ("LEFT", "dpleft", 0, 1), ("RIGHT", "dpright", 2, 1), ("DOWN", "dpdown", 1, 2));
        Cross("Buttons", right, cube ? [("Y", "Y", 1, 0), ("A", "A", 0, 1), ("X", "X", 2, 1), ("B", "B", 1, 2)] : [("X", "X", 1, 0), ("Y", "Y", 0, 1), ("A", "A", 2, 1), ("B", "B", 1, 2)]);
        // (a line from the box in question to its button on the drawing, behind the boxes it passes)
        if (roomy && focus != "" && chosen.Width > 0 && PadProfile.Buttons.FirstOrDefault(Asked) is { } shown && PadSpot(kind, shown) is var (px, py, pr))
        {
            // (out of its card at the box's height, along the gap beside the drawing where a card lies in the way, then straight to the button)
            float u = padW * s / 600, bx = padX + px * u, by = padY + (PadAbove(kind) + py) * u; bool atLeft = chosen.X + chosen.Width / 2 < bx;
            float ax = atLeft ? chosen.Right + 7 * s : chosen.Left - 7 * s, ay = chosen.Y + chosen.Height / 2, gx = (atLeft ? left + side + between / 2 : right - between / 2) * s, low = (top + pickH + 12) * s, high = (stickY - 12) * s;
            // (it leaves the gap at the box's height, or where that keeps it clear of the other buttons)
            float Clear(float from)
            {
                float least = 99 * u;
                foreach (string other in PadProfile.Buttons) if (other != shown && PadSpot(kind, other) is var (ox, oy, or))
                {
                    float qx = padX + ox * u, qy = padY + (PadAbove(kind) + oy) * u, vx = bx - gx, vy = by - from, t = Math.Clamp(((qx - gx) * vx + (qy - from) * vy) / (vx * vx + vy * vy), 0, 1), ex = gx + t * vx - qx, ey = from + t * vy - qy;
                    least = Math.Min(least, MathF.Sqrt(ex * ex + ey * ey) - or * u);
                }
                return least;
            }
            float gy = new[] { ay, by, by + 80 * u, by - 80 * u, by + 160 * u, by - 160 * u }.Select(v => Math.Clamp(v, low, high)).OrderByDescending(v => Math.Min(Clear(v), 6 * u)).First();
            float dx = bx - gx, dy = by - gy, far = MathF.Sqrt(dx * dx + dy * dy), stop = (pr + 9) * u;
            if (far > stop + 4 * s)
            {
                (float X, float Y)[] at = [(ax, ay), (gx, ay), (gx, gy), (bx - dx / far * stop, by - dy / far * stop)];
                foreach (var (thick, c) in new[] { (7f, Color.Black), (3.4f, Color.FromArgb(255, 255, 222, 66)) })
                {
                    using (var pen = new Pen(A(c), thick * s)) for (int i = 0; i + 1 < at.Length; i++) g.DrawLine(pen, at[i].X, at[i].Y, at[i + 1].X, at[i + 1].Y);
                    using (var b = new SolidBrush(A(c))) for (int i = 0; i < at.Length; i++) { float dot = (thick * .5f + (i == at.Length - 1 ? 2.2f : 0)) * s; g.FillEllipse(b, at[i].X - dot, at[i].Y - dot, 2 * dot, 2 * dot); }
                }
            }
        }
        foreach (var paint in boxes) paint();
        SticksCard(midX, stickY, midW, stickH);
        Strip();
        foreach (var paint in later) paint();

        Say();
        PadList();
        return end;

        // the help line: what to do now, else what was just done
        void Say()
        {
            string says = r?.Capturing != null ? r.Status : measuring ? StickCalibration.Prompt(st!.Cal.Now) : "";
            if (says != "") _help = UiLocaleText(says);
            else if (_help == "") _help = OpenSmash.Launcher.UiLocale.Message(_padSays != "" ? _padSays : "Changes apply the next time the game starts.");
        }

        // both sticks as they are now, one part of the page: pressed, it opens
        void SticksCard(float x, float y, float w, float h)
        {
            bool on = At("sticks:open"); var lean = g.Save(); Sink(g, "sticks:open", x * s, y * s, w * s, h * s); if (on) { Lean(g); CellFrame(g, x * s, y * s, w * s, h * s); }
            PadGroup(g, "Sticks", x * s, y * s, w * s, h * s, title * s, false);
            for (int k = 0; k < 2; k++)
            {
                float rad = (h - title - 24) / 2, cx = x + k * w / 2 + inset + rad + 4, cy = y + title + (h - title) / 2, tx = cx + rad + 14, tw = x + (k + 1) * w / 2 - 8 - tx; string b = k == 0 ? "LSTICK" : "RSTICK", press = cube ? "" : layout?.Shown(b) ?? "";
                StickRing(g, k, cx * s, cy * s, rad * s, layout != null, .8f);
                var (names, px, _) = OptName(k == 0 ? "Left stick" : cube ? "C-stick" : "Right stick", 16 * s, tw * s); float ty = cy - (press == "" ? 0 : 13) - (names.Length - 1) * px / s * .5f;
                for (int i = 0; i < names.Length; i++) PaintWord(g, names[i], tx * s + WordWidth(names[i], px) / 2, ty * s + i * px * 1.06f, px, ready ? OptInk : ArtworkTheme.Mix(OptInk, OptPale, .5f));
                if (press == "") continue;
                float pw = Math.Max(44 * s, WordWidth(press, 15 * s) + 18 * s), ph = 24 * s, py = (ty + 13) * s + (names.Length - 1) * px; bool down = Down(b);
                using (var p = ArtworkTheme.RoundRect(tx * s, py, pw, ph, 6 * s)) using (var br = new SolidBrush(A(down ? Vivid(PageColor()) : OptSlate))) g.FillPath(br, p);
                PaintWord(g, press, tx * s + pw / 2, py + ph / 2, 15 * s, Color.White);
            }
            g.Restore(lean);
            if (ready) AddHit("sticks:open", x * s, y * s, w * s, h * s); else AddCant("sticks:open", WhyCant("sticks:open"), x * s, y * s, w * s, h * s);
            if (on && _help == "") _help = UiLocaleText("Dead zone, range and calibration.");
        }
        // opened: the two beside each other, as large as the page
        void Sticks()
        {
            float half = (wide - between) / 2, under = ComesUp("sticks"), slide = roomy ? 54 : 52, y = top + pickH + 14 + under, room = strip - 14 - y + under, rad = Within((room - title - 36 - 2 * slide) / 2, 40, Math.Min(100, half * .24f)), h = title + 36 + 2 * rad + 2 * slide;
            for (int k = 0; k < 2; k++) PadStick(g, k, k == 0 ? "Left stick" : cube ? "C-stick" : "Right stick", left + k * (half + between), y, half, h, title, inset, rad, slide, layout, ready, Cell);
            float bw = Math.Min(200, wide); bool on = _keys && _hover == "" && !InColumn && _remapFocus == "sticks:done"; strip = Math.Min(strip, y - under + h + 18);
            OptButton(g, "sticks:done", "Done", "check", (left + (wide - bw) / 2) * s, strip * s, bw * s, stripH * s, !measuring, on, "Done"); end = strip + stripH;
        }

        // under it: what is about the whole of this one
        void Strip()
        {
            // (the keyboard: its player and both buttons in one row; a controller: the two buttons, under it)
            float gap = 14, bw, y2 = strip, bx;
            if (keys)
            {
                bw = twoLines ? (wide - gap) / 2 : Math.Min(172, (wide - 2 * gap) * .21f); float rowW = twoLines ? wide : wide - 2 * (bw + gap); bx = twoLines ? left : left + rowW + gap;
                if (twoLines) y2 += stripH + 14;
                KeyboardPlayer(g, left, strip, rowW, stripH);
            }
            else (bw, bx) = roomy ? ((midW - gap) / 2, midX) : ((wide - gap) / 2, left);
            string reset = keys ? "keys:reset" : "remap:reset"; bool Focused(string id) => _keys && _hover == "" && !InColumn && _remapFocus == id;
            OptButton(g, reset, "Reset all", "retry", bx * s, y2 * s, bw * s, stripH * s, keys || ready, Focused(reset), "controllers.ini");
            OptButton(g, "settings:pads", "controllers.ini", "opt:page", (bx + bw + gap) * s, y2 * s, bw * s, stripH * s, Project != null, Focused("settings:pads"), "Reset all");
            if (At("settings:pads") && _help == "") _help = UiLocaleText("Open the file with every controller setting."); if (At(reset) && _help == "" && !keys && _padSays == "") _help = UiLocaleText("Set all of this controller back to default.");
            end = y2 + stripH;
        }

        void PadList()
        {
            if (!_padsOpen || pads.Count == 0) return;   // (the list, over the page, as a Settings row's: DetailsArtwork.cs PaintDropdown)
            // (more controllers than have room, as an adapter and virtual ones can make up: lower rows)
            float ly = top + pickH + 9, itemH = Math.Clamp((bottom - ly - 8) / (pads.Count + 1), 16, 40);
            ListBox(g, midX * s, ly * s, midW * s, ((pads.Count + 1) * itemH + 8) * s);
            for (int i = 0; i <= pads.Count; i++)   // (the keyboard last)
            {
                bool board = i == pads.Count; string id = "remap:pad:" + (board ? "keyboard" : i), called = board ? "Keyboard" : PadNames.Of(pads[i], pads); float iy = (ly + 4 + i * itemH) * s, px = Math.Min(18, itemH * .62f) * s;
                bool hot = At(id); if (hot) using (var b = new SolidBrush(Vivid(PageColor()))) g.FillRectangle(b, (midX + 4) * s, iy, (midW - 8) * s, itemH * s);
                else ListLine(g, midX * s, iy, midW * s, itemH * s, board ? keys : !keys && pads[i] == sel, false);
                px *= Math.Min(1, (midW - 60) * s / WordWidth(called, px));
                PaintWord(g, called, (midX + 18) * s + WordWidth(called, px) / 2, iy + itemH * s / 2, px, hot ? Color.White : OptInk);
                if (board ? keys : !keys && pads[i] == sel) DrawMarkIn(g, "check", (midX + midW - 34) * s, iy + (itemH - Math.Min(18, itemH * .62f)) / 2 * s, Math.Min(18, itemH * .62f) * s, hot ? Color.White : OptInk);   // (the one shown, as in every other list)
                AddHit(id, midX * s, iy, midW * s, itemH * s);
            }
        }
    }

    // A console button's name on the page; as a GameCube controller, by its letters.
    static string ConsoleName(string b, bool cube) => (b, cube) switch { ("PLUS", true) => "Start", ("ZR", true) => "Z", ("PLUS", _) => "+", ("MINUS", _) => "-", _ => b };

    // The yellow frame round a small part.
    void CellFrame(Graphics g, float x, float y, float w, float h)
    {
        float s = _s;
        foreach (var (o, c) in new[] { (7f, Color.Black), (5.5f, Color.FromArgb(255, 255, 222, 66)), (2f, Color.Black) })
            using (var p = ArtworkTheme.RoundRect(x - o * s, y - o * s, w + 2 * o * s, h + 2 * o * s, (5 + o) * s)) using (var b = new SolidBrush(A(c))) g.FillPath(b, p);
    }

    // A group's card: a dark head with its name, pale under it.
    void PadGroup(Graphics g, string title, float x, float y, float w, float h, float head, bool number = true) =>   // (`number`: a figure stands at its right end)
        Still(g, $"padgroup:{title}:{head}:{number}", x, y, w, h, 8 * _s, (d, l, t) =>
        {
            float s = _s;
            OptEdge(d, l, t, w, h);
            using (var b = new SolidBrush(OptPale)) d.FillRectangle(b, l, t, w, h);
            using (var b = new SolidBrush(OptSlate)) d.FillRectangle(b, l, t, w, head);
            Hatch(d, l, t, w, head, .055f, 7);
            float px = 17 * s; px *= Math.Min(1, (w - (number ? 84 : 26) * s) / WordWidth(title, px));
            PaintWord(d, title, l + 14 * s + WordWidth(title, px) / 2, t + head / 2, px, Color.White);
        });

    // One console button: its name, and the control that presses it. Lit while it is pressed.
    void PadCell(Graphics g, string b, string label, float x, float y, float w, float h, bool beside, PadLayout? layout, bool enabled, bool on, bool down) =>
        ControlCell(g, "remap", b, label, layout?.Shown(b) ?? "", x, y, w, h, beside, layout != null, enabled, on, down, _remap?.Capturing == b, layout?.Changed(b) == true, layout?.Face(b) ?? "");
    void ControlCell(Graphics g, string kind, string b, string label, string text, float x, float y, float w, float h, bool beside, bool there, bool enabled, bool on, bool down, bool capturing, bool changed, string face = "")
    {
        // (what is printed on a controller is no word of the launcher's: with the space, "Options" is not looked up and stays as it is on the pad)
        static string AsPrinted(string name) => name is "Start" or "Options" or "Share" ? name + " " : name;
        (label, text) = (AsPrinted(label), AsPrinted(text));
        Says($"{kind}:set:{b}", KeyMap.Called(b), capturing ? UiLocaleText("Press...") : text switch { "dpup" => KeyMap.Called("UP"), "dpdown" => KeyMap.Called("DOWN"), "dpleft" => KeyMap.Called("LEFT"), "dpright" => KeyMap.Called("RIGHT"), "-" => "", _ => text.Trim() });
        bool bare = label == ""; float s = _s, name = beside || bare ? 0 : 23 * s, bx = x, by = y + name, bw = w, bh = h - name;
        string id = $"{kind}:set:{b}", undo = $"{kind}:clear:{b}";
        bool hot = _hover == undo || _hover == "" && _keys && _remapFocus == undo;
        var lean = g.Save(); Sink(g, id, bx, by, bw, bh, .94f); Sink(g, undo, bx, by, bw, bh, .94f); if (on) { if (!capturing) Lean(g); CellFrame(g, bx, by, bw, bh); }
        if (capturing) KeepsMoving();
        float lit = Glide($"cell:{kind}:{b}", down ? 1 : 0, 40), beat = capturing ? _calm ? 1 : .5f + .5f * MathF.Sin((float)(Now % 100) * 6) : 0;
        lit = MathF.Round(lit * 4) / 4; beat = MathF.Round(beat * 6) / 6;
        bool sign = label.StartsWith("dp");   // (an arrow for a name)
        bool round = sign || label is "-" or "+" || label.Length == 1 && b is "A" or "B" or "X" or "Y" && !label.StartsWith("dp");   // (its sign: a round button's or an arm's is a circle, any other's a plate)
        float inner = Math.Min(30 * s, bh - 8 * s), pad = (bh - inner) / 2, plate = !beside ? 0 : round ? inner : Math.Max(inner * 1.2f, Math.Min(w * .5f - pad, WordWidth(label, 15 * s) + 13 * s)), end = beside ? plate + pad : 0;
        bool undoable = changed && !capturing && _used == UsedLast.Mouse, corner = undoable && (w < 84 * s || beside && !text.StartsWith("dp") && WordWidth(text, 17 * s) > w - end - 28 * s);   // (corner: a small box, or one with a long name, has its Default on its corner, not in the room of the name)
        Still(g, $"cell:{label}:{text}:{face}:{beside}:{there}:{on}:{lit}:{capturing}:{beat}:{undoable}:{hot}", x, y, w, h, 8 * s, (d, l, t) =>
        {
            float top = t + name, k = 2 * s;
            Color fill = capturing ? ArtworkTheme.Mix(Color.FromArgb(255, 248, 202, 66), Color.White, .55f * beat) : ArtworkTheme.Mix(on || changed ? Color.White : Color.FromArgb(255, 199, 209, 216), Vivid(PageColor()), lit);
            Color ink = capturing ? OptInk : ArtworkTheme.Mix(changed ? OptMark : OptInk, Color.White, lit);
            using (var p = ArtworkTheme.RoundRect(l - k, top - k, w + 2 * k, bh + 2 * k, 6 * s)) using (var br = new SolidBrush(!there ? ArtworkTheme.Mix(OptSlate, OptPale, .6f) : OptSlate)) d.FillPath(br, p);
            using (var p = ArtworkTheme.RoundRect(l, top, w, bh, 4 * s)) using (var br = new SolidBrush(fill)) d.FillPath(br, p);
            float from = l + 6 * s, room = w - 12 * s;
            void Name(float cx, float cy, Color c)
            {
                if (sign) { DpadArrow(d, label, cx, cy, inner * .24f, c); return; }
                if (label is "-" or "+") { PlusMinus(d, label, cx, cy, inner * .25f, c); return; }
                float px = (beside ? Math.Min(16 * s, inner * .56f) : 15 * s); px *= Math.Min(1, (beside ? plate - 8 * s : w - (undoable ? 44 : 4) * s) / WordWidth(label, px));
                PaintWord(d, label, cx, cy, px, c);
            }
            if (beside)
            {   // (its sign at the left, as on the controller)
                using (var p = ArtworkTheme.RoundRect(l + pad, top + pad, plate, inner, round ? inner / 2 : 7 * s)) using (var br = new SolidBrush(OptSlate)) d.FillPath(br, p);
                Name(l + pad + plate / 2, top + bh / 2, Color.White); from += end - 1 * s; room -= end + (undoable && !corner ? 18 * s : 0);
            }
            else if (bare) room -= undoable && !corner ? 18 * s : 0;
            else Name(l + w / 2, t + 8 * s, OptInk);
            string value = capturing ? WordWidth("Press...", 17 * s) * .8f > room ? "..." : "Press..." : text; if (value == "") return;
            if (value is "dpup" or "dpdown" or "dpleft" or "dpright")
            {
                float cx = from + room / 2, cy = top + bh / 2, a = 11 * s, z = a / 3; var (dx, dy) = value switch { "dpup" => (0, -1), "dpdown" => (0, 1), "dpleft" => (-1, 0), _ => (1, 0) };
                if (bare || sign) DpadArrow(d, value, cx, cy, 8 * s, ink);
                else
                {   // (among letters: a small cross with that arm filled)
                    using (var br = new SolidBrush(ArtworkTheme.Mix(fill, ink, .38f))) { d.FillRectangle(br, cx - a, cy - z, 2 * a, 2 * z); d.FillRectangle(br, cx - z, cy - a, 2 * z, a - z); d.FillRectangle(br, cx - z, cy + z, 2 * z, a - z); }
                    using (var br = new SolidBrush(ink)) d.FillRectangle(br, cx - z + dx * 2 * z - .5f * s, cy - z + dy * 2 * z - .5f * s, 2 * z + s, 2 * z + s);
                }
            }
            else if (face != "" && !capturing) { float z = Math.Min(24 * s, bh - 8 * s); SignBody(d, new(SignSet.Other, face, ""), from + (room - z) / 2, top + (bh - z) / 2, z, z, Math.Max(1, z * .055f)); }   // (PadSigns.cs)
            else if (value is "-" or "+" && kind == "remap") PlusMinus(d, value, from + room / 2, top + bh / 2, 6.5f * s, ink);
            else
            {
                float vpx = 17 * s, vw = WordWidth(value, vpx), more = Within(vw - room, 0, 2 * s); room += more; from -= more / 2; if (vw > room) vpx *= Math.Max(.5f, room / vw);
                string cut = UiLocaleText(value); for (int i = 0; i < 5 && WordWidth(cut, vpx) > room + 1; i++) vpx *= .97f;   // (small letters stand a little wider)
                while (cut.Length > 2 && WordWidth(cut, vpx) > room + 1) cut = cut.TrimEnd('\u2026')[..^1].TrimEnd() + "\u2026";
                PaintWord(d, cut, from + room / 2, top + bh / 2, vpx, ink);
            }
            if (undoable)
            {   // (only a button that was changed has something to undo)
                float z = 16 * s, ux = l + w - z - (beside || bare ? 4 : 0) * s, uy = beside || bare ? top + (bh - z) / 2 : t; if (corner) (ux, uy) = (l + w - z + 5 * s, top - 5 * s);
                using (var p = ArtworkTheme.RoundRect(ux, uy, z, z, 4 * s)) using (var br = new SolidBrush(hot ? Color.FromArgb(255, 248, 202, 66) : OptMark)) d.FillPath(br, p);
                DrawMarkIn(d, "retry", ux + 3 * s, uy + 3 * s, z - 6 * s, hot ? OptInk : Color.White);
            }
        });
        g.Restore(lean);
        if (!enabled) return;
        AddHit(id, x, y, w, h);
        if (corner) AddHit(undo, x + w - 15 * s, by - 9 * s, 24 * s, 24 * s); else if (undoable) AddHit(undo, x + w - 26 * s, y - 4 * s, 30 * s, beside || bare ? h + 8 * s : name + 3 * s);
        if (hot) _help = UiLocaleText("Set this back to default.");
    }

    // The two small buttons' signs, as they are printed: even bars.
    static void PlusMinus(Graphics g, string which, float cx, float cy, float a, Color c)
    {
        using var br = new SolidBrush(c); float z = a * .3f; g.FillRectangle(br, cx - a, cy - z, 2 * a, 2 * z);
        if (which == "+") { g.FillRectangle(br, cx - z, cy - a, 2 * z, a - z); g.FillRectangle(br, cx - z, cy + z, 2 * z, a - z); }
    }
    void DpadArrow(Graphics g, string way, float cx, float cy, float a, Color c) => Arrow(g, way switch { "dpleft" => 0, "dpup" => 1, "dpright" => 2, _ => 3 }, cx, cy, a, c);   // (KeyboardArtwork.cs)

    // One stick: where it is now in its circle, the button in it, its calibration, dead zone and range.
    void PadStick(Graphics g, int k, string title, float x, float y, float w, float h, float head, float inset, float rad, float slide, PadLayout? layout, bool ready, Action<string, string, float, float, float, float, bool> cell)
    {
        float s = _s; var st = _sticks; var cal = st?.Cal; bool measuring = st?.Measuring == true, turn = measuring && cal!.Stick == k, rolling = turn && cal!.Now == StickCalibration.Step.Roll, on = ready && !measuring;
        bool Here(string id) => _hover == id || _hover == "" && _keys && _remapFocus == id;
        int dead = st?.Deadzone[k] ?? 0, range = st?.Range[k] ?? 100;
        var (sx, sy) = k == 0 ? st?.Left ?? default : st?.Right ?? default;
        int push = StickCalibration.Percent(sx, sy);
        PadGroup(g, title, x * s, y * s, w * s, h * s, head * s);
        if (layout != null) { string far = Math.Min(push, 100) + "%"; float px = 16 * s; PaintWord(g, far, (x + w - inset) * s - WordWidth(far, px) / 2, (y + head / 2) * s, px, push <= dead ? Color.FromArgb(255, 165, 178, 188) : push >= range ? Color.FromArgb(255, 255, 222, 66) : Color.White); }

        float R = rad * s, cx = (x + inset + rad) * s, cy = (y + head + 12 + rad) * s;
        StickRing(g, k, cx, cy, R, layout != null);

        // beside the circle: its button (what to do now, while it is measured), and Calibrate
        float bx = x + inset + 2 * rad + 16, bw = x + w - inset - bx, by = y + head + 12, high = 2 * rad, btn = high > 90 ? 36 : 28;
        bool tight = bw < 130 || high < 90;   // (the long sentence does not fit there: the bar at the bottom says all of it)
        if (turn) ArtworkTheme.DrawWrapped(g, tight && cal!.Now == StickCalibration.Step.Roll ? "Roll it slowly." : StickCalibration.Prompt(cal!.Now), FB((tight ? 12.5f : 16) * s, true), A(OptInk), (bx - 4) * s, (by - 5) * s, (bw + 10) * s, (high - btn + 2) * s);
        else if (layout?.GameCube != true) cell(k == 0 ? "LSTICK" : "RSTICK", "Click", bx, by - 2, bw, Math.Min(56, high - btn - 8), false);
        string calibrate = "sticks:calibrate:" + k;
        PadButton(g, calibrate, turn ? "Start over" : "Calibrate", bx * s, (by + (layout?.GameCube == true && !turn ? (high - btn) / 2 : high - btn)) * s, bw * s, btn * s, ready, Here(calibrate));

        void Slider(string id, string label, int value, int min, int max, float top, out float trackX, out float trackW)
        {
            bool here = Here(id) && on, edit = _editRow == id;
            if (here && _keys && _hover == "")
            {
                float fx = (x + inset - 5) * s, fy = (top - 4) * s, fw = (w - 2 * inset + 10) * s, fh = 41 * s; CellFrame(g, fx, fy, fw, fh);
                using var b = new SolidBrush(edit ? Color.White : OptPale); g.FillRectangle(b, fx, fy, fw, fh);
            }
            float px = 15.5f * s; string number = value + "%"; Color ink = here ? Vivid(PageColor()) : on ? OptInk : ArtworkTheme.Mix(OptInk, OptPale, .5f);
            var (names, npx, nw) = OptName(label, px, (w - 2 * inset - 60) * s);
            PaintWord(g, names[0], (x + inset) * s + nw / 2, (top + 7) * s, npx, ink);
            PaintWord(g, number, (x + w - inset) * s - WordWidth(number, px) / 2, (top + 7) * s, px, ink);
            (trackX, trackW) = ((x + inset + 4) * s, (w - 2 * inset - 8) * s);
            PadSlider(g, trackX, (top + 20) * s, trackW, 16 * s, Glide(id, (value - min) / (float)(max - min), 45, _pressed == id), edit || here && !_keys, on);
            if (edit) { float at = trackX + trackW * (value - min) / (max - min); EditArrows(g, at - 10 * s, at + 10 * s, (top + 28) * s, value > min, value < max); }   // (SettingsEdit.cs)
            if (on) AddHit(id, trackX - 6 * s, top * s, trackW + 12 * s, slide * s);
        }
        float sy0 = y + head + 12 + 2 * rad + 16;
        Slider("sticks:dz:" + k, "Dead zone", dead, 0, StickCalibration.MaxDeadzone, sy0, out _dzTrackX[k], out _dzTrackW[k]);
        Slider("sticks:range:" + k, "Range", range, StickCalibration.MinOuter, 100, sy0 + slide, out _rangeTrackX[k], out _rangeTrackW[k]);
    }

    // A stick's circle: its dead zone and range, and where it is.
    void StickRing(Graphics g, int k, float cx, float cy, float R, bool there, float thick = 1)
    {
        float s = _s; var st = _sticks; var cal = st?.Cal; bool rolling = st?.Measuring == true && cal!.Stick == k && cal.Now == StickCalibration.Step.Roll; int dead = st?.Deadzone[k] ?? 0, range = st?.Range[k] ?? 100;
        var (sx, sy) = k == 0 ? st?.Left ?? default : st?.Right ?? default; int push = StickCalibration.Percent(sx, sy);
        Still(g, "padring", cx - R, cy - R, 2 * R, 2 * R, 4 * s, (d, l, t) =>
        {
            using (var b = new SolidBrush(Color.FromArgb(255, 240, 244, 248))) d.FillEllipse(b, l, t, 2 * R, 2 * R);
            using (var pen = new Pen(ArtworkTheme.Fade(OptInk, .16f), Math.Max(1, 1.2f * s))) { d.DrawLine(pen, l, t + R, l + 2 * R, t + R); d.DrawLine(pen, l + R, t, l + R, t + 2 * R); }
            using (var pen = new Pen(OptInk, 3 * s * thick)) d.DrawEllipse(pen, l, t, 2 * R, 2 * R);
        });
        float dz = Glide("dead" + k, rolling ? cal!.DriftPercent(k) : dead, 40) / 100 * R, reach = Glide("range" + k, range, 40) / 100 * R;
        if (dz > .5f) using (var b = new SolidBrush(A(ArtworkTheme.Fade(OptInk, .24f)))) g.FillEllipse(b, cx - dz, cy - dz, 2 * dz, 2 * dz);
        if (rolling)
        {   // (the reach so far: each direction's farthest, joined to its neighbours reached too)
            var far = cal!.ReachOf(k);
            PointF To(int i) { double a = (i + .5) / far.Length * 2 * Math.PI - Math.PI, len = Math.Min(1, far[i]) * R; return new((float)(cx + Math.Cos(a) * len), (float)(cy - Math.Sin(a) * len)); }
            using var pen = new Pen(A(Color.FromArgb(255, 240, 150, 24)), 4 * s);
            for (int i = 0; i < far.Length; i++) { int j = (i + 1) % far.Length; if (far[i] > 0 && far[j] > 0) { var (p, q) = (To(i), To(j)); g.DrawLine(pen, p.X, p.Y, q.X, q.Y); } }
        }
        else if (range < 100) using (var pen = new Pen(A(ArtworkTheme.Fade(Vivid(PageColor()), .8f)), 1.6f * s)) g.DrawEllipse(pen, cx - reach, cy - reach, 2 * reach, 2 * reach);
        if (there)
        {
            float dx = (float)Math.Clamp(sx / 32767.0, -1, 1) * R, dy = (float)Math.Clamp(sy / 32767.0, -1, 1) * R, dot = 6.5f * s * thick;
            using (var b = new SolidBrush(A(Color.White))) g.FillEllipse(b, cx + dx - dot - 2 * s, cy + dy - dot - 2 * s, 2 * dot + 4 * s, 2 * dot + 4 * s);
            using (var b = new SolidBrush(A(push <= dead ? OptSlate : Vivid(PageColor())))) g.FillEllipse(b, cx + dx - dot, cy + dy - dot, 2 * dot, 2 * dot);
        }
    }

    // As a row's slider (SettingsMenu.cs OptSlider), slim: the words over it are close.
    void PadSlider(Graphics g, float x, float y, float w, float h, float at, bool on, bool enabled)
    {
        float s = _s, th = 8 * s, top = y + (h - th) / 2, to = Math.Clamp(at, 0, 1) * w, kw = 9 * s, kh = Math.Min(h, 19 * s), k = 2.5f * s;
        Still(g, "padtrack", x, top, w, th, 2 * s, (d, l, t) => { using var p = ArtworkTheme.RoundRect(l, t, w, th, 4 * s); using var b = new SolidBrush(Color.FromArgb(255, 178, 190, 197)); d.FillPath(b, p); });
        if (to > 1) using (var p = ArtworkTheme.RoundRect(x, top, Math.Max(th, to), th, 4 * s)) using (var b = new SolidBrush(A(enabled ? Vivid(PageColor()) : ArtworkTheme.Mix(Vivid(PageColor()), OptPale, .6f)))) g.FillPath(b, p);
        using (var p = ArtworkTheme.RoundRect(x + to - kw / 2 - k, y + (h - kh) / 2 - k, kw + 2 * k, kh + 2 * k, 4 * s)) using (var b = new SolidBrush(A(enabled ? OptInk : Color.FromArgb(255, 130, 140, 146)))) g.FillPath(b, p);
        using (var p = ArtworkTheme.RoundRect(x + to - kw / 2, y + (h - kh) / 2, kw, kh, 2 * s)) using (var b = new SolidBrush(A(on ? Color.FromArgb(255, 252, 206, 70) : Color.White))) g.FillPath(b, p);
    }

    // A small dark button of a group.
    void PadButton(Graphics g, string id, string label, float x, float y, float w, float h, bool enabled, bool on)
    {
        float s = _s; Says(id, label); on &= enabled; var st = g.Save(); Sink(g, id, x, y, w, h, .94f);
        if (on) CellFrame(g, x, y, w, h);
        Still(g, $"padbutton:{label}:{enabled}:{on}", x, y, w, h, 4 * s, (d, l, t) =>
        {
            using (var p = ArtworkTheme.RoundRect(l, t, w, h, 5 * s)) using (var b = new SolidBrush(on ? Vivid(PageColor()) : enabled ? OptSlate : ArtworkTheme.Mix(OptSlate, OptPale, .5f))) d.FillPath(b, p);
            var (names, px, _) = OptName(label, 17 * s, w - 16 * s);
            for (int i = 0; i < names.Length; i++) PaintWord(d, names[i], l + w / 2, t + h / 2 + (i - (names.Length - 1) / 2f) * px * 1.06f, px, Color.White);
        });
        g.Restore(st);
        if (enabled) AddHit(id, x, y, w, h); else AddCant(id, WhyCant(id), x, y, w, h);
    }
}
