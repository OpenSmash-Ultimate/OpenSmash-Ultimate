// Settings > Controls > Sticks > Calibrate (main's StickPage.cs, drawn on the surface): pick a connected pad, press a
// stick's CALIBRATE, let go of it, roll it round the edge: what fits that stick is saved straight away (the other is
// left as it is). Under each
// stick its Dead zone and Range sliders set the two by hand (a calibration moves them to what it measured) and save as
// they change, in the pad's [device <GUID>] section of config/controllers.ini (StickZones, StickCalibration.cs, shared
// with main), as the remap page's buttons do. SDL is open only while the page is shown, so the game finds the pads free.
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
    public int[] Deadzone { get; } = { 0, 0 };      // (each stick's sliders, 0 left 1 right: 0-50, 50-100)
    public int[] Range { get; } = { 100, 100 };

    // A slider moved by hand: the pad's four keys saved straight away (StickZones, StickCalibration.cs).
    public void SetDeadzone(int stick, int value) => SetSlider(Deadzone, stick, Math.Clamp(value, 0, StickCalibration.MaxDeadzone));
    public void SetRange(int stick, int value) => SetSlider(Range, stick, Math.Clamp(value, StickCalibration.MinOuter, 100));
    void SetSlider(int[] slider, int stick, int value)
    {
        if (!Ready || Measuring || slider[stick] == value) return;
        slider[stick] = value;
        if (WriteText(StickZones.Write(IniText(), Selected!, Deadzone, Range))) SetStatus("Saved.", false);
    }

    // The sliders back on what the pad's section holds (or its defaults).
    void SyncSliders()
    {
        if (Selected == null) { Deadzone[0] = Deadzone[1] = 0; Range[0] = Range[1] = 100; return; }
        var (dz, range) = StickZones.Read(IniText(), Selected);
        for (int k = 0; k < 2; k++) { Deadzone[k] = dz[k]; Range[k] = range[k]; }
    }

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
        if (Selected == null && Pads.Count > 0) { Selected = Pads[0]; SyncSliders(); }
        if (source.Problem == "" && Pads.Count == 0) SetStatus(NoPads, false);
        else if (source.Problem == "" && Status == NoPads) SetStatus("", false);
    }

    public void Choose(int index)
    {
        if (index < 0 || index >= Pads.Count) return;
        Selected = Pads[index]; Cal.Cancel(); SyncSliders(); SetStatus("", false);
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
        if (Cal.Now != was)
        {
            SetStatus("", false);
            if (Cal.Now == StickCalibration.Step.Done) SaveMeasured();
        }
    }

    // One stick measured (0 left, 1 right); the other keeps its values.
    public void Calibrate(int stick)
    {
        if (!Ready) return;
        Cal.Start(clock(), stick);
        SetStatus("", false);
    }

    public bool Cancel()
    {
        if (!Measuring) return false;
        Cal.Cancel(); SetStatus("Cancelled.", false);
        return true;
    }

    // A finished calibration: the measured stick's sliders moved to what it measured, and saved. A stick not measured,
    // or never moved, keeps what it had.
    void SaveMeasured()
    {
        for (int k = 0; k < 2; k++)
        {
            if (!Cal.Measures(k) || !Cal.Moved(k)) continue;
            var (dz, outer) = Cal.Result(Selected!.Type, k);
            Deadzone[k] = dz ?? StickCalibration.DefaultDeadzone(Selected.Type);
            Range[k] = outer ?? StickCalibration.DefaultOuter(Selected.Type);
        }
        if (WriteText(StickZones.Write(IniText(), Selected!, Deadzone, Range))) SetStatus("Saved.", false);
        Cal.Cancel();
    }

    public void Reset()
    {
        if (Selected == null) return;
        Cal.Cancel();
        if (WriteText(StickZones.Clear(IniText(), Selected))) { SetStatus("Sticks reset.", false); SyncSliders(); }
    }

    bool WriteText(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(iniPath)!);
            File.WriteAllText(iniPath, text, new UTF8Encoding(false));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("controllers.ini could not be written: " + e.Message, true); return false; }
    }

    void SetStatus(string text, bool bad) { Status = text; StatusBad = bad; }
}

public sealed partial class ClassicSurface
{
    StickState? _sticks;
    DispatcherTimer? _sticksTimer;
    readonly float[] _dzTrackX = new float[2], _dzTrackW = new float[2], _rangeTrackX = new float[2], _rangeTrackW = new float[2];   // (the sliders' tracks, for a drag: ClassicSurface's pointer handlers)
    bool _stickPadsOpen;   // (the controller dropdown)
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
        _stickPadsOpen = false;
    }

    // A slider's id: "sticks:dz:0" (the left stick's Dead zone), "sticks:range:1" (the right stick's Range).
    static (bool Dz, int Stick)? StickSliderOf(string id) =>
        id.StartsWith("sticks:dz:") && int.TryParse(id[10..], out int a) && a is 0 or 1 ? (true, a)
        : id.StartsWith("sticks:range:") && int.TryParse(id[13..], out int b) && b is 0 or 1 ? (false, b) : null;

    bool ActivateSticks(string id)
    {
        var r = _sticks;
        if (id == "nav:back") { Navigate("settings"); return true; }
        if (r == null) return false;
        bool wasOpen = _stickPadsOpen;
        _stickPadsOpen = false;
        if (id == "sticks:pads") _stickPadsOpen = !wasOpen && !r.Measuring;
        else if (id.StartsWith("sticks:pad:") && int.TryParse(id[11..], out int pad)) { r.Choose(pad); _remapFocus = _keys ? "sticks:pads" : ""; }
        else if (id is "sticks:calibrate:0" or "sticks:calibrate:1") r.Calibrate(id[^1] - '0');
        else if (id == "sticks:reset") r.Reset();
        else if (StickSliderOf(id) != null) { }   // (the sliders: a press sets them, DragStickSlider)
        else return false;
        return true;
    }

    // Esc closes the list, then stops a calibration, then goes back; the arrows and Enter work the controls as on the
    // remap page, and Left / Right change the slider that has the focus.
    bool HandleSticksKey(Key key)
    {
        if (key == Key.Escape)
        {
            if (_stickPadsOpen) { _stickPadsOpen = false; _remapFocus = _keys ? "sticks:pads" : ""; }
            else if (_sticks?.Cancel() != true) Navigate("settings");
            return true;
        }
        if (_keys && key is Key.Left or Key.Right && _sticks is { } r && StickSliderOf(_remapFocus) is { } sl)
        {
            int step = key == Key.Right ? 1 : -1;
            if (sl.Dz) r.SetDeadzone(sl.Stick, r.Deadzone[sl.Stick] + step);
            else r.SetRange(sl.Stick, r.Range[sl.Stick] + step);
            return true;
        }
        return HandleRemapKey(key);
    }

    // A press or drag on one of the sliders (the pointer's x in the surface's pixels).
    internal bool DragStickSlider(string pressed, float px)
    {
        if (_sticks == null || StickSliderOf(pressed) is not { } sl) return false;
        int k = sl.Stick;
        if (sl.Dz && _dzTrackW[k] > 0) _sticks.SetDeadzone(k, (int)Math.Round((px - _dzTrackX[k]) / _dzTrackW[k] * StickCalibration.MaxDeadzone));
        else if (!sl.Dz && _rangeTrackW[k] > 0) _sticks.SetRange(k, StickCalibration.MinOuter + (int)Math.Round((px - _rangeTrackX[k]) / _rangeTrackW[k] * (100 - StickCalibration.MinOuter)));
        else return false;
        return true;
    }

    void PaintSticks(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s, cw = W - 2 * x, colW = (cw - 24 * s) / 2;
        PaintSectionHead(g, "04 / SETTINGS", "CALIBRATE STICKS");
        var r = _sticks;
        var st = PushFade(g, Up((float)(Now - _viewAt), 0.2f), 16 * s);
        float top = ContentTop * s - 4 * s;
        bool Focus(string id) => _keys && _remapFocus == id;
        void Btn(string id, string label, float bx, float by, float bw, float bh, bool primary, bool enabled)
        {
            ArtworkTheme.ButtonAnimated(g, label, bx, by, bw, bh, s, primary, Hov(id, enabled && _hover == id), enabled, 12 * s, _alpha, press: Press(id));
            if (enabled && Focus(id))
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
        bool ready = r?.Ready == true, on = ready && r?.Measuring != true;
        float pw = Math.Min(420 * s, colW - 212 * s), fieldH = 40 * s;
        if (pads.Count == 0 || sel == null)
            ArtworkTheme.Label(g, "NO CONTROLLER CONNECTED", FM(12 * s), A(ArtworkTheme.Muted), x, top, fieldH, 12 * s * 0.16f);
        else
        {   // (the controller dropdown, as a Settings row's list: a slanted field, the pad's name, a chevron; its list is
            // drawn last, over the page)
            float fh = Hov("sticks:pads", on && (_hover == "sticks:pads" || _stickPadsOpen));
            using (var p = ArtworkTheme.Para(x, top, pw, fieldH, 8 * s))
            {
                using (var b = new SolidBrush(A(White(14 + (int)(10 * fh))))) g.FillPath(b, p);
                using (var pen = new Pen(A(_stickPadsOpen || Focus("sticks:pads") ? ArtworkTheme.Accent : ArtworkTheme.Mix(ArtworkTheme.Line, White(150), fh)), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            using var font = FM(13 * s);
            ArtworkTheme.Label(g, ArtworkTheme.FitText(g, sel.Name.ToUpperInvariant(), font, 13 * s * 0.06f, pw - 64 * s), font, A(on ? ArtworkTheme.Text : ArtworkTheme.Muted), x + 20 * s, top, fieldH, 13 * s * 0.06f);
            float chx = x + pw - 32 * s, chy = top + fieldH / 2, ca = 4.5f * s, dir = _stickPadsOpen ? -1 : 1;
            using (var pen = new Pen(A(_stickPadsOpen ? ArtworkTheme.Accent : ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, fh)), Math.Max(1.2f, 1.6f * s)))
                g.DrawLines(pen, new[] { new PointF(chx - ca, chy - ca * 0.5f * dir), new PointF(chx, chy + ca * 0.5f * dir), new PointF(chx + ca, chy - ca * 0.5f * dir) });
            if (on) AddHit("sticks:pads", x, top, pw, fieldH);
        }
        Btn("sticks:reset", "RESET STICKS", x + pw + 12 * s, top + 1 * s, 200 * s, fieldH - 2 * s, false, ready);   // (beside the dropdown: this pad's sticks)

        var cal = r?.Cal;
        float rad = 88 * s, circlesTop = top + fieldH + 20 * s, cy = circlesTop + 26 * s + rad;
        float dzY = cy + rad + 36 * s, rangeY = dzY + 38 * s, sh = 34 * s;
        void Slider(string id, string label, int value, int min, int max, float sx, float sw, float sy, out float trackX, out float trackW)
        {   // (as the Volume row's)
            float labelW = 120 * s, valueW = 56 * s, tx = sx + labelW, tw = sw - labelW - valueW, mid = sy + sh / 2, th = 4 * s, at = (value - min) / (float)(max - min);
            trackX = tx; trackW = tw;
            ArtworkTheme.DrawText(g, UiLocale.Text(label).ToUpperInvariant(), FM(12 * s, true), A(ArtworkTheme.Muted), sx, sy + (sh - 20 * s) / 2, labelW - 12 * s, 20 * s, localize: false);
            using (var b = new SolidBrush(A(White(40)))) g.FillRectangle(b, tx, mid - th / 2, tw, th);
            using (var b = new SolidBrush(A(on ? ArtworkTheme.Accent : ArtworkTheme.Muted))) g.FillRectangle(b, tx, mid - th / 2, tw * at, th);
            float kr = 7 * s, kx = tx + tw * at;
            using (var b = new SolidBrush(A(on ? ArtworkTheme.Text : ArtworkTheme.Muted))) g.FillEllipse(b, kx - kr, mid - kr, 2 * kr, 2 * kr);
            if (on && Focus(id))
                using (var pen = new Pen(A(ArtworkTheme.Accent), 2 * s)) g.DrawEllipse(pen, kx - kr - 3 * s, mid - kr - 3 * s, 2 * (kr + 3 * s), 2 * (kr + 3 * s));
            ArtworkTheme.DrawText(g, value + "%", FB(13 * s, true), A(on ? ArtworkTheme.Text : ArtworkTheme.Muted), tx + tw, sy + (sh - 22 * s) / 2, valueW, 22 * s, StringAlignment.Far, localize: false);
            if (on) AddHit(id, tx - kr, sy, tw + 2 * kr, sh);
        }
        for (int k = 0; k < 2; k++)
        {
            float px = x + k * (colW + 24 * s), cx = px + colW / 2;
            int slider = r?.Deadzone[k] ?? 0, range = r?.Range[k] ?? 100;
            bool measured = cal?.Now is StickCalibration.Step.Roll or StickCalibration.Step.Done && cal.Measures(k);
            ArtworkTheme.DrawText(g, k == 0 ? "LEFT STICK" : "RIGHT STICK", FM(12 * s, true), A(ArtworkTheme.Muted), px, circlesTop, colW, 20 * s, StringAlignment.Center);
            using (var fill = new SolidBrush(A(White(10)))) g.FillEllipse(fill, cx - rad, cy - rad, 2 * rad, 2 * rad);
            using (var pen = new Pen(A(ArtworkTheme.Muted), 1.5f * s)) g.DrawEllipse(pen, cx - rad, cy - rad, 2 * rad, 2 * rad);
            int dz = cal?.Now == StickCalibration.Step.Roll && cal.Measures(k) ? cal.DriftPercent(k) : slider;   // (rolling: the drift it saw; else the slider's)
            if (dz > 0)
                using (var fill = new SolidBrush(A(White(28)))) g.FillEllipse(fill, cx - rad * dz / 100f, cy - rad * dz / 100f, 2 * rad * dz / 100f, 2 * rad * dz / 100f);
            if (!measured && range < 100)
            {   // (the Range: past this ring counts as pushed all the way)
                float rr = rad * range / 100f;
                using var pen = new Pen(A(Color.FromArgb(150, ArtworkTheme.Accent)), 1.5f * s);
                g.DrawEllipse(pen, cx - rr, cy - rr, 2 * rr, 2 * rr);
            }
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
            float dx = (float)Math.Clamp(sx / 32767.0, -1, 1) * rad, dy = (float)Math.Clamp(sy / 32767.0, -1, 1) * rad;
            {   // (where the stick is: a fine crosshair and a 4 px dot, to read against the dead zone and the Range ring)
                float px0 = cx + dx, py0 = cy + dy, arm = 10 * s, gap = 3 * s;
                var c = A(sel == null ? ArtworkTheme.Muted : ArtworkTheme.Accent);
                using (var pen = new Pen(c, Math.Max(1, 1.2f * s)))
                {
                    g.DrawLine(pen, px0 - arm, py0, px0 - gap, py0); g.DrawLine(pen, px0 + gap, py0, px0 + arm, py0);
                    g.DrawLine(pen, px0, py0 - arm, px0, py0 - gap); g.DrawLine(pen, px0, py0 + gap, px0, py0 + arm);
                }
                using (var fill = new SolidBrush(c)) g.FillEllipse(fill, px0 - 2 * s, py0 - 2 * s, 4 * s, 4 * s);
            }
            // (under the stick: the measurement while calibrating; else how far it is pushed now, dim inside the dead zone
            // and in the accent once it counts as all the way)
            int now = StickCalibration.Percent(sx, sy);
            if (measured)
                ArtworkTheme.DrawText(g, UiLocale.Format("Drift {0}%   Reach {1}%", cal!.DriftPercent(k), cal.ReachPercent(k)), FB(13 * s), A(ArtworkTheme.Text),
                    px, cy + rad + 6 * s, colW, 22 * s, StringAlignment.Center, localize: false);
            else if (sel != null)
                ArtworkTheme.DrawText(g, now + "%", FB(14 * s, true), A(now <= slider ? ArtworkTheme.Muted : now >= range ? ArtworkTheme.Accent : ArtworkTheme.Text),
                    px, cy + rad + 6 * s, colW, 22 * s, StringAlignment.Center, localize: false);
            // (the stick's own Dead zone, then its Range, stacked under it)
            Slider("sticks:dz:" + k, "Dead zone", slider, 0, StickCalibration.MaxDeadzone, px, colW, dzY, out _dzTrackX[k], out _dzTrackW[k]);
            Slider("sticks:range:" + k, "Range", range, StickCalibration.MinOuter, 100, px, colW, rangeY, out _rangeTrackX[k], out _rangeTrackW[k]);
        }

        float bh = 38 * s, bw = 200 * s, by = rangeY + sh + 16 * s;
        for (int k = 0; k < 2; k++)   // (each stick's CALIBRATE under its sliders)
            Btn("sticks:calibrate:" + k, r?.Measuring == true && cal!.Stick == k ? "START OVER" : "CALIBRATE", x + k * (colW + 24 * s), by, bw, bh, true, ready);
        var step = cal?.Now ?? StickCalibration.Step.Idle;
        string prompt = r?.Status is { Length: > 0 } text ? text
            : step == StickCalibration.Step.Idle && sel != null ? ""   // (the sliders show what is saved)
            : StickCalibration.Prompt(step);
        float promptX = r?.Measuring == true && cal!.Stick == 1 ? x + colW + 24 * s : x;   // (under the stick being measured)
        ArtworkTheme.DrawText(g, prompt, FB(14 * s, step != StickCalibration.Step.Idle), A(r?.StatusBad == true ? ArtworkTheme.Bad : step == StickCalibration.Step.Idle ? ArtworkTheme.Muted : ArtworkTheme.Text),
            promptX, by + bh + 12 * s, cw - (promptX - x), 24 * s);
        ArtworkTheme.DrawText(g, "Changes apply the next time the game starts.", FB(13 * s), A(ArtworkTheme.Muted), x + colW + 24 * s, top + (fieldH - 22 * s) / 2, colW, 22 * s, StringAlignment.Far);   // (top right, out of the way)
        if (_stickPadsOpen && sel != null)
        {   // (the dropdown's list, over the page, as a Settings row's (DetailsArtwork.cs PaintDropdown): a cut-corner
            // panel, the hovered row washed in the accent with a bar at its left, the chosen one marked at its right)
            float itemH = 34 * s, ly = top + fieldH + 6 * s, listH = pads.Count * itemH + 8 * s;
            using (var p = ArtworkTheme.CutCorner(x, ly, pw, listH, 14 * s))
            {
                using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(White(60)), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            using var font = FM(13 * s);
            for (int i = 0; i < pads.Count; i++)
            {
                string id = "sticks:pad:" + i;
                float iy = ly + 4 * s + i * itemH;
                bool hot = _hover == id || Focus(id), chosen = pads[i] == sel;
                if (hot)
                {
                    using (var b = new SolidBrush(A(Color.FromArgb(46, ArtworkTheme.Accent)))) g.FillRectangle(b, x + 1, iy, pw - 2, itemH);
                    using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, x + 1, iy, 3 * s, itemH);
                }
                ArtworkTheme.Label(g, ArtworkTheme.FitText(g, pads[i].Name.ToUpperInvariant(), font, 13 * s * 0.06f, pw - 64 * s), font, A(hot || chosen ? ArtworkTheme.Text : ArtworkTheme.Muted), x + 20 * s, iy, itemH, 13 * s * 0.06f);
                if (chosen)
                    using (var b = new SolidBrush(A(ArtworkTheme.Accent)))
                        g.FillPolygon(b, new[] { new PointF(x + pw - 28 * s, iy + itemH / 2 - 4 * s), new PointF(x + pw - 18 * s, iy + itemH / 2 - 4 * s), new PointF(x + pw - 21 * s, iy + itemH / 2 + 4 * s), new PointF(x + pw - 31 * s, iy + itemH / 2 + 4 * s) });
                AddHit(id, x, iy, pw, itemH);
            }
        }
        PopFade(g, st);
    }
}
