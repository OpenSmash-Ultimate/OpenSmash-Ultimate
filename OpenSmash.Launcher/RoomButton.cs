using System.Drawing;
using System.Windows.Forms;
namespace OpenSmash.Launcher;
internal sealed class RoomButton : Button
{
    readonly bool primary;
    bool hover;
    bool selected;
    public float UiScale { get; set; } = 1;
    public bool FitLabel { get; init; }   // (a pad's name: cut with "…" to the button, not clipped at both ends)
    public bool Chevron { get; init; }    // (a dropdown: a small arrow at the right)
    public bool Selected { get => selected; set { selected = value; Invalidate(); } }
    public RoomButton(string text, string name, bool primary = false)
    {
        Text = text; Name = name; this.primary = primary;
        AccessibleName = text;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        FlatStyle = FlatStyle.Flat; BackColor = Theme.Bg;
        MouseEnter += (_, _) => { hover = true; Invalidate(); };
        MouseLeave += (_, _) => { hover = false; Invalidate(); };
        GotFocus += (_, _) => Invalidate(); LostFocus += (_, _) => Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        string label = Text.ToUpperInvariant();
        if (FitLabel) using (var f = Theme.Body(12*UiScale, true)) label = Theme.FitText(e.Graphics, label, f, f.Size*0.1f, Width-(Chevron ? 64 : 32)*UiScale);
        // (focus: an accent edge, and only once the keyboard is in use. Drawn as a hover, a focused primary button went
        // grey, and a clicked one keeps the focus: CALIBRATE turned START OVER looked disabled while it measured)
        bool cue = Focused && ShowFocusCues;
        Theme.ButtonAnimated(e.Graphics, label, 0, 3*UiScale, Width-1, Height-4*UiScale, UiScale,
            primary || selected, hover ? 1 : 0, Enabled, 12*UiScale);
        if (Chevron)
        {
            float cx = Width - 26*UiScale, cy = Height/2f + 1*UiScale, a = 5*UiScale;
            using var pen = new Pen(Enabled ? Theme.Text : Theme.Muted, 1.8f*UiScale) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.DrawLines(pen, new[] { new PointF(cx - a, cy - a/2), new PointF(cx, cy + a/2), new PointF(cx + a, cy - a/2) });
        }
        if (cue)
        {
            using var path = Theme.Para(0, 3*UiScale, Width-1, Height-4*UiScale, Math.Min(12*UiScale, (Height-4*UiScale)*0.24f));
            var clip = e.Graphics.Save();
            e.Graphics.SetClip(path, System.Drawing.Drawing2D.CombineMode.Intersect);
            using (var pen = new Pen(Theme.Accent, 4*UiScale)) e.Graphics.DrawPath(pen, path);
            e.Graphics.Restore(clip);
        }
    }
}
