// Settings > Controls > Sticks > Calibrate (main's StickPage.cs, drawn on the surface): pick a connected pad, press
// CALIBRATE, let go of the sticks, roll them round the edge, SAVE. The dead zone and outer zone that fit
// (StickCalibration.cs, shared with main) go in the pad's [device <GUID>] section of config/controllers.ini, as the
// remap page's buttons do. SDL is open only while the page is shown, so the game finds the pads free.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

// The page's state, apart from its drawing (the desktop tests drive it with simulated pads and a clock).
internal sealed class StickState
{
    readonly string iniPath;
    readonly Func<IPadSource> makeSource;
    readonly Func<DateTime> clock;
    IPadSource? source;
    DateTime nextScan;
    internal const string NoPads = "Connect a controller.";

    public StickCalibration Cal { get; } = new();
    public IReadOnlyList<PadDevice> Pads { get; private set; } = Array.Empty<PadDevice>();
    public PadDevice? Selected { get; private set; }
    public (int X, int Y) Left { get; private set; }
    public (int X, int Y) Right { get; private set; }
    public string Status { get; private set; } = "";
    public bool StatusBad { get; private set; }
    public bool Ready => Selected != null && source != null;
    public bool Measuring => Cal.Now is StickCalibration.Step.LetGo or StickCalibration.Step.Roll;

    public StickState(string iniPath, Func<IPadSource> makeSource, Func<DateTime>? clock = null)
    {
        this.iniPath = iniPath;
        this.makeSource = makeSource;
        this.clock = clock ?? (() => DateTime.UtcNow);
    }

    public string IniText() { try { return File.Exists(iniPath) ? File.ReadAllText(iniPath) : ""; } catch (IOException) { return ""; } }

    public void Start()
    {
        if (source == null)
        {
            try { source = makeSource(); }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException)
            {
                source = null; SetStatus("Controllers could not be read: " + e.Message, true);
            }
        }
        if (source != null && source.Problem != "") SetStatus(source.Problem, true);
        Scan();
    }

    public void Stop()
    {
        Cal.Cancel();
        source?.Dispose();
        source = null;
    }

    void Scan()
    {
        nextScan = clock().AddSeconds(1);
        if (source == null) { Pads = Array.Empty<PadDevice>(); Selected = null; return; }
        Pads = source.Pads();
        if (Selected != null && !Pads.Contains(Selected)) { Selected = null; Cal.Cancel(); }
        if (Selected == null && Pads.Count > 0) Selected = Pads[0];
        if (source.Problem == "" && Pads.Count == 0) SetStatus(NoPads, false);
        else if (source.Problem == "" && Status == NoPads) SetStatus("", false);
    }

    public void Choose(int index)
    {
        if (index < 0 || index >= Pads.Count) return;
        Selected = Pads[index]; Cal.Cancel(); SetStatus("", false);
    }

    // One reading of the sticks (the surface's timer; the tests call it with their own pad and clock).
    public void Poll()
    {
        if (clock() >= nextScan && !Measuring) Scan();
        if (Selected == null || source == null) { Left = Right = (0, 0); return; }
        source.Pressed(Selected.Id);   // (SDL's update)
        Left = source.Stick(Selected.Id, false);
        Right = source.Stick(Selected.Id, true);
        var was = Cal.Now;
        Cal.Feed(clock(), Left, Right);
        if (Cal.Now != was) SetStatus("", false);
    }

    public void Calibrate()
    {
        if (!Ready) return;
        Cal.Start(clock());
        SetStatus("", false);
    }

    public bool Cancel()
    {
        if (!Measuring) return false;
        Cal.Cancel(); SetStatus("Cancelled.", false);
        return true;
    }

    public void Save()
    {
        if (Selected == null || Cal.Now != StickCalibration.Step.Done) return;
        var (dz, outer) = Cal.Result(Selected.Type);
        if (Write(dz, outer)) { Cal.Cancel(); SetStatus(StickCalibration.Saved(dz, outer), false); }
    }

    public void Reset()
    {
        if (Selected == null) return;
        Cal.Cancel();
        if (Write(null, null)) SetStatus("Sticks reset.", false);
    }

    bool Write(int? deadzone, int? outer)
    {
        try
        {
            string section = PadProfile.SectionFor(Selected!.Guid), comment = Selected.Name + " (" + Selected.Type + ")";
            string text = PadProfile.Set(IniText(), section, "deadzone", deadzone?.ToString(), comment);
            text = PadProfile.Set(text, section, "outer_zone", outer?.ToString(), comment);
            Directory.CreateDirectory(Path.GetDirectoryName(iniPath)!);
            File.WriteAllText(iniPath, text, new UTF8Encoding(false));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("controllers.ini could not be written: " + e.Message, true); return false; }
    }

    // The pad's saved dead zone and outer zone, as the game takes them (a key no section sets: the game's default).
    public (string Deadzone, string Outer) SavedValues()
    {
        if (Selected == null) return ("", "");
        string ini = IniText();
        string Of(string key)
        {
            var (v, from) = PadProfile.Effective(ini, Selected.Guid, Selected.Name, Selected.Type, key);
            return from == "" || v == "" ? "default" : v + "%";
        }
        return (Of("deadzone"), Of("outer_zone"));
    }

    void SetStatus(string text, bool bad) { Status = text; StatusBad = bad; }
}

public sealed partial class ClassicSurface
{
    StickState? _sticks;
    DispatcherTimer? _sticksTimer;
    internal StickState? Sticks => _sticks;

    void EnterSticks()
    {
        _remapFocus = "";
        if (Project == null) return;
        string root = Project.Root;
        _sticks = new StickState(Project.ConfigFile("controllers.ini"), PadSourceFactory ?? (() => PadSources.ForProject(root)));
        _sticks.Start();
        _sticksTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _sticksTimer.Tick += (_, _) => { _sticks?.Poll(); InvalidateVisual(); };
        _sticksTimer.Start();
    }

    void LeaveSticks()
    {
        _sticksTimer?.Stop(); _sticksTimer = null;
        _sticks?.Stop(); _sticks = null;
    }

    bool ActivateSticks(string id)
    {
        var r = _sticks;
        if (id == "nav:back") { Navigate("settings"); return true; }
        if (r == null) return false;
        if (id.StartsWith("sticks:pad:") && int.TryParse(id[11..], out int pad)) r.Choose(pad);
        else if (id == "sticks:calibrate") r.Calibrate();
        else if (id == "sticks:save") r.Save();
        else if (id == "sticks:reset") r.Reset();
        else return false;
        return true;
    }

    // Esc stops a calibration first, then goes back; the arrows and Enter work the buttons as on the remap page.
    bool HandleSticksKey(Key key)
    {
        if (key == Key.Escape)
        {
            if (_sticks?.Cancel() != true) Navigate("settings");
            return true;
        }
        return HandleRemapKey(key);
    }

    void PaintSticks(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s, cw = W - 2 * x, colW = (cw - 24 * s) / 2;
        PaintSectionHead(g, "04 / SETTINGS", "CALIBRATE STICKS");
        var r = _sticks;
        var st = PushFade(g, Up((float)(Now - _viewAt), 0.2f), 16 * s);
        float top = ContentTop * s - 4 * s;
        void Btn(string id, string label, float bx, float by, float bw, float bh, bool primary, bool enabled, bool selected = false)
        {
            ArtworkTheme.ButtonAnimated(g, label, bx, by, bw, bh, s, primary || selected, Hov(id, enabled && _hover == id), enabled, 12 * s, _alpha, press: Press(id));
            if (enabled && _keys && _remapFocus == id)
            {   // (the arrows' button: an accent edge, as on the remap page)
                using var path = ArtworkTheme.Para(bx, by, bw, bh, Math.Min(12 * s, bh * 0.24f));
                var clip = g.Save();
                g.SetClip(path, CombineMode.Intersect);
                using (var pen = new Pen(A(ArtworkTheme.Accent), 4 * s)) g.DrawPath(pen, path);
                g.Restore(clip);
            }
            if (enabled) AddHit(id, bx, by, bw, bh);
        }
        var pads = r?.Pads ?? Array.Empty<PadDevice>();
        var sel = r?.Selected;
        if (pads.Count == 0)
            ArtworkTheme.Label(g, "NO CONTROLLER CONNECTED", FM(12 * s), A(ArtworkTheme.Muted), x, top, 38 * s, 12 * s * 0.16f);
        float pw = (cw - 3 * 10 * s) / 4;
        using (var padFont = ArtworkTheme.Body(12 * s, true))
            for (int i = 0; i < Math.Min(4, pads.Count); i++)
                Btn("sticks:pad:" + i, ArtworkTheme.FitText(g, pads[i].Name.ToUpperInvariant(), padFont, padFont.Size * 0.1f, pw - 32 * s),
                    x + i * (pw + 10 * s), top, pw, 38 * s, false, true, pads[i] == sel);

        var cal = r?.Cal;
        bool measured = cal?.Now is StickCalibration.Step.Roll or StickCalibration.Step.Done;
        var saved = r?.SavedValues() ?? ("", "");
        int savedDz = int.TryParse(saved.Item1.TrimEnd('%'), out int d) ? d : 0;
        float rad = 96 * s, circlesTop = top + 58 * s;
        for (int k = 0; k < 2; k++)
        {
            float px = x + k * (colW + 24 * s), cx = px + colW / 2, cy = circlesTop + 26 * s + rad;
            ArtworkTheme.DrawText(g, k == 0 ? "LEFT STICK" : "RIGHT STICK", FM(12 * s, true), A(ArtworkTheme.Muted), px, circlesTop, colW, 20 * s, StringAlignment.Center);
            using (var fill = new SolidBrush(A(White(10)))) g.FillEllipse(fill, cx - rad, cy - rad, 2 * rad, 2 * rad);
            using (var pen = new Pen(A(ArtworkTheme.Muted), 1.5f * s)) g.DrawEllipse(pen, cx - rad, cy - rad, 2 * rad, 2 * rad);
            int dz = measured ? cal!.DriftPercent(k) : savedDz;
            if (dz > 0)
                using (var fill = new SolidBrush(A(White(28)))) g.FillEllipse(fill, cx - rad * dz / 100f, cy - rad * dz / 100f, 2 * rad * dz / 100f, 2 * rad * dz / 100f);
            if (measured)
            {   // (the reach so far: each direction's farthest, joined to its neighbours reached too)
                var reach = cal!.ReachOf(k);
                PointF At(int i)
                {
                    double a = (i + 0.5) / reach.Length * 2 * Math.PI - Math.PI, len = Math.Min(1, reach[i]) * rad;
                    return new PointF((float)(cx + Math.Cos(a) * len), (float)(cy - Math.Sin(a) * len));
                }
                using var pen = new Pen(A(ArtworkTheme.Accent), 2 * s);
                for (int i = 0; i < reach.Length; i++)
                {
                    int j = (i + 1) % reach.Length;
                    if (reach[i] > 0 && reach[j] > 0) { var (p, q) = (At(i), At(j)); g.DrawLine(pen, p.X, p.Y, q.X, q.Y); }
                }
            }
            var (sx, sy) = r == null ? (0, 0) : k == 0 ? r.Left : r.Right;
            float dx = (float)Math.Clamp(sx / 32767.0, -1, 1) * rad, dy = (float)Math.Clamp(sy / 32767.0, -1, 1) * rad, dot = 9 * s;
            using (var fill = new SolidBrush(A(sel == null ? ArtworkTheme.Muted : ArtworkTheme.Accent))) g.FillEllipse(fill, cx + dx - dot, cy + dy - dot, 2 * dot, 2 * dot);
            if (measured)
                ArtworkTheme.DrawText(g, UiLocale.Format("Drift {0}%   Reach {1}%", cal!.DriftPercent(k), cal.ReachPercent(k)), FB(13 * s), A(ArtworkTheme.Text),
                    px, cy + rad + 8 * s, colW, 22 * s, StringAlignment.Center, localize: false);
        }

        float by = circlesTop + 26 * s + 2 * rad + 40 * s, bh = 38 * s, bw = 200 * s;
        bool ready = r?.Ready == true;
        Btn("sticks:calibrate", r?.Measuring == true ? "START OVER" : "CALIBRATE", x, by, bw, bh, true, ready);
        Btn("sticks:save", "SAVE", x + bw + 12 * s, by, bw, bh, false, ready && cal?.Now == StickCalibration.Step.Done);
        Btn("sticks:reset", "RESET STICKS", x + 2 * (bw + 12 * s), by, bw, bh, false, ready);
        var step = cal?.Now ?? StickCalibration.Step.Idle;
        string prompt = r?.Status is { Length: > 0 } text ? text
            : step == StickCalibration.Step.Idle && sel != null ? UiLocale.Format("Saved: dead zone {0}, outer zone {1}.", UiLocale.Text(saved.Item1), UiLocale.Text(saved.Item2))
            : StickCalibration.Prompt(step);
        ArtworkTheme.DrawText(g, prompt, FB(14 * s, step != StickCalibration.Step.Idle), A(r?.StatusBad == true ? ArtworkTheme.Bad : step == StickCalibration.Step.Idle ? ArtworkTheme.Muted : ArtworkTheme.Text),
            x, by + bh + 12 * s, cw, 24 * s);
        ArtworkTheme.DrawText(g, "Changes apply the next time the game starts.", FB(13 * s), A(ArtworkTheme.Muted), x, by + bh + 38 * s, cw, 22 * s);
        PopFade(g, st);
    }
}
