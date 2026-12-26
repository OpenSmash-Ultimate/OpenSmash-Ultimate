using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenSmash.Launcher2.Controls;

/// <summary>
/// One stick of the Calibrate sticks screen, drawn: the stick's whole travel, its dead zone (filled, round the centre),
/// its Range (the ring past which it counts as all the way), while it is measured the outline of how far it has reached
/// in each direction, and where it is now (a crosshair). Colors follow the theme.
/// </summary>
public sealed class StickDial : Control
{
    public static readonly StyledProperty<double> XProperty = AvaloniaProperty.Register<StickDial, double>(nameof(X));
    public static readonly StyledProperty<double> YProperty = AvaloniaProperty.Register<StickDial, double>(nameof(Y));
    public static readonly StyledProperty<int> DeadzoneProperty = AvaloniaProperty.Register<StickDial, int>(nameof(Deadzone));
    public static readonly StyledProperty<int> RangeProperty = AvaloniaProperty.Register<StickDial, int>(nameof(Range), 100);
    public static readonly StyledProperty<double[]?> ReachProperty = AvaloniaProperty.Register<StickDial, double[]?>(nameof(Reach));
    public static readonly StyledProperty<bool> IsLiveProperty = AvaloniaProperty.Register<StickDial, bool>(nameof(IsLive));

    /// <summary>Where the stick is, -1..1 each way (+y down).</summary>
    public double X { get => GetValue(XProperty); set => SetValue(XProperty, value); }
    public double Y { get => GetValue(YProperty); set => SetValue(YProperty, value); }
    /// <summary>Percent of the travel ignored round the centre.</summary>
    public int Deadzone { get => GetValue(DeadzoneProperty); set => SetValue(DeadzoneProperty, value); }
    /// <summary>Percent of the travel that already counts as all the way.</summary>
    public int Range { get => GetValue(RangeProperty); set => SetValue(RangeProperty, value); }
    public double[]? Reach { get => GetValue(ReachProperty); set => SetValue(ReachProperty, value); }
    /// <summary>A pad is read (else the crosshair is dim).</summary>
    public bool IsLive { get => GetValue(IsLiveProperty); set => SetValue(IsLiveProperty, value); }

    static StickDial() => AffectsRender<StickDial>(XProperty, YProperty, DeadzoneProperty, RangeProperty, ReachProperty, IsLiveProperty);

    IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : fallback;

    public override void Render(DrawingContext g)
    {
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 4) return;
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        double r = size / 2 - 2;
        var accent = Brush("AccentBrush", Brushes.OrangeRed);
        var line = Brush("LineStrongBrush", Brushes.Gray);
        var muted = Brush("TextDimBrush", Brushes.Gray);

        g.DrawEllipse(Brush("SurfaceBrush", Brushes.Transparent), new Pen(line, 1.5), c, r, r);
        // the dead zone, then the Range ring
        if (Deadzone > 0)
            g.DrawEllipse(Brush("AccentSoftBrush", Brushes.Transparent), new Pen(accent, 1, new DashStyle([3, 3], 0)), c, r * Deadzone / 100.0, r * Deadzone / 100.0);
        g.DrawEllipse(null, new Pen(accent, 1.5, new DashStyle([6, 4], 0)), c, r * Range / 100.0, r * Range / 100.0);
        // the axes
        var axis = new Pen(line, 1) { DashStyle = new DashStyle([2, 4], 0) };
        g.DrawLine(axis, new Point(c.X - r, c.Y), new Point(c.X + r, c.Y));
        g.DrawLine(axis, new Point(c.X, c.Y - r), new Point(c.X, c.Y + r));

        // how far it reached in each direction so far, neighbours reached too joined up
        if (Reach is { Length: > 0 } reach)
        {
            var pen = new Pen(accent, 2.5);
            Point At(int i)
            {
                double a = (i + 0.5) / reach.Length * 2 * Math.PI - Math.PI, len = Math.Min(1, reach[i]) * r;
                return new Point(c.X + Math.Cos(a) * len, c.Y - Math.Sin(a) * len);
            }
            for (int i = 0; i < reach.Length; i++)
            {
                int j = (i + 1) % reach.Length;
                if (reach[i] > 0 && reach[j] > 0) g.DrawLine(pen, At(i), At(j));
            }
        }

        // where it is now
        var dot = IsLive ? accent : muted;
        var p = new Point(c.X + Math.Clamp(X, -1, 1) * r, c.Y + Math.Clamp(Y, -1, 1) * r);
        var cross = new Pen(dot, 1.5);
        double arm = 12, gap = 4;
        g.DrawLine(cross, new Point(p.X - arm, p.Y), new Point(p.X - gap, p.Y));
        g.DrawLine(cross, new Point(p.X + gap, p.Y), new Point(p.X + arm, p.Y));
        g.DrawLine(cross, new Point(p.X, p.Y - arm), new Point(p.X, p.Y - gap));
        g.DrawLine(cross, new Point(p.X, p.Y + gap), new Point(p.X, p.Y + arm));
        g.DrawEllipse(dot, null, p, 3, 3);
    }
}
