// The signs of the buttons, wherever the launcher names one (the help bar, the answers of a question, the keyboard on the screen,
// the top bar, a search box): drawn as they look on the controller that was used last, or as key caps after the keyboard. After the
// mouse there are none. Shapes and colours are drawn here; the letters are the launcher's own.
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

/// <summary>Sideways: a single Joy-Con, whose buttons are known by where they are; Other: a controller of no known make, the same</summary>
internal enum SignSet { Keys, Nintendo, Sideways, Cube, Xbox, Sony, Other }
/// <param name="Control">the control as the pads name it (PadProfile.Sources), or the key</param>
/// <param name="Text">what is printed on it, "" where that is a picture</param>
internal sealed record Sign(SignSet Set, string Control, string Text);

public sealed partial class ClassicSurface
{
    internal static SignSet SignsOf(PadDevice pad) => IsGameCube(pad) ? SignSet.Cube : pad.Type.ToLowerInvariant() switch
    {
        "joyconleft" or "joyconright" => SignSet.Sideways,
        var t when t.StartsWith("switch") || t.StartsWith("joycon") => SignSet.Nintendo,
        var t when t.StartsWith("xbox") => SignSet.Xbox,
        var t when t.StartsWith("ps") => SignSet.Sony,
        _ => SignSet.Other,
    };
    // The control of this pad that is the key of the menus: the other way round from PadMeaning (PadMenu.cs). "": it has none.
    internal static string ControlFor(PadDevice pad, Key key)
    {
        bool cube = IsGameCube(pad), one = SignsOf(pad) == SignSet.Sideways;
        return key switch
        {
            Key.Enter => PadConfirm(pad).Yes, Key.Escape => PadConfirm(pad).Back, Key.Space => "north", Key.F3 => PadSearch(pad), Key.F10 => "start",
            Key.PageUp => cube ? "lefttrigger" : "leftshoulder", Key.PageDown => cube ? "righttrigger" : "rightshoulder",
            Key.Home => cube ? "cstick" : one ? "" : "lefttrigger", Key.End => cube || one ? "" : "righttrigger",   // (the C-stick is one sign for both ways)
            Key.Left => "level", Key.Up => "upright", _ => "",   // (so is the D-pad, or a single Joy-Con's stick)
        };
    }
    /// <summary>the sign of what the player would press for this key; null: the mouse is used, or the controller has no such button</summary>
    Sign? SignFor(Key key)
    {
        if (_used == UsedLast.Keys)
            return key switch { Key.Enter => ReplayReady && !HasPrompt ? "Space" : "Enter", Key.Escape => "Esc", Key.PageUp => "PgUp", Key.PageDown => "PgDn", Key.Delete => "Del", Key.H or Key.S => key.ToString(), Key.Left or Key.Right or Key.Up or Key.Down => key.ToString(), _ => "" } is { Length: > 0 } cap ? new(SignSet.Keys, cap, cap is "Enter" or "Left" or "Right" or "Up" or "Down" ? "" : cap) : null;
        if (StartingGame && PadsTaken) return null;   // (the game has the controllers: none is read here)
        return _used == UsedLast.Pad && _usedPad is { } pad && ControlFor(pad, key) is { Length: > 0 } control ? SignOn(pad, control) : null;
    }
    internal static Sign SignOn(PadDevice pad, string control)
    {
        var set = SignsOf(pad); string type = pad.Type.ToLowerInvariant();
        string text = control switch
        {
            "cstick" => "C",
            "leftshoulder" when set == SignSet.Sideways => "SL", "rightshoulder" when set == SignSet.Sideways => "SR",
            "start" when set == SignSet.Sideways => type == "joyconleft" ? "-" : "+",
            "south" or "east" or "west" or "north" when set is SignSet.Sony or SignSet.Sideways or SignSet.Other => "",
            "start" when set == SignSet.Xbox || type == "ps5" => "",   // (three lines. An old Xbox 360 one has "Start" there, but through XInput the new ones too say that they are one)
            "start" when type == "ps3" || set is SignSet.Cube or SignSet.Other => "Start",
            "leftshoulder" when set == SignSet.Other => "L1", "rightshoulder" when set == SignSet.Other => "R1", "lefttrigger" when set == SignSet.Other => "L2", "righttrigger" when set == SignSet.Other => "R2",
            _ => PadLayout.PrintedOn(pad, control) ?? "",
        };
        return new(set, control, text);
    }

    /// <summary>the sign in words, for a screen reader</summary>
    internal static string SignName(Sign sign) => sign switch
    {
        { Control: "cstick" } => "C-stick",
        { Control: "level" or "upright" } => UiLocale.Text(sign.Set == SignSet.Sideways ? "Left stick" : "D-pad"),
        { Text: "+" } => UiLocale.Text("Plus button"), { Text: "-" } => UiLocale.Text("Minus button"),
        { Text: not "" } => sign.Text,
        { Set: SignSet.Keys } => sign.Control == "Enter" ? "Enter" : UiLocale.Text(sign.Control + " arrow"),
        { Control: "start" } => sign.Set == SignSet.Sony ? "Options" : "Menu",
        { Set: SignSet.Sony } => UiLocale.Text(sign.Control switch { "south" => "Cross", "east" => "Circle", "west" => "Square", _ => "Triangle" }),
        _ => UiLocale.Text(PadProfile.SourceLabel(sign.Control)),
    };

    static bool RoundSign(Sign sign) => sign.Control is "south" or "east" or "west" or "north" or "cstick" or "level" or "upright" || sign.Text is "+" or "-" || sign is { Control: "start", Set: SignSet.Xbox, Text: "" };
    // How wide a sign is that is z high.
    float SignWidth(Sign sign, float z) => MathF.Ceiling(RoundSign(sign) ? z : sign switch
    {
        { Set: SignSet.Keys, Control: "Enter" } => z * 1.3f, { Set: SignSet.Keys, Text: "" } => z,
        { Text: "" } => z * 1.12f,
        { Set: SignSet.Keys } => Math.Max(z, PrintedWidth(sign.Text, z * .46f) + z * .5f),
        { Control: "start" } => PrintedWidth(sign.Text, z * .44f) + z * .62f,
        _ => Math.Max(z * 1.2f, PrintedWidth(sign.Text, z * .52f) + z * .6f),
    });
    void PaintSign(Graphics g, Sign sign, float x, float cy, float z)
    {
        float w = SignWidth(sign, z), edge = Math.Max(1, z * .055f); int room = (int)MathF.Ceiling(edge) + 1;
        var image = Drawn($"sign:{sign.Set}:{sign.Control}:{sign.Text}:{z}", w + 2 * room, z + 2 * room, (d, _, _) => SignBody(d, sign, room, room, w, z, edge));
        g.DrawImage(image, new RectangleF(MathF.Round(x) - room, MathF.Round(cy - z / 2) - room, image.Width, image.Height), _alpha);
    }

    /// <summary>the same sign for the pages of the web view (Browse mods), as the text of an SVG that is `high` pixels high; "": there is none</summary>
    internal string SignSvg(Key key, int high = 26)
    {
        if (SignFor(key) is not { } sign) return "";
        string id = $"{sign.Set}:{sign.Control}:{sign.Text}:{high}"; if (_signSvgs.TryGetValue(id, out var ready)) return ready;
        const int fine = 3; float z = high * fine, w = SignWidth(sign, z), edge = z * .055f; int room = (int)MathF.Ceiling(edge) + 1, wide = (int)w + 2 * room, tall = (int)z + 2 * room;
        using var image = new Bitmap(wide, tall); float was = _alpha; _alpha = 1;
        try { using var g = Graphics.FromImage(image); SignBody(g, sign, room, room, w, z, edge); } finally { _alpha = was; }
        using var points = image.Native.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        string Size(int n) => ((double)n / fine).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        string name = System.Net.WebUtility.HtmlEncode(SignName(sign));
        return _signSvgs[id] = $"<svg xmlns=\"http://www.w3.org/2000/svg\" role=\"img\" aria-label=\"{name}\" width=\"{Size(wide)}\" height=\"{Size(tall)}\" viewBox=\"0 0 {wide} {tall}\"><image width=\"{wide}\" height=\"{tall}\" href=\"data:image/png;base64,{Convert.ToBase64String(points.ToArray())}\"/></svg>";
    }
    readonly Dictionary<string, string> _signSvgs = [];

    static readonly Color SignPale = Color.FromArgb(255, 238, 242, 247);
    // (with a thin dark edge, for the pale boxes: on the black of the help bar it is not seen)
    void SignBody(Graphics g, Sign sign, float x, float y, float w, float z, float edge)
    {
        float cx = x + w / 2, cy = y + z / 2, r = z / 2;
        void Shape(Func<float, (float X, float Y)[]> at, Color c) { Poly(g, OptInk, at(edge)); Poly(g, c, at(0)); }
        void Disc(Color c) => Shape(o => ArcLine(cx, cy, r + o, 0, 360), c);
        void Say(string text, float px, float tx, float ty, Color c) => PaintPrinted(g, text, tx, ty, px, c);

        void Way(float ax, float ay, float size, string to)
        {   // (a triangle that points that way)
            var (dx, dy) = to switch { "Left" => (-1, 0), "Right" => (1, 0), "Up" => (0, -1), _ => (0, 1) };
            Poly(g, OptInk, (ax + dx * size, ay + dy * size), (ax - dx * size * .6f - dy * size, ay - dy * size * .6f + dx * size), (ax - dx * size * .6f + dy * size, ay - dy * size * .6f - dx * size));
        }

        if (sign.Set == SignSet.Keys)
        {   // a key seen from a little below: its top, and its front as a darker line under it
            Shape(o => Plate(x - o, y - o, w + 2 * o, z + 2 * o, z * .2f + o), Color.FromArgb(255, 158, 170, 181));
            Poly(g, SignPale, Plate(x, y, w, z * .86f, z * .2f)); float my = y + z * .43f;
            if (sign.Text != "") { Say(sign.Text, z * .46f, cx, my, OptInk); return; }
            if (sign.Control != "Enter") { Way(cx, my, z * .2f, sign.Control); return; }
            // (Enter's arrow: down, then to the left)
            float a = z * .3f, k = z * .1f, top = my - z * .2f, low = my + z * .1f;
            Poly(g, OptInk, (cx + a - k, top), (cx + a, top), (cx + a, low + k / 2), (cx - a + k, low + k / 2), (cx - a + k, low - k / 2), (cx + a - k, low - k / 2));
            Poly(g, OptInk, (cx - a - k * .4f, low), (cx - a + z * .2f, low - z * .17f), (cx - a + z * .2f, low + z * .17f));
            return;
        }
        if (sign.Control == "cstick")
        {   // yellow, with the two ways it is pushed
            Disc(Color.FromArgb(255, 252, 205, 62)); Say("C", z * .42f, cx, cy, OptInk);
            foreach (int way in new[] { -1, 1 }) Poly(g, OptInk, (cx - z * .13f, cy + way * z * .285f), (cx + z * .13f, cy + way * z * .285f), (cx, cy + way * z * .41f));
            return;
        }
        if (sign.Control is "level" or "upright")
        {   // the D-pad, or a single Joy-Con's stick, with the two ways that are meant
            if (sign.Set == SignSet.Sideways) Disc(SignPale);
            else { float a = z * .185f; Shape(o => [(cx - a - o, y - o), (cx + a + o, y - o), (cx + a + o, cy - a - o), (x + z + o, cy - a - o), (x + z + o, cy + a + o), (cx + a + o, cy + a + o), (cx + a + o, y + z + o), (cx - a - o, y + z + o), (cx - a - o, cy + a + o), (x - o, cy + a + o), (x - o, cy - a - o), (cx - a - o, cy - a - o)], SignPale); }
            if (sign.Control == "level") { Way(cx - z * .31f, cy, z * .11f, "Left"); Way(cx + z * .31f, cy, z * .11f, "Right"); } else { Way(cx, cy - z * .31f, z * .11f, "Up"); Way(cx, cy + z * .31f, z * .11f, "Down"); }
            return;
        }
        if (sign.Text is "+" or "-") { Disc(SignPale); PlusMinus(g, sign.Text, cx, cy, z * .25f, OptInk); return; }
        if (sign.Control == "start")
        {
            if (sign is { Set: SignSet.Xbox, Text: "" }) Disc(SignPale);
            else { float h = sign.Text == "" ? z * .66f : z * .74f; Shape(o => Plate(x - o, cy - h / 2 - o, w + 2 * o, h + 2 * o, h / 2 + o), SignPale); }
            if (sign.Text != "") Say(sign.Text, z * .44f, cx, cy, OptInk);
            else for (int i = -1; i < 2; i++) { float a = z * .21f, k = z * .085f; Poly(g, OptInk, Plate(cx - a, cy + i * z * .165f - k / 2, 2 * a, k, k / 2)); }
            return;
        }
        if (!RoundSign(sign))
        {   // a bumper is low, a trigger as high as it can be; both are round on the side away from the middle, as on the pad
            bool left = sign.Control.StartsWith("left"), low = sign.Control.EndsWith("shoulder"); float h = low ? z * .76f : z * .98f, big = low ? z * .4f : z * .56f, small = z * .17f;
            Shape(o => Plate(x - o, cy - h / 2 - o, w + 2 * o, h + 2 * o, (left ? big : small) + o, (left ? small : big) + o, small + o, small + o), SignPale);
            Say(sign.Text, z * .52f, cx + (left ? 1 : -1) * z * .03f, cy + (low ? 0 : z * .04f), OptInk);
            return;
        }
        switch (sign.Set)
        {
            case SignSet.Xbox:
                Disc(sign.Control switch { "south" => Color.FromArgb(255, 122, 200, 88), "east" => Color.FromArgb(255, 246, 104, 94), "west" => Color.FromArgb(255, 92, 176, 246), _ => Color.FromArgb(255, 250, 202, 58) });
                Say(sign.Text, z * .6f, cx, cy, OptInk); break;
            case SignSet.Cube when sign.Control is "south" or "west":
                if (sign.Control == "south") Disc(Color.FromArgb(255, 0, 134, 108)); else Shape(o => ArcLine(cx, cy, r * .88f + o, 0, 360), Color.FromArgb(255, 208, 38, 50));
                Say(sign.Text, z * (sign.Control == "south" ? .62f : .54f), cx, cy, Color.White); break;
            case SignSet.Cube:
            {   // X and Y are beans round the A: one at its right, one over it
                float to = sign.Control == "east" ? 0 : -90, ring = z * 1.1f, wide = z * .62f, sweep = 19, from = to - sweep / 2;
                var (mx, my) = (cx - ring * MathF.Cos(to * MathF.PI / 180), cy - ring * MathF.Sin(to * MathF.PI / 180));
                (float X, float Y) End(float a) => (mx + ring * MathF.Cos(a * MathF.PI / 180), my + ring * MathF.Sin(a * MathF.PI / 180));
                Shape(o => { float k = wide / 2 + o; var (p, q) = (End(from), End(from + sweep)); return [.. ArcLine(mx, my, ring + k, from, sweep), .. ArcLine(q.X, q.Y, k, from + sweep, 180), .. ArcLine(mx, my, ring - k, from + sweep, -sweep), .. ArcLine(p.X, p.Y, k, from + 180, 180)]; }, SignPale);
                Say(sign.Text, z * .52f, cx, cy, OptInk); break;
            }
            case SignSet.Sony:
            {
                Disc(SignPale); float a = z * .25f, k = z * .095f;
                Color ink = sign.Control switch { "south" => Color.FromArgb(255, 44, 98, 190), "east" => Color.FromArgb(255, 204, 40, 58), "west" => Color.FromArgb(255, 186, 48, 134), _ => Color.FromArgb(255, 0, 128, 104) };
                using var pen = new Pen(ink, k) { LineJoin = LineJoin.Round };
                switch (sign.Control)
                {
                    case "south": g.DrawLine(pen, cx - a * .86f, cy - a * .86f, cx + a * .86f, cy + a * .86f); g.DrawLine(pen, cx - a * .86f, cy + a * .86f, cx + a * .86f, cy - a * .86f); break;
                    case "east": g.DrawEllipse(pen, cx - a, cy - a, 2 * a, 2 * a); break;
                    case "west": using (var p = PolyPath((cx - a * .9f, cy - a * .9f), (cx + a * .9f, cy - a * .9f), (cx + a * .9f, cy + a * .9f), (cx - a * .9f, cy + a * .9f))) g.DrawPath(pen, p); break;
                    default: using (var p = PolyPath((cx, cy - a * 1.18f), (cx + a * 1.1f, cy + a * .7f), (cx - a * 1.1f, cy + a * .7f))) g.DrawPath(pen, p); break;
                }
                break;
            }
            case SignSet.Sideways or SignSet.Other:
                Disc(SignPale);
                foreach (var (b, dx, dy) in new[] { ("north", 0, -1), ("south", 0, 1), ("west", -1, 0), ("east", 1, 0) })
                {
                    bool it = b == sign.Control; float dot = z * (it ? .15f : .1f);
                    Poly(g, it ? OptInk : Color.FromArgb(255, 164, 175, 186), ArcLine(cx + dx * z * .27f, cy + dy * z * .27f, dot, 0, 360));
                }
                break;
            default: Disc(SignPale); Say(sign.Text, z * .62f, cx, cy, OptInk); break;
        }
    }
    static (float X, float Y)[] Plate(float x, float y, float w, float h, float round) => Plate(x, y, w, h, round, round, round, round);
    static (float X, float Y)[] Plate(float x, float y, float w, float h, float tl, float tr, float br, float bl) =>
        [.. ArcLine(x + tl, y + tl, tl, 180, 90, 24), .. ArcLine(x + w - tr, y + tr, tr, 270, 90, 24), .. ArcLine(x + w - br, y + h - br, br, 0, 90, 24), .. ArcLine(x + bl, y + h - bl, bl, 90, 90, 24)];

    // What is printed on a controller or a key, in the names' letters. Never translated: "Start" is a word of the launcher's too.
    (GraphicsPath Path, float W) PrintedPath(string text)
    {
        string key = "printed:" + text; if (_names.TryGetValue(key, out var known)) return (known.Path, known.W);
        var (path, w) = SpacedName(text); var (cap, top) = ArtworkTheme.Caps(FH(100)); _names[key] = (path, w, top, cap); return (path, w);
    }
    float PrintedWidth(string text, float px) => PrintedPath(text).W * px / 100;
    void PaintPrinted(Graphics g, string text, float cx, float cy, float px, Color c)
    {
        var (path, w) = PrintedPath(text); var (cap, top) = ArtworkTheme.Caps(FH(100)); float k = px / 100;
        var st = g.Save(); g.TranslateTransform(cx - w * k / 2, cy - (top + cap / 2) * k); g.ScaleTransform(k, k);
        InkName(g, path, 100, c, 0, Color.Transparent); g.Restore(st);
    }

    // ---- which of them are in the help bar ----

    /// <param name="Keep">how long it stays where there is no room for all: the lowest goes first</param>
    internal sealed record Hint(Sign[] Signs, string What, int Keep);

    // The order they have on every page: confirm, back, what is done to the chosen thing, search, start, then the page. Where there
    // is no room, what one can do without goes first: turning pages (the arrows lead there too), the search, start, then back, which is
    // the same everywhere. What is done to the chosen thing stays: with a controller nothing else on the page tells of it.
    static readonly (Key Key, int Keep)[] HintOrder = [(Key.Enter, 6), (Key.Escape, 5), (Key.Space, 7), (Key.Delete, 7), (Key.H, 4), (Key.F3, 3), (Key.F10, 4), (Key.S, 4), (Key.Left, 3), (Key.Up, 2), (Key.PageUp, 2), (Key.Home, 1)];
    internal Hint[] Hints()
    {
        if (_used == UsedLast.Mouse) return [];
        var does = new Dictionary<Key, string>(); FillHints(does, _used == UsedLast.Pad && _usedPad != null);
        var hints = new List<Hint>();
        foreach (var (key, keep) in HintOrder)
        {
            if (!does.TryGetValue(key, out var what)) continue;
            Key? other = key switch { Key.PageUp => Key.PageDown, Key.Home => Key.End, Key.Left => Key.Right, Key.Up => Key.Down, _ => null };
            Sign[] signs = [.. new[] { SignFor(key), other is { } o ? SignFor(o) : null }.OfType<Sign>()];
            if (signs.Length > 0) hints.Add(new(signs, what, keep));
        }
        return [.. hints];
    }
    void FillHints(Dictionary<Key, string> does, bool pad)
    {
        // (a key or a button is waited for, and the line beside says how to stop that: PaintHelpWithKey. With a controller the key is
        // chosen on the drawn keyboard)
        if (_keyMap?.Capturing != null) { if (pad) (does[Key.Enter], does[Key.Escape]) = ("Select", "Cancel"); return; }
        if (_remap?.Capturing != null) return;
        if (_board != null)
        {
            if (!pad) { does[Key.Enter] = "Done"; does[Key.Escape] = "Cancel"; return; }
            does[Key.Enter] = "Select"; does[Key.Escape] = BoardBacksOut ? "Cancel" : "Delete"; does[Key.F10] = "Done"; if (!_board.Code) does[Key.Space] = "Space bar";
            return;
        }
        if (_folders is { } folders)
        {
            does[Key.Enter] = FolderRowAt(folders) is >= 0 and var row && row < folders.Rows.Count && !folders.Rows[row].File ? "Open" : "Select"; does[Key.Escape] = folders.At == "" ? "Cancel" : "Back";
            if (pad && folders.Ready) does[Key.F10] = folders.Files != null ? "Add" : "Use this folder";
            if (pad && folders.Rows.Count > FolderRows) does[Key.Home] = "Page";
            return;
        }
        if (ReplayReady && !HasPrompt)
        {   // (ReplayArtwork.cs)
            does[Key.Enter] = _replayPlays ? "Pause" : "Play"; does[Key.Escape] = "Back"; does[pad ? Key.Space : Key.H] = "Hitboxes"; does[pad ? Key.F10 : Key.S] = "Stats";
            does[Key.Left] = _replayPlays ? "2 seconds" : "Frame by frame"; does[Key.Up] = "Speed"; does[pad ? Key.Home : Key.PageUp] = "Knockout";
            return;
        }
        if (_sticks?.Measuring == true) { does[Key.Escape] = "Cancel"; return; }
        if (_editRow != null && !HasPrompt) { does[Key.Enter] = "Done"; does[Key.Escape] = "Cancel"; return; }   // (SettingsEdit.cs)
        if (HasPrompt)
        {
            if (pad && StartPress is { } start && start.Id != BackAnswer?.Id) does[Key.F10] = start.Word;   // (one answer: back has told it. The corner of a page is not told here: it stands beside the help bar with its own sign)
            if (PresetPicking && _modal == null)
            {   // (PresetPicker.cs)
                does[Key.Enter] = "Select"; does[Key.Escape] = BackAnswer!.Value.Word; if (_pickShown.Count > _pickRows) does[pad ? Key.Home : Key.PageUp] = "Page";
                return;
            }
            does[Key.Enter] = "Select"; if (BackAnswer is { } answer) does[Key.Escape] = answer.Word;
            return;
        }
        if (StartingGame) { if (StartCanStop && !StartStopping) does[Key.Escape] = "Cancel"; return; }   // (GameStart.cs)
        if (ConfirmHere) does[Key.Enter] = "Select";
        if (IsInstaller)
        {
            if (SetupBack != "") does[Key.Escape] = SetupBack == "setup:tab:0" ? "Back" : _running ? "Stop" : _bootstrapBusy ? "Cancel" : "Back"; else if (pad) does[Key.Escape] = "Quit";
            if (!IsFirstRun) does[Key.PageUp] = "Page";
            if (FirmwareToClear) does[Key.Space] = "Clear";
            if (pad && SetupPage == "log") does[Key.Home] = "Scroll";
            return;
        }
        if (_view != "play" || _playOpen != "") does[Key.Escape] = _view == "mods" && (_modFind != "" || _modFindOn) ? "Clear" : MarketplaceOpen && _marketplaceBack != "" ? _marketplaceBack : _view == "play" && RoomLooking ? "Cancel" : "Back";   // (it empties the search first)
        if (!pad && _view == "settings" && _settingsOpen && !(SettingsSide && _sideColumn) && _openDropdownKey == null) does[Key.PageUp] = "Page";
        bool mod = _view == "mods" && !Busy && _modBar == "" && _openDropdownKey == null && _sel >= ModActionCount && _sel - ModActionCount < _modLines.Count;
        if (ReplayToDelete != null) does[pad ? Key.Space : Key.Delete] = "Delete";   // (ReplaysArtwork.cs)
        if (PresetToDelete != "") does[pad ? Key.Space : Key.Delete] = "Delete"; else if (PresetModPicked >= 0) does[pad ? Key.Space : Key.Delete] = "Take out";   // (PresetsArtwork.cs)
        if (DownloadAct is { Length: > 0 } act) does[pad ? Key.Space : Key.Delete] = act;   // (DownloadsArtwork.cs)
        if (ProgressCancelAct is { Length: > 0 } pAct) does[pad ? Key.Space : Key.Delete] = pAct;   // (ProgressArtwork.cs)
        if (!pad) { if (CanReset) does[Key.Delete] = "Reset"; if (mod) does[Key.Delete] = "Remove"; return; }
        if (CanReset) does[Key.Space] = "Reset";
        if (OnPadPage && !_sticksOpen && !InColumn && !PadsBusy) does[Key.F10] = "Reset all";
        // (Controls: a trigger, like any button the menus have no use for, goes to its own box; a GameCube controller's sign for this key is the C-stick, which does not)
        if (OnPadPage && !_sticksOpen && !InColumn && !PadsBusy && !PadJumps && !OnKeyboard && _usedPad is { } held && !IsGameCube(held)) does[Key.Home] = "Jump";
        if (mod) does[Key.Space] = "Remove";
        if (MarketplaceOpen && _marketplaceAct != "") does[Key.Space] = _marketplaceAct;
        if (mod && !ModsHeld && _modLines[_sel - ModActionCount].Pick) does[Key.F10] = "Versions";
        if (PadQuits) does[Key.F10] = "Quit";
        if (PresetToPlay != null) does[Key.F10] = "Play";   // (PresetsArtwork.cs)
        // (the search is not told here: every page that has one shows its button in the search box)
        if (PadJumps && _view != "mods_browser") does[Key.Home] = "Page";
    }

    // The yellow button that Start presses, and its word: of a box where something is typed, ticked or listed, and of the page's corner.
    // A plain question has none: what is asked there is read first, and Start itself opens one (PadQuits).
    (string Id, string Word)? StartPress
    {
        get
        {
            if (_board != null) return null;   // (the keyboard's Done has a sign of its own: PadBoard.cs)
            if (_folders is { } f) return !f.Ready || f.Files != null && !f.Many ? null : ("folder:use", f.Files != null ? "Add" : "Use this folder");
            if (_modal is { } m) return m.Files is { Count: > 0 } && !m.Loses ? ("modal:yes", m.Yes) : null;
            if (PresetPicking) return _pickOn.Count > 0 ? ("ps:ask:add", "Add") : null;
            if (_presetAsk != "") return PresetNamed ? ("ps:ask:save", "Save") : null;
            if (_checkModsPrompt) return _checkModsUpdates.Count > 0 ? ("check_prompt:install", "Install updates") : null;
            if (_newModsPrompt) return ("newmods:build", _newMods.Count == 1 ? "Add mod" : "Add mods");
            if (HasPrompt || StartingGame || _openDropdownKey != null || _editRow != null) return null;
            return _corner is { On: true } c ? (c.Id, c.Label) : null;
        }
    }
    // The corner is known once its page is painted: before that, Start does not press the one of the page that was left.
    (string, bool, int, bool, int, bool) _cornerPage;
    (string, bool, int, bool, int, bool) PageNow => (_view, IsInstaller, _settingsTab, _settingsOpen, _setupTab, _logTab);
    bool PadStart()
    {
        if (StartPress is not { } start) { if (_modal == null && _presetAsk is "new" or "rename") { Refuse(Key.Right); return true; } return false; }
        if (!HasPrompt && _cornerPage != PageNow) return false;
        if (_settingEdit.IsFocused || RoomFieldFocused || _presetName is { IsFocused: true }) { CommitEdit(); Focus(); }   // (what is typed counts)
        _inputAt = Now; Activate(start.Id); return true;
    }
    /// <summary>the button that has it on it in this frame (for the checks)</summary>
    internal string StartPainted { get; private set; } = "";
    const float StartRoom = 34;   // (what the sign adds to the width of its button)
    bool Signed(string id) => StartPress is { } start && start.Id == id;
    // Start's sign on that button, while a controller is used; returns how wide it is (0: none). mid: x is its middle, not its left edge.
    float PaintStart(Graphics g, string id, float x, float cy, float z, bool mid = false)
    {
        if (_used != UsedLast.Pad || !Signed(id) || SignFor(Key.F10) is not { } sign) return 0;
        float w = SignWidth(sign, z); if (mid) { if (w > 46 * _s) w = SignWidth(sign, z = MathF.Floor(z * 46 * _s / w)); x -= w / 2; }
        PaintSign(g, sign, x, cy, z); StartPainted = id; return w;
    }

    // What back answers in the box that is asked now, and the word on that answer. null: it has to be answered another way.
    (string Id, string Word)? BackAnswer => _modal == null && _presetAsk != "" ? ("ps:ask:cancel", PresetPicking && _pickAll.Count == 0 ? "Close" : "Cancel") : _modal is { } m ? m.BackIsYes || m is { No: "", Mid: "", Also: "", OnYes: null } ? ("modal:yes", m.Yes) : m.No != "" ? ("modal:no", m.No) : ("", "Close")
        : _newModsPrompt ? null : _pluginPrompt ? ("plugin_prompt:cancel", _pluginPromptPlays ? "Cancel" : "Later") : _rebuildPrompt ? ("rebuild_prompt:cancel", "Cancel") : _shaderPrompt ? ("shader_prompt:later", "Later")
        : _updatePrompt ? ("update_prompt:later", "Remind later") : _sharePrompt ? ("share_prompt:cancel", "Close") : _checkModsPrompt ? ("check_prompt:close", "Close") : null;

    // Whether confirm does something where the page stands: not on what is greyed out, nor where nothing is chosen.
    bool ConfirmHere
    {
        get
        {
            if (_openDropdownKey != null) return true;
            if (IsInstaller) return _setupSel is not ("" or "log");
            switch (_view)
            {
                case "play":
                    var choices = PlayChoices; if (choices.Length == 0) return false;
                    string on = choices[Math.Clamp(_sel, 0, choices.Length - 1)];
                    return on != "play:back" && (_playOpen == "" || MenuOf(_playOpen, PlayMenus())?.Items.Any(i => i.Id == on && !i.On) != true);
                case "news": return _news.Count > 0;
                case "mods_browser": return _marketplaceReady && _marketplaceError == "";
                case "setup_modding": return PluginActionIds[Math.Clamp(_sel, 0, PluginActionIds.Length - 1)] is var id && (id == "setup_log" || !_setupModding && !(id == "act:rebuild" && Busy));
                case "mods": return _modBar != "" || (_sel < ModActionCount ? ModActionIds[_sel] != "act:add" || !Busy : _modLines.Count > 0 && (!ModsHeld || _modPart is "remove" or "folder" or "open"));
                case "presets": return (_presetFocus == "" ? _presetFramed : _presetFocus) is var at && at != "" && !at.StartsWith("ps:mod:");
                case DownloadsPage: return false;
                case ProgressPage: return ProgressConfirmHere;
                case "profile": return _fighterPickOpen ? _fighterSel < FighterEntries().Count : _profSel != "";
                case "settings" when _settingsOpen && !InColumn:
                    if (OnPadPage) return _remapFocus != "" && !_cant.ContainsKey(_remapFocus) && (OnKeyboard || _remap?.Ready == true || !_remapFocus.StartsWith("remap:set:"));
                    if (_settingsTabs[_settingsTab].Name is "Update" or "DLC" or "Storage") return _hover != "" && !_cant.ContainsKey(_hover) && (_corner is { On: true } main && main.Id == _hover || _hits.Any(h => h.Id == _hover));   // (the corner is painted after this)
                    var rows = GetVisibleSettings(); return _sel >= 0 && _sel < rows.Length && SettingOn(rows[_sel]);
                default: return !_cant.ContainsKey(_hover);
            }
        }
    }

    /// <summary>what was painted last, where it ends and where it had to (for the checks)</summary>
    internal (Hint[] Shown, float End, float Room) HintsPainted { get; private set; }
    // Paints them and returns where they end (0: there are none). All of them a little smaller before one is left out.
    float PaintHints(Graphics g, float x, float cy, float room)
    {
        float s = _s, k = 1; var hints = Hints().ToList(); HintsPainted = ([], 0, x + room); if (hints.Count == 0) return 0;
        float Px() => 17 * s * k; float Z() => MathF.Round(29 * s * k);
        float Wide(Hint h) => h.Signs.Sum(t => SignWidth(t, Z()) + 4 * s * k) + ArtworkTheme.TextWidth(g, h.What, FB(Px())) + 5 * s * k;
        float Gap() => 21 * s * k; float All() => hints.Sum(Wide) + (hints.Count - 1) * Gap();
        foreach (float less in new[] { 1, .92f, .84f }) { k = less; if (All() <= room) break; }
        while (hints.Count > 1 && All() > room) hints.Remove(hints.MinBy(h => h.Keep)!);
        foreach (var h in hints)
        {
            float at = x; foreach (var sign in h.Signs) { PaintSign(g, sign, at, cy, Z()); at += SignWidth(sign, Z()) + 4 * s * k; }
            ArtworkTheme.Label(g, h.What, FB(Px()), Color.FromArgb(255, 214, 220, 227), at + 2 * s * k, cy - 20 * s, 40 * s);
            x += Wide(h) + Gap();
        }
        HintsPainted = ([.. hints], x - Gap(), HintsPainted.Room);
        return x;
    }

    // A line of the help bar that names the Esc key ("Press a key for A. Esc to cancel."): the key itself stands in it.
    bool PaintHelpWithKey(Graphics g, string text, Font f, Color ink, float x, float y, float h, float room)
    {
        if (_keyMap?.Capturing == null && _remap?.Capturing == null) return false;
        string? word = new[] { "Esc", "\u00c9chap" }.FirstOrDefault(text.Contains); if (word == null) return false;
        int at = text.IndexOf(word, StringComparison.Ordinal); string before = text[..at].TrimEnd(), after = text[(at + word.Length)..].TrimStart(); var key = new Sign(SignSet.Keys, "Esc", "Esc");
        float z = MathF.Round(27 * _s), gap = 7 * _s, w1 = ArtworkTheme.TextWidth(g, before, f, 0, false), w2 = ArtworkTheme.TextWidth(g, after, f, 0, false), w = w1 + w2 + SignWidth(key, z) + (w1 > 0 ? gap : 0) + (w2 > 0 ? gap : 0);
        if (w > room) return false;
        x += (room - w) / 2; if (w1 > 0) { ArtworkTheme.Label(g, before, f, ink, x, y, h); x += w1 + gap; }
        PaintSign(g, key, x, y + h / 2, z); x += SignWidth(key, z) + gap; ArtworkTheme.Label(g, after, f, ink, x, y, h);
        return true;
    }

    // A sign on the corner of a key of the keyboard on the screen. It lies over the edge, so that nothing moves when the player changes
    // from the mouse to a controller. Cancel, and the answers of a box, have none: players know that back does that.
    void PaintBadge(Graphics g, Key key, float x, float y, float z) { if (SignFor(key) is { } sign) PaintSign(g, sign, x - SignWidth(sign, z) * .4f, y, z); }
}
