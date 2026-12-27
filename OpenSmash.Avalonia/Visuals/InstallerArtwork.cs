// Setup's pages in the look of the game's Options: the header with the way through setup, the files and the options as rows with the
// main action in the corner. Choosing and moving: SetupMenu.cs.
using System.Drawing;
using System.Globalization;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    void PaintInstaller(Graphics g, int W, int H)
    {
        SetupPoint();
        if (IsFirstRun) PaintBootstrap(g, W, H); else if (_view == "build") PaintBuild(g, W, H); else PaintSetup(g, W, H);
        PaintSettingsLeaving(g, W, H);
        PaintHelpBar(g, W, H); PaintSettingsCorner(g, W, H);
        using (OnBlack()) PaintSetupHeader(g, W);
        SetupKeep();
    }

    // Setup opens as Play does: the mark lands on black. Then a round hole opens round it and the first page comes in behind.
    const float SetupLead = .85f, SetupOpens = .34f;
    // The page draws the name itself, so that it moves with its row; the box shows it only while it is written in.
    bool NameWritten => _username.IsFocused && (!Lively || SettingsIn(3) >= 1 && !Opening);
    bool Opening => IsInstaller && _lead > 0 && Lively && Lead >= 0 && Lead < _lead + SetupOpens;
    /// <summary>a press while the first page is still covered opens it at once, and does nothing on the page</summary>
    bool SkipOpening()
    {
        if (!Opening || Lead >= _lead) return false;
        _shownAt = Now - _lead; _viewAt = Now; InvalidateVisual(); return true;
    }
    void PaintSetupOpening(Graphics g, int W, int H)
    {
        if (!Opening) return;
        float t = Lead, s = _s, cx = W / 2f, cy = H * .45f, r = 104 * s, rim = 14 * s, p = Clamp01((t - _lead) / SetupOpens), land = Land(t / .34f), k = Math.Max(.01f, .3f + .7f * land + .5f * p * p);
        float open = p <= 0 ? 0 : r + (MathF.Sqrt(cx * cx + H * H) - r) * p * p * (3 - 2 * p);
        using (var b = new SolidBrush(Color.Black))
        using (var hole = new GraphicsPath())
        {
            hole.Holes(); hole.AddRectangle(new RectangleF(-2, -2, W + 4, H + 4));
            if (open > 1) hole.AddEllipse(new RectangleF(cx - open, cy - open, 2 * open, 2 * open));
            g.FillPath(b, hole);
        }
        float seen = p > 0 ? 1 - Clamp01(p / .55f) : Clamp01(t / .1f); if (seen <= 0) return;
        using (OnBlack())
        {
            var st = PushFade(g, seen, 0); var turn = g.Save(); g.TranslateTransform(cx - cx * k, cy - cy * k); g.ScaleTransform(k, k);
            void Disc(float q, Color c) { using var b = new SolidBrush(A(c)); g.FillEllipse(b, cx - q, cy - q, 2 * q, 2 * q); }
            Disc(r + rim, Color.White);
            using (var round = new GraphicsPath())
            {
                round.AddEllipse(new RectangleF(cx - r, cy - r, 2 * r, 2 * r)); var inner = g.Save(); g.SetClip(round, CombineMode.Intersect);
                g.DrawImage(SceneImage(PageColor(), 2 * r, 2 * r), new RectangleF(cx - r, cy - r, 2 * r, 2 * r), _alpha); g.Restore(inner);
            }
            LandingLight(g, cx, cy, r); g.Restore(turn);
            // (the name follows the mark, and leaves with it)
            float word = Clamp01((t - .2f) / .16f); var name = PushFade(g, word * (1 - Clamp01(p / .12f)), (1 - ArtworkTheme.Ease(word)) * 14 * s);
            PaintName(g, "OpenSmash Ultimate", cx, cy + r + 74 * s, 36 * s, Color.White, 0, Color.Transparent); PopFade(g, name);
            PopFade(g, st);
        }
    }

    // A pre-release says so on every page, setup's too, under the name: nothing beside it moves.
    void PaintTestLabel(Graphics g, float x, float h)
    {
        if (OpenSmash.Core.Updater.TestLabel is not string test) return;
        float s = _s; var tf = FB(9.5f * s, true); float tw = ArtworkTheme.TextWidth(g, test, tf, .8f * s, false), th = 12 * s, ty = h - th;
        using (var b = new SolidBrush(A(FrameYellow))) g.FillRectangle(b, x, ty, tw + 10 * s, th);
        ArtworkTheme.Label(g, test, tf, A(Color.Black), x + 5 * s, ty, th, .8f * s);
    }

    // The black bar at the top: the brand, and the steps of setup where the other pages have their names.
    void PaintSetupHeader(Graphics g, int W)
    {
        float s = _s, h = HeaderH * s, cy = h / 2, mark = 40 * s, x = 28 * s, wx = x + mark + 10 * s;
        using (var bar = new SolidBrush(Color.Black)) g.FillRectangle(bar, 0, 0, W, h);
        float right = PaintWindowButtons(g, W);
        if (_logo != null) g.DrawImage(_logo, new RectangleF((int)x, (int)(cy - mark / 2), (int)mark, (int)mark), 1);
        Font brand = Fnt(7, 21 * s), small = Fnt(7, 9.5f * s);
        float w1 = ArtworkTheme.TextWidth(g, "OPENSMASH", brand, 0, false), spread = (w1 - ArtworkTheme.TextWidth(g, "ULTIMATE", small, 0, false) - 2 * s) / 7;
        ArtworkTheme.Label(g, "OPENSMASH", brand, ArtworkTheme.Text, wx, cy - 19 * s, 24 * s);
        ArtworkTheme.Label(g, "ULTIMATE", small, ArtworkTheme.Mix(ArtworkTheme.Bg, ArtworkTheme.Text, .72f), wx + s, cy + 6 * s, 12 * s, spread);
        PaintTestLabel(g, x, h);

        string[] names = Installed && _view == "setup" || _jobKind != "install" && _view == "build" ? [] : ["Folder", "Game files", "Build"];
        int at = IsFirstRun ? 0 : _view == "setup" ? 1 : 2;
        if (names.Length == 0) return;
        float px = 17.5f * s, z = 24 * s, gap = 40 * s, all = names.Sum(n => NameWidth(n, px) + z + 9 * s) + gap * (names.Length - 1), left = Math.Max((W - all) / 2, wx + w1 + 30 * s);
        if (left + all > right - 20 * s) return;
        for (int i = 0; i < names.Length; i++)
        {
            float w = NameWidth(names[i], px); bool on = i == at, done = i < at || i == 2 && _view == "build" && _succeeded && !SetupWaits;
            Color ink = on ? Color.White : Color.FromArgb(255, 168, 174, 180), disc = done ? SetupGreen : on ? Vivid(PageColor()) : Color.FromArgb(255, 58, 64, 70);
            using (var b = new SolidBrush(disc)) g.FillEllipse(b, left, cy - z / 2, z, z);
            if (done) DrawMarkIn(g, "check", left + z * .22f, cy - z * .28f, z * .56f, Color.White); else PaintName(g, (i + 1).ToString(), left + z / 2, cy, 14 * s, Color.White, 0, Color.Transparent);
            PaintName(g, names[i], left + z + 9 * s + w / 2, cy, px, ink, 0, Color.Transparent);
            if (on) Poly(g, ArtworkTheme.Mix(PageColor(), Color.White, .12f), (left + (z + 9 * s + w) / 2, h - 11 * s), (left + (z + 9 * s + w) / 2 + 11 * s, h), (left + (z + 9 * s + w) / 2 - 11 * s, h));
            left += z + 9 * s + w; if (i == names.Length - 1) break;
            Poly(g, Color.FromArgb(255, 92, 98, 104), (left + gap / 2 - 4 * s, cy - 6 * s), (left + gap / 2 + 4 * s, cy), (left + gap / 2 - 4 * s, cy + 6 * s));
            left += gap;
        }
    }
    static readonly Color SetupGreen = Color.FromArgb(255, 34, 142, 70), SetupRed = Color.FromArgb(255, 200, 38, 32);

    // The band with the page's name, the way back when there is one, and the page's tabs hanging in it.
    void PaintSetupHead(Graphics g, int W, string title, string? under, string[] tabs, int tab)
    {
        _bandEnd = tabs.Length > 0 ? 54 : 40; PaintBand(g, W, title, under, (float)(Now - _viewAt)); _bandEnd = 40;
        if (under != null) PaintBack(g);
        float s = _s, y = HeaderH * s, h = 60 * s, th = 46 * s, px = 19 * s, gap = 8 * s;
        var widths = tabs.Select(t => Math.Max(132 * s, NameWidth(t, px) + 48 * s)).ToArray();
        float x = W - 40 * s - widths.Sum() - gap * (tabs.Length - 1);
        for (int i = 0; i < tabs.Length; i++)
        {
            string id = "setup:tab:" + i; bool on = i == tab; float w = widths[i], hv = ArtworkTheme.Ease(Hov(id, _hover == id));
            using (var p = new GraphicsPath())
            {
                p.AddPolygon([.. ArcLine(x + 18 * s, y + h - th + 16 * s, 16 * s, 186, 84, 10).Select(q => new PointF(q.X, q.Y)), .. ArcLine(x + w - 18 * s, y + h - th + 16 * s, 16 * s, 270, 84, 10).Select(q => new PointF(q.X, q.Y)), new(x + w + 4 * s, y + h), new(x - 4 * s, y + h)]);
                using var b = new SolidBrush(on ? ArtworkTheme.Bg : ArtworkTheme.Mix(Color.FromArgb(255, 104, 104, 116), Color.FromArgb(255, 190, 190, 200), hv)); g.FillPath(b, p);
            }
            PaintName(g, tabs[i], x + w / 2, y + h - th / 2 + 1 * s, px, on ? OptInk : TabInk(hv), 0, Color.Transparent);
            Says(id, tabs[i]); AddHit(id, x, y + h - th, w, th);
            x += w + gap;
        }
    }

    // The rows' place: in the middle, never wider than the game's.
    // In a tall window the page stays together, a little over the middle: its buttons do not fall to the bottom, far from the rest.
    (float Down, float Foot) SetupSpan(int H) { float over = Math.Max(0, H - (720 + 90) * _s); return (over * .4f, H - StatusH * _s - over * .6f); }
    (float X, float W) SetupColumn(int W) { float w = Math.Min(W - 2 * 60 * _s, 1040 * _s); return ((W - w) / 2, w); }

    const string GameHint = "With update 13.0.5 and DLC. yuzu and Ryujinx folders work.", KeysHint = "The folder with prod.keys and title.keys.", FirmwareHint = "Optional. Adds the console's own fonts.", BuildHint = "Takes about 10 minutes on a PC with 6 cores, longer on a slower one. You can stop and pick up later.";
    void PaintSetup(Graphics g, int W, int H)
    {
        float s = _s; var (down, foot) = SetupSpan(H); var (x, w) = SetupColumn(W);
        PaintSetupHead(g, W, Installed ? "Rebuild the game" : "Set up the game", Installed ? SetupParent : null, ["Your files", "Options"], _setupTab);
        bool windows = Project?.Platform == OpenSmash.Core.DesktopPlatform.Windows, mac = Project?.Platform == OpenSmash.Core.DesktopPlatform.MacOS, files = _setupTab == 0;
        int n = (files ? windows ? 5 : 4 : mac ? 3 : 4) + (!files && SaveDiskSupported ? 1 : 0); float h = (n > 5 ? 56 : n > 4 ? 59 : 68) * s, gap = (n > 5 ? 12 : n > 4 ? 13 : 18) * s;
        string note = files ? windows ? "Building downloads Microsoft's compiler, about 570 MB." : "Missing build tools are installed first. Your system may ask for your password."
            : mac ? "If your firewall is on, macOS asks once about connections when you host a room: choose Allow." : "The shaders are prepared after the build: Play opens when they are done.";
        bool tight = files && ShortOfSpace, doubt = files && !tight && _unconfirmed;
        if (doubt) note = "Some of your game files are not confirmed. Check files says what to do.";
        if (tight) note = OpenSmash.Launcher.UiLocale.Format("Only {0} GB free on this drive. Building needs about {1} GB.", Math.Floor(FreeSpace(Project!.Root)!.Value), BuildSpace(Project, SaveDiskOn));
        float all = n * h + (n - 1) * gap, room = foot - 146 * s - down - 116 * s, y = 146 * s + down + Math.Max(8 * s, (room - all) * .45f); int i = 0;
        // (the chosen row last: its frame lies over its neighbours)
        var rows = new List<(string Id, Action<float, int> Paint)>();
        if (files)
        {
            rows.Add(("game", (ry, k) => PaintPathRow(g, "game", "opt:card", "Game files", _gamePath, _gameStatus, CheckingFiles && VerdictHere == null ? null : _gameOk, VerdictHere is { Ok: false, Problem.Length: > 0 } v ? char.ToUpperInvariant(v.Problem[0]) + v.Problem[1..] : GameHint, x, ry, w, h)));
            rows.Add(("keys", (ry, k) => PaintPathRow(g, "keys", "opt:key", "Keys", _keysPath, _keysStatus, _keysOk, KeysHint, x, ry, w, h)));
            rows.Add(("firmware", (ry, k) => PaintPathRow(g, "firmware", "opt:chip", "Firmware", _fwPath, _fwStatus, _fwOk, FirmwareHint, x, ry, w, h)));
            rows.Add(("name", (ry, k) => PaintNameRow(g, x, ry, w, h, k)));
            if (windows) rows.Add(("license", (ry, k) => PaintOption(g, "opt:license", "opt:page", "Microsoft license terms", "Decline", "Accept", "Accepts the license terms for the C runtime and Windows SDK.", x, ry, w, h)));
        }
        else
        {
            rows.Add(("shortcuts", (ry, k) => PaintOption(g, "opt:shortcuts", "opt:pointer", "Desktop shortcut", "Off", "On", "A desktop shortcut that starts OpenSmash.", x, ry, w, h)));
            if (!mac) rows.Add(("firewall", (ry, k) => PaintOption(g, "opt:firewall", "opt:online", "Allow online play", "Off", "On", windows ? "Opens Windows Firewall for the game. Asks for administrator rights once." : "Opens the firewall for the game. Asks for administrator rights once.", x, ry, w, h)));
            rows.Add(("jobs", (ry, k) => PaintJobs(g, x, ry, w, h)));
            if (SaveDiskSupported) rows.Add(("save_disk", (ry, k) => PaintOption(g, "opt:save_disk", "opt:drive", "Save disk space", "Off", "On", "About 30 GB less. The game reads your own game files: keep them where they are.", x, ry, w, h)));
            rows.Add(("updates", (ry, k) => PaintOption(g, "opt:updates", "opt:manage", "Check for updates first", "Off", "On", "Looks for a newer OpenSmash on GitHub before building.", x, ry, w, h)));
        }
        var places = rows.Select(r => (r.Id, r.Paint, Y: y + i * (h + gap), K: i++)).ToList();
        foreach (var r in places.OrderBy(r => _setupSel.EndsWith(":" + r.Id))) { var st = PushIn(g, r.K); r.Paint(r.Y, r.K); PopFade(g, st); }

        float by = foot - 100 * s, bx = x + EdgeIn * s;
        var last = PushIn(g, n);
        if (note != "") ArtworkTheme.DrawText(g, note, FB(16 * s), A(tight || doubt ? SetupRed : ArtworkTheme.Muted), x - 2 * s, y + all + 14 * s, w, 24 * s);
        PopFade(g, last); last = PushRound(g, n);
        bx = SetupButton(g, "act:check", CheckingFiles ? "Checking\u2026" : "Check files", "check", bx, by, "Checks your game files, without building.");
        // (before the first build there are no logs, but questions)
        bool logs = Installed || BuildBegun || _failedBefore;
        if (logs && !ByPad) bx = SetupButton(g, "act:logs", "Open logs", "opt:page", bx, by, "The folder with the build's logs.");
        else if (!logs) bx = SetupButton(g, "setup:guide", "Guide", "about", bx, by, "What you need and which game files work. Opens in your browser.");
        if (windows && files) SetupButton(g, "setup:terms", "Read the terms", "opt:page", bx, by, "Opens Microsoft's license terms in your browser.");
        PopFade(g, last);
        if (_setupSel == _setupNeed && SetupMissing(_setupNeed)) _help = OpenSmash.Launcher.UiLocale.Text(_setupNeedText);
        string label = _failedBefore || BuildBegun ? "Resume" : _succeeded && _jobKind == "install" && !_jobDry ? "Build again" : Installed ? "Rebuild" : "Build the game";
        _corner = ("act:install", label, "build", VerdictHere is not { Ok: false });   // (off while the build would stop at the game files: CantUse.cs)
        if (Sel("act:install")) _help = OpenSmash.Launcher.UiLocale.Text(_gameOk == true && _keysOk == true ? BuildHint : "Choose your game files and keys first.");
    }

    // One of the smaller buttons under the rows; returns where the next one goes.
    float SetupButton(Graphics g, string id, string label, string mark, float x, float y, string help, bool enabled = true)
    {
        float s = _s, h = 46 * s, w = NameWidth(label, 19 * s) + h * .92f + 44 * s; var (dx, dy) = Sel(id) ? Nudge : (0, 0);
        OptButton(g, id, label, mark, x + dx, y + dy, w, h, enabled, Sel(id));
        if (Sel(id)) _help = OpenSmash.Launcher.UiLocale.Text(help);
        return x + w + 22 * s;
    }

    // A row's dark end with its name; returns where its pale end starts.
    float SetupRow(Graphics g, bool on, string mark, string name, float x, float y, float w, float h, float split, string help)
    {
        float s = _s; var (dx, dy) = on ? Nudge : (0, 0);
        var (names, px, _) = OptName(name, 25 * s, split - x - OptNameLeft(h, true) - 24 * s);
        OptRow(g, x + dx, y + dy, w, h, split + dx, mark, names, px, on, on ? OptSince("setup:" + name) : 1);
        if (on) _help = OpenSmash.Launcher.UiLocale.Text(help);
        return split + h * .21f + 18 * s;
    }

    // A row's own button gives way while it is held, as every other one (SettingsMenu.cs Sink).
    void SinkDoes(Graphics g, string id, string label, string mark, float x, float y, float w, float h, bool on)
    {
        var st = g.Save(); Sink(g, id, x, y, w, h, .94f); OptDoes(g, label, x, y, w, h, on, mark: mark); g.Restore(st);
    }

    void PaintPathRow(Graphics g, string id, string mark, string title, string path, string status, bool? ok, string hint, float x, float y, float w, float h, string? pick = null)
    {
        pick ??= "pick:" + id;
        float s = _s, ph = 38 * s, pw = Math.Max(150 * s, Math.Max(WordWidth("Browse", 19 * s), WordWidth("Clear", 19 * s)) + ph * 1.1f + 30 * s), end = x + w - 22 * s;
        bool clear = id == "firmware" && path != "" && !ByPad, on = Sel(pick) || Sel("clear:" + id), chosen = path != "";
        float from = SetupRow(g, on, mark, title, x, y, w, h, x + Math.Min(330 * s, w * .34f), hint), py = y + (h - ph) / 2;
        if (clear)
        {
            SinkDoes(g, "clear:" + id, "Clear", "bin", end - pw, py, pw, ph, Sel("clear:" + id)); AddHit("clear:" + id, end - pw - 6 * s, y, pw + 6 * s + 22 * s, h); end -= pw + 14 * s;
        }
        Says(pick, title, chosen ? path + ", " + UiLocaleText(status) : UiLocaleText(status)); Says("clear:" + id, "Clear", UiLocaleText(title));
        SinkDoes(g, pick, "Browse", "folder", end - pw, py, pw, ph, Sel(pick));
        AddHit(pick, x, y, (clear ? end + 7 * s : x + w) - x, h);
        // the folder, and under it what was found there
        float room = end - pw - 22 * s - from; Color tone = ok == false && chosen || SetupMissing(pick) ? SetupRed : ok == true && chosen ? SetupGreen : ArtworkTheme.Fade(OptInk, .75f);
        float line = y + h / 2 + (chosen ? 11 * s : 0), z = 14 * s, left = from;
        if (chosen)
        {
            var pf = FB(17 * s, true); string shown = path;
            while (shown.Length > 4 && ArtworkTheme.TextWidth(g, shown, pf, 0, false) > room) shown = "\u2026" + shown.TrimStart('\u2026')[1..];   // (a path keeps its end)
            ArtworkTheme.DrawText(g, shown, pf, A(OptInk), from - 2 * s, y + h / 2 - 25 * s, room + 8 * s, 24 * s, localize: false);
        }
        if (chosen && ok != null) { DrawMarkIn(g, ok == false ? "opt:warn" : "check", left, line - z / 2, z, A(tone)); left += z + 8 * s; }
        var (sf, text) = FitNav(g, status, (chosen ? 14.5f : 16.5f) * s, end - pw - 22 * s - left, false);
        if (text != status) (sf, text) = FitNav(g, status, 14 * s, end - pw - 22 * s - left, false);   // (all of it, a little smaller, before any of it is cut off)
        ArtworkTheme.Label(g, text, sf, A(tone), left, line - 12 * s, 24 * s);
    }

    Avalonia.Rect _nameRect;   // (where the text box goes: ClassicSurface.cs ArrangeOverride)
    void PaintNameRow(Graphics g, float x, float y, float w, float h, int k)
    {
        float s = _s, bh = 42 * s, from = SetupRow(g, Sel("setup:name"), "person", "Your name", x, y, w, h, x + Math.Min(330 * s, w * .34f), "Shown to other players online."), bw = x + w - 22 * s - from;
        using (new Scheme(ArtworkTheme, Color.White, OptInk, Slate)) SettingsBox(g, from, y + (h - bh) / 2, bw, bh, 0, _username.IsFocused);
        if (SetupMissing("setup:name")) using (var pen = new Pen(A(SetupRed), 3 * s)) g.DrawRectangle(pen, from, y + (h - bh) / 2, bw, bh);
        if (!NameWritten || string.IsNullOrEmpty(_username.Text))
        {
            string shown = string.IsNullOrEmpty(_username.Text) ? OpenSmash.Launcher.UiLocale.Text("Shown to other players online") : _username.Text;
            ArtworkTheme.DrawText(g, shown, FB(16 * s), A(string.IsNullOrEmpty(_username.Text) ? Color.FromArgb(255, 94, 102, 109) : OptInk), from + 11 * s, y, bw, h, localize: false);
        }
        Says("setup:name", "Your name", _username.Text ?? ""); AddHit("setup:name", x, y, w, h);
        var r = new Avalonia.Rect((from + 12 * s) / _pixelScale, (y + (h - bh) / 2 + 4 * s) / _pixelScale, Math.Max(1, (bw - 24 * s) / _pixelScale), (bh - 8 * s) / _pixelScale);
        if (r != _nameRect || NameWritten != _username.Opacity > .5) { _nameRect = r; Avalonia.Threading.Dispatcher.UIThread.Post(() => { UpdateNativeControls(); InvalidateArrange(); }); }
    }

    // Off and On (or the license terms' two answers) beside each other, as in Settings.
    void PaintOption(Graphics g, string id, string mark, string label, string no, string yes, string help, float x, float y, float w, float h)
    {
        float s = _s, ph = 38 * s, pw = Math.Max(136 * s, Math.Max(WordWidth(no, 19 * s), WordWidth(yes, 19 * s)) + 30 * s), ctl = 2 * pw + 14 * s, cx = x + w - 24 * s - ctl;
        SetupRow(g, Sel(id), mark, label, x, y, w, h, cx - 40 * s, help);
        OptTwo(g, id, no, yes, cx, y + (h - ph) / 2, ctl, ph, 14 * s);
        Says(id, label); AddHit(id, x, y, w, h);
    }

    // How many compilers run at once: less and more, the number between them. Below 1 is Auto (JobsShown), where it starts.
    void PaintJobs(Graphics g, float x, float y, float w, float h)
    {
        float s = _s, ph = 38 * s, pw = 64 * s, ctl = 2 * 136 * s + 14 * s, cx = x + w - 24 * s - ctl; bool on = Sel("opt:jobs");
        SetupRow(g, on, "opt:chip", "Compiler jobs", x, y, w, h, cx - 40 * s, "Compilers running at once. Fewer leaves the PC usable.");
        Says("opt:jobs", "Compiler jobs", JobsShown); Says("jobs:-", "Compiler jobs", "-"); Says("jobs:+", "Compiler jobs", "+");
        AddHit("opt:jobs", x, y, cx - x - 8 * s, h);
        foreach (int way in new[] { -1, 1 })
        {
            string id = way < 0 ? "jobs:-" : "jobs:+"; float at = way < 0 ? cx : cx + ctl - pw; bool can = way < 0 ? _jobs > 0 : _jobs < 64;
            var st = g.Save(); if (can) Sink(g, id, at, y + (h - ph) / 2, pw, ph, .94f);
            OptPill(g, "", at, y + (h - ph) / 2, pw, ph, on, can, false, Hov(id, can && _hover == id));
            using (var b = new SolidBrush(A(can ? OptInk : ArtworkTheme.Fade(OptInk, .4f)))) { g.FillRectangle(b, at + pw / 2 - 8 * s, y + h / 2 - 2 * s, 16 * s, 4 * s); if (way > 0) g.FillRectangle(b, at + pw / 2 - 2 * s, y + h / 2 - 8 * s, 4 * s, 16 * s); }
            g.Restore(st); if (can) AddHit(id, at, y, pw, h);
        }
        if (_editRow == "opt:jobs") EditArrows(g, cx + ctl / 2 - 26 * s, cx + ctl / 2 + 26 * s, y + h / 2, _jobs > 0, _jobs < 64);
        float jpx = 25 * s; jpx *= Math.Min(1, (ctl - 2 * pw - 60 * s) / Math.Max(1, NameWidth(JobsShown, jpx)));
        PaintName(g, JobsShown, cx + ctl / 2, y + h / 2, jpx, OptInk, 0, Color.Transparent);
    }
}
