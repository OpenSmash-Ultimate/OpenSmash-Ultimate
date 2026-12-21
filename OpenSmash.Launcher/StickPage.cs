using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
using System.Windows.Forms;

namespace OpenSmash.Launcher;

// Settings > Controls > Sticks > Calibrate: pick a connected pad, press CALIBRATE, let go of the sticks, roll them round
// the edge, SAVE. The dead zone and outer zone that fit (StickCalibration.cs) go in the pad's [device <GUID>] section of
// config\controllers.ini, as the remap page's buttons do (PadProfile.cs). The Esc menu's Controllers > Sticks page is the
// in-game side: its Recalibrate is for the GameCube adapter the game reads itself, for that run only.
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
    readonly List<RoomButton> padButtons = new();
    readonly RoomButton calibrate = new("CALIBRATE", "calibrate", primary: true), save = new("SAVE", "save"), reset = new("RESET STICKS", "reset");
    DateTime nextScan;
    const string NoPads = "Connect a controller.";
    public event Action? BackRequested;

    public string StatusText => status;
    public PadDevice? Selected => pad;
    public StickCalibration.Step Step => cal.Now;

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
        Size = new Size(1088, 440);
        int tab = 10;
        foreach (var b in new[] { calibrate, save, reset }) { b.TabIndex = tab++; Controls.Add(b); }
        calibrate.Click += (_, _) => Calibrate();
        save.Click += (_, _) => Save();
        reset.Click += (_, _) => Reset();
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
        if (keyData == Keys.Escape) { if (!CancelCalibration()) BackRequested?.Invoke(); return true; }
        if (keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right) { MoveFocus(keyData); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    public bool CancelCalibration()
    {
        if (cal.Now is not (StickCalibration.Step.LetGo or StickCalibration.Step.Roll)) return false;
        cal.Cancel(); SetStatus("Cancelled.", false); UpdateButtons();
        return true;
    }

    // Arrows move between the buttons by position, Enter presses one (as the remap page).
    public void MoveFocus(Keys key)
    {
        var items = Controls.OfType<RoomButton>().Where(b => b.Visible && b.Enabled).ToList();
        if (items.Count == 0) return;
        if (ActiveControl is not RoomButton cur || !cur.Focused || !items.Contains(cur)) { items.OrderBy(b => b.TabIndex).First().Focus(); return; }
        var c = cur.Bounds;
        float cx = c.X + c.Width / 2f, cy = c.Y + c.Height / 2f;
        bool sideways = key is Keys.Left or Keys.Right;
        var next = new List<(RoomButton B, float Along, float Off)>();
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
            if (had) RebuildPadButtons();
            UpdateButtons(); return;
        }
        var now = source.Pads();
        bool changed = now.Count != pads.Count || now.Where((p, i) => p != pads[i]).Any();
        pads = now;
        if (pad != null && !pads.Contains(pad)) { pad = null; cal.Cancel(); }
        if (pad == null && pads.Count > 0) pad = pads[0];
        if (changed) { RebuildPadButtons(); UpdateButtons(); }
        if (source.Problem == "" && pads.Count == 0) SetStatus(NoPads, false);
        else if (source.Problem == "" && status == NoPads) SetStatus("", false);
    }

    void RebuildPadButtons()
    {
        foreach (var b in padButtons) { Controls.Remove(b); b.Dispose(); }
        padButtons.Clear();
        int i = 0;
        foreach (var p in pads.Take(4))
        {
            var b = new RoomButton(p.Name.ToUpperInvariant(), "pad-" + i++) { TabIndex = i, AccessibleName = p.Name, FitLabel = true };
            var chosen = p;
            b.Click += (_, _) => { pad = chosen; cal.Cancel(); SetStatus("", false); UpdateButtons(); };
            padButtons.Add(b); Controls.Add(b);
        }
        LayoutPage(scale);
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
        if (cal.Now != was) { SetStatus("", false); UpdateButtons(); }
        Invalidate();
    }

    public void Calibrate()
    {
        if (pad == null || source == null) return;
        cal.Start(clock());
        SetStatus("", false);
        UpdateButtons();
    }

    public void Save()
    {
        if (pad == null || cal.Now != StickCalibration.Step.Done) return;
        var (dz, outer) = cal.Result(pad.Type);
        if (Write(dz, outer)) { cal.Cancel(); SetStatus(StickCalibration.Saved(dz, outer), false); }
        UpdateButtons();
    }

    public void Reset()
    {
        if (pad == null) return;
        cal.Cancel();
        if (Write(null, null)) SetStatus("Sticks reset.", false);
        UpdateButtons();
    }

    bool Write(int? deadzone, int? outer)
    {
        try
        {
            string section = PadProfile.SectionFor(pad!.Guid), comment = pad.Name + " (" + pad.Type + ")";
            string text = PadProfile.Set(IniText(), section, "deadzone", deadzone?.ToString(), comment);
            text = PadProfile.Set(text, section, "outer_zone", outer?.ToString(), comment);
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
        calibrate.Enabled = ready;
        calibrate.Text = cal.Now is StickCalibration.Step.LetGo or StickCalibration.Step.Roll ? "START OVER" : "CALIBRATE";
        save.Enabled = ready && cal.Now == StickCalibration.Step.Done;
        reset.Enabled = ready;
        for (int i = 0; i < padButtons.Count; i++) padButtons[i].Selected = i < pads.Count && pads[i] == pad;
        Invalidate();
    }

    // The pad's saved dead zone and outer zone, as the game takes them (a key no section sets: the game's default).
    (string Deadzone, string Outer) SavedValues()
    {
        if (pad == null) return ("", "");
        string ini = IniText();
        string Of(string key)
        {
            var (v, from) = PadProfile.Effective(ini, pad.Guid, pad.Name, pad.Type, key);
            return from == "" || v == "" ? "default" : v + "%";
        }
        return (Of("deadzone"), Of("outer_zone"));
    }

    public void LayoutPage(float s)
    {
        scale = s;
        int X(float v) => (int)Math.Round(v * s);
        float W = Width / s;
        for (int i = 0; i < padButtons.Count; i++) padButtons[i].SetBounds(X(i * (W / 4)), X(28), X(W / 4 - 10), X(40));
        float by = 350, bw = 200;
        calibrate.SetBounds(X(0), X(by), X(bw), X(38));
        save.SetBounds(X(bw + 12), X(by), X(bw), X(38));
        reset.SetBounds(X(2 * (bw + 12)), X(by), X(bw), X(38));
        foreach (RoomButton b in Controls.OfType<RoomButton>()) b.UiScale = s;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics; float s = scale, W = Width / s, colW = (W - 24) / 2;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        void Text(string text, float x, float y, float width, float height, float size, Color color, bool bold = false, bool center = false)
        {
            using var font = Theme.Body(size * s, bold);
            using var brush = new SolidBrush(color);
            using var fmt = new StringFormat { Alignment = center ? StringAlignment.Center : StringAlignment.Near };
            g.DrawString(UiLocale.Text(text), font, brush, new RectangleF(x * s, y * s, width * s, height * s), fmt);
        }
        Text(pads.Count == 0 ? "NO CONTROLLER CONNECTED" : "CONTROLLER", 0, 0, W, 24, 13, Theme.Muted, true);
        bool measured = cal.Now is StickCalibration.Step.Roll or StickCalibration.Step.Done;
        var saved = SavedValues();
        int savedDz = int.TryParse(saved.Deadzone.TrimEnd('%'), out int d) ? d : 0;
        for (int k = 0; k < 2; k++)
        {
            float px = k * (colW + 24), r = 100, cx = px + colW / 2, cy = 100 + 14 + r;
            Text(k == 0 ? "LEFT STICK" : "RIGHT STICK", px, 88, colW, 22, 12, Theme.Muted, true, center: true);
            using (var fill = new SolidBrush(Theme.Bg2)) g.FillEllipse(fill, (cx - r) * s, (cy - r) * s, 2 * r * s, 2 * r * s);
            using (var pen = new Pen(Theme.Muted, 1.5f * s)) g.DrawEllipse(pen, (cx - r) * s, (cy - r) * s, 2 * r * s, 2 * r * s);
            int dz = measured ? Math.Max(cal.DriftPercent(k), 0) : savedDz;
            if (dz > 0)
                using (var fill = new SolidBrush(Color.FromArgb(60, Theme.Muted))) g.FillEllipse(fill, (cx - r * dz / 100f) * s, (cy - r * dz / 100f) * s, 2 * r * dz / 100f * s, 2 * r * dz / 100f * s);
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
            float dx = (float)Math.Clamp(sx / 32767.0, -1, 1) * r, dy = (float)Math.Clamp(sy / 32767.0, -1, 1) * r, dot = 9;
            using (var fill = new SolidBrush(pad == null ? Theme.Muted : Theme.Accent)) g.FillEllipse(fill, (cx + dx - dot) * s, (cy + dy - dot) * s, 2 * dot * s, 2 * dot * s);
            string line = measured ? UiLocale.Format("Drift {0}%   Reach {1}%", cal.DriftPercent(k), cal.ReachPercent(k)) : "";
            Text(line, px, cy + r + 8, colW, 22, 12, Theme.Text, center: true);
        }
        string prompt = status != "" ? status
            : cal.Now == StickCalibration.Step.Idle && pad != null ? UiLocale.Format("Saved: dead zone {0}, outer zone {1}.", UiLocale.Text(saved.Deadzone), UiLocale.Text(saved.Outer))
            : StickCalibration.Prompt(cal.Now);
        Text(prompt, 0, 400, W, 24, 13, statusBad ? Theme.Bad : cal.Now == StickCalibration.Step.Idle ? Theme.Muted : Theme.Text, cal.Now != StickCalibration.Step.Idle);
        Text("Changes apply the next time the game starts.", 0, 424, W, 22, 12, Theme.Muted);
    }
}
