// The Play page, the launcher's first, as the game's main menu: one large panel for each way to play (without mods, with
// them, HDR and SSBU Arena), the same ones on every system: the last two run on Windows only so far, and say so elsewhere
// (HdrArtwork.cs, ArenaArtwork.cs). A panel opens that way's own
// menu, where its choices are: play, a private room, install and so on.
using System.Drawing;
using System.Globalization;
using Avalonia.Input;
using OpenSmash.Core;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    /// <summary>one choice in a panel's menu (with no Id only shown, as how far a job is); Help is the line about it in the help bar, Tint its own colour in place of the menu's</summary>
    readonly record struct PlayItem(string Id, string Label, string Help, bool Main = false, bool On = true, string? Icon = null, Color? Tint = null);
    /// <summary>a panel and its menu: Line is what the menu says, Percent how far a job is (below 0: none), a bar on the panel</summary>
    sealed record PlayMenu(string Id, string Title, string Help, string Line, PlayItem[] Items, string Detail = "", int Percent = -1);

    string _playOpen = "";   // (the panel whose menu is open; "": all of them)
    string _playWas = "";    // (the panel chosen when Play was left)
    string _playFrom = "";   // (the menu that is being left)
    double _playOpenAt = -9;
    bool _playRows;   // (a narrow window: the panels one under the other)
    bool _launched;  // (one was started before, or chosen)
    bool _lastHdr;   // (the game was last started with HDR)

    PlayMenu[] PlayMenus()
    {
        const string together = "Play with friends by sharing a room code.";
        var menus = new List<PlayMenu>
        {
            new("vanilla", "Vanilla", "Play without mods.", "",
                [new("play:vanilla", "Play", "Start the game without mods and their plugins.", true, !Taken), new("play:vanilla:room", "Private room", together, On: !Taken), new("play:vanilla:pad", "Controls", "Choose what each button does.")]),
            ModdedMenu(together),   // (PlayModded.cs)
        };
        menus.Add(HdrSupported ? HdrMenu() : NotHere("hdr", "HDR"));
        for (int i = 0; i < menus.Count; i++) menus[i] = WhileShut(menus[i]);   // (until every shader is prepared: ShaderProgress.cs)
        if (CompetitiveOn) { menus.Add(menus[0]); menus[0] = ArenaSupported ? RankedMenu() : NotHere("arena", "Ranked"); }   // (Ranked has the large panel, to be noticed; Vanilla takes the last one)
        return menus.ToArray();
    }

    /// <summary>the system this launcher runs on, as the player knows it</summary>
    internal string SystemName = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
    string NotHereYet(string what) => OpenSmash.Launcher.UiLocale.Format("{0} is not on {1} yet. It is coming in a later version.", UiLocaleText(what), SystemName);
    // A way to play that this system does not have yet: its panel is there as on Windows, and its menu says so where Play would be.
    // Nothing in it can be pressed (a choice without an Id), so nothing is looked for, installed, started or remembered.
    PlayMenu NotHere(string id, string title)
    {
        if (id == "arena") (_rankedSays, _rankedJob) = (true, false);   // (PlayRanked.cs: room for the line)
        string says = NotHereYet(title);
        return new(id, title, says, says, [new("", "Not available yet", "", true)]);
    }

    // Every control the arrows reach, in reading order: the panels, or the open menu's choices.
    string[] PlayChoices => PlayMenus() is var menus && (_playOpen == "" ? null : MenuOf(_playOpen, menus)) is { } open
        ? open.Items.Any(i => i.Id != "") ? open.Items.Where(i => i.Id != "").Select(i => i.Id).ToArray() : ["play:back"] : menus.Select(m => "play:open:" + m.Id).ToArray();

    internal void OpenPlayMenu(string id)
    {
        string from = _playOpen; bool back = from != "" && (id == "" || from.StartsWith(id + "/"));
        _playOpen = id; _playFrom = back ? from : ""; _playOpenAt = Now; _hover = ""; _sel = 0; _roomAsking = null;
        if (id == "") _sel = Math.Max(0, Array.IndexOf(PlayChoices, "play:open:" + from));   // (back on the panel it came from)
        else if (back) _sel = Math.Max(0, Array.IndexOf(PlayChoices, WayInto(from)));
    }

    void OpenPlayPage()
    {
        if (!_built) { Navigate("setup"); return; }   // (the game is gone since the launcher opened)
        if (_view == "play" && !IsInstaller)
        {   // (there already: out of the open menu the way Back goes, and nothing on the panels, which would all come in again)
            if (RankedShown) ActionRequested?.Invoke("arena:look");
            if (_playOpen == "") return;
            _playOpen = PanelOf(_playOpen); OpenPlayMenu(""); return;
        }
        Navigate("play");
        if (RankedShown) ActionRequested?.Invoke("arena:look");   // (MainWindow.Arena.cs: the install looked at again)
        if (_playWas == "") PickLastPlayed();
    }
    // The way that was played last, at first the large one, or Vanilla where that is not there yet: confirm twice starts it again. One that was uninstalled since is not it.
    void PickLastPlayed() => _sel = PlayedRanked() ? Math.Max(0, Array.IndexOf(PlayChoices, "play:open:arena")) : !_launched && RankedShown ? 0 : Math.Max(0, Array.IndexOf(PlayChoices, "play:open:" + (!_launched ? "vanilla" : _lastHdr && HdrSupported && HdrStatus().InstalledVersion != null ? "hdr" : _launchMode)));
    // (launch_mode.txt knows nothing of SSBU Arena, whose starts leave their own file: GameStart.cs. The newer one is the last)
    bool PlayedRanked()
    {
        if (!RankedShown || Project == null || Arena.State.Kind == OpenSmash.Core.Arena.ArenaStateKind.NotInstalled) return false;
        try { string ranked = Project.PathIn("build", "work", "start_seconds_ranked.txt"), others = Project.PathIn("build", "launch_mode.txt"); return File.Exists(ranked) && (!File.Exists(others) || File.GetLastWriteTimeUtc(ranked) > File.GetLastWriteTimeUtc(others)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    bool ActivatePlayHit(string id)
    {
        if (id.StartsWith("play:open:")) { OpenPlayMenu(id[10..]); return true; }
        if (StartsGame(id) && StartShut()) return true;   // (ShaderProgress.cs)
        if (ActivateHdr(id) || ActivateRoom(id)) return true;   // (HdrArtwork.cs, PlayRoom.cs)
        switch (id)
        {
            case "play:back": OpenPlayMenu(MenuAbove(_playOpen)); return true;
            case "play:vanilla:pad": OpenFromPlay("vanilla", id, "settings", () => Navigate("remap")); return true;   // (PlayReturn.cs)
            case "play:arena:board": OpenFromPlay("arena", id, "profile", () => { Navigate("profile"); Activate("comp:tab:ranked"); }); return true;
            case "play:vanilla":
            case "play:mods":
                if (!Busy) { SetLaunchMode(id == "play:vanilla" ? "vanilla" : "mods"); ActionRequested?.Invoke("play"); }
                return true;
            case "play:vanilla:room":
            case "play:mods:room": OpenRoomMenu(id == "play:vanilla:room" ? "vanilla" : "mods"); return true;   // (PlayRoom.cs)
            default: return ActivateModded(id) || ActivateRanked(id);   // (PlayModded.cs, ArenaArtwork.cs)
        }
    }

    // Remembered in build/launch_mode.txt.
    internal void SetLaunchMode(string mode)
    {
        if (PrivatePlay != null) return;   // (a private room's start leaves the choice as it was)
        _lastHdr = mode == "hdr";   // (only remembered: Play's own mode stays as it was, as on Windows)
        _launched = true; _playWas = "";
        if (!_lastHdr) _launchMode = mode;
        if (Project == null) return;
        try
        {
            Directory.CreateDirectory(Project.PathIn("build"));
            File.WriteAllText(Project.PathIn("build", "launch_mode.txt"), mode + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (not remembered; still plays)
    }

    // The pointer moves the same selection as the arrows, and it stays there when the pointer goes elsewhere.
    void PlayPointed(string id) { int at = Array.IndexOf(MenuChoices, id); if (at >= 0) _sel = at; }

    bool HandlePlayKey(Key key)
    {
        KeepChoice(PlayMenus());   // (the menu may have changed since it was painted)
        var choices = MenuChoices;
        int n = choices.Length, at = Math.Clamp(_sel, 0, n - 1);
        switch (key)
        {
            case Key.Escape or Key.Back when _roomAsking != null: RoomStop(); break;   // (PlayRoom.cs)
            case Key.Left or Key.Right or Key.Up or Key.Down when _roomAsking != null: Bump(key); break;
            case Key.Back or Key.Delete when CodeOpen: string had = _roomTyped; RoomErase(key == Key.Delete); if (_roomTyped != had) Sound(MenuSound.Erase); break;
            case Key.Escape or Key.Back when _playOpen != "": OpenPlayMenu(MenuAbove(_playOpen)); break;
            case Key.Left or Key.Right when choices[at] == ModdedPresetId && _presets.Presets.Count > 0: NextModdedPreset(key == Key.Left ? -1 : 1); Sound(MenuSound.Move); break;   // (PlayModded.cs: its arrows)
            case Key.Left or Key.Right when choices[at] == DownloadsId: Bump(key); break;   // (as wide as the menu, which leans: its end lies beside the tile over it)
            case Key.Left or Key.Right or Key.Up or Key.Down:
                _sel = !_playSpots.Any(p => p.Id == choices[at]) ? Math.Clamp(at + (key is Key.Left or Key.Up ? -1 : 1), 0, n - 1)   // (not drawn yet: in their order)
                    : Neighbour(_playSpots, choices[at], key) is { } next && Array.IndexOf(choices, next) is >= 0 and var to ? to : at;   // (Moves.cs)
                if (_sel == at) Bump(key);   // (Feel.cs)
                else _lastMove = (choices[at], choices[_sel], key);
                break;
            case Key.Enter:
                string taken = choices.Contains(_hover) ? _hover : choices[at];
                if (JustChanged(taken)) break;
                if (taken == "play:back") { Bump(Key.Right); break; }   // (only something under way is shown: confirm is no way out)
                if (_playOpen != "" && MenuOf(_playOpen, PlayMenus())?.Items.Any(i => i.Id == taken && !i.On) == true) Refuse(Key.Right);   // (not now: the help bar says why)
                else Activate(taken);
                break;
            default: return false;
        }
        _keys = true; _hover = "";
        return true;
    }

    // A menu changes by itself when a job gets to its end: Cancel turns into Play. What is selected stays so as long as it is
    // there, else it is the first choice, and a press meant for what was there a moment ago does nothing.
    string _hadMenu = ""; string[] _hadIds = [], _hadMarks = []; double _hadChanged = -9;
    void KeepChoice(PlayMenu[] menus)
    {
        var open = _playOpen != "" && !_playOpen.Contains('/') ? MenuOf(_playOpen, menus) : null;   // (the private room's pages see to it themselves)
        var items = open?.Items.Where(i => i.Id != "").ToArray() ?? [];
        string[] ids = items.Select(i => i.Id).ToArray(), marks = items.Select(ItemMark).ToArray();
        if (open != null && _hadMenu == open.Id && !(ids.SequenceEqual(_hadIds) && marks.SequenceEqual(_hadMarks)))
        {
            string was = _hadIds.Length == 0 ? "" : _hadIds[Math.Clamp(_sel, 0, _hadIds.Length - 1)];
            _sel = Math.Max(0, Array.IndexOf(ids, was)); _hadChanged = Now;
            if (_playSel == was && Array.IndexOf(_hadIds, was) is >= 0 and var old && Array.IndexOf(ids, was) is >= 0 and var now && _hadMarks[old] != marks[now]) _playSelAt = Now;   // (Ranked's first tile keeps its id: it lights up as a new one all the same)
        }
        (_hadMenu, _hadIds, _hadMarks) = (open?.Id ?? "", ids, marks);
    }
    bool JustChanged(string id) => _view == "play" && !HasPrompt && (Now - _hadChanged < .4 && _hadIds.Contains(id) || Now - _playOpenAt < .6 && Downloads(id));
    // A panel pressed twice at once plays. It is no way to begin a download of gigabytes: that menu has to be seen first.
    bool Downloads(string id) => id == "hdr:install" || id == RankedMain && RankedButtons().FirstOrDefault().Id is "arena:install" or "arena:update" or "arena:retry";

    // Why a choice can't be taken now, in the help bar in place of what it does.
    string WhyNot(PlayItem item) => (item.Icon ?? item.Id) switch
    {
        "hdr:cancel" => "It stops after this step.",
        "arena:signin" => "Finish in the browser.",
        "arena:update" when Arena.PlayBusy => "Close SSBU Arena's game first.",
        "arena:play" or "arena:offline" when Arena.PlayBusy => "Close SSBU Arena's window first.",
        _ => GameRunning ? "Close the game first." : PlayShut && StartsGame(item.Id) ? "Play opens when the shaders are ready." : "OpenSmash is busy: wait for it to finish.",
    };

    // Where the panels or the open menu's choices were last drawn.
    readonly List<(string Id, (float X, float Y)[] At)> _playSpots = [];
    void PlaySpot(string id, (float X, float Y)[] at) => _playSpots.Add((id, at));

    // A panel's colour belongs to its place, whatever lies there: red for the large one, orange for the last.
    Color PanelColor(string id) => PanelOf(id) switch { ModsHome => ModsTeal, "mods" => ModdedBlue, "hdr" => HdrGreen, "vanilla" when CompetitiveOn => PlayOrange, _ => PlayRed };
    float MenuShade(string id) => PanelColor(id) == PlayOrange ? .2f : LookOf(PanelOf(id)).Shade;
    string _playPanel = "";   // (the panel that is selected, or whose menu is open: Play has its colour)
    static float LitShade(Color c) => c == PlayOrange ? .15f : .34f;   // (how much darker the selected panel is towards the picture: orange turns brown sooner than the others)
    static string UiLocaleText(string t) => OpenSmash.Launcher.UiLocale.Text(t);

    // Opening a menu flies into its panel's mark until the mark fills the page: the white shapes behind a menu are the
    // mark's own, very large. Leaving it flies back out.
    const float FlyIn = .36f, FlyOut = .28f;

    void PaintPlayPage(Graphics g, int W, int H)
    {
        float s = _s, top = HeaderH * s, bottom = H - StatusH * s, t = (float)(Now - _playOpenAt);
        using (var b = new SolidBrush(Color.Black)) g.FillRectangle(b, 0, top, W, H - top);
        _playRows = W < 1050 * s;
        _playSpots.Clear();
        var menus = PlayMenus(); KeepChoice(menus);
        bool into = _playFrom == "";
        var menu = (into ? _playOpen : _playFrom) is { Length: > 0 } id ? MenuOf(id, menus) : null;
        float p = Clamp01(t / (into ? FlyIn : FlyOut)), e = p * p * (3 - 2 * p);
        if (menu == null || p >= 1 && !into)
        {
            if (menu != null && _playOpen != "" && MenuOf(_playOpen, menus) is { } above) PaintPlayMenu(g, above, W, top, bottom, true, 1); else PaintPlayPanels(g, menus, W, top, bottom, true);
            return;
        }
        if (p >= 1) { PaintPlayMenu(g, menu, W, top, bottom, true, Clamp01((t - FlyIn) / .16f)); CodeBoardComes(); return; }
        if (!into) e = 1 - e;
        if (H <= (Plain ? 700 : 1500) || g.OnCard) { PaintFlight(g, menus, menu, W, top, bottom, into, p, e); return; }
        // (without a graphics card a very large window, or any but a small one on a slow PC, has more points to fill than it can: what is under way is painted at half the size, which the eye does
        // not catch in a third of a second, and it keeps pace)
        int hw = (W + 1) / 2, hh = (int)MathF.Ceiling((bottom - top) / 2);
        if (_flight == null || _flight.Width != hw || _flight.Height != hh) { _flight?.Dispose(); _flight = new Bitmap(hw, hh); }
        using (var half = Graphics.FromImage(_flight))
        {
            half.ScaleTransform(.5f, .5f); half.TranslateTransform(0, -top);
            using (var b = new SolidBrush(Color.Black)) half.FillRectangle(b, 0, top, W + 2, bottom - top + 2);
            _halfSize = true; PaintFlight(half, menus, menu, W, top, bottom, into, p, e); _halfSize = false;
        }
        g.DrawDoubled(_flight, 0, top);
    }
    Bitmap? _flight;

    void PaintFlight(Graphics g, PlayMenu[] menus, PlayMenu menu, int W, float top, float bottom, bool into, float p, float e)
    {
        // the way from the mark on the panel, or on the tile of the menu above, to the mark behind the menu, about the one point that stays where it is
        var above = MenuAbove(menu.Id) is { Length: > 0 } up ? MenuOf(up, menus) : null;
        var from = above == null ? PanelMark(menus, Array.FindIndex(menus, m => m.Id == menu.Id), W, top, bottom) : TileMark(above, WayInto(menu.Id), W, top, bottom);
        var way = from.Back.Then(MenuMark(menu.Id, W, top, bottom));
        float k = way.Scale, turn = MathF.Atan2(way.B, way.A), d = (1 - way.A) * (1 - way.A) + way.B * way.B;
        float fx = ((1 - way.A) * way.X - way.B * way.Y) / d, fy = ((1 - way.A) * way.Y + way.B * way.X) / d;
        float now = MathF.Pow(k, e), ca = now * MathF.Cos(turn * e), sa = now * MathF.Sin(turn * e);
        var eye = new Turn(ca, sa, fx - ca * fx + sa * fy, fy - sa * fx - ca * fy);
        if (into && WindowFrame.OnCard && _sentFor != _playOpenAt)
        {   // (all of them in the frame where the menu appears took the card a tenth of a second)
            _sentFor = _playOpenAt; var (help, on, at) = (_help, _playSel, _playSelAt); _warmLeft = false; SendMenu(menu, W, top, bottom, true); (_help, _playSel, _playSelAt) = (help, on, at);
        }
        var clip = g.Save();
        g.SetClip(new RectangleF(0, top, W, bottom - top)); g.Moving = true;
        // (the panel's light gives way to the menu's darker colour, with the mark still white in it)
        float seen = Clamp01((e - .42f) / .2f), over = ArtworkTheme.Ease(Clamp01((e - .35f) / .3f));
        var st = g.Save();
        if (above != null)
        {
            if (over < 1) { g.MultiplyTransform(eye.Matrix); PaintMenuField(g, above.Id, PanelColor(above.Id), W, top, bottom); PaintPlayMenu(g, above, W, top, bottom, false, 1, WayInto(menu.Id)); }
        }
        else if (over < 1 || !into) { g.MultiplyTransform(eye.Matrix); PaintPlayPanels(g, menus, W, top, bottom, !into, menu.Id, over >= 1); }   // (hidden: only where a click would land)
        g.Restore(st);
        if (over > 0)
        {
            float alpha = _alpha; _alpha = over;
            // (the menu's own ground, which stays where it is while its tiles fly in: no edge of theirs is seen)
            g.DrawImage(FieldImage("menu:" + PanelOf(menu.Id), PanelColor(menu.Id), W, bottom - top, 91, MenuShade(menu.Id)), new RectangleF(0, top, W, bottom - top), _alpha);
            _alpha = alpha;
            DrawMark(g, LookOf(menu.Id).Behind ?? menu.Id, from.Then(eye).At, Color.White);
        }
        if (seen > 0)
        {
            st = g.Save(); g.MultiplyTransform(way.Back.Then(eye).Matrix);
            float alpha = _alpha; _alpha = seen; PaintPlayMenu(g, menu, W, top, bottom, false, into ? 0 : 1 - Clamp01(p / .3f)); _alpha = alpha;
            g.Restore(st);
        }
        g.Restore(clip); g.Moving = false;
    }

    // How far a shape reaches to the left and to the right at a height.
    static (float L, float R) Across((float X, float Y)[] at, float y)
    {
        float l = float.MaxValue, r = float.MinValue;
        for (int k = 0; k < at.Length; k++)
        {
            var (p, q) = (at[k], at[(k + 1) % at.Length]);
            if (p.Y > y == q.Y > y) continue;
            float x = p.X + (y - p.Y) / (q.Y - p.Y) * (q.X - p.X);
            l = Math.Min(l, x); r = Math.Max(r, x);
        }
        return (l, r);
    }

    // A slanted panel takes clicks where it is drawn: in slices, since a hit is a rectangle.
    void AddPolyHit(string id, (float X, float Y)[] at)
    {
        const int slices = 12;
        float y0 = at.Min(p => p.Y), h = (at.Max(p => p.Y) - y0) / slices;
        for (int i = 0; i < slices; i++)
        {   // (no wider than the panel at the slice's top and bottom, so that it never reaches the next panel)
            var (a, b) = (Across(at, y0 + (i + .01f) * h), Across(at, y0 + (i + .99f) * h));
            float l = Math.Max(a.L, b.L), r = Math.Min(a.R, b.R);
            if (r > l) AddHit(id, l, y0 + i * h, r - l, h);
        }
    }

    // ---- the panels ----
    // Round a picture of what is selected, two over two, or one under the other in a narrow window. The selected panel has a
    // white frame that runs into the picture's; the others keep to their own colour, names included.
    const float DiscR = 128, DiscWhite = 145, DiscBlack = 166, DiscJoin = 14;   // (DiscJoin: how much wider the white is where the selected panel is, as in the game)
    static (float X, float Y)[] PanelShape(int i, int n, float W, float top, float bottom, float s, bool rows)
    {
        float full = bottom - top, gap = 22 * s, v = full / 616;
        if (rows) { float g = 12 * s, h = (full - g * (n - 1)) / n, y = top + i * (h + g); return [(0, y), (W, y), (W, y + h), (0, y + h)]; }
        (float X, float Y)[] Box(float l, float t, float r, float b) => [(l * W, top + t * v), (r * W, top + t * v), (r * W, top + b * v), (l * W, top + b * v)];
        float half = gap / 2 / W, line = gap / 2 / v;
        return (n, i) switch
        {
            ( < 3, 0) => Box(0, 0, .5f - half, 616), ( < 3, _) => Box(.5f + half, 0, 1, 616),
            (_, 0) => Box(0, 0, .53f - half, 352 - line), (_, 1) => Box(.53f + half, 0, 1, (n == 3 ? 352 : 282) - line),
            (3, _) => Box(0, 352 + line, 1, 616),
            (_, 2) => Box(0, 352 + line, .465f - half, 616), _ => Box(.465f + half, 282 + line, 1, 616),
        };
    }
    static (float X, float Y) DiscAt(int n, float W, float top, float bottom) => (W * .5f, top + (bottom - top) * (n < 3 ? .5f : .52f));

    // Where a panel's mark is, and how the name lies under it.
    (Turn Mark, float NameX, float NameY, float Px, float Room, bool Row) PanelWords(PlayMenu[] menus, int i, float W, float top, float bottom)
    {
        float s = _s;
        var at = PanelShape(i, menus.Length, W, top, bottom, s, _playRows);
        float l = at[0].X, r = at[1].X, t = at[0].Y, b = at[2].Y, h = b - t;
        if (_playRows)
        {
            float z = Math.Min(h * .5f, 64 * s), x = 70 * s;
            return (new(z / 48, 0, x, t + (h - z) / 2), x + z + 22 * s, t + h / 2 - (menus[i].Percent < 0 ? 0 : 7 * s), Math.Min(42 * s, h * .32f), W - x * 2 - z - 22 * s, true);
        }
        var (dx, _) = DiscAt(menus.Length, W, top, bottom);
        bool wide = menus.Length == 3 && i == 2;
        if (wide)
        {   // (under the picture: the mark beside the name)
            float under = DiscAt(3, W, top, bottom).Y + DiscBlack * s, z = Math.Min(58 * s, (b - under) * .5f), name = z * .95f, all = z + 18 * s + NameWidth(UiLocaleText(menus[i].Title), name), from = (W - all) / 2, mid = (under + b) / 2 - 2 * s;
            return (new(z / 48, 0, from, mid - z / 2), from + z + 18 * s, mid - (menus[i].Percent < 0 ? 0 : 10 * s), name, W * .5f, true);
        }
        if ((l + r) / 2 < dx) r = dx - (DiscBlack - 14) * s;
        else l = dx + (DiscBlack - 14) * s;
        h = b - t;
        // (the first way to play is the large one, as Smash is; everything is measured on the letters themselves, not on their lines)
        // (and the last of four, larger than the two beside it, has a larger name too)
        bool main = i == 0 && menus.Length > 2, last = i == 3;
        float px = main ? Math.Min(100 * s, h * .3f) : last ? Math.Min(86 * s, h * .27f) : Math.Min(68 * s, h * .25f), cap = px * .73f, mark = px * (main ? 1.25f : 1.35f), gap = px * (main ? .34f : .3f), line = menus[i].Percent < 0 ? 0 : 34 * s;
        float cx = (l + r) / 2 + (main ? 22 : last ? -14 : l < dx ? 10 : -4) * s, y = t + (h - mark - gap - cap - line) / 2 - 2 * s;
        float middle = y + mark + gap + cap / 2, room = r - l - 40 * s;
        if (main)
        {   // (its name ends clear of the black ring: at the letters' height nearest to the picture's middle)
            float w = Math.Min(room, NameWidth(menus[i].Title, px)), off = Math.Max(0, Math.Abs(middle - DiscAt(menus.Length, W, top, bottom).Y) - cap / 2), ring = dx - MathF.Sqrt(Math.Max(0, DiscBlack * DiscBlack * s * s - off * off));
            float over = cx + w / 2 + 18 * s - ring;
            if (over > 0)
            {   // (mostly smaller: on its other side lies the white of the panel, when it is chosen)
                float move = over * .3f; cx -= move; room = Math.Min(room, Math.Max(w * .8f, w - 2 * (over - move)));
            }
        }
        return (new(mark / 48, 0, cx - mark / 2, y), cx, middle, px, room, false);
    }
    Turn PanelMark(PlayMenu[] menus, int i, float W, float top, float bottom) => PanelWords(menus, i, W, top, bottom).Mark;

    string _playSel = ""; double _playSelAt = -9;   // (what is selected, and since when)
    float Selected(string id, bool still)
    {   // (not `still`: on the way to a menu or back, when nothing lights up)
        if (!still) (_playSel, _playSelAt) = ("", Now);
        else if (id != _playSel) (_playSelAt, _playSel) = (_playSel == "" || _calm ? -9 : Now, id);
        return still ? (float)(Now - _playSelAt) : 9;
    }

    // The last of four panels reaches under the first one behind the picture: there a click is the first one's.
    static (float X, float Y)[] BesideFirst((float X, float Y)[] at, (float X, float Y)[] first) =>
        [(first[2].X, at[0].Y), at[1], at[2], at[3], (at[3].X, first[2].Y), first[2]];

    void PaintPlayPanels(Graphics g, PlayMenu[] menus, int W, float top, float bottom, bool live, string? chosen = null, bool hidden = false)
    {
        float s = _s, t = (float)(Now - Math.Max(_viewAt, 0)), k = 14 * s;
        int n = menus.Length;
        string at = chosen != null ? "play:open:" + chosen : _hover.StartsWith("play:open:") ? _hover : "play:open:" + menus[Math.Clamp(_sel, 0, n - 1)].Id;
        int sel = Math.Max(0, Array.FindIndex(menus, m => "play:open:" + m.Id == at));
        float since = Selected("play:open:" + menus[sel].Id, chosen == null); _playPanel = menus[sel].Id;
        if (live) _help = UiLocaleText(menus[sel].Help);
        var (cx, cy) = DiscAt(n, W, top, bottom);
        float In(int i) => ArtworkTheme.Ease(Clamp01((t - .05f - i * .04f) / .34f));   // (the panels come in from the page's edges)
        var page = new RectangleF(0, top, W, bottom - top);
        string state = "panels:" + CompetitiveOn + OpenSmash.Launcher.UiLocale.Language + _playRows + string.Join('|', menus.Select(m => m.Id + (m.Percent >= 0)));
        Bitmap Resting() => PageImage(state, W, top, bottom, to =>
        {
            using (var b = new SolidBrush(Color.Black)) to.FillRectangle(b, page);
            for (int i = 0; i < n; i++)
            {
                PaintPanel(to, menus, i, PanelShape(i, n, W, top, bottom, s, _playRows), W, top, bottom, false, 9, cx, cy);
                PaintPanelWords(to, menus, i, W, top, bottom, false, 9);
            }
        });
        if (live) for (int i = 0; i < n; i++) { var shape = PanelShape(i, n, W, top, bottom, s, _playRows); AddPolyHit("play:open:" + menus[i].Id, n == 4 && i == 3 && !_playRows ? BesideFirst(shape, PanelShape(0, n, W, top, bottom, s, false)) : shape); PlaySpot("play:open:" + menus[i].Id, shape); }
        if (hidden) return;
        if (live)
        {   // (PlayScenes.cs: the ones behind the menus, and those of the lit panels)
            IEnumerable<(string, Color, float, float, int, float)> Fields()
            {
                for (int i = 0; i < n; i++)
                {
                    var c = PanelColor(menus[i].Id); var box = PanelShape(i, n, W, top, bottom, s, _playRows);
                    yield return (menus[i].Id + "+", c, box[1].X - box[0].X - 2 * k, box[2].Y - box[0].Y - 2 * k, 40 + i * 13, LitShade(c));
                    yield return ("menu:" + menus[i].Id, c, W, bottom - top, 91, MenuShade(menus[i].Id));
                }
                yield return ("menu:" + ModsHome, PanelColor(ModsHome), W, bottom - top, 91, MenuShade(ModsHome));   // (the Mods tab's: ModsMenu.cs)
            }
            FieldsEarly(Fields().ToArray(), W + "x" + bottom + ":" + n + _playRows);
        }
        // (the pictures: all of it with the panel selected, and that panel alone, which comes in from the side)
        bool come = t <= .05f + (n - 1) * .04f + .35f;
        Bitmap Whole() => PageImage(state + "+" + at, W, top, bottom, to =>
        {   // (as it is once everything has come in, however far that is)
            var now = (t, come, _lead); (t, come, _lead) = (9, false, 0);
            to.DrawImage(Plate(), page); PaintPanelWords(to, menus, sel, W, top, bottom, true, 9); if (!_playRows) Pour(to, 9, DiscR * s, PanelShape(sel, n, W, top, bottom, s, _playRows));
            (t, come, _lead) = now;
        });
        Bitmap Alone() => WindowFrame.OnCard ? Part("+only+", Around(false), to => Panel(to, 9)) : PageImage(state + "+only+" + at, W, top, bottom, to => Panel(to, 9));
        // (what a graphics card holds are its own copies, so there only what differs from Resting() has one for each panel: the selected
        // panel with the middle, not the whole page three times over)
        RectangleF Around(bool middle)
        {
            var own = PanelShape(sel, n, W, top, bottom, s, _playRows); float l = own[0].X - 6 * s, u = own[0].Y - 6 * s, r = own[1].X + 6 * s, d = own[2].Y + 6 * s, m = (DiscBlack + 2) * s;
            if (middle && !_playRows) (l, u, r, d) = (Math.Min(l, cx - m), Math.Min(u, cy - m), Math.Max(r, cx + m), Math.Max(d, cy + m));
            // (whole points from the page's top, as Resting() has them: off by a part of one, a row of what is below shows at an edge)
            (l, u, r, d) = (MathF.Floor(Math.Max(l, 0)), top + MathF.Floor(Math.Max(u - top, 0)), MathF.Ceiling(Math.Min(r, W)), top + MathF.Ceiling(Math.Min(d, bottom) - top));
            return new(l, u, r - l, d - u);
        }
        Bitmap Part(string name, RectangleF of, Action<Graphics> paint) => Drawn(state + name + at, of.Width, of.Height, (to, _, _) =>
        {
            var now = (t, come, _lead); (t, come, _lead) = (9, false, 0);
            to.TranslateTransform(-of.X, -of.Y); paint(to);
            (t, come, _lead) = now;
        });
        Bitmap Chosen() => Part("+plate+", Around(true), to => Front(to, 9, true));
        Bitmap Named() => Part("+", Around(true), to => { to.DrawImage(Chosen(), Around(true)); PaintPanelWords(to, menus, sel, W, top, bottom, true, 9); if (!_playRows) Pour(to, 9, DiscR * s, PanelShape(sel, n, W, top, bottom, s, _playRows)); });
        void DrawWhole(Graphics to)
        {
            if (!WindowFrame.OnCard) { to.DrawImage(Whole(), page, _alpha); return; }
            to.DrawImage(Resting(), page, _alpha); to.DrawImage(Named(), Around(true), _alpha);
        }
        void DrawPlate(Graphics to)
        {
            if (!WindowFrame.OnCard) { to.DrawImage(Plate(), page, _alpha); return; }
            to.DrawImage(Resting(), page, _alpha); to.DrawImage(Chosen(), Around(true), _alpha);
        }
        // (the same without the panel's name, for the moment after a move)
        Bitmap Plate() => PageImage(state + "+plate+" + at, W, top, bottom, to =>
        {
            var now = (t, come, _lead); (t, come, _lead) = (9, false, 0);
            to.DrawImage(Resting(), page); Front(to, 9, true);
            (t, come, _lead) = now;
        });
        void WarmPlates()
        {   // (one at a time while nothing moves, so that no move waits for its picture)
            if (!Awake || StartingGame || !PlayRoom(W, bottom - top, 2)) return;
            var now = (sel, at);
            foreach (var m in menus)
            {
                at = "play:open:" + m.Id; if (!WindowFrame.OnCard && _scenes.Keys.Any(k => k.Item1 == state + "+plate+" + at) || !WarmOnce(at)) continue;   // (the card may have let go of it)
                sel = Array.IndexOf(menus, m); if (WindowFrame.OnCard) CardPictures.Want(Chosen()); else Plate();
                (sel, at) = now; return;
            }
            (sel, at) = now;
            if (WarmOnce("+only+" + at)) CardPictures.Want(Alone());   // (for when Play is come back to)
        }
        float Slide(int i, (float X, float Y)[] shape) => MathF.Round((_playRows || (shape[0].X + shape[1].X) / 2 < cx - 1 ? -1 : 1) * (1 - In(i)) * W * .55f);   // (whole pixels, so that a picture is only copied)
        if (live && _entering && Awake && PlayRoom(W, bottom - top, 2)) { if (WindowFrame.OnCard) { Resting(); Named(); } else Whole(); }   // (made with the first frame, not in the middle of the opening)
        bool still = !live || !Moving("play:open:" + menus[sel].Id);   // (Feel.cs)
        if (!come && since > .3f && still)
        {   // (at rest, or flown into: one picture of it all)
            if (live) _playKept = (state, state + "+only+" + at);
            DrawWhole(g); PaintPanelBars(g, menus, W, top, bottom, _ => 0);
            if (live && !_playRows && Drift(since - .5f) is var drift && drift != 0) Pour(g, since, DiscR * s, PanelShape(sel, n, W, top, bottom, s, false), drift);
            if (live && !_playRows && !Plain) IdleLight(g, cx, cy, DiscR * s, (float)(Now - Math.Max(_playSelAt, _viewAt)));   // (Feel.cs)
            if (live && chosen == null && since > (CardPictures.Ready ? .15f : .4f) && !WarmMenu(menus[sel], W, top, bottom)) WarmPlates();   // (one thing a frame)
            return;
        }
        if (!come && live && Nudge == (0, 0) && Down(at))
        {   // (held down: its mark and name sink in)
            var own = PanelShape(sel, n, W, top, bottom, s, _playRows); float mx = (own[0].X + own[1].X) / 2, my = (own[0].Y + own[2].Y) / 2;
            g.DrawImage(Plate(), page, _alpha);
            var st = g.Save(); g.TranslateTransform(mx * .08f, my * .08f); g.ScaleTransform(.92f, .92f); PaintPanelWords(g, menus, sel, W, top, bottom, true, 9); g.Restore(st);
            if (!_playRows) Pour(g, 9, DiscR * s, own);
            PaintPanelBars(g, menus, W, top, bottom, _ => 0);
            return;
        }
        if (!come && since <= .3f && live && Nudge == (0, 0) && !Down(at) && Flash(at) <= 0)
        {   // (a move: only the name, the flash and the picture's colour change)
            DrawPlate(g);
            var own = PanelShape(sel, n, W, top, bottom, s, _playRows); float white = .5f * (1 - since / .14f);
            if (white > 0) using (var beside = new GraphicsPath()) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, white))))
            {
                var inside = g.Save(); g.SetClip(new RectangleF(own[0].X + k, own[0].Y + k, own[1].X - own[0].X - 2 * k, own[2].Y - own[0].Y - 2 * k));
                beside.Holes(); beside.AddRectangle(new RectangleF(0, top, W, bottom - top)); if (!_playRows) beside.AddEllipse(new RectangleF(cx - (DiscWhite + DiscJoin) * s, cy - (DiscWhite + DiscJoin) * s, 2 * (DiscWhite + DiscJoin) * s, 2 * (DiscWhite + DiscJoin) * s));
                g.FillPath(b, beside); g.Restore(inside);
            }
            PaintPanelWords(g, menus, sel, W, top, bottom, true, since);
            if (!_playRows) Pour(g, since, DiscR * s, own);
            PaintPanelBars(g, menus, W, top, bottom, _ => 0);
            return;
        }
        if (!come) g.DrawImage(Resting(), page, _alpha);
        else for (int i = 0; i < n; i++)
        {
            if (i == sel) continue;
            var shape = PanelShape(i, n, W, top, bottom, s, _playRows); var st = g.Save();
            g.TranslateTransform(Slide(i, shape), 0);
            g.SetClip(new RectangleF(shape[0].X, shape[0].Y, shape[1].X - shape[0].X, shape[2].Y - shape[0].Y));
            g.DrawImage(Resting(), page, _alpha); g.Restore(st);
        }
        Front(g, since);
        PaintPanelBars(g, menus, W, top, bottom, i => Slide(i, PanelShape(i, n, W, top, bottom, s, _playRows)) + (live && i == sel ? Nudge.X : 0));

        void Panel(Graphics g, float since, bool bare = false)
        {
            PaintPanel(g, menus, sel, PanelShape(sel, n, W, top, bottom, s, _playRows), W, top, bottom, true, since, cx, cy);
            if (!bare) PaintPanelWords(g, menus, sel, W, top, bottom, true, since);
        }
        // the selected panel, and the picture in the middle, its frame joined to the panel's
        void Front(Graphics g, float since, bool bare = false)
        {
        var own = PanelShape(sel, n, W, top, bottom, s, _playRows);
        void Disc(float r, Color c) { using var b = new SolidBrush(A(c)); g.FillEllipse(b, cx - r, cy - r, 2 * r, 2 * r); }
        var (dx, dy) = live ? Nudge : (0, 0);
        var aside = g.Save(); g.TranslateTransform(Slide(sel, own) + dx, dy);
        if (come && live && !bare)
        {   // (its picture comes in, lit up at first when it was not the selected one before)
            g.SetClip(new RectangleF(own[0].X - 6 * s, own[0].Y - 6 * s, own[1].X - own[0].X + 12 * s, own[2].Y - own[0].Y + 12 * s));
            g.DrawImage(Alone(), WindowFrame.OnCard ? Around(false) : page, _alpha); float lit = .5f * (1 - since / .14f);
            if (lit > 0) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, lit)))) g.FillRectangle(b, own[0].X, own[0].Y, own[1].X - own[0].X, own[2].Y - own[0].Y);
        }
        else if (live && !bare && since > .3f && !WindowFrame.OnCard && !Down(at) && Flash(at) <= 0)
        {   // (nudged at the edge: its picture is moved, by whole points. Painted anew in each frame it took one processor 30 ms)
            g.TranslateTransform(MathF.Round(dx) - dx, MathF.Round(dy) - dy); g.DrawImage(Alone(), page, _alpha);
        }
        else Panel(g, since, bare);
        g.Restore(aside);
        if (_playRows) return;
        if (since > .3f && come && t >= .3f && In(sel) >= 1)
        {   // (the middle is as it stays)
            using var all = new GraphicsPath(); all.AddEllipse(new RectangleF(cx - DiscBlack * s, cy - DiscBlack * s, 2 * DiscBlack * s, 2 * DiscBlack * s));
            var st = g.Save(); g.SetClip(all, CombineMode.Intersect); DrawWhole(g); g.Restore(st);
            return;
        }
        float pop = ArtworkTheme.Ease(Clamp01((t + _lead) / .3f)), rr = DiscR * s * (_lead > 0 ? 1 : .7f + .3f * pop);
        var landing = g.Save();
        if (live && _lead > 0 && Lead < .4f)
        {   // (the launcher opens: the picture lands on the empty page, Feel.cs)
            float k = Math.Max(.01f, .3f + .7f * Land(Lead / .34f)); g.TranslateTransform(cx - cx * k, cy - cy * k); g.ScaleTransform(k, k); _alpha = Clamp01(Lead / .1f);
        }
        if (pop < 1 || In(sel) < 1) Disc(DiscBlack * s, Color.Black);
        else
        {   // (black round it everywhere but where the selected panel is)
            var st = g.Save();
            using (var ring = new GraphicsPath()) { ring.AddEllipse(new RectangleF(cx - DiscBlack * s, cy - DiscBlack * s, 2 * DiscBlack * s, 2 * DiscBlack * s)); foreach (int i in Enumerable.Range(0, n).Where(i => i != sel)) { var o = PanelShape(i, n, W, top, bottom, s, false); var keep = g.Save(); g.SetClip(new RectangleF(o[0].X, o[0].Y, o[1].X - o[0].X, o[2].Y - o[0].Y)); using (var b = new SolidBrush(Color.Black)) g.FillPath(b, ring); g.Restore(keep); } }
            g.Restore(st);
        }
        Color rim = Rim(PanelColor(menus[sel].Id));
        Disc(DiscWhite * s + 4 * s, rim); Disc(DiscWhite * s, Color.White);
        if (In(sel) >= 1)
        {   // (the white of both frames run together: the rim shows only outside the panel)
            var st = g.Save(); g.SetClip(new RectangleF(own[0].X, own[0].Y, own[1].X - own[0].X, own[2].Y - own[0].Y)); Disc((DiscWhite + DiscJoin) * s, Color.White); g.Restore(st);
            // (and the game's small arrow in it, that points at the panel)
            float ax = (own[0].X + own[1].X) / 2 - cx, ay = (own[0].Y + own[2].Y) / 2 - cy, al = Math.Max(1, MathF.Sqrt(ax * ax + ay * ay)); (ax, ay) = (ax / al, ay / al);
            float foot = (DiscR + 4) * s, tip = (DiscWhite + 11) * s, half = 7 * s;   // (longer than wide: its tip has to be told from its foot)
            Poly(g, Color.Black, (cx + ax * tip, cy + ay * tip), (cx + ax * foot - ay * half, cy + ay * foot + ax * half), (cx + ax * foot + ay * half, cy + ay * foot - ax * half));
        }
        if (!bare) Pour(g, since, rr, own);
        if (live && _lead > 0 && Lead < .4f) _alpha = 1;
        if (live && _lead > 0) LandingLight(g, cx, cy, DiscWhite * s);   // (Feel.cs)
        g.Restore(landing);
        }
        // the picture in the middle, in the selected panel's colour
        void Pour(Graphics g, float since, float rr, (float X, float Y)[] own, float drift = 0)
        {
            using var round = new GraphicsPath();
            round.AddEllipse(new RectangleF(cx - rr, cy - rr, 2 * rr, 2 * rr));
            var st = g.Save(); g.SetClip(round, CombineMode.Intersect);
            string before = _discOld; if (menus[sel].Id != _discNow) { (_discOld, _discNow) = (_discNow, menus[sel].Id); before = _discOld; }
            float swap = Clamp01(since / .16f), z = 2 * rr;
            var full = new RectangleF(cx - rr, cy - rr, z, z);
            if (swap < 1 && before != "" && before != menus[sel].Id)
            {   // (the new colour comes in from the selected panel's side, behind a white edge; one faded over the other turns grey halfway)
                g.DrawImage(SceneImage(PanelColor(before), DiscR * 2 * s, DiscR * 2 * s), full, _alpha);
                float ax = (own[0].X + own[1].X) / 2 - cx, ay = (own[0].Y + own[2].Y) / 2 - cy, al = Math.Max(1, MathF.Sqrt(ax * ax + ay * ay)); (ax, ay) = (ax / al, ay / al);
                float at = rr * (1 - 2 * ArtworkTheme.Ease(swap)), far = 3 * rr;
                PointF[] Side(float d) => [new(cx + ax * d - ay * far, cy + ay * d + ax * far), new(cx + ax * d + ay * far, cy + ay * d - ax * far), new(cx + ax * far + ay * far, cy + ay * far - ax * far), new(cx + ax * far - ay * far, cy + ay * far + ax * far)];
                using (var white = new SolidBrush(A(Color.White))) g.FillPolygon(white, Side(at - 10 * s));
                using var part = new GraphicsPath(); part.AddPolygon(Side(at)); g.SetClip(part, CombineMode.Intersect);
            }
            g.DrawImage(SceneImage(PanelColor(menus[sel].Id), DiscR * 2 * s, DiscR * 2 * s, mark: drift == 0), full, _alpha);
            if (drift != 0) FloatingMark(g, PanelColor(menus[sel].Id), full.X, full.Y, z, z, .5f, .86f, drift);
            g.Restore(st);
        }
    }
    // The selected panel's menu is drawn ahead, so that flying into it does not wait for it.
    bool WarmMenu(PlayMenu m, int W, float top, float bottom)
    {
        if (StartingGame) return false;   // (Memory.cs: the game needs the room)
        if (_warm == m.Id + W + m.Items.Length || !PlayRoom(W, bottom - top, 4)) return false;
        var (help, on, at) = (_help, _playSel, _playSelAt);
        (_warming, _warmLeft, _drawing) = (true, false, 0);   // (a few pictures in each frame, so that a key pressed meanwhile does not wait: Drawn)
        try
        {   // (into nothing, which with a graphics card has to be written down too: painted by the processor, it would work out every picture itself)
            if (WindowFrame.OnCard) SendMenu(m, W, top, bottom, false);
            else { using var none = new Bitmap(1, 1); using var g = Graphics.FromImage(none); PaintPlayMenu(g, m, W, top, bottom, false, 1); }
        }
        finally { _warming = false; }
        if (!_warmLeft) _warm = m.Id + W + m.Items.Length;
        (_help, _playSel, _playSelAt) = (help, on, at);   // (what is selected stays so: the next move has its light and its sound)
        return true;
    }
    string _warm = "";
    // A menu's pictures, sent to the card one a frame. Also when they were written down long ago: the card has no room for those of
    // every menu, and may have let these go. One it still has costs nothing.
    void SendMenu(PlayMenu m, int W, float top, float bottom, bool soon)
    {
        _shown = [];
        try
        {
            Field(); Bitmap.ForCard(1, 1, g => PaintPlayMenu(g, m, W, top, bottom, false, 1)).Dispose();
            if (!_warmLeft) foreach (var one in _menuShown = [.. _shown]) CardPictures.Want(one, soon);
        }
        finally { _shown = null; }
        void Field() => FieldImage("menu:" + PanelOf(m.Id), PanelColor(m.Id), W, bottom - top, 91, MenuShade(m.Id));   // (first: it lies in the others)
    }
    double _sentFor = -1; HashSet<Bitmap> _menuShown = [];
    string _discNow = "", _discOld = "";

    // One panel: its colour, light at the page's edge behind a wide curve. Selected, the curve is white like the frame, and
    // the mark lights the panel up from behind.
    void PaintPanel(Graphics g, PlayMenu[] menus, int i, (float X, float Y)[] at, float W, float top, float bottom, bool on, float since, float cx, float cy)
    {
        var m = menus[i]; Color c = PanelColor(m.Id);
        float s = _s, k = 14 * s, x = at[0].X, y = at[0].Y, w = at[1].X - x, h = at[2].Y - y;
        bool left = x + w / 2 < cx - 1 || _playRows;
        if (on)
        {
            using (var b = new SolidBrush(A(Rim(c)))) g.FillRectangle(b, x - 5 * s, y - 5 * s, w + 10 * s, h + 10 * s);
            using (var b = new SolidBrush(A(Color.White))) g.FillRectangle(b, x, y, w, h);
            (x, y, w, h) = (x + k, y + k, w - 2 * k, h - 2 * k);
        }
        var box = new RectangleF(x, y, w, h);
        var st = g.Save(); g.SetClip(box);
        g.DrawImage(FieldImage(m.Id + (on ? "+" : ""), on ? c : c, w, h, 40 + i * 13, on ? LitShade(c) : 0), box, _alpha);
        var mark = PanelWords(menus, i, W, top, bottom).Mark.At(24, 24);
        if (on)
        {
            using var p = new GraphicsPath(); float r = 250 * s; p.AddEllipse(new RectangleF(mark.X - r, mark.Y - r, 2 * r, 2 * r));
            using var b = new PathGradientBrush(p) { CenterColor = A(ArtworkTheme.Fade(ArtworkTheme.Mix(Lit(c), Color.FromArgb(255, 255, 120, 50), c == PlayRed ? .3f : 0), 1)), SurroundColors = [ArtworkTheme.Fade(c, 0)] };
            g.FillPath(b, p);
        }
        // the curve at the page's side
        // (as in the game it leans out towards the panel's inner end, so that a name in the corner lies on the colour, not across the edge)
        bool upper = y + h / 2 < cy;
        float R = (_playRows ? 1300 : 680) * s, reach = (_playRows ? 22 : on ? 24 : 12) * s, ex = left ? x + reach + R : x + w - reach - R, ey = _playRows ? y + h / 2 : upper ? y + h + 60 * s : y - 60 * s;
        using (var p = new GraphicsPath())
        {
            var arc = Enumerable.Range(0, 33).Select(q => y - 4 + (h + 8) * q / 32f).Select(yy => { float dy = yy - ey, dx = MathF.Sqrt(Math.Max(0, R * R - dy * dy)); return new PointF(left ? ex - dx : ex + dx, yy); }).ToList();
            arc.Add(new(left ? x - 4 : x + w + 4, y + h + 4)); arc.Insert(0, new(left ? x - 4 : x + w + 4, y - 4));
            p.AddPolygon(arc.ToArray());
            using var b = new SolidBrush(A(on ? Color.White : ArtworkTheme.Fade(ArtworkTheme.Mix(c, Color.White, .5f), .42f)));
            g.FillPath(b, p);
        }
        if (on && !_playRows)
        {   // (a dark wedge by the picture)
            float e = left ? x + w : x, q = left ? -1 : 1; bool up = upper;
            Poly(g, Color.Black, (e, up ? y : y + h), (e + q * 96 * s, up ? y : y + h), (e + q * 60 * s, up ? y + h : y), (e, up ? y + h : y));
        }
        if (since < .14f && on) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .5f * (1 - since / .14f))))) g.FillRectangle(b, x, y, w, h);
        g.Restore(st);
    }

    void PaintPanelWords(Graphics g, PlayMenu[] menus, int i, float W, float top, float bottom, bool on, float since)
    {
        float s = _s; var m = menus[i];
        var (mark, nx, ny, px, room, row) = PanelWords(menus, i, W, top, bottom);
        Color c = PanelColor(m.Id), pale = on ? Color.White : ArtworkTheme.Mix(c, Color.White, .8f), under = ArtworkTheme.Mix(c, Color.Black, .45f);
        DrawMark(g, m.Id, mark.At, pale);
        float w = NameWidth(m.Title, px); if (w > room) { px *= room / w; w = room; }
        float bounce = on ? 1 + .06f * (1 - ArtworkTheme.Ease(Clamp01(since / .2f))) : 1;
        PaintName(g, m.Title, row ? nx + w / 2 : nx, ny, px * bounce, pale, on ? 1 : 0, under);
    }
    // How far an install is, under the panel's name. (Not in the kept pictures: it moves.)
    void PaintPanelBars(Graphics g, PlayMenu[] menus, float W, float top, float bottom, Func<int, float> aside)
    {
        float s = _s;
        for (int i = 0; i < menus.Length; i++)
        {
            var m = menus[i]; if (m.Percent < 0) continue;
            var (_, nx, ny, px, room, row) = PanelWords(menus, i, W, top, bottom); float w = NameWidth(m.Title, px); if (w > room) px *= room / w;
            float bw = Math.Min((row ? 280 : 150) * s, room);   // (between the curve and the dark wedge)
            PaintPanelBar(g, JobShown(m), (row ? nx : nx - bw / 2) + aside(i), ny + px * .365f + (row ? 14 : 24) * s, bw);
        }
    }

    // ---- large names ----
    readonly Dictionary<string, (GraphicsPath Path, float W, float Top, float Cap)> _names = [];
    (GraphicsPath Path, float W, float Top, float Cap) NamePath(string text)
    {   // (at 100 pixels, moved and scaled where it is drawn)
        text = UiLocaleText(text);
        string key = OpenSmash.Launcher.UiLocale.Language + text;
        if (_names.TryGetValue(key, out var known)) return known;
        var (p, w) = SpacedName(text); var (cap, top) = ArtworkTheme.Caps(FH(100));   // (Lettering.cs)
        return _names[key] = (p, w, top, cap);
    }
    float NameWidth(string text, float px) => NamePath(text).W * px / 100;

    // A name with its middle at (cx, cy). Outlined in black when `line` is 1, else flat with a hard shade below it.
    void PaintName(Graphics g, string text, float cx, float cy, float px, Color c, float line, Color under)
    {
        var (path, w, top, cap) = NamePath(text);
        float k = px / 100;
        var st = g.Save();
        g.TranslateTransform(cx - w * k / 2, cy - (top + cap / 2) * k); g.ScaleTransform(k, k);
        InkName(g, path, 100, c, line, under);
        g.Restore(st);
    }
    void InkName(Graphics g, GraphicsPath path, float px, Color c, float line, Color under)
    {
        if (line > 0)
        {
            using (var pen = new Pen(A(ArtworkTheme.Fade(Color.Black, line)), px * .155f) { LineJoin = LineJoin.Round })
            {
                var low = g.Save(); g.TranslateTransform(px * .012f, px * .055f); g.DrawPath(pen, path); g.Restore(low);
                g.DrawPath(pen, path);
            }
        }
        else if (under.A > 0)
        {
            var low = g.Save();
            for (int i = 0; i < 3; i++) { g.TranslateTransform(px * .015f, px * .02f); using var b = new SolidBrush(A(under)); g.FillPath(b, path); }
            g.Restore(low);
        }
        using (var pen = new Pen(A(c), px * .03f) { LineJoin = LineJoin.Round }) g.DrawPath(pen, path);   // (a little heavier)
        using (var b = new SolidBrush(A(c))) g.FillPath(b, path);
    }
    // The thin line round what is selected: warm on red and orange, as in the game; blue and green would turn purple and brown.
    Color Rim(Color c) => c.R > c.B && c.R > c.G ? ArtworkTheme.Mix(c, Color.FromArgb(255, 255, 60, 30), .35f) : ArtworkTheme.Mix(Vivid(c), Color.White, .12f);
    static Color Vivid(Color c) => Color.FromArgb(255, Math.Min(255, c.R * 112 / 100 + 4), Math.Min(255, c.G * 104 / 100), Math.Min(255, c.B * 104 / 100));

    void PaintPanelBar(Graphics g, float percent, float x, float y, float w)
    {
        float h = 10 * _s, k = 2.5f * _s;
        using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, x - k, y - k, w + 2 * k, h + 2 * k);
        using (var b = new SolidBrush(A(FrameYellow))) g.FillRectangle(b, x, y, w * Math.Clamp(percent, 0, 100) / 100f, h);
    }

    // ---- a panel's own menu ----
    // As the game's: the panel's colour over the whole page, white where the mark behind it shows, a picture in the
    // largest white part, and the choices as tiles. The selected tile is bright in a yellow frame, the others are
    // dark. Each way to play has its own arrangement of tiles, so that the menus are told apart at a glance.

    // How one menu is laid out, in units of a page that is 1280 wide and 616 high: its tiles for n choices (the main one
    // first), two points of the mark and where they lie on the page (the mark, very large, is the white behind the menu), the
    // part of the mark and of the page that the picture lies in and where the picture's middle is, and the strip's line.
    // Shade is how dark the page behind is, Lit the selected tile's colour where it isn't the panel's,
    // Pattern a mark that lies faintly in the corners of the large tiles, Dark how much black is in the other tiles.
    // Big is how much of its room the picture's mark takes; a PicturePart of -1 is all of the mark. A tile up to Above times as wide as high has its mark above its name, a wider one beside it.
    // Narrow is its tiles in a narrow window (its width, from, to) where they are not simply one under the other.
    // Paper is another part of the page where the mark's white is printed as the picture's paper is.
    // Behind is the mark behind the menu where it is not just the panel's own; Sloped tiles have four corners and may curve between them.
    // Each menu's own is in its file: PlayVanilla.cs, PlayModded.cs, PlayHdr.cs, PlayRanked.cs.
    sealed record MenuLook(Func<int, List<(float X, float Y)[]>> Tiles, (float X, float Y) Mark1, (float X, float Y) Page1, (float X, float Y) Mark2, (float X, float Y) Page2,
        int PicturePart, RectangleF Picture, float Middle, RectangleF Strip, float Shade = .5f, Color? Lit = null, string? Pattern = null, float Dark = .84f,
        float Big = .86f, float Above = 1.75f, Func<float, float, float, List<(float X, float Y)[]>>? Narrow = null, string? Behind = null, bool Sloped = false, RectangleF? Paper = null);
    MenuLook LookOf(string id) => MenuKind(id) switch { "room" => RoomLook, "join" => CodeLook, "vanilla" => VanillaLook, "mods" => ModdedLook(ClientSize.Width / Math.Max(1, _s) / 1280), "hdr" => HdrLook, ModsHome => ModsHomeLook, _ => RankedLook };

    Turn MenuMark(string id, float W, float top, float bottom)
    {
        float s = _s;
        if (_playRows) return Turn.Between((0, 0), (48, 0), new(W * .5f - 700 * s, (top + bottom) / 2 - 700 * s), new(W * .5f + 700 * s, (top + bottom) / 2 - 700 * s));
        PointF Q((float X, float Y) p) => new(p.X * W / 1280, top + p.Y * (bottom - top) / 616);
        var look = LookOf(id);
        return Turn.Between(look.Mark1, look.Mark2, Q(look.Page1), Q(look.Page2));
    }

    // Points on a rounded corner in place of a polygon's corner: `round` is how far from it the curve starts.
    static (float X, float Y)[] Rounded((float X, float Y)[] at, params float[] round)
    {
        var path = new List<(float, float)>();
        static float Far((float X, float Y) a, (float X, float Y) b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
        for (int i = 0; i < at.Length; i++)
        {
            float d = i < round.Length ? round[i] : 0;
            var (p, q, n) = (at[i], at[(i + at.Length - 1) % at.Length], at[(i + 1) % at.Length]);
            if (d <= 0) { path.Add(p); continue; }
            (float X, float Y) Toward((float X, float Y) o) { float l = MathF.Max(1, MathF.Sqrt((o.X - p.X) * (o.X - p.X) + (o.Y - p.Y) * (o.Y - p.Y))), k = MathF.Min(.5f, d / l); return (p.X + (o.X - p.X) * k, p.Y + (o.Y - p.Y) * k); }
            var (a, b) = (Toward(q), Toward(n));
            // (a true arc of a circle where both sides are cut alike, as the game's corners are)
            float half = .5f * MathF.Acos(Math.Clamp(((q.X - p.X) * (n.X - p.X) + (q.Y - p.Y) * (n.Y - p.Y)) / MathF.Max(1e-6f, Far(p, q) * Far(p, n)), -1, 1)), pull = MathF.Sin(half);
            for (int k = 0; k <= 24; k++) { float t = k / 24f, u = 1 - t, m = 2 * u * t * pull, all = u * u + m + t * t; path.Add(((u * u * a.X + m * p.X + t * t * b.X) / all, (u * u * a.Y + m * p.Y + t * t * b.Y) / all)); }
        }
        return path.ToArray();
    }

    // Tiles side by side between two lines (y at the left and at the right end), cut at a slant; `lean` is how far a cut moves
    // to the left from top to bottom.
    static IEnumerable<(float X, float Y)[]> TileRow(int n, float x0, float x1, (float L, float R) top, (float L, float R) bottom, float lean, float gap)
    {
        float w = (x1 - x0 - gap * (n - 1)) / n;
        float Y((float L, float R) line, float x) => line.L + (line.R - line.L) * (x - x0) / (x1 - x0);
        for (int i = 0; i < n; i++)
        {
            float l = x0 + i * (w + gap), r = l + w;
            yield return [(l, Y(top, l)), (r, Y(top, r)), (r - lean, Y(bottom, r)), (l - lean, Y(bottom, l))];
        }
    }

    // Moved outwards by d on every side (d below 0: inwards).
    static (float X, float Y)[] Wider((float X, float Y)[] at, float d)
    {
        int n = at.Length; float area = 0;
        for (int i = 0; i < n; i++) { var (p, q) = (at[i], at[(i + 1) % n]); area += p.X * q.Y - q.X * p.Y; }
        var to = new (float X, float Y)[n];
        for (int i = 0; i < n; i++)
        {
            var (a, p, b) = (at[(i + n - 1) % n], at[i], at[(i + 1) % n]);
            (float X, float Y) N((float X, float Y) u, (float X, float Y) v) { float x = v.X - u.X, y = v.Y - u.Y, l = MathF.Max(.001f, MathF.Sqrt(x * x + y * y)) * (area > 0 ? 1 : -1); return (y / l, -x / l); }
            var (m, o) = (N(a, p), N(p, b)); float dot = Math.Max(.35f, 1 + m.X * o.X + m.Y * o.Y);
            to[i] = (p.X + d * (m.X + o.X) / dot, p.Y + d * (m.Y + o.Y) / dot);
        }
        return to;
    }

    // Where a menu's tiles and its line lie, and what lies on the tiles.
    (MenuLook Look, List<(float X, float Y)[]> Tiles, RectangleF Strip, TileText[] Laid) LayMenu(PlayMenu m, int W, float top, float bottom)
    {
        float s = _s, v = (bottom - top) / 616, w = W / s; int n = m.Items.Length; string info = m.Line;
        var look = LookOf(m.Id);
        var tiles = new List<(float X, float Y)[]>();
        var strip = new RectangleF();
        if (_playRows)
        {   // (a narrow window: the strip, then the tiles one under the other)
            float x = 30, y = 72, end = 616 - 24, gap = 16;
            if (RankCardOn(m)) y += RankBandHigh * s / v + 24;   // (RankCard.cs)
            if (info != "") { strip = new(x * s, top + y * v, (w - 2 * x) * s, 76 * s); y += 76 * s / v + 26; }
            float all = n == 0 ? 0 : Math.Min(end - y, 210 + (n - 1) * 130) - gap * (n - 1) - 10 * m.Items.Count(i => i.Main), weights = m.Items.Sum(i => i.Main ? 1.6f : 1f);
            if (look.Narrow is { } narrow) tiles = narrow(w, y, end);
            else foreach (var item in m.Items) { float h = all * (item.Main ? 1.6f : 1f) / weights; tiles.Add([(x + 16, y), (w - x, y), (w - x - 16, y + h), (x, y + h)]); y += h + gap + (item.Main ? 10 : 0); }   // (the main one's frame is wider than the gap)
        }
        else
        {
            if (n > 0) tiles = look.Tiles(n).Select(at => at.Select(p => (p.X * w / 1280, p.Y)).ToArray()).ToList();
            if (info != "") strip = new(look.Strip.X * W / 1280, top + look.Strip.Y * v, look.Strip.Width * W / 1280, look.Strip.Height * s);
        }

        var laid = LayTiles(m.Items, tiles.Select(at => at.Select(p => (p.X * s, top + p.Y * v)).ToArray()).ToList(), look);
        return (look, tiles, strip, laid);
    }
    // Where the mark on one of a menu's tiles is, as good as straight.
    Turn TileMark(PlayMenu m, string id, int W, float top, float bottom)
    {
        var t = LayMenu(m, W, top, bottom).Laid[Math.Max(0, Array.FindIndex(m.Items, i => i.Id == id))];
        return Turn.Between((0, 24), (48, 24), t.On.At(t.MarkX, t.MarkY + t.Z / 2), t.On.At(t.MarkX + t.Z, t.MarkY + t.Z / 2));
    }

    // `shown` is how far the picture and the name are there: they come once the menu fills the page. Not `live`: flying in or out.
    void PaintPlayMenu(Graphics g, PlayMenu m, int W, float top, float bottom, bool live, float shown, string? pick = null)
    {
        float s = _s, full = bottom - top, v = full / 616, w = W / s;
        Color c = PanelColor(m.Id);
        // (what is downloading is painted over the menu's pictures: with it in them all of them would be made anew at every percent)
        if (m.Id == ModsHome) m = m with { Items = [.. m.Items.Select(i => i.Id == DownloadsId ? i with { Label = "Downloads" } : i)] };
        int n = m.Items.Length;
        (float X, float Y)[] Page(params (float X, float Y)[] at) => at.Select(p => (p.X * s, top + p.Y * v)).ToArray();

        var choices = m.Items.Where(i => i.Id != "").Select(i => i.Id).ToArray();
        string chosen = pick ?? (choices.Length == 0 ? "" : choices.Contains(_hover) ? _hover : choices[Math.Clamp(MenuShown == m.Id ? _sel : 0, 0, choices.Length - 1)]);
        float since = Selected(chosen, live);
        var (look, tiles, strip, laid) = LayMenu(m, W, top, bottom);
        if (MenuShown == m.Id) _rankCardAt = RankCardOn(m) ? RankCardAt(W, top, bottom) : null;
        int sel = Array.FindIndex(m.Items, i => i.Id != "" && i.Id == chosen);
        if (sel >= 0 && MenuShown == m.Id) _help = UiLocaleText(m.Items[sel].On ? m.Items[sel].Help : WhyNot(m.Items[sel]));
        // What stays as it is comes from pictures of the page: one without anything selected, and one of the page at rest.
        string state = "page:" + m.Id + c.ToArgb() + OpenSmash.Launcher.UiLocale.Language + _playRows + m.Line + m.Detail + string.Join('|', m.Items.Select(i => i.Id == "" ? "" : i.Label + i.On + i.Icon)) + (RankCardOn(m) ? RankCardMark() : "");
        float back = Hov("play:back", _hover == "play:back" || _keys && sel < 0);
        void Still(Graphics to) { PaintMenuField(to, m.Id, c, W, top, bottom); Tiles(to); }
        void Tiles(Graphics to)
        {
            for (int i = 0; i < n; i++) if (m.Items[i].Id != "") PaintMenuTile(to, m.Items[i], Page(tiles[i]), c, look, false, -1, 9, laid[i]);
            PaintMenuStrip(to, m, strip, c);
            if (RankCardOn(m)) PaintRankCard(to, RankCardAt(W, top, bottom), c);
        }
        void Chosen(Graphics to, float late) { if (sel >= 0) PaintMenuTile(to, m.Items[sel], Page(tiles[sel]), c, look, true, -1, late, laid[sel]); }
        void Beside(Graphics to, float seen) { PaintMenuPicture(to, m.Id, c, W, top, bottom, seen); PaintMenuName(to, m, top, seen, back); }
        var page = new RectangleF(0, top, W, bottom - top);
        // (with the choice lit but without the ground, the picture and the name: what flies in and out)
        Bitmap Ground() => live ? PageImage(state, W, top, bottom, Still) : PageImage(state + "+tiles", W, top, bottom, Tiles);
        Bitmap Flying() => PageImage(state + "+fly+" + chosen, W, top, bottom, to => { Tiles(to); Chosen(to, 9); });
        Bitmap Open() => PageImage(state + "+open", W, top, bottom, to => { to.DrawImage(PageImage(state, W, top, bottom, Still), page); Beside(to, 1); });
        // (one tile as it is when chosen, by itself)
        RectangleF Round(int i)
        {
            var at = Page(tiles[i]); float far = 40 * s, l = MathF.Floor(at.Min(p => p.X) - far), t = MathF.Floor(at.Min(p => p.Y) - far);
            return new(l, t, MathF.Ceiling(at.Max(p => p.X) + far - l), MathF.Ceiling(at.Max(p => p.Y) + far - t));
        }
        (string, int, int) LitKey(int i) { var r = Round(i); return (state + "+lit+" + i + "/" + W + "x" + bottom, (int)r.Width, (int)r.Height); }
        void Lit(int i, Graphics? to)
        {
            var r = Round(i);
            var image = Drawn(LitKey(i).Item1, r.Width, r.Height, (on, _, _) => { on.TranslateTransform(-r.X, -r.Y); PaintMenuTile(on, m.Items[i], Page(tiles[i]), c, look, true, -1, 9, laid[i]); });
            if (to == null && !_warming) CardPictures.Want(image);
            to?.DrawImage(image, r, _alpha);
        }
        // (what is being done: its tile when nothing is done and when all is, as far as it is, and the words over it)
        void Job(int i, float done)
        {
            var r = Round(i); var at = Page(tiles[i]); string key = LitKey(i).Item1.Replace("+lit+", "+job+");
            Bitmap Ground(float far) => Drawn(key + "+" + far, r.Width, r.Height, (on, _, _) => { on.TranslateTransform(-r.X, -r.Y); PaintMenuTile(on, m.Items[i], at, c, look, false, far, 9, laid[i], words: false); });
            g.DrawImage(Ground(m.Items[i].Main && done >= 0 ? 0 : -1), r, _alpha);
            if (m.Items[i].Main && done > 0)
            {
                using var part = Done(at, done, look.Sloped && !_playRows); var st = g.Save(); g.SetClip(part, CombineMode.Intersect);
                g.DrawImage(Ground(100), r, _alpha); g.Restore(st);
            }
            g.DrawImage(Drawn(key + m.Items[i].Label, r.Width, r.Height, (on, _, _) => { on.TranslateTransform(-r.X, -r.Y); PaintMenuTile(on, m.Items[i], at, c, look, false, -1, 9, laid[i], ground: false); }), r, _alpha);
        }
        void Fly()
        {
            if (!WindowFrame.OnCard) { g.DrawImage(Flying(), page, _alpha); return; }
            if (!live) JustTiles(); if (sel >= 0) Lit(sel, g);
        }
        void OnGround()
        {
            if (!WindowFrame.OnCard || !live) { g.DrawImage(Ground(), page, _alpha); return; }
            PaintMenuField(g, m.Id, c, W, top, bottom); JustTiles();   // (both are there from the flight)
        }
        void JustTiles()
        {   // (no larger than they are)
            var all = Enumerable.Range(0, n).Where(i => m.Items[i].Id != "").Select(Round).Append(RectangleF.Inflate(strip, 4 * s, 4 * s)).Concat(RankCardOn(m) ? [RectangleF.Inflate(RankBox(RankCardAt(W, top, bottom)), 4 * s, 4 * s)] : []).Aggregate(RectangleF.Union);
            float l = MathF.Floor(all.X), u = top + MathF.Floor(all.Y - top); var of = new RectangleF(l, u, MathF.Ceiling(all.Right - l), MathF.Ceiling(all.Bottom - u));
            g.DrawImage(Drawn(state + "+tiles", of.Width, of.Height, (to, _, _) => { to.TranslateTransform(-l, -u); Tiles(to); }), of, _alpha);
        }
        void Whole(Graphics to) { to.DrawImage(Open(), page); if (sel >= 0) Lit(sel, to); }
        bool still = !live || !Moving(chosen);   // (Feel.cs)
        float drift = live && shown >= 1 && !_playRows ? Drift((float)(Now - MenuShownAt) - FlyIn - .4f) : 0;
        void Opened()
        {   // (a card puts it together from what is there since the flight, and needs no picture of the whole page: 14 MB in a large window)
            if (WindowFrame.OnCard) OnGround(); else g.DrawImage(Open(), page, _alpha);
            if (WindowFrame.OnCard || drift != 0) { PaintMenuPicture(g, m.Id, c, W, top, bottom, 1, drift, Open); PaintMenuName(g, m, top, 1, 0); }
        }
        if (m.Items.Any(i => i.Id == ""))
        {   // (something is being done: what says how far it is moves all the time, so it is in none of the pictures)
            bool open = live && shown >= 1 && back <= 0; float done = JobShown(m);
            if (open) Opened(); else { OnGround(); PaintMenuPicture(g, m.Id, c, W, top, bottom, shown, drift); }
            for (int i = 0; i < n; i++)
            {
                if (m.Items[i].Id != "") continue;
                Job(i, done);
                if (open && (m.Items[i].Main || RoomLooking) && m.Items[i].Label != "Playing") WorkingLight(g, Page(tiles[i]), done, look.Sloped && !_playRows);   // (Feel.cs)
            }
            if (sel >= 0) { if (since > .18f && still) Lit(sel, g); else Pressable(g, chosen, Page(tiles[sel]), () => { if (since > .18f) Lit(sel, g); else Chosen(g, since); }); }
            if (!open) PaintMenuName(g, m, top, shown, back);
            if (open && sel >= 0 && m.Items[sel].On && since > .6f) BreatheFrame(g, Page(tiles[sel]), 8 * s, 8.5f * s);
        }
        else if (since > .3f && live && shown >= 1 && back <= 0 && still)
        {
            if (drift == 0 && !WindowFrame.OnCard) g.DrawImage(PageImage(state + "+" + chosen, W, top, bottom, Whole), page, _alpha);   // (a card puts the two together in no time, and has no copy of the page for each choice)
            else { Opened(); if (sel >= 0) Lit(sel, g); }
            if (sel >= 0 && m.Items[sel].On && since > .6f) BreatheFrame(g, Page(tiles[sel]), 8 * s, 8.5f * s);
            if (since > .4f && Awake) for (int i = 0; i < n; i++) if (m.Items[i].Id != "" && !_scenes.ContainsKey(LitKey(i)) && WarmOnce(m.Items[i].Id)) { Lit(i, null); break; }   // (one at a time while nothing moves, so that no move waits for its picture)
        }
        else if (since > .3f && still) { if (live) OnGround(); Fly(); Beside(g, shown); if (!live && shown >= 1) { if (WindowFrame.OnCard) foreach (float from in new[] { 0, .001f }) PaintMenuPicture(g, m.Id, c, W, top, bottom, 1, from, Open); else Open(); if (sel >= 0) Lit(sel, null); } }   // (WarmMenu: what comes right after the flight, too, and when the picture begins to float)
        else if (live && shown >= 1 && back <= 0 && still)
        {   // (a move: only the choice just taken changes)
            Opened();
            if (sel < 0) return;
            var at = Page(tiles[sel]); bool on = m.Items[sel].On; float o = (1 - ArtworkTheme.Ease(Clamp01(since / .18f))) * 12 * s, white = .6f * (1 - since / .16f);
            void Fill((float X, float Y)[] shape, Color k) { using var p = PolyPath(shape); using var b = new SolidBrush(A(k)); g.FillPath(b, p); }
            if (on && o > .1f) { Fill(Wider(at, 14 * s + o), Color.FromArgb(255, 214, 178, 0)); Fill(Wider(at, 12 * s + o), Color.FromArgb(255, 255, 244, 58)); }   // (the frame closes in)
            Lit(sel, g);
            if (on && white > 0) Fill(Wider(at, -6 * s), ArtworkTheme.Fade(Color.White, white));
        }
        else if (since > .18f && live && shown >= 1 && back <= 0)
        {   // (held down, just confirmed or nudged: the choice's own picture moves)
            Opened(); if (sel >= 0) Pressable(g, chosen, Page(tiles[sel]), () => Lit(sel, g));
        }
        else { OnGround(); PaintMenuPicture(g, m.Id, c, W, top, bottom, shown, drift); if (sel >= 0) Pressable(g, chosen, Page(tiles[sel]), () => Chosen(g, since)); PaintMenuName(g, m, top, shown, back); }
        if (m.Items.FirstOrDefault().Id == "play:room:code") { var shape = Page(tiles[0]); if (sel == 0) Pressable(g, chosen, shape, () => PaintRoomCode(g, shape, c, true)); else PaintRoomCode(g, shape, c, false); }
        if (m.Id == ModsHome && Array.FindIndex(m.Items, i => i.Id == DownloadsId) is >= 0 and var strips)
        {
            var shape = Page(tiles[strips]); Color tint = m.Items[strips].Tint ?? c;
            if (sel == strips) Pressable(g, chosen, shape, () => PaintDownloadsStrip(g, shape, tint, true)); else PaintDownloadsStrip(g, shape, tint, false);
        }
        if (live && m.Id != ModsHome) AddHit("play:back", 0, top, MenuNameWidth(m) - 14 * s, 46 * s);
        if (live || m.Id == ModsHome)   // (there also while it comes in: ModsMenu.cs)
        {
            for (int i = 0; i < n; i++)
            {
                if (m.Items[i].Id == "") continue;
                PlaySpot(m.Items[i].Id, Page(tiles[i]));
                AddPolyHit(m.Items[i].Id, Page(tiles[i])); if (!m.Items[i].On) _cant[m.Items[i].Id] = WhyNot(m.Items[i]);   // (CantUse.cs)
            }
        }
    }

    // What there is to know, beside the tiles.
    void PaintMenuStrip(Graphics g, PlayMenu m, RectangleF strip, Color c)
    {
        float s = _s;
        string info = m.Line == "" ? "" : UiLocaleText(m.Line), detail = m.Detail == "" ? "" : UiLocaleText(m.Detail);
        if (info == "") return;
        string text = detail == "" || detail == info ? info : info + "\n" + detail;
        float Wide(string l) => ArtworkTheme.TextWidth(g, l, FB(16.5f * s, true), 0, false);
        if (!text.Contains('\n') && Wide(text) > strip.Width - 56 * s)
        {   // (two sentences that don't fit beside each other: a line each, not a last word alone below)
            string apart = text.Replace(". ", ".\n").Replace("。", "。\n").Trim();
            if (apart.Split('\n') is { Length: 2 } lines && lines.All(l => Wide(l) <= strip.Width - 56 * s)) text = apart;
        }
        strip.Width = Math.Min(strip.Width, text.Split('\n').Max(Wide) + 60 * s);
        if (!text.Contains('\n') && Wide(text) <= strip.Width - 56 * s) strip.Height = 42 * s;
        using (new Scheme(ArtworkTheme, c, Color.White, Slate))
        {
            float cut = 12 * s, y2 = strip.Bottom;
            Poly(g, ArtworkTheme.Fade(ArtworkTheme.Mix(c, Color.Black, .84f), .95f), (strip.X + cut, strip.Y), (strip.Right, strip.Y), (strip.Right - cut, y2), (strip.X, y2));
            Poly(g, ArtworkTheme.Mix(c, Color.White, .6f), (strip.X + cut, strip.Y), (strip.X + cut + 7 * s, strip.Y), (strip.X + 7 * s, y2), (strip.X, y2));
            float px = 16.5f * s, tw = strip.Width - 50 * s;
            float High() => g.MeasureString(text, FB(px, true), (int)tw).Height;
            while (px > 11 * s && High() > strip.Height - 4 * s) px -= .5f * s;
            ArtworkTheme.DrawWrapped(g, text, FB(px, true), A(Color.White), strip.X + 30 * s, strip.Y + Math.Max(2 * s, (strip.Height - High()) / 2), tw, strip.Height);
        }
    }

    // The page behind a menu: the colour with its light and shade, the mark in white, and the picture in the mark's largest part.
    void PaintMenuField(Graphics g, string id, Color c, int W, float top, float bottom)
    {
        float s = _s, h = bottom - top;
        g.DrawImage(FieldImage("menu:" + PanelOf(id), c, W, h, 91, MenuShade(id)), new RectangleF(0, top, W, h), _alpha);
        if (_playRows) return;
        var mark = MenuMark(id, W, top, bottom);
        var clip = g.Save(); g.SetClip(new RectangleF(0, top, W, h));
        DrawMark(g, LookOf(id).Behind ?? id, mark.At, Color.White);
        if (LookOf(id) is { Paper: { } paper } look)
        {   // (the picture's own paper, as large as there, its lower right end in this corner)
            float f = W / 1280f, v = h / 616, pw = Math.Max(look.Picture.Width, paper.Width) * f + 1 + 30 * s, ph = Math.Max(look.Picture.Height, paper.Height) * v; var room = new RectangleF(paper.X * f, top + paper.Y * v, paper.Width * f, paper.Height * v);
            using var path = new GraphicsPath(); path.Holes(); foreach (var line in Mark(look.Behind ?? id)[0]) path.AddPolygon(line.Select(p => mark.At(p.X, p.Y)).ToArray());
            g.SetClip(room); g.SetClip(path, CombineMode.Intersect);
            var image = SceneImage(c, pw, ph, look.Middle, look.Big, false); g.DrawImage(image, new RectangleF(MathF.Round(room.Right - image.Width), MathF.Round(room.Bottom - image.Height), image.Width, image.Height), _alpha);
        }
        g.Restore(clip);
    }
    void PaintMenuPicture(Graphics g, string id, Color c, int W, float top, float bottom, float shown, float drift = 0, Func<Bitmap>? around = null)
    {
        if (_playRows || shown <= 0 || LookOf(id).Picture.Width <= 0) return;
        float s = _s, h = bottom - top;
        var mark = MenuMark(id, W, top, bottom);
        // (the part of the mark that the picture lies in)
        var look = LookOf(id);
        float f = W / 1280f, v = h / 616; var room = new RectangleF(look.Picture.X * f, top + look.Picture.Y * v, look.Picture.Width * f + 1, look.Picture.Height * v);
        using var path = new GraphicsPath(); path.Holes();
        foreach (var line in look.PicturePart < 0 ? Mark(look.Behind ?? id)[0] : [Mark(look.Behind ?? id)[0][look.PicturePart]]) path.AddPolygon(line.Select(p => mark.At(p.X, p.Y)).ToArray());
        bool behind = g.OnCard && shown >= 1 && around != null;   // (the page itself, with a hole in it, goes over the floating mark: no curved clip, which is dear in every frame)
        var cut = Rectangle.FromLTRB((int)MathF.Floor(room.X), (int)MathF.Floor(room.Y), (int)MathF.Ceiling(room.Right), (int)MathF.Ceiling(room.Bottom));
        int Of() { _drawingIn++; try { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(around!()); } finally { _drawingIn--; } }   // (the page itself is only written down, for the frame: the card needs none of it)
        Bitmap Frame() => Drawn("around:" + Of() + cut, cut.Width, cut.Height, (to, w, h) =>
        {
            using var outside = new GraphicsPath(); outside.Holes(); outside.AddRectangle(new RectangleF(cut.X - 1, cut.Y - 1, cut.Width + 2, cut.Height + 2));
            foreach (var line in look.PicturePart < 0 ? Mark(look.Behind ?? id)[0] : [Mark(look.Behind ?? id)[0][look.PicturePart]]) outside.AddPolygon(line.Select(p => mark.At(p.X, p.Y)).ToArray());
            to.TranslateTransform(-cut.X, -cut.Y); to.SetClip(outside, CombineMode.Intersect); to.DrawImage(around!(), new RectangleF(0, top, W, bottom - top));
        });
        if (behind && !CardPictures.Has(Frame())) behind = false;   // (not there yet: the clip is dear, but the card working out the page takes longer)
        var clip = g.Save(); g.SetClip(room); if (!behind) g.SetClip(path, CombineMode.Intersect);
        var image = SceneImage(c, room.Width + 30 * s, room.Height, look.Middle, look.Big, drift == 0);
        var at = new RectangleF(MathF.Round(room.X - 15 * s), MathF.Round(room.Y), image.Width, image.Height);   // (its own size, so that it is only copied)
        g.DrawImage(image, at, _alpha * shown);
        if (drift != 0) FloatingMark(g, c, at.X, at.Y, at.Width, at.Height, look.Middle, look.Big, drift);
        g.Restore(clip);
        if (!behind) return;
        g.DrawImage(Frame(), new RectangleF(cut.X, cut.Y, cut.Width, cut.Height), _alpha);
    }

    // The way back and the open menu's name, in the corner.
    float MenuNameWidth(PlayMenu m) => CornerWidth(m.Title, true);
    void PaintMenuName(Graphics g, PlayMenu m, float top, float shown, float over)
    {
        float a = _alpha; _alpha = a * shown;
        if (m.Id == ModsHome) PaintCorner(g, m.Title, "mods", top);   // (a page of its own)
        else PaintCorner(g, m.Title, MenuKind(m.Id), top, PanelColor(m.Id), over);
        _alpha = a;
    }

    // A few large marks in a tile's upper right corner, and in the lower left one of the main tile, cut off by its sides.
    void PaintTilePattern(Graphics g, string mark, (float X, float Y)[] at, Color k, bool both)
    {
        float s = _s, high = at[3].Y - at[0].Y;
        if (high < 170 * s) return;   // (a low tile is full as it is)
        float size = Math.Min(high * .46f, 150 * s), slope = (at[1].Y - at[0].Y) / (at[1].X - at[0].X), lean = (at[0].X - at[3].X) / high;
        void Marks((float X, float Y) corner, int way)
        {
            for (int i = 0; i < 3; i++)
            {   // (each smaller and further from the corner than the one before)
                float z = size * (1 - .2f * i), dx = -way * size * (.34f + .62f * i), dy = way * size * (.3f - .06f * i);
                float x = corner.X + dx - lean * dy, y = corner.Y + dy + slope * dx;
                DrawMark(g, mark, (px, py) => { float u = (px / 48 - .5f) * z, v = (py / 48 - .5f) * z; return new(x + u - lean * v * .5f, y + v + slope * u); }, k);
            }
        }
        Marks(at[1], 1);
        if (both) Marks(at[3], -1);
    }

    // The four corners of a sloped tile with curved sides, from its upper left one on. A side that curves into the tile moves its corners half as far.
    static (float X, float Y)[] Corners((float X, float Y)[] at)
    {
        int n = at.Length;
        var turns = Enumerable.Range(0, n).OrderByDescending(i =>
        {
            var (a, p, b) = (at[(i + n - 1) % n], at[i], at[(i + 1) % n]);
            return MathF.Abs(MathF.IEEERemainder(MathF.Atan2(b.Y - p.Y, b.X - p.X) - MathF.Atan2(p.Y - a.Y, p.X - a.X), 2 * MathF.PI));
        }).Take(4).Order().Select(i => at[i]).ToArray();
        float y = turns.Average(p => p.Y); var (l, r) = Across(at, y);
        float left = Math.Max(0, l - (turns[0].X + turns[3].X) / 2) / 2, right = Math.Max(0, (turns[1].X + turns[2].X) / 2 - r) / 2;
        return [(turns[0].X + left, turns[0].Y), (turns[1].X - right, turns[1].Y), (turns[2].X - right, turns[2].Y), (turns[3].X + left, turns[3].Y)];
    }

    // The surface that a tile's mark and name lie on: as wide as the tile's narrowest part, sloped like its top and bottom.
    (float L, float R, float TopL, float TopR, float LowL, float LowR) TileRoom((float X, float Y)[] at)
    {
        float s = _s;
        if (at.Length != 4)
        {
            float y0 = at.Min(p => p.Y), y1 = at.Max(p => p.Y); var (a, b) = Across(at, (y0 + y1) / 2);
            return (a + 26 * s, b - 26 * s, y0, y0, y1, y1);
        }
        float lean = 10 * s, l = Math.Max(at[0].X, at[3].X) + lean, r = Math.Min(at[1].X, at[2].X) - lean;
        if (r - l < (at[2].Y - at[1].Y) * 1.6f) (l, r) = ((at[0].X + at[3].X) / 2 + 6 * s, (at[1].X + at[2].X) / 2 - 6 * s);   // (a narrow tile: from the middle of each side)
        float Y((float X, float Y) a, (float X, float Y) b, float x) => a.Y + (b.Y - a.Y) * (x - a.X) / (b.X - a.X);
        return (l, r, Y(at[0], at[1], l), Y(at[0], at[1], r), Y(at[3], at[2], l), Y(at[3], at[2], r));
    }

    // What lies on a tile: the surface it is on, its mark and its name's lines, each with its middle.
    sealed record TileText(Perspective On, bool Tall, string Kind, float Z, float MarkX, float MarkY, string[] Lines, (float X, float Y)[] At, float Px);

    // The name as large as the tile takes it (and at most `most`), with a clear margin to every side, a round one too. The mark
    // and the name are one group, and it lies towards the middle of the room that the tile's shape leaves it.
    TileText LayTile(PlayItem item, (float X, float Y)[] shape, MenuLook look, float most = float.MaxValue)
    {
        float s = _s; bool sloped = look.Sloped && !_playRows, job = item.Id == "";
        var at = sloped ? Corners(shape) : shape;
        var (l, r, tl, tr, bl, br) = TileRoom(at);
        float w = r - l, h = (bl - tl + br - tr) / 2;
        var on = new Perspective(w, h, new(l, tl), new(r, tr), new(r, br), new(l, bl));
        string kind = ItemMark(item);
        var fills = MarkBox(job ? "note" : kind);   // (laid out by what is seen of a mark: a pad is wide and low, a bolt narrow and high)
        bool tall = !_playRows && w < h * look.Above;
        var inner = Wider(shape, -Math.Min((item.Main ? 40 : 34) * s, h * .28f));
        if (item.Id == ModdedPresetId) { float mid = (l + r) / 2, arrow = 44 * s; inner = inner.Select(p => (p.X > mid ? p.X - arrow : p.X + arrow, p.Y)).ToArray(); }   // (room for its arrows: PaintMenuTile)
        float y0 = inner.Min(p => p.Y) + 1, y1 = inner.Max(p => p.Y) - 1;
        // (above one another: each in the middle of the tile at its own height, so that the group leans as the tile does)
        float Lean(float y) => !tall || at.Length != 4 ? 0 : ((at[0].X + at[1].X) * (1 - y / h) + (at[3].X + at[2].X) * (y / h) - l - r) / 2;
        float full = tall ? Math.Min(h * .22f, (item.Main ? 68 : 46) * s) : Math.Min(h * (item.Main ? .5f : .36f), (item.Main ? 124 : 52) * s);

        (TileText Text, bool Fits) Try(string[] lines, float px)
        {
            float z = job ? 0 : tall ? Math.Min(h * (lines.Length > 1 ? .32f : .45f), item.Main ? full * 2.6f : Math.Max(full * 2.1f, h * .36f)) : Math.Min(h * .62f, px * 1.45f);
            float deep = z * fills.Height / 48, broad = z * fills.Width / 48, wide = lines.Max(q => NameWidth(q, px)), between = job ? 0 : px * (tall ? .42f : .46f), step = px * (job ? 1.2f : 1);
            float under = tall && lines[^1].IndexOfAny(['g', 'j', 'p', 'q', 'y']) >= 0 ? px * .1f : 0;   // (measured on the capitals; a tail below the line counts a little)
            float left = tall ? 0 : -(broad + between + wide) / 2, my = tall ? (h - deep - between - px * .73f - step * (lines.Length - 1)) / 2 - under : (h - deep) / 2;
            float mx = tall ? -broad / 2 + Lean(my + deep / 2) : left, nx = tall ? 0 : left + broad + between + wide / 2, ny = tall ? my + deep + between + px * .365f : h / 2 - step * (lines.Length - 1) / 2;
            var names = lines.Select((_, i) => (X: nx + (job ? 0 : Lean(ny + i * step)), Y: ny + i * step)).ToArray();
            float from = float.MinValue, to = float.MaxValue;
            void Room(float a, float b, float top, float low)
            {   // (how far the group can move to each side with this part of it still inside)
                for (int i = 0; i <= 4; i++)
                {
                    float y = top + (low - top) * i / 4;
                    from = Math.Max(from, Across(inner, Math.Clamp(on.At(w / 2 + a, y).Y, y0, y1)).L - l - a); to = Math.Min(to, Across(inner, Math.Clamp(on.At(w / 2 + b, y).Y, y0, y1)).R - l - b);
                }
            }
            if (!job) Room(mx, mx + broad, my, my + deep);
            for (int i = 0; i < lines.Length; i++) { float half = NameWidth(lines[i], px) / 2; Room(names[i].X - half, names[i].X + half, names[i].Y - px * .37f, names[i].Y + px * .37f); }
            float x = from > to ? (from + to) / 2 : Math.Clamp((w / 2 + (from + to) / 2) / 2, from, to);   // (between the tile's middle and that of its room)
            return (new(on, tall, kind, z, x + mx - fills.X * z / 48, my - fills.Y * z / 48, lines, names.Select(p => (p.X + x, p.Y)).ToArray(), px), from <= to);
        }
        TileText Best(string[] lines, float px)
        {
            for (int i = 0; ; i++, px *= .975f) if (Try(lines, px) is var (text, fits) && (fits || i > 70)) return text;
        }
        string label = UiLocaleText(item.Label); full = Math.Min(full, most);
        var one = Best(label.Split('\n'), full);
        if (one.Lines.Length > 1 || !label.Contains(' ') || item.Id == ModdedPresetId || one.Px > full * (tall || job ? .86f : .72f)) return one;
        // (in two lines, cut where they come out most alike, if that makes the name larger)
        int cut = Enumerable.Range(0, label.Length).Where(i => label[i] == ' ').MinBy(i => Math.Max(NameWidth(label[..i], 100), NameWidth(label[(i + 1)..], 100)));
        var two = Best([label[..cut], label[(cut + 1)..]], tall ? full : Math.Min(full, h * (job ? .36f : .3f)));
        return two.Px > one.Px * 1.12f ? two : one;
    }

    // The dark tiles are lettered alike: as large as fits all of them, but none much smaller than it could be.
    TileText[] LayTiles(PlayItem[] items, List<(float X, float Y)[]> tiles, MenuLook look)
    {
        var laid = items.Select((item, i) => LayTile(item, tiles[i], look)).ToArray();
        bool Dark(int i) => !items[i].Main && items[i].Id is not ("" or DownloadsId);
        return laid.Select((text, i) => Dark(i) && Enumerable.Range(0, items.Length).Where(j => Dark(j) && laid[j].Tall == text.Tall).Min(j => laid[j].Px) is var least && least < text.Px ? LayTile(items[i], tiles[i], look, Math.Max(least, text.Px * .8f)) : text).ToArray();
    }

    // One tile. Its mark and name lie on it, turned the way it is.
    void PaintMenuTile(Graphics g, PlayItem item, (float X, float Y)[] at, Color c, MenuLook look, bool on, float percent, float since, TileText text, bool ground = true, bool words = true)
    {
        float s = _s;
        Color bright = look.Lit ?? Vivid(c), above = ArtworkTheme.Mix(bright, Color.Black, .1f);   // (the selected tile runs from this down to bright)
        if (item.Tint is { } tint) { c = tint; if (item.Main) above = Vivid(tint); else { bright = Vivid(tint); above = ArtworkTheme.Mix(bright, Color.Black, .1f); } }
        bool lit = on && item.On, job = item.Id == "", value = item.Id is ModdedPresetId or DownloadsId;   // (it says how something stands, and is no large way to go: PlayModded.cs, DownloadsArtwork.cs)
        Color dark = ArtworkTheme.Mix(c, Color.Black, item.Tint == null ? look.Dark : .66f), pale = ArtworkTheme.Mix(c, Color.White, .84f);
        if (value) (dark, pale) = (ArtworkTheme.Mix(c, Color.White, .88f), ArtworkTheme.Mix(c, Color.Black, .62f));   // (pale, its words dark)
        void Fill((float X, float Y)[] shape, Color k) { using var p = PolyPath(shape); using var b = new SolidBrush(A(k)); g.FillPath(b, p); }
        var inside = at;
        if (lit)
        {   // the frame: a dark halo, gold, yellow, black. It closes in on the tile when the tile is selected.
            float o = (1 - ArtworkTheme.Ease(Clamp01(since / .18f))) * 12 * s;
            using (var p = PolyPath(Wider(at, 13 * s + o))) Glow(g, p, Color.Black, 11 * s, .6f);
            Fill(Wider(at, 14 * s + o), Color.FromArgb(255, 214, 178, 0)); Fill(Wider(at, 12 * s + o), Color.FromArgb(255, 255, 244, 58)); Fill(Wider(at, 3.5f * s), Color.FromArgb(255, 226, 196, 16)); Fill(Wider(at, 1.5f * s), Color.Black);
            inside = Wider(at, -6 * s);
        }
        else if (on)
        {   // (selected, but not to be taken now: a frame without the gold, so that the arrows are never lost)
            Fill(Wider(at, 7 * s), ArtworkTheme.Mix(c, Color.White, .62f)); Fill(Wider(at, 1.5f * s), Color.Black);
        }
        if (ground)
        {
            using var path = PolyPath(inside);
            var box = path.GetBounds();
            if (!lit) Fill(at, ArtworkTheme.Mix(dark, c, .05f));   // (solid: the white of the mark behind the menu must not show through)
            else using (var b = new LinearGradientBrush(new RectangleF(box.X, box.Y - 1, box.Width, box.Height + 2), A(above), A(bright), LinearGradientMode.Vertical)) g.FillPath(b, path);
            var st = g.Save(); g.SetClip(path, CombineMode.Intersect);
            if (look.Sloped && !_playRows) at = Corners(at);   // (from here on: what lies on the tile)
            if (job && item.Main && percent > 0)
            {   // (how far it is: from the left side, its edge turning from that side's slope to the right one's)
                float far = Math.Clamp(percent, 0, 100) / 100f;
                (float, float) Along((float X, float Y) a, (float X, float Y) b) => (a.X + (b.X - a.X) * far, a.Y + (b.Y - a.Y) * far);
                if (at.Length == 4) Fill([(box.X, box.Y), Along(at[0], at[1]), Along(at[3], at[2]), (box.X, box.Bottom)], bright);
                else using (var b = new SolidBrush(A(bright))) g.FillRectangle(b, box.X, box.Y, box.Width * far, box.Height);
            }
            if (look.Pattern is { } pattern && !job && !_playRows && at.Length == 4) PaintTilePattern(g, pattern, at, lit ? ArtworkTheme.Fade(ArtworkTheme.Mix(c, Color.Black, .45f), .3f) : ArtworkTheme.Fade(bright, .11f), item.Main);
            if (lit || job && item.Main) Hatch(g, box.X, box.Y, box.Width, box.Height, .045f, 5);
            if (lit)
            {   // (darker towards the frame)
                for (int i = 1; i <= 6; i++) using (var pen = new Pen(A(ArtworkTheme.Fade(Color.Black, .05f)), i * 6 * s) { LineJoin = LineJoin.Round }) g.DrawPath(pen, path);
                if (since < .16f) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .6f * (1 - since / .16f))))) g.FillPath(b, path);
            }
            g.Restore(st);
        }
        if (!words || item.Id is "play:room:code" or DownloadsId) return;   // (the code's places: PlayRoom.cs, and words that change all the time: DownloadsArtwork.cs)
        float dim = _alpha; if (!item.On) _alpha *= .4f;
        Color ink = lit || job && item.Main ? Color.White : pale;
        if (!job)
        {
            PointF On(float x, float y) => text.On.At(text.MarkX + x * text.Z / 48, text.MarkY + y * text.Z / 48);
            if (lit) foreach (var p in MarkPaths(text.Kind, On)) using (p) Glow(g, p, ArtworkTheme.Mix(c, Color.White, .4f), 15 * s, .5f);
            DrawMark(g, text.Kind, On, ink);
        }
        for (int i = 0; i < text.Lines.Length; i++)
        {
            string line = UiLocaleText(text.Lines[i]); var (_, nw, ntop, cap) = NamePath(line); float px = text.Px, k = px / 100, x0 = text.At[i].X - nw * k / 2, y = text.At[i].Y - (ntop + cap / 2) * k;
            using var p = new GraphicsPath(); var f = FH(px);
            foreach (var (letter, x) in Spaced(line).At) p.AddString(letter, f.FontFamily, (int)f.Style, px, new PointF(x0 + x * k, y), ArtworkTheme.Typo);
            p.Warp(text.On);
            InkName(g, p, px, ink, lit || job && item.Main ? 1 : 0, Color.Transparent);
        }
        if (item.Id == ModdedPresetId && text.Lines.Length == 1 && _presets.Presets.Count > 0)
        {   // (an arrow before and after: it changes. None while there is no preset to change to)
            float px = text.Px, half = NameWidth(UiLocaleText(text.Lines[0]), px) / 2, z = px * .34f, y = text.At[0].Y, gap = px * .9f;
            float left = Math.Min(text.MarkX, text.At[0].X - half) - gap, right = text.At[0].X + half + gap;
            using var b = new SolidBrush(A(ink));
            g.FillPolygon(b, new[] { text.On.At(left, y - z), text.On.At(left - z * 1.2f, y), text.On.At(left, y + z) });
            g.FillPolygon(b, new[] { text.On.At(right, y - z), text.On.At(right + z * 1.2f, y), text.On.At(right, y + z) });
        }
        _alpha = dim;
    }

    // "1,204 players online  ·  38 open rooms", its right end at right.
    void PaintOnlineLine(Graphics g, float right, float y, float h)
    {
        var c = Community;
        if (!c.Enabled || !c.Asked) return;
        float s = _s;
        var st = PushFade(g, 1, 0);
        string text = c.NoInternet ? "No internet connection" : "Lobby offline";
        if (c.Up)
        {
            string players = OpenSmash.Launcher.UiLocale.Format(c.Lobby!.Online == 1 ? "{0} player online" : "{0} players online", c.Lobby.Online.ToString("N0", CultureInfo.InvariantCulture));
            string rooms = OpenSmash.Launcher.UiLocale.Format(c.Lobby.OpenRooms == 1 ? "{0} open room" : "{0} open rooms", c.Lobby.OpenRooms.ToString("N0", CultureInfo.InvariantCulture));
            text = players + "  \u00B7  " + rooms;
        }
        var f = FB(15 * s);
        float w = ArtworkTheme.Label(g, text, f, A(c.Up ? ArtworkTheme.Text : ArtworkTheme.Muted), 0, y, h, 0, StringAlignment.Far, right), d = 9 * s;
        using (var b = new SolidBrush(A(c.Up ? ArtworkTheme.Ready : ArtworkTheme.Dim))) g.FillEllipse(b, right - w - 20 * s, y + (h - d) / 2, d, d);
        PopFade(g, st);
    }
}
