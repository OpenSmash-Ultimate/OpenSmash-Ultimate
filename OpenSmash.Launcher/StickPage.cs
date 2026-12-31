using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
using System.Windows.Forms;

namespace OpenSmash.Launcher;

// Settings > Controls > Sticks > Calibrate: pick a connected pad from the dropdown, press a stick's CALIBRATE, let go of
// it, roll it round the edge: what fits that stick is saved straight away (the other is left as it is). Under each stick its Dead zone and
// Range sliders set the two by hand (a calibration moves them to what it measured) and save as they change, in the
// pad's [device <GUID>] section of config\controllers.ini (StickZones, StickCalibration.cs), as the remap page's buttons
// do (PadProfile.cs). The Esc menu's Controllers > Sticks page is the in-game side: its Recalibrate is for the GameCube
// adapter the game reads itself, for that run only.
internal sealed class StickPage : UserControl
{
    readonly string repo;
    readonly Func<IPadSource> makeSource;
    readonly Func<DateTime> clock;
    IPadSource? source;
    IReadOnlyList<PadDevice> pads = Array.Empty<PadDevice>();
    PadDevice? pad;
    readonly StickCalibration cal = new();
    (int X, int Y) left, right;
    string status = "";
    bool statusBad;
    float scale = 1;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 16 };
    readonly PadPicker padPick = new();
    readonly RoomButton[] calibrate = { new("CALIBRATE", "calibrate-left", primary: true), new("CALIBRATE", "calibrate-right", primary: true) };
    readonly RoomButton reset = new("RESET STICKS", "reset");
    readonly StickSlider[] deadzone =
        { new("deadzone-left", "Dead zone", 0, StickCalibration.MaxDeadzone), new("deadzone-right", "Dead zone", 0, StickCalibration.MaxDeadzone) };
    readonly StickSlider[] range =
        { new("range-left", "Range", StickCalibration.MinOuter, 100), new("range-right", "Range", StickCalibration.MinOuter, 100) };
    bool syncing;     // (the sliders set from the file: not a change to save)
    bool listOpen;    // (the controller dropdown's list, drawn over the page)
    int listHot = -1;
    DateTime nextScan;
    const string NoPads = "Connect a controller.";
    // A card in the 450 px the launcher gives it (as the remap page), its rows inset by Pad: the dropdown, RESET STICKS
    // and the note; each stick's name, circle and readout, its Dead zone and Range, its CALIBRATE; then the prompt.
    const float Pad = 24, Gap = 32;                       // (the card's inner padding; between the two sticks)
    const float R = 74;                                   // (a stick's circle)
    const float NameY = 50, CircleY = NameY + 36, SliderY = CircleY + 2 * R + 28, SliderH = 32, ButtonY = SliderY + 2 * SliderH + 16;
    public event Action? BackRequested;

    public string StatusText => status;
    public PadDevice? Selected => pad;
    public StickCalibration.Step Step => cal.Now;
    public bool ListOpen => listOpen;
    public StickSlider DeadzoneSlider(int stick) => deadzone[stick];
    public StickSlider RangeSlider(int stick) => range[stick];

    public StickPage(string repo, Func<IPadSource> makeSource, Func<DateTime>? clock = null)
    {
        this.repo = repo;
        this.makeSource = makeSource;
        this.clock = clock ?? (() => DateTime.UtcNow);
        Name = "stick-page";
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        AutoScaleMode = AutoScaleMode.None;
        Size = new Size(1088, 450);
        int tab = 10;
        padPick.TabIndex = tab++; padPick.Visible = false; Controls.Add(padPick);
        padPick.Click += (_, _) => { if (listOpen) CloseList(); else OpenList(); };
        reset.TabIndex = tab++; Controls.Add(reset);
        reset.Click += (_, _) => Reset();
        for (int k = 0; k < 2; k++)
        {
            foreach (var sl in new[] { deadzone[k], range[k] }) { sl.TabIndex = tab++; Controls.Add(sl); sl.Changed += SliderMoved; }
            int stick = k;
            calibrate[k].TabIndex = tab++; Controls.Add(calibrate[k]);
            calibrate[k].Click += (_, _) => Calibrate(stick);
        }
        timer.Tick += (_, _) => Poll();
    }

    string IniPath => GameFolder.ConfigFile(repo, "controllers.ini");
    string IniText() { try { return File.Exists(IniPath) ? File.ReadAllText(IniPath) : ""; } catch (IOException) { return ""; } }

    // Shown: SDL opened (the game's own SDL3.dll) and the pads listed; hidden: closed again, so the game gets them.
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
        UpdateButtons();
        timer.Start();
    }

    public void Stop()
    {
        timer.Stop();
        cal.Cancel();
        CloseList();
        source?.Dispose();
        source = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { Stop(); timer.Dispose(); }
        base.Dispose(disposing);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (listOpen)
        {   // (the open list: Up / Down choose, Enter takes, Esc closes)
            if (keyData == Keys.Escape) { CloseList(); return true; }
            if (keyData is Keys.Up or Keys.Down) { listHot = Math.Clamp((listHot < 0 ? Math.Max(0, IndexOfPad()) : listHot) + (keyData == Keys.Down ? 1 : -1), 0, pads.Count - 1); Invalidate(); return true; }
            if (keyData is Keys.Enter or Keys.Space) { if (listHot >= 0) ChoosePad(listHot); CloseList(); return true; }
        }
        if (keyData == Keys.Escape) { if (!CancelCalibration()) BackRequested?.Invoke(); return true; }
        if (keyData is Keys.Left or Keys.Right && ActiveControl is StickSlider { Focused: true, Enabled: true } sl) { sl.Value += keyData == Keys.Right ? 1 : -1; return true; }
        if (keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right) { MoveFocus(keyData); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    public bool CancelCalibration()
    {
        if (cal.Now is not (StickCalibration.Step.LetGo or StickCalibration.Step.Roll)) return false;
        cal.Cancel(); SetStatus("Cancelled.", false); UpdateButtons();
        return true;
    }

    // Arrows move between the dropdown, the sliders (Left / Right change one) and the buttons by position, Enter presses
    // one (as the remap page).
    public void MoveFocus(Keys key)
    {
        var items = Controls.Cast<Control>().Where(b => b is RoomButton or StickSlider or PadPicker && b.Visible && b.Enabled).ToList();
        if (items.Count == 0) return;
        if (ActiveControl is not { } cur || !cur.Focused || !items.Contains(cur)) { items.OrderBy(b => b.TabIndex).First().Focus(); return; }
        var c = cur.Bounds;
        float cx = c.X + c.Width / 2f, cy = c.Y + c.Height / 2f;
        bool sideways = key is Keys.Left or Keys.Right;
        var next = new List<(Control B, float Along, float Off)>();
        foreach (var b in items)
        {
            var r = b.Bounds;
            float dx = r.X + r.Width / 2f - cx, dy = r.Y + r.Height / 2f - cy;
            float along = key switch { Keys.Up => -dy, Keys.Down => dy, Keys.Left => -dx, _ => dx };
            if (along <= 1 || sideways && (r.Bottom <= c.Top || r.Top >= c.Bottom)) continue;
            next.Add((b, along, Math.Abs(sideways ? dy : dx)));
        }
        if (next.Count == 0) return;
        float near = next.Min(n => n.Along), band = sideways ? 1 : c.Height / 2f;
        next.Where(n => n.Along <= near + band).MinBy(n => n.Off).B.Focus();
    }

    void Scan()
    {
        nextScan = clock().AddSeconds(1);
        if (source == null)
        {
            bool had = pads.Count > 0;
            pads = Array.Empty<PadDevice>(); pad = null; cal.Cancel();
            if (had) { CloseList(); UpdatePadPick(); }
            UpdateButtons(); return;
        }
        var now = source.Pads();
        bool changed = now.Count != pads.Count || now.Where((p, i) => p != pads[i]).Any();
        pads = now;
        if (pad != null && !pads.Contains(pad)) { pad = null; cal.Cancel(); }
        if (pad == null && pads.Count > 0) { pad = pads[0]; SyncSliders(); }
        if (changed) { if (listOpen) CloseList(); UpdatePadPick(); UpdateButtons(); }
        if (source.Problem == "" && pads.Count == 0) SetStatus(NoPads, false);
        else if (source.Problem == "" && status == NoPads) SetStatus("", false);
    }

    int IndexOfPad() => pad == null ? -1 : pads.ToList().IndexOf(pad);

    void UpdatePadPick()
    {
        padPick.Value = pad?.Name ?? "";
        padPick.AccessibleName = pad?.Name ?? "";
        padPick.Visible = pads.Count > 0;
        padPick.Invalidate();
    }

    // The dropdown's list: drawn by the page over its own drawing (OnPaint), as the Settings rows' lists are.
    public void OpenList()
    {
        if (pads.Count == 0 || cal.Now is StickCalibration.Step.LetGo or StickCalibration.Step.Roll) return;
        listOpen = true; listHot = IndexOfPad(); padPick.Open = true; Invalidate();
    }

    void CloseList() { listOpen = false; listHot = -1; padPick.Open = false; Invalidate(); }

    RectangleF ListRow(int i)
    {
        var b = padPick.Bounds;
        float rowH = 34 * scale;
        return new RectangleF(b.X, b.Bottom + 6 * scale + 4 * scale + i * rowH, b.Width, rowH);
    }

    int ListRowAt(Point p) { for (int i = 0; i < pads.Count; i++) if (ListRow(i).Contains(p)) return i; return -1; }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!listOpen) return;
        int hot = ListRowAt(e.Location);
        if (hot != listHot) { listHot = hot; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!listOpen) return;
        int at = ListRowAt(e.Location);
        if (at >= 0) ChoosePad(at);
        CloseList();
    }

    // Another pad from the dropdown: its own dead zones and ranges on the sliders.
    public void ChoosePad(int index)
    {
        if (index < 0 || index >= pads.Count) return;
        pad = pads[index]; cal.Cancel(); SyncSliders(); SetStatus("", false); UpdatePadPick(); UpdateButtons();
    }

    // One reading of the sticks (the timer's tick; the tests call it with their own pad and clock).
    public void Poll()
    {
        bool measuring = cal.Now is StickCalibration.Step.LetGo or StickCalibration.Step.Roll;
        if (clock() >= nextScan && !measuring) Scan();
        if (pad == null || source == null) { left = right = (0, 0); return; }
        source.Pressed(pad.Id);   // (SDL's update)
        left = source.Stick(pad.Id, false);
        right = source.Stick(pad.Id, true);
        var was = cal.Now;
        cal.Feed(clock(), left, right);
        if (cal.Now != was)
        {
            SetStatus("", false);
            if (cal.Now == StickCalibration.Step.Done) SaveMeasured();
            UpdateButtons();
        }
        Invalidate();
    }

    // One stick measured (0 left, 1 right); the other keeps its values.
    public void Calibrate(int stick)
    {
        if (pad == null || source == null) return;
        CloseList();
        cal.Start(clock(), stick);
        SetStatus("", false);
        UpdateButtons();
    }

    // A finished calibration: the measured stick's sliders moved to what it measured, and saved. A stick not measured,
    // or never moved, keeps what it had.
    void SaveMeasured()
    {
        var dz = new[] { deadzone[0].Value, deadzone[1].Value }; var outer = new[] { range[0].Value, range[1].Value };
        for (int k = 0; k < 2; k++)
        {
            if (!cal.Measures(k) || !cal.Moved(k)) continue;
            var (d, o) = cal.Result(pad!.Type, k);
            dz[k] = d ?? StickCalibration.DefaultDeadzone(pad.Type);
            outer[k] = o ?? StickCalibration.DefaultOuter(pad.Type);
        }
        Sync(dz, outer);
        if (Write()) SetStatus("Saved.", false);
        cal.Cancel();
    }

    // A slider moved by hand: saved straight away.
    void SliderMoved()
    {
        if (syncing || pad == null) return;
        if (Write()) SetStatus("Saved.", false);
        Invalidate();
    }

    public void Reset()
    {
        if (pad == null) return;
        cal.Cancel();
        if (WriteText(StickZones.Clear(IniText(), pad))) { SetStatus("Sticks reset.", false); SyncSliders(); }
        UpdateButtons();
    }

    // The sliders back on what the pad's section holds (or its defaults).
    void SyncSliders()
    {
        if (pad == null) { Sync(new[] { 0, 0 }, new[] { 100, 100 }); return; }
        var (dz, outer) = StickZones.Read(IniText(), pad);
        Sync(dz, outer);
    }

    void Sync(int[] dz, int[] outer)
    {
        syncing = true;
        for (int k = 0; k < 2; k++) { deadzone[k].Value = dz[k]; range[k].Value = outer[k]; }
        syncing = false;
        Invalidate();
    }

    bool Write() => WriteText(StickZones.Write(IniText(), pad!, new[] { deadzone[0].Value, deadzone[1].Value }, new[] { range[0].Value, range[1].Value }));

    bool WriteText(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(IniPath)!);
            File.WriteAllText(IniPath, text, new UTF8Encoding(false));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("controllers.ini could not be written: " + e.Message, true); return false; }
    }

    void SetStatus(string text, bool bad) { status = text; statusBad = bad; Invalidate(); }

    void UpdateButtons()
    {
        bool ready = pad != null && source != null;
        bool measuring = cal.Now is StickCalibration.Step.LetGo or StickCalibration.Step.Roll;
        for (int k = 0; k < 2; k++)
        {
            calibrate[k].Enabled = ready;
            calibrate[k].Text = measuring && cal.Stick == k ? "START OVER" : "CALIBRATE";
        }
        reset.Enabled = ready;
        padPick.Enabled = ready && !measuring;
        foreach (var sl in deadzone.Concat(range)) sl.Enabled = ready && !measuring;
        Invalidate();
    }

    public void LayoutPage(float s)
    {
        scale = s;
        int X(float v) => (int)Math.Round((Pad + v) * s);   // (a place inside the padding)
        int Size(float v) => (int)Math.Round(v * s);       // (a size)
        float W = Width / s - 2 * Pad, colW = (W - Gap) / 2;
        float pickW = Math.Min(420, colW - 212);
        padPick.SetBounds(X(0), X(0), Size(pickW), Size(40));
        padPick.UiScale = s;
        reset.SetBounds(X(pickW + 12), X(1), Size(200), Size(38));   // (beside the dropdown: this pad's sticks)
        for (int k = 0; k < 2; k++)
        {   // (under each stick: its readout, then Dead zone and Range, then its CALIBRATE)
            float px = k * (colW + Gap);
            deadzone[k].SetBounds(X(px), X(SliderY), Size(colW), Size(SliderH));
            range[k].SetBounds(X(px), X(SliderY + SliderH + 4), Size(colW), Size(SliderH));
            deadzone[k].UiScale = range[k].UiScale = s;
            calibrate[k].SetBounds(X(px), X(ButtonY), Size(200), Size(38));
        }
        foreach (RoomButton b in Controls.OfType<RoomButton>()) b.UiScale = s;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics; float s = scale, W = Width / s - 2 * Pad, colW = (W - Gap) / 2;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var edge = new Pen(Color.FromArgb(36, 255, 255, 255), Math.Max(1, s))) g.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);   // (the card)
        using (var accent = new SolidBrush(Theme.Accent)) g.FillRectangle(accent, 0, 0, 40 * s, Math.Max(2, 2 * s));
        var inside = g.Save();
        g.TranslateTransform(Pad * s, Pad * s);   // (everything below inside the padding)
        void Text(string text, float x, float y, float width, float height, float size, Color color, bool bold = false, bool center = false, bool right = false)
        {
            using var font = Theme.Body(size * s, bold);
            using var brush = new SolidBrush(color);
            using var fmt = new StringFormat { Alignment = center ? StringAlignment.Center : right ? StringAlignment.Far : StringAlignment.Near, LineAlignment = StringAlignment.Center };
            g.DrawString(UiLocale.Text(text), font, brush, new RectangleF(x * s, y * s, width * s, height * s), fmt);
        }
        if (pads.Count == 0) Text("NO CONTROLLER CONNECTED", 0, 0, W, 40, 13, Theme.Muted, true);
        Text("Changes apply the next time the game starts.", colW + Gap, 0, colW, 40, 12, Theme.Muted, right: true);   // (top right, out of the way)
        float r = R;
        for (int k = 0; k < 2; k++)
        {
            bool measured = cal.Now is StickCalibration.Step.Roll or StickCalibration.Step.Done && cal.Measures(k);
            float px = k * (colW + Gap), cx = px + colW / 2, cy = CircleY + r;
            Text(k == 0 ? "LEFT STICK" : "RIGHT STICK", px, NameY, colW, 22, 12, Theme.Muted, true, center: true);
            using (var fill = new SolidBrush(Theme.Bg2)) g.FillEllipse(fill, (cx - r) * s, (cy - r) * s, 2 * r * s, 2 * r * s);
            using (var pen = new Pen(Theme.Muted, 1.5f * s)) g.DrawEllipse(pen, (cx - r) * s, (cy - r) * s, 2 * r * s, 2 * r * s);
            int dz = cal.Now == StickCalibration.Step.Roll && cal.Measures(k) ? Math.Max(cal.DriftPercent(k), 0) : deadzone[k].Value;   // (rolling: the drift it saw; else the slider's)
            if (dz > 0)
                using (var fill = new SolidBrush(Color.FromArgb(60, Theme.Muted))) g.FillEllipse(fill, (cx - r * dz / 100f) * s, (cy - r * dz / 100f) * s, 2 * r * dz / 100f * s, 2 * r * dz / 100f * s);
            if (!measured && range[k].Value < 100)
            {   // (the Range: past this ring counts as pushed all the way)
                float rr = r * range[k].Value / 100f;
                using var pen = new Pen(Color.FromArgb(160, Theme.Accent), 1.5f * s) { DashStyle = DashStyle.Dash };
                g.DrawEllipse(pen, (cx - rr) * s, (cy - rr) * s, 2 * rr * s, 2 * rr * s);
            }
            if (measured)
            {   // (the reach so far: each direction's farthest, joined to its neighbours reached too)
                var reach = cal.ReachOf(k);
                PointF At(int i)
                {
                    double a = (i + 0.5) / reach.Length * 2 * Math.PI - Math.PI, len = Math.Min(1, reach[i]) * r;
                    return new PointF((float)(cx + Math.Cos(a) * len) * s, (float)(cy - Math.Sin(a) * len) * s);
                }
                using var pen = new Pen(Theme.Accent, 2 * s);
                for (int i = 0; i < reach.Length; i++)
                {
                    int j = (i + 1) % reach.Length;
                    if (reach[i] > 0 && reach[j] > 0) { var (p, q) = (At(i), At(j)); g.DrawLine(pen, p.X, p.Y, q.X, q.Y); }
                }
            }
            var (sx, sy) = k == 0 ? left : right;
            float dx = (float)Math.Clamp(sx / 32767.0, -1, 1) * r, dy = (float)Math.Clamp(sy / 32767.0, -1, 1) * r;
            {   // (where the stick is: a fine crosshair and a 4 px dot, to read against the dead zone and the Range ring)
                float px0 = (cx + dx) * s, py0 = (cy + dy) * s, arm = 10 * s, gap = 3 * s;
                var c = pad == null ? Theme.Muted : Theme.Accent;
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
            if (measured) Text(UiLocale.Format("Drift {0}%   Reach {1}%", cal.DriftPercent(k), cal.ReachPercent(k)), px, cy + r + 4, colW, 22, 12, Theme.Text, center: true);
            else if (pad != null) Text(now + "%", px, cy + r + 4, colW, 22, 13, now <= deadzone[k].Value ? Theme.Muted : now >= range[k].Value ? Theme.Accent : Theme.Text, true, center: true);
        }
        float by = ButtonY + 38;
        string prompt = status != "" ? status
            : cal.Now == StickCalibration.Step.Idle && pad != null ? ""   // (the sliders show what is saved)
            : StickCalibration.Prompt(cal.Now);
        bool measuring = cal.Now is StickCalibration.Step.LetGo or StickCalibration.Step.Roll;
        float promptX = measuring && cal.Stick == 1 ? colW + Gap : 0;   // (under the stick being measured)
        Text(prompt, promptX, by + 8, W - promptX, 22, 13, statusBad ? Theme.Bad : cal.Now == StickCalibration.Step.Idle ? Theme.Muted : Theme.Text, cal.Now != StickCalibration.Step.Idle);
        g.Restore(inside);
        if (listOpen) PaintList(g);
    }

    // The open dropdown's list, as the Settings rows' (LauncherForm.Paint.cs PaintDropdown): a cut-corner panel, the
    // hovered row washed in the accent with a bar at its left, the chosen one marked at its right.
    void PaintList(Graphics g)
    {
        float s = scale;
        var b = padPick.Bounds;
        float fx = b.X, fw = b.Width, ly = b.Bottom + 6 * s, itemH = 34 * s, listH = pads.Count * itemH + 8 * s;
        using (var p = Theme.CutCorner(fx, ly, fw, listH, 14 * s))
        {
            using (var fill = new SolidBrush(Theme.Bg2)) g.FillPath(fill, p);
            using (var pen = new Pen(Color.FromArgb(60, 255, 255, 255), Math.Max(1, s))) g.DrawPath(pen, p);
        }
        using var font = Theme.Mono(13 * s);
        for (int i = 0; i < pads.Count; i++)
        {
            var row = ListRow(i);
            bool hot = i == listHot, sel = pads[i] == pad;
            if (hot)
            {
                using (var wash = new SolidBrush(Color.FromArgb(46, Theme.Accent))) g.FillRectangle(wash, fx + 1, row.Y, fw - 2, itemH);
                using (var bar = new SolidBrush(Theme.Accent)) g.FillRectangle(bar, fx + 1, row.Y, 3 * s, itemH);
            }
            string name = Theme.FitText(g, pads[i].Name.ToUpperInvariant(), font, 13 * s * 0.06f, fw - 64 * s);
            Theme.Label(g, name, font, hot || sel ? Theme.Text : Theme.Muted, fx + 20 * s, row.Y, itemH, 13 * s * 0.06f);
            if (sel)
                using (var mark = new SolidBrush(Theme.Accent))
                    g.FillPolygon(mark, new[] { new PointF(fx + fw - 28 * s, row.Y + itemH / 2 - 4 * s), new PointF(fx + fw - 18 * s, row.Y + itemH / 2 - 4 * s), new PointF(fx + fw - 21 * s, row.Y + itemH / 2 + 4 * s), new PointF(fx + fw - 31 * s, row.Y + itemH / 2 + 4 * s) });
        }
    }
}

// The controller dropdown's field, as a Settings row's list (LauncherForm.Paint.cs): a slanted box, the pad's name,
// a chevron that turns when the list is open. Its list is the page's (StickPage.PaintList).
internal sealed class PadPicker : Control
{
    bool hover, open;
    public float UiScale { get; set; } = 1;
    public string Value { get; set; } = "";
    public bool Open { get => open; set { open = value; Invalidate(); } }

    public PadPicker()
    {
        Name = "pads";
        TabStop = true;
        AccessibleRole = AccessibleRole.ComboBox;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);   // (the press opens or closes the list: no second Click on release to undo it)
        BackColor = Theme.Bg;
        MouseEnter += (_, _) => { hover = true; Invalidate(); };
        MouseLeave += (_, _) => { hover = false; Invalidate(); };
        GotFocus += (_, _) => Invalidate(); LostFocus += (_, _) => Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left && Enabled) { Focus(); OnClick(EventArgs.Empty); } }
    protected override void OnClick(EventArgs e) { if (Enabled) base.OnClick(e); }
    protected override bool IsInputKey(Keys k) => k is Keys.Enter or Keys.Space || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode is Keys.Enter or Keys.Space && !open) { OnClick(EventArgs.Empty); e.Handled = true; } }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics; float s = UiScale, h = Height - 4 * s;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool lit = Enabled && (hover || open || Focused && ShowFocusCues);
        using (var p = Theme.Para(0, 2 * s, Width - 1, h, 8 * s))
        {
            using (var fill = new SolidBrush(Color.FromArgb(lit ? 26 : 14, 255, 255, 255))) g.FillPath(fill, p);
            using (var pen = new Pen(open || Focused && ShowFocusCues ? Theme.Accent : Color.FromArgb(lit ? 150 : 70, 255, 255, 255), Math.Max(1, 1.2f * s))) g.DrawPath(pen, p);
        }
        using var font = Theme.Mono(13 * s);
        string text = Theme.FitText(g, Value.ToUpperInvariant(), font, 13 * s * 0.06f, Width - 64 * s);
        Theme.Label(g, text, font, Enabled ? Theme.Text : Theme.Muted, 20 * s, 2 * s, h, 13 * s * 0.06f);
        float chx = Width - 32 * s, chy = 2 * s + h / 2, ca = 4.5f * s, dir = open ? -1 : 1;
        using (var pen = new Pen(open ? Theme.Accent : Enabled ? Theme.Text : Theme.Muted, Math.Max(1.2f, 1.6f * s)))
            g.DrawLines(pen, new[] { new PointF(chx - ca, chy - ca * 0.5f * dir), new PointF(chx, chy + ca * 0.5f * dir), new PointF(chx + ca, chy - ca * 0.5f * dir) });
    }
}

// One of the page's sliders (Dead zone 0-50%, Range 50-100%): dragged, clicked, or Left / Right while it has the
// focus (StickPage.ProcessCmdKey).
internal sealed class StickSlider : Control
{
    readonly string label;
    readonly int min, max;
    int value;
    public float UiScale { get; set; } = 1;
    public event Action? Changed;

    public int Value
    {
        get => value;
        set { int v = Math.Clamp(value, min, max); if (v == this.value) return; this.value = v; Invalidate(); Changed?.Invoke(); }
    }

    public StickSlider(string name, string label, int min, int max)
    {
        Name = name;
        this.label = label;
        this.min = min; this.max = max; value = min;
        TabStop = true;
        AccessibleRole = AccessibleRole.Slider;
        AccessibleName = label;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        BackColor = Theme.Bg;
    }

    RectangleF Track { get { float l = 120 * UiScale, v = 56 * UiScale; return new RectangleF(l, Height / 2f - 2 * UiScale, Math.Max(20, Width - l - v), 4 * UiScale); } }
    float At => (value - min) / (float)(max - min);

    void SetFromX(float x) { var t = Track; Value = min + (int)Math.Round((x - t.X) / t.Width * (max - min)); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button != MouseButtons.Left || !Enabled) return; Focus(); SetFromX(e.X); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (e.Button == MouseButtons.Left && Enabled) SetFromX(e.X); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics; float s = UiScale;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var t = Track;
        Color text = Enabled ? Theme.Text : Theme.Muted;
        using (var font = Theme.Body(12 * s, true))
        using (var brush = new SolidBrush(Theme.Muted))
        using (var fmt = new StringFormat { LineAlignment = StringAlignment.Center })
            g.DrawString(UiLocale.Text(label).ToUpperInvariant(), font, brush, new RectangleF(0, 0, t.X - 12 * s, Height), fmt);
        using (var b = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) g.FillRectangle(b, t);
        using (var b = new SolidBrush(Enabled ? Theme.Accent : Theme.Muted)) g.FillRectangle(b, t.X, t.Y, t.Width * At, t.Height);
        float r = 7 * s, kx = t.X + t.Width * At, ky = t.Y + t.Height / 2;
        using (var b = new SolidBrush(text)) g.FillEllipse(b, kx - r, ky - r, 2 * r, 2 * r);
        if (Focused) using (var pen = new Pen(Theme.Accent, 2 * s)) g.DrawEllipse(pen, kx - r - 3 * s, ky - r - 3 * s, 2 * (r + 3 * s), 2 * (r + 3 * s));
        using (var font = Theme.Body(13 * s, true))
        using (var brush = new SolidBrush(text))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
            g.DrawString(value + "%", font, brush, new RectangleF(t.Right, 0, Width - t.Right, Height), fmt);
    }
}
