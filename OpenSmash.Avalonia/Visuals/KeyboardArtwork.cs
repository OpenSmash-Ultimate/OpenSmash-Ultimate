// The keyboard on the Controls page (ControllerArtwork.cs): chosen in the list of controllers, or shown when none is
// connected. A drawn keyboard has on its keys what the game takes them for and lights up as they are pressed; over it is the
// key for each button and stick direction. Written to controllers.ini as [leverless] (the default: WASD and one modifier) or
// [keyboard], whichever the game uses, as its own menu does
// (runtime/hle_pad.c kb_line, runtime/gpu_menu.c R_KEYS); its player is [general] keyboard_player.
using System.Drawing;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

// What each key does, and the change being made. Keys are Windows' virtual-key codes, as in the game.
internal sealed class KeyMap(string iniPath)
{
    public static readonly string[] Buttons = ["LSTICK_UP", "LSTICK_LEFT", "LSTICK", "LSTICK_RIGHT", "LSTICK_DOWN", "UP", "LEFT", "RIGHT", "DOWN", "ZL", "ZR", "L", "R", "MINUS", "PLUS",
        "X", "A", "Y", "B", "WALK", "MODX", "MODY", "RSTICK_UP", "RSTICK_LEFT", "RSTICK", "RSTICK_RIGHT", "RSTICK_DOWN"];
    static readonly Dictionary<string, string> Standard = new()
    {   // (hle_pad.c KB_DEFAULT)
        ["A"] = "Z", ["B"] = "X", ["X"] = "C", ["Y"] = "V", ["L"] = "A", ["R"] = "S", ["ZL"] = "Q", ["ZR"] = "W", ["PLUS"] = "Enter", ["MINUS"] = "Backspace", ["WALK"] = "Shift",
        ["LSTICK_LEFT"] = "Left", ["LSTICK_UP"] = "Up", ["LSTICK_RIGHT"] = "Right", ["LSTICK_DOWN"] = "Down", ["RSTICK_LEFT"] = "J", ["RSTICK_UP"] = "I", ["RSTICK_RIGHT"] = "L", ["RSTICK_DOWN"] = "K",
    };
    static readonly Dictionary<string, string> Leverless = new()
    {   // (the same for [leverless])
        ["A"] = "U", ["B"] = "O", ["X"] = "Space", ["Y"] = "N", ["L"] = "Q", ["R"] = "P", ["ZL"] = "E", ["ZR"] = "Semicolon", ["PLUS"] = "Enter", ["MINUS"] = "Backspace", ["MODX"] = "Shift",
        ["LSTICK_LEFT"] = "A", ["LSTICK_UP"] = "W", ["LSTICK_RIGHT"] = "D", ["LSTICK_DOWN"] = "S", ["RSTICK_LEFT"] = "J", ["RSTICK_UP"] = "I", ["RSTICK_RIGHT"] = "L", ["RSTICK_DOWN"] = "K",
        ["LEFT"] = "Left", ["UP"] = "Up", ["RIGHT"] = "Right", ["DOWN"] = "Down",
    };
    static readonly (int Code, string Name)[] Named = [(37, "Left"), (38, "Up"), (39, "Right"), (40, "Down"), (13, "Enter"), (8, "Backspace"), (32, "Space"), (9, "Tab"), (16, "Shift"), (17, "Ctrl"), (18, "Alt"), (27, "Esc"),
        .. Marks.Select(m => (m.Code, m.Name))];

    // (the keys of punctuation: their name in the file, and what is printed on them)
    static (int Code, string Name, string Print)[] Marks => [(0xBA, "Semicolon", ";"), (0xBB, "Equals", "="), (0xBC, "Comma", ","), (0xBD, "Minus", "-"), (0xBE, "Period", "."), (0xBF, "Slash", "/"), (0xC0, "Grave", "`"), (0xDB, "LBracket", "["), (0xDC, "Backslash", "\\"), (0xDD, "RBracket", "]"), (0xDE, "Quote", "'")];

    readonly PadFile file = new(iniPath);
    string read = "\0"; Dictionary<string, int[]> keys = []; bool leverless, said; string player = "0";   // (said: the file has a movement line)
    public string? Capturing { get; private set; }
    public string Status { get; private set; } = "";
    public string About { get; private set; } = "";   // (the button that is about)
    public string Player { get { Read(); return player; } }
    HashSet<int> before = [];

    // A key's name as controllers.ini has it, and back (0: none or unknown).
    public static string Name(int code) => code is >= 'A' and <= 'Z' or >= '0' and <= '9' ? ((char)code).ToString() : code is >= 0x60 and <= 0x69 ? "Num" + (code - 0x60) : code is >= 0x70 and <= 0x7B ? "F" + (code - 0x6F)
        : Named.FirstOrDefault(k => k.Code == code).Name ?? $"0x{code:X2}";
    static int Code(string name)
    {
        name = name.Trim(); if (name == "") return 0;   // (a line left empty, or a comma too many: the game passes over it, hle_pad.c kb_line)
        if (name.Length == 1) { char c = char.ToUpperInvariant(name[0]); return c is >= 'A' and <= 'Z' or >= '0' and <= '9' ? c : 0; }
        name = name.ToLowerInvariant() switch { "return" => "Enter", "escape" => "Esc", "control" => "Ctrl", _ => name };
        if (Named.FirstOrDefault(k => k.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Code: > 0 } known) return known.Code;
        if (name.Length == 4 && name.StartsWith("num", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(name[3])) return 0x60 + name[3] - '0';
        if (name.StartsWith("f", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[1..], out int f) && f is >= 1 and <= 12) return 0x6F + f;
        return name.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[2..], System.Globalization.NumberStyles.HexNumber, null, out int code) && code is > 0 and < 256 ? code : 0;
    }
    // The keys the game's own menu lets a button have: not Esc and the F keys, which the game uses itself.
    public static bool Usable(int code) => code is >= 'A' and <= 'Z' or >= '0' and <= '9' or >= 0x60 and <= 0x69 || code != 27 && Named.Any(k => k.Code == code);

    void Read()
    {
        string text = file.Text(); if (text == read) return;
        read = text; var all = PadProfile.Sections(text);
        player = int.TryParse(all.GetValueOrDefault("general")?.GetValueOrDefault("keyboard_player"), out int n) && n is >= 1 and <= 8 ? n.ToString() : "0";
        said = all.GetValueOrDefault("keyboard")?.ContainsKey("movement") == true;
        (leverless, var own) = InUse(all);
        keys = Buttons.ToDictionary(b => b, b => KeysOf(own, b, leverless));
    }
    /// <summary>the set of keys the game uses with this file, and its lines (hle_pad.c config_set): [leverless], unless another
    /// movement is chosen or the file is from before there was a choice and has keys of its own</summary>
    public static (bool Leverless, Dictionary<string, string> Own) InUse(Dictionary<string, Dictionary<string, string>> all)
    {
        var old = all.GetValueOrDefault("keyboard") ?? [];
        bool lever = old.TryGetValue("movement", out string? how) ? how.Trim().Equals("leverless", StringComparison.OrdinalIgnoreCase) : !Lines.Any(old.ContainsKey);
        return (lever, lever ? all.GetValueOrDefault("leverless") ?? [] : old);
    }
    /// <summary>every name a key's line can have</summary>
    public static IEnumerable<string> Lines => Buttons.Concat(["STICK_L", "STICK_R"]);
    static bool Has(string b, bool leverless) => b switch { "WALK" => !leverless, "MODX" or "MODY" => leverless, _ => true };
    /// <summary>whether the set in use has this button (Walk, or the modifiers)</summary>
    public bool Has(string button) { Read(); return Has(button, leverless); }
    static int[] KeysOf(Dictionary<string, string> own, string b, bool leverless)
    {
        if (!Has(b, leverless)) return [];
        string? line = own.GetValueOrDefault(b) ?? b switch { "LSTICK" => own.GetValueOrDefault("STICK_L"), "RSTICK" => own.GetValueOrDefault("STICK_R"), _ => null };
        return (line ?? (leverless ? Leverless : Standard).GetValueOrDefault(b, "none")).Split(',').Select(Code).Where(c => c != 0).Take(4).ToArray();
    }
    /// <summary>each button's first key with these lines of its set (0: none; ArenaPads.cs)</summary>
    public static IEnumerable<(string Button, int Key)> FirstKeys(Dictionary<string, string> own, bool leverless) => Buttons.Where(b => b is not ("WALK" or "MODX" or "MODY")).Select(b => (b, KeysOf(own, b, leverless).FirstOrDefault()));
    public int[] Keys(string button) { Read(); return keys[button]; }
    public string Shown(string button) => string.Join(" / ", Keys(button).Select(k => k switch { 8 => "Back ", 37 => "\u2190", 38 => "\u2191", 39 => "\u2192", 40 => "\u2193", _ => Printed(k) }));   // (Back and the arrows: as they are printed on the drawn keys)
    static string Printed(int code) => Marks.FirstOrDefault(m => m.Code == code).Print ?? UiLocale.Text(Name(code));
    public bool Changed(string button) => Has(button) && string.Join(',', Keys(button).Select(Name)) != (leverless ? Leverless : Standard).GetValueOrDefault(button, "");
    public IEnumerable<string> On(int code) => Buttons.Where(b => Keys(b).Contains(code));

    public static string Called(string button) => UiLocale.Text(button switch
    {
        "LSTICK_UP" => "Left stick up", "LSTICK_DOWN" => "Left stick down", "LSTICK_LEFT" => "Left stick left", "LSTICK_RIGHT" => "Left stick right",
        "RSTICK_UP" => "Right stick up", "RSTICK_DOWN" => "Right stick down", "RSTICK_LEFT" => "Right stick left", "RSTICK_RIGHT" => "Right stick right",
        "LSTICK" => "Left stick click", "RSTICK" => "Right stick click", "WALK" => "Walk", "MODX" => "Mod X", "MODY" => "Mod Y", _ => PadProfile.ButtonLabel(button),
    });

    public void Begin(string button, IEnumerable<int> held, bool pad = false) { Capturing = About = button; before = [.. held]; Status = UiLocale.Format(pad ? "Choose a key for {0}." : "Press a key for {0}. Esc to cancel.", Called(button)); }
    public bool Cancel() { if (Capturing == null) return false; Capturing = null; Status = "Cancelled."; return true; }
    public void LetGo(int code) => before.Remove(code);
    // A key pressed while one is waited for. (One still held from before does not count.)
    public void Pressed(int code)
    {
        if (Capturing is not { } button || before.Contains(code)) return;
        if (!Usable(code)) { Status = "The game keeps that key for itself. Press another one."; return; }
        Capturing = null; WriteKey(button, Name(code), UiLocale.Format("{0} is now {1}.", Called(button), Printed(code)));
    }
    public void Default(string button) { About = button; WriteKey(button, null, UiLocale.Format("{0} is back to default.", Called(button))); }
    public void StepPlayer(int way) { About = ""; int to = ((int.Parse(Player) + way) % 9 + 9) % 9; Write("general", "keyboard_player", to.ToString(), to == 0 ? "The keyboard does not play." : UiLocale.Format("The keyboard plays as player {0}.", to)); }
    public void Reset()
    {
        About = ""; string text = PadProfile.Set(file.Text(), "keyboard", "movement", null);   // (the default is [leverless], as without a file)
        foreach (string part in new[] { "keyboard", "leverless" }) foreach (string b in Lines) text = PadProfile.Set(text, part, b, null);
        Save(text, "Keyboard reset.");
    }
    void WriteKey(string button, string? value, string done)
    {
        Read(); string text = PadProfile.Set(file.Text(), leverless ? "leverless" : "keyboard", button, value);
        if (!leverless && !said) text = PadProfile.Set(text, "keyboard", "movement", "full");   // (or with its last key back to default, the file would mean the other set)
        Save(text, done);
    }
    void Write(string section, string key, string? value, string done) => Save(PadProfile.Set(file.Text(), section, key, value), done);
    void Save(string text, string done)
    {
        try { file.Write(text); Status = done; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = "controllers.ini could not be written: " + e.Message; }
    }
}

public sealed partial class ClassicSurface
{
    KeyMap? _keyMap; bool _keyboardPicked;
    readonly HashSet<int> _keysHeld = [];
    internal KeyMap? Keyboard => _keyMap;
    // The page is about the keyboard: picked in the list, or there is no controller.
    internal bool OnKeyboard => OnPadPage && _keyMap != null && (_keyboardPicked || _remap?.Selected == null);

    static int KeyCode(Key key) => key switch
    {
        >= Key.A and <= Key.Z => 'A' + (key - Key.A), >= Key.D0 and <= Key.D9 => '0' + (key - Key.D0), >= Key.NumPad0 and <= Key.NumPad9 => 0x60 + (key - Key.NumPad0), >= Key.F1 and <= Key.F12 => 0x70 + (key - Key.F1),
        Key.Left => 37, Key.Up => 38, Key.Right => 39, Key.Down => 40, Key.Enter => 13, Key.Back => 8, Key.Space => 32, Key.Tab => 9, Key.Escape => 27,
        Key.LeftShift or Key.RightShift => 16, Key.LeftCtrl or Key.RightCtrl => 17, Key.LeftAlt or Key.RightAlt => 18,
        Key.OemSemicolon => 0xBA, Key.OemPlus => 0xBB, Key.OemComma => 0xBC, Key.OemMinus => 0xBD, Key.OemPeriod => 0xBE, Key.OemQuestion => 0xBF, Key.OemTilde => 0xC0, Key.OemOpenBrackets => 0xDB, Key.OemPipe => 0xDC, Key.OemCloseBrackets => 0xDD, Key.OemQuotes => 0xDE, _ => 0xFF,
    };
    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e); int code = KeyCode(e.Key); if (e.Key is Key.F11 or Key.Enter) _largeHeld = false;   // (PcKeys.cs)
        if (_keysHeld.Remove(code)) InvalidateVisual();
        _keyMap?.LetGo(code);
    }

    // A key on this page. True: it was for the button being changed, and does nothing else.
    bool KeyboardKey(Key key)
    {
        var map = _keyMap!; int code = KeyCode(key);
        if (!_padKey) _keysHeld.Add(code);
        if (map.Capturing != null && !_padKey)
        {
            if (key == Key.Escape) Said(() => map.Cancel()); else Said(() => map.Pressed(code));
            return true;
        }
        if (map.Capturing != null)
        {   // (with a controller: the key is chosen on the drawn keyboard)
            if (key == Key.Escape) { _remapFocus = "keys:set:" + map.Capturing; Said(() => map.Cancel()); }
            else if (key == Key.Enter && _remapFocus.StartsWith("keys:key:")) Activate(_remapFocus);
            else if (key is Key.Up or Key.Down or Key.Left or Key.Right)
            {
                var caps = _hits.Where(h => h.Id.StartsWith("keys:key:")).ToList(); int at = caps.FindIndex(h => h.Id == _remapFocus);
                if (caps.Count == 0) return true;
                if (at < 0) _remapFocus = caps[caps.Count / 2].Id; else if (NextItem(caps, at, key) is { } to) _remapFocus = to; else Bump(key);
            }
            return true;
        }
        return key is Key.Space or Key.Tab or Key.Back;   // (they only light up)
    }
    void StepKeyboardPlayer(int way) => Said(() => { _keyMap!.StepPlayer(way); _iniValues["keyboard_player"] = _keyMap.Player; });

    bool ActivateKeyboard(string id)
    {
        if (!id.StartsWith("keys:") || _keyMap is not { } map) return false;
        _padsOpen = false; string b = id[(id.LastIndexOf(':') + 1)..];
        if (id.StartsWith("keys:set:")) { Said(() => map.Begin(b, _keysHeld, _padKey)); if (_padKey) _remapFocus = "keys:key:" + (map.Keys(b) is [var first, ..] ? first : 'G'); }
        else if (id.StartsWith("keys:clear:")) { Said(() => map.Default(b)); _remapFocus = _keys ? "keys:set:" + b : ""; }
        else if (id.StartsWith("keys:key:"))
        {   // (a key of the drawn keyboard: the answer, or the button it is for)
            int code = int.Parse(b); string? was = map.Capturing;
            if (was != null) { Said(() => { map.LetGo(code); map.Pressed(code); }); _remapFocus = _keys ? "keys:set:" + was : ""; }
            else if (map.On(code).FirstOrDefault() is { } on) Said(() => map.Begin(on, _keysHeld, _padKey));
        }
        else if (id == "keys:player") StepKeyboardPlayer(1);
        else if (id == "keys:less") StepKeyboardPlayer(-1);
        else if (id == "keys:reset") AskReset();
        return true;
    }

    // ---- the page ----
    void PaintKeyboardPage(Graphics g, float left, float room, float top, float bottom)   // (in units, over what is under it: ControllerArtwork.cs)
    {
        if (_keyMap is not { } map) return;
        float s = _s, gap = 10; bool roomy = room >= PadWide;
        if (FrozenTime == null && TopLevel.GetTopLevel(this) is Window { IsActive: false }) _keysHeld.Clear();   // (a key let go elsewhere)
        bool At(string id) => _hover == id || _hover == "" && _keys && !InColumn && _remapFocus == id;
        var held = _keysHeld; string focus = map.Capturing ?? "";
        foreach (string b in KeyMap.Buttons) if (focus == "" && (At("keys:set:" + b) || At("keys:clear:" + b))) focus = b;
        if (focus == "") foreach (string b in KeyMap.Buttons) if (focus == "" && map.Keys(b).Any(k => _hover == "keys:key:" + k)) focus = b;

        // the key for each button
        var later = new List<Action>(); float title = roomy ? 28 : 24, boxH = roomy ? Math.Min(160, (bottom - top) * .46f) : 132, boxesY = top;
        void Cell(string b, string label, float x, float y, float w, float h, bool beside)
        {
            void Paint()
            {
                string text = map.Shown(b); if (!beside && map.Keys(b) is [var one] && one is >= 37 and <= 40) text = one switch { 37 => "dpleft", 38 => "dpup", 39 => "dpright", _ => "dpdown" };
                ControlCell(g, "keys", b, label, text == "" ? "-" : text, x * s, y * s, w * s, h * s, beside, true, true, focus == b, map.Keys(b).Any(held.Contains), map.Capturing == b, map.Changed(b));
            }
            if (focus == b) later.Add(Paint); else Paint();
        }
        void Cross(string head, string p, string? hub, float x, float y, float w)
        {
            PadGroup(g, head, x * s, y * s, w * s, boxH * s, title * s, false);
            float gp = 5, k = 4, ch = (boxH - title - 20 - 2 * gp) / 3, cw = Math.Min(80, (w - 22 - 2 * gp) / 3), cx = x + (w - 3 * cw - 2 * gp) / 2, cy = y + title + 10, mx = cx + cw + gp, my = cy + ch + gp;
            using (var br = new SolidBrush(A(OptSlate)))
            {
                using (var r = ArtworkTheme.RoundRect((mx - k) * s, (cy - k) * s, (cw + 2 * k) * s, (3 * ch + 2 * gp + 2 * k) * s, 8 * s)) g.FillPath(br, r);
                using (var r = ArtworkTheme.RoundRect((cx - k) * s, (my - k) * s, (3 * cw + 2 * gp + 2 * k) * s, (ch + 2 * k) * s, 8 * s)) g.FillPath(br, r);
            }
            if (hub != null) Cell(hub, "", mx, my, cw, ch, false);
            else { float dot = ch * .56f; using var br = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .13f))); g.FillEllipse(br, (mx + cw / 2 - dot / 2) * s, (my + ch / 2 - dot / 2) * s, dot * s, dot * s); }
            foreach (var (b, ax, ay) in new[] { ("UP", mx, cy), ("LEFT", cx, my), ("RIGHT", mx + cw + gp, my), ("DOWN", mx, my + ch + gp) }) Cell(p + b, "", ax, ay, cw, ch, false);
        }
        void Pairs(string head, float x, float y, float w, (string Button, string Label)[] of)
        {
            PadGroup(g, head, x * s, y * s, w * s, boxH * s, title * s, false);
            int rows = (of.Length + 1) / 2; float gp = 8, ch = (boxH - title - 20 - gp * (rows - 1)) / rows, cw = (w - 24 - 10) / 2;
            for (int i = 0; i < of.Length; i++) Cell(of[i].Button, of[i].Label, x + 12 + i % 2 * (cw + 10), y + title + 10 + i / 2 * (ch + gp), i == of.Length - 1 && i % 2 == 0 ? w - 24 : cw, ch, true);
        }
        Action<float, float, float>[] boxes =
        [
            (x, y, w) => Cross("Left stick", "LSTICK_", "LSTICK", x, y, w), (x, y, w) => Cross("D-pad", "", null, x, y, w),
            (x, y, w) => Pairs("Shoulders", x, y, w, [("ZL", "ZL"), ("ZR", "ZR"), ("L", "L"), ("R", "R"), ("MINUS", "-"), ("PLUS", "+")]),
            (x, y, w) => Pairs("Buttons", x, y, w, [("X", "X"), ("A", "A"), ("Y", "Y"), ("B", "B"), .. map.Has("WALK") ? new[] { ("WALK", "Walk") } : [("MODX", "Mod X"), ("MODY", "Mod Y")]]),
            (x, y, w) => Cross("Right stick", "RSTICK_", "RSTICK", x, y, w),
        ];
        if (roomy)
        {   // (two buttons beside each other need more than a cross does, where there is little)
            float each = (room - 4 * gap) / 5, more = Within(190 - each, 0, Math.Max(0, each * .12f)), x = left;
            for (int i = 0; i < 5; i++) { float w = i is 2 or 3 ? each + 1.5f * more : each - more; boxes[i](x, boxesY, w); x += w + gap; }
        }
        else for (int i = 0; i < 5; i++) { int n = i < 3 ? 3 : 2, at = i < 3 ? i : i - 3; float w = (room - (n - 1) * gap) / n; boxes[i](left + at * (w + gap), boxesY + i / 3 * (boxH + gap), w); }

        float boardY = boxesY + (roomy ? boxH : 2 * boxH + gap) + 16;
        float under = ComesUp("keyboard"); PaintKeys(g, map, left, boardY + under, room, bottom - boardY, focus, held, At);
        foreach (var paint in later) paint();
        if (focus != "" && _help == "" && map.Capturing == null && (map.Status == "" || map.About != focus)) _help = OpenSmash.Launcher.UiLocale.Format("{0}: {1}", KeyMap.Called(focus), map.Shown(focus) is { Length: > 0 } key ? key : UiLocaleText("None"));
    }

    // Who the keyboard plays as: a row with a step at either side.
    void KeyboardPlayer(Graphics g, float x, float y, float w, float h)
    {
        if (_keyMap is not { } map) return;
        float s = _s, choose = Math.Min(176, w * .42f), cx = x + w - choose - 12;
        bool on = _hover is "keys:player" or "keys:less" || _hover == "" && _keys && !InColumn && _remapFocus == "keys:player";
        var (names, px, _) = OptName("Keyboard player", 17.5f * s, (w - choose - 104) * s); var row = g.Save(); if (on) Lean(g);
        OptRow(g, x * s, y * s, w * s, h * s, (cx - 20) * s, "opt:keys", names, px, on, on ? OptSince("keys:player") : 1);
        OptPill(g, map.Player == "0" ? "None" : map.Player, (cx + 30) * s, (y + 6) * s, (choose - 60) * s, (h - 12) * s, true, true, px: 16 * s);
        for (int i = 0; i < 2; i++)
        {
            float ax = (cx + (i == 0 ? 12 : choose - 12)) * s, ay = (y + h / 2) * s, a = (Down(i == 0 ? "keys:less" : "keys:player") ? 6.4f : 8) * s * (i == 0 ? -1 : 1); bool hot = _hover == (i == 0 ? "keys:less" : "keys:player");
            Poly(g, hot || _editRow == "keys:player" ? Vivid(PageColor()) : OptInk, (ax + a, ay), (ax - a * .6f, ay - 9 * s), (ax - a * .6f, ay + 9 * s));
        }
        g.Restore(row);
        AddHit("keys:player", x * s, y * s, w * s, h * s); AddHit("keys:less", (cx - 4) * s, y * s, 34 * s, h * s);
    }

    // ---- the drawn keyboard ----
    // Its keys: where they are, in key widths, with their code (0: the game cannot use it) and what is printed on them.
    static readonly (float X, float Y, float W, float H, int Code, string Print)[] KeyCaps = KeyCapList();
    static (float, float, float, float, int, string)[] KeyCapList()
    {
        var to = new List<(float, float, float, float, int, string)>(); float x = 0, y = 0;
        void K(string print, int code = 0, float w = 1, float h = 1) { to.Add((x, y, w, h, code, print)); x += w; }
        void Row(float at, float row) => (x, y) = (at, row);
        Row(0, 0); K("`", 0xC0); foreach (char c in "1234567890") K(c.ToString(), c); K("-", 0xBD); K("=", 0xBB); K("Back ", 8, 2);   // (the space at the end: a key's name, not the launcher's word "Back", which is translated; so is "Home")
        Row(0, 1); K("Tab", 9, 1.5f); foreach (char c in "QWERTYUIOP") K(c.ToString(), c); K("[", 0xDB); K("]", 0xDD); K("\\", 0xDC, 1.5f);
        Row(0, 2); K("Caps", 0, 1.75f); foreach (char c in "ASDFGHJKL") K(c.ToString(), c); K(";", 0xBA); K("'", 0xDE); K("Enter", 13, 2.25f);
        Row(0, 3); K("Shift", 16, 2.25f); foreach (char c in "ZXCVBNM") K(c.ToString(), c); K(",", 0xBC); K(".", 0xBE); K("/", 0xBF); K("Shift", 16, 2.75f);
        Row(0, 4); K("Ctrl", 17, 1.25f); K("", 0, 1.25f); K("Alt", 18, 1.25f); K("Space", 32, 6.25f); K("Alt", 18, 1.25f); K("", 0, 1.25f); K("", 0, 1.25f); K("Ctrl", 17, 1.25f);
        Row(15.35f, 0); K("Ins"); K("Home "); K("PgUp"); Row(15.35f, 1); K("Del"); K("End"); K("PgDn"); Row(16.35f, 3); K("\u2191", 38); Row(15.35f, 4); K("\u2190", 37); K("\u2193", 40); K("\u2192", 39);
        Row(18.7f, 0); K("Num"); K("/"); K("*"); K("-");
        for (int r = 0; r < 3; r++) { Row(18.7f, r + 1); for (int c = 0; c < 3; c++) K((7 - 3 * r + c).ToString(), 0x67 - 3 * r + c); }
        Row(21.7f, 1); K("+", 0, 1, 2); Row(21.7f, 3); K("Enter", 13, 1, 2); Row(18.7f, 4); K("0", 0x60, 2); K(".");
        return [.. to];
    }

    void PaintKeys(Graphics g, KeyMap map, float x, float y, float w, float h, string focus, HashSet<int> held, Func<string, bool> at)
    {
        float s = _s; bool pads = w >= 1000 || KeyMap.Buttons.Any(b => map.Keys(b).Any(k => k is >= 0x60 and <= 0x69));   // (the number pad where there is room, or when it is used)
        float across = pads ? 22.7f : 18.35f, u = Math.Min((w - 28) / across, (h - 28) / 5), bw = across * u + 28, bh = 5 * u + 28;
        x += (w - bw) / 2; y += (h - bh) / 2; if (u < 8) return;
        var caps = KeyCaps.Where(k => pads || k.X < 18.5f).ToArray(); bool waiting = map.Capturing != null; var of = waiting ? map.Keys(map.Capturing!) : focus != "" ? map.Keys(focus) : [];
        string does = string.Join(';', KeyMap.Buttons.Select(b => string.Join(',', map.Keys(b))));
        RectangleF Place((float X, float Y, float W, float H, int, string) k, float ox, float oy) => new(ox + (14 + k.X * u + 2) * s, oy + (14 + k.Y * u + 2) * s, (k.W * u - 4) * s, (k.H * u - 4) * s);
        Still(g, $"keyboard:{pads}", x * s, y * s, bw * s, bh * s, 14 * s, (d, l, t) =>
        {
            // (a body as the controllers': one flat tone with a dark line round it, its lower edge in shade, the keys in a darker tray, on a soft shadow)
            for (int i = 5; i > 0; i--) using (var p = ArtworkTheme.RoundRect(l - i * 1.6f * s, t + (4 - i * 1.2f) * s, (bw + i * 3.2f) * s, (bh + i * 2f) * s, (18 + i) * s)) using (var b = new SolidBrush(ArtworkTheme.Fade(Color.Black, .05f))) d.FillPath(b, p);
            void Plate(float inset, float lift, float round, Color c) { using var p = ArtworkTheme.RoundRect(l + inset * s, t + inset * s, (bw - 2 * inset) * s, (bh - 2 * inset - lift) * s, round * s); using var b = new SolidBrush(c); d.FillPath(b, p); }
            Plate(-3, 0, 18, KeyEdge); Plate(0, 0, 15, ArtworkTheme.Mix(KeyShell, Color.Black, .38f)); Plate(0, 4, 15, KeyShell);
            Plate(9.5f, 2.5f, 8, ArtworkTheme.Mix(KeyShell, Color.White, .1f)); Plate(9.5f, 4, 8, KeyTray);
        });
        // (each row of keys a picture of its own: all of them at once would hold up a frame)
        for (int row = 0; row < 5; row++)
        {
            var keys = caps.Where(k => (int)k.Y == row).ToArray(); float ky = y + 14 + row * u;
            Still(g, $"keys:{row}:{does}:{pads}:{waiting}", x * s, ky * s, bw * s, 2 * u * s, 8 * s, (d, l, t) =>
            {
                foreach (var k in keys) KeyCap(d, Place(k, l, t - (14 + row * u) * s), k.Code, k.Print, map.On(k.Code).ToArray(), 0, false, waiting && KeyMap.Usable(k.Code), u);
            });
        }
        foreach (var k in caps)
        {
            string id = "keys:key:" + k.Code; bool usable = KeyMap.Usable(k.Code), used = usable && map.On(k.Code).Any(); var r = Place(k, x * s, y * s);
            float lit = k.Code == 0 ? 0 : MathF.Round(Glide($"key:{k.Code}:{k.X}", held.Contains(k.Code) ? 1 : 0, 40) * 4) / 4; bool chosen = usable && (waiting && at(id) || !waiting && of.Contains(k.Code));
            var cap = g.Save(); Sink(g, id, r.X, r.Y, r.Width, r.Height, .94f);
            if (lit > 0 || chosen)
                Still(g, $"key:{k.Print}:{k.X}:{string.Join(',', map.On(k.Code))}:{lit}:{chosen}:{waiting}", r.X, r.Y, r.Width, r.Height, 8 * s, (d, l, t) =>
                {
                    using (var p = ArtworkTheme.RoundRect(l - 2 * s, t - 2 * s, r.Width + 4 * s, r.Height + 4 * s, 6 * s)) using (var b = new SolidBrush(KeyTray)) d.FillPath(b, p);
                    KeyCap(d, new(l, t, r.Width, r.Height), k.Code, k.Print, map.On(k.Code).ToArray(), lit, chosen, waiting && usable, u);
                });
            g.Restore(cap);
            if (waiting ? usable : used) AddHit(id, r.X, r.Y, r.Width, r.Height);
        }
    }

    static readonly Color KeyShell = Color.FromArgb(255, 60, 68, 78), KeyEdge = Color.FromArgb(255, 26, 31, 37), KeyTray = Color.FromArgb(255, 42, 48, 55);   // (the controllers' tones: ControllerDrawing.cs)
    // One key: a dark side with its lit top, sunk when it is pressed. What it does in the game is on it, large; its own letter small.
    void KeyCap(Graphics g, RectangleF r, int code, string print, string[] does, float lit, bool chosen, bool open, float u)
    {
        float s = _s, deep = u * .11f * s, down = deep * .8f * lit, round = Math.Min(6 * s, u * .14f * s); bool used = does.Length > 0;
        if (chosen) foreach (var (o, c) in new[] { (5.5f, Color.Black), (4f, Color.FromArgb(255, 255, 222, 66)) }) using (var p = ArtworkTheme.RoundRect(r.X - o * s, r.Y - o * s, r.Width + 2 * o * s, r.Height + 2 * o * s, round + o * s)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        Color top = used || open ? Color.FromArgb(255, 232, 237, 243) : ArtworkTheme.Mix(KeyShell, Color.White, .07f), side = used || open ? Color.FromArgb(255, 146, 157, 169) : KeyEdge;
        if (open && !used) (top, side) = (Color.FromArgb(255, 176, 187, 197), Color.FromArgb(255, 112, 122, 134));
        top = ArtworkTheme.Mix(top, Vivid(PageColor()), lit); side = ArtworkTheme.Mix(side, ArtworkTheme.Mix(Vivid(PageColor()), Color.Black, .45f), lit);
        using (var p = ArtworkTheme.RoundRect(r.X, r.Y + down, r.Width, r.Height - down, round)) using (var b = new SolidBrush(side)) g.FillPath(b, p);
        var face = new RectangleF(r.X + 1.5f * s, r.Y + down + 1 * s, r.Width - 3 * s, r.Height - deep - 1 * s);
        using (var p = ArtworkTheme.RoundRect(face.X, face.Y, face.Width, face.Height, round)) using (var b = new SolidBrush(top)) g.FillPath(b, p);   // (flat, as the controllers' buttons)
        Color ink = lit > .5f ? Color.White : used || open ? OptInk : Color.FromArgb(255, 188, 195, 202);
        bool arrow = code is >= 37 and <= 40;
        void Print(float cx, float cy, float px, Color c)
        {
            if (arrow) { float a = px * .38f; Arrow(g, code - 37, cx, cy, a, c); return; }
            if (print != "") PaintWord(g, print, cx, cy, Math.Min(px, px * (face.Width - 6 * s) / Math.Max(1, WordWidth(print, px))), c);
        }
        if (!used) { Print(face.X + face.Width / 2, face.Y + face.Height / 2, u * .3f * s, ink); return; }
        float small = u * .23f * s, pw = arrow ? small * .8f : Math.Min(WordWidth(print, small), face.Width - 8 * s);
        bool covered = does.Length == 1 && u < 26 && !arrow && face.Width < (Sign(does[0]).Length > 2 ? 4.5f : 2) * u * s;   // (so small that the sign takes the key)
        if (arrow && does is [var way] && (way.Contains("STICK_") || way is "UP" or "DOWN" or "LEFT" or "RIGHT")) covered = true;   // (an arrow with an arrow on it says it once)
        if (!covered) Print(face.X + 5 * s + pw / 2, face.Y + 4 * s + small * .45f, small, ArtworkTheme.Mix(ink, top, .2f));
        float z = u * .5f * s, step = z * 1.12f, cx0 = face.X + face.Width / 2 - (does.Length - 1) * step / 2, cy0 = face.Y + face.Height * .63f;
        if (does.Length * step > face.Width) { z = face.Width / does.Length * .86f; step = z * 1.1f; cx0 = face.X + face.Width / 2 - (does.Length - 1) * step / 2; }
        // (one sign: in the lower right corner, clear of what is printed on the key)
        else if (does.Length == 1 && !covered) { z = u * .47f * s; cx0 = face.Right - 3 * s - (Sign(does[0]) is { Length: > 1 } sign && !does[0].Contains("STICK") ? WordWidth(sign, z * .58f) + z * .45f : z * 1.05f) / 2; cy0 = face.Bottom - 2.5f * s - z / 2; }
        for (int i = 0; i < does.Length; i++) ButtonSign(g, does[i], cx0 + i * step, cy0, z);
    }
    void Arrow(Graphics g, int way, float cx, float cy, float a, Color c) => Poly(g, c, way switch
    { 0 => [(cx - a, cy), (cx + a * .7f, cy - a), (cx + a * .7f, cy + a)], 2 => [(cx + a, cy), (cx - a * .7f, cy - a), (cx - a * .7f, cy + a)], 1 => [(cx, cy - a), (cx + a, cy + a * .7f), (cx - a, cy + a * .7f)], _ => [(cx, cy + a), (cx + a, cy - a * .7f), (cx - a, cy - a * .7f)] });

    static string Sign(string b) => b switch { "PLUS" => "+", "MINUS" => "-", "WALK" => "Walk", "MODX" => "Mod X", "MODY" => "Mod Y", _ => b };
    // The console's button as a sign: a round button with its letter, a stick with the way it is pushed, an arm of the D-pad.
    void ButtonSign(Graphics g, string b, float cx, float cy, float z)
    {
        Color dark = Color.FromArgb(255, 40, 45, 54), stick = Color.FromArgb(255, 236, 190, 50); bool right = b.StartsWith("RSTICK");
        int way = b.EndsWith("LEFT") ? 0 : b.EndsWith("UP") ? 1 : b.EndsWith("RIGHT") ? 2 : b.EndsWith("DOWN") ? 3 : -1;
        void Disc(float r, Color c) { using var br = new SolidBrush(c); g.FillEllipse(br, cx - r, cy - r, 2 * r, 2 * r); }
        if (b.Contains("STICK"))
        {
            Disc(z * .54f, dark); Disc(z * .46f, right ? stick : Vivid(PageColor())); Color c = right ? dark : Color.White;
            if (way >= 0) Arrow(g, way, cx, cy, z * .24f, c); else PaintWord(g, right ? "R" : "L", cx, cy, z * .52f, c);
        }
        else if (way >= 0)
        {
            // (a cross with round ends, as the D-pads drawn on the controllers, and an arrow on the arm that is meant)
            float a = z * .54f, t = a * .37f; using (var br = new SolidBrush(dark))
            {
                using (var r = ArtworkTheme.RoundRect(cx - a, cy - t, 2 * a, 2 * t, t * .45f)) g.FillPath(br, r);
                using (var r = ArtworkTheme.RoundRect(cx - t, cy - a, 2 * t, 2 * a, t * .45f)) g.FillPath(br, r);
            }
            var (dx, dy) = way switch { 0 => (-1, 0), 1 => (0, -1), 2 => (1, 0), _ => (0, 1) }; Arrow(g, way, cx + dx * a * .58f, cy + dy * a * .58f, t * .72f, Color.FromArgb(255, 255, 222, 66));
        }
        else
        {
            string name = Sign(b); bool letter = name.Length == 1 && b is not ("L" or "R"); float px = z * .58f, w = letter ? z : Math.Max(z * 1.1f, WordWidth(name, px) + z * .45f);
            if (letter) Disc(z * .5f, dark); else using (var p = ArtworkTheme.RoundRect(cx - w / 2, cy - z * .42f, w, z * .84f, z * .26f)) using (var br = new SolidBrush(dark)) g.FillPath(br, p);
            PaintWord(g, name, cx, cy, px, Color.White);
        }
    }
}
