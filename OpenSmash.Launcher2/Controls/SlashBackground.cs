using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace OpenSmash.Launcher2.Controls;

/// <summary>
/// The home page's background, as OpenSmash.Avalonia draws it (Visuals/LauncherArtwork.cs DrawSlashes, DrawField): five
/// bars slashed across at -14 degrees that grow in one after another, the third in the accent color, each with a soft glow
/// and a glint that runs along it; behind them, speed lines drifting left and sparks rising. All of it leans a little
/// toward the mouse. Sizes are in the original's units, where the window is 720 high.
/// </summary>
public sealed class SlashBackground : Control
{
    public static readonly StyledProperty<Color> AccentProperty = AvaloniaProperty.Register<SlashBackground, Color>(nameof(Accent), Colors.Red);
    public static readonly StyledProperty<Color> ForegroundProperty = AvaloniaProperty.Register<SlashBackground, Color>(nameof(Foreground), Colors.White);

    public Color Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Color Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>(tests) start with the bars already grown in, for a still picture</summary>
    internal static bool SkipEntrance;

    // (top as a share of the height, thickness, delay in seconds, opacity, accent)
    static readonly (double Top, double H, double Delay, double Op, bool Accent)[] Slashes =
        [(.30, 3, .15, 1, false), (.34, 18, .30, .95, false), (.66, 6, .45, 1, true), (.71, 1, .60, .7, false), (.12, 1, .75, .4, false)];

    struct SpeedLine { public double X, Y, Len, V, W, A, Z; public bool Accent; }
    struct Spark { public double X, Y, Size, Vy, Vx, A, Z; public bool Accent; }

    SpeedLine[] _lines = [];
    Spark[] _sparks = [];
    Size _fieldSize;
    double _s = 1, _tx, _ty, _targetX, _targetY;
    readonly Stopwatch _clock = new();
    TimeSpan _lastFrame;
    TopLevel? _top;

    static double Rnd() => Random.Shared.NextDouble();
    static double Clamp01(double v) => Math.Clamp(v, 0, 1);
    static double Ease(double t) => 1 - Math.Pow(1 - t, 3);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _clock.Restart();
        _lastFrame = TimeSpan.Zero;
        _top = TopLevel.GetTopLevel(this);
        _top?.AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        _top?.RequestAnimationFrame(OnFrame);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _top?.RemoveHandler(PointerMovedEvent, OnPointerMoved);
        _top = null;
        _clock.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_top == null || _top.Bounds.Width < 1) return;
        var p = e.GetPosition(_top);
        _targetX = (p.X / _top.Bounds.Width - 0.5) * 2;
        _targetY = (p.Y / _top.Bounds.Height - 0.5) * 2;
    }

    void OnFrame(TimeSpan _)
    {
        if (_top == null) return;
        var now = _clock.Elapsed;
        double frames = Math.Min(4, (now - _lastFrame).TotalSeconds * 60);
        _lastFrame = now;
        if (IsEffectivelyVisible)
        {
            _tx += (_targetX - _tx) * Math.Min(1, 0.06 * frames);
            _ty += (_targetY - _ty) * Math.Min(1, 0.06 * frames);
            StepField(frames);
            InvalidateVisual();
            _top.RequestAnimationFrame(OnFrame);
            return;
        }
        // (its page hidden, kept in the window: a look four times a second, not a frame each 16 ms)
        Avalonia.Threading.DispatcherTimer.RunOnce(() => _top?.RequestAnimationFrame(OnFrame), TimeSpan.FromMilliseconds(250));
    }

    double Time => _clock.Elapsed.TotalSeconds + (SkipEntrance ? 3 : 0);

    public override void Render(DrawingContext ctx)
    {
        double W = Bounds.Width, H = Bounds.Height;
        if (W < 1 || H < 1) return;
        _s = H / 720;
        EnsureField(W, H);
        DrawField(ctx, W, H);
        DrawSlashes(ctx, W, H, Time);
    }

    void EnsureField(double W, double H)
    {
        if (_fieldSize.Width == W && _fieldSize.Height == H) return;
        _fieldSize = new Size(W, H);
        int n = (int)Math.Round(Math.Min(70, W / _s / 18));
        _lines = new SpeedLine[n];
        for (int i = 0; i < n; i++) _lines[i] = NewLine(true);
        _sparks = new Spark[(int)Math.Round(n * 0.9)];
        for (int i = 0; i < _sparks.Length; i++) _sparks[i] = NewSpark(true);
    }

    SpeedLine NewLine(bool anywhere)
    {
        double W = _fieldSize.Width, H = _fieldSize.Height, len = (60 + Rnd() * 260) * _s;
        return new SpeedLine
        {
            X = anywhere ? Rnd() * W * 1.4 - W * 0.2 : W + len + Rnd() * W * 0.3,
            Y = Rnd() * H * 1.4 - H * 0.2,
            Len = len,
            V = (6 + Rnd() * 16) * _s,
            W = Math.Max(1, (Rnd() < 0.12 ? 2 : 1) * _s),
            A = 0.08 + Rnd() * 0.32,
            Accent = Rnd() < 0.08,
            Z = 0.4 + Rnd(),
        };
    }

    Spark NewSpark(bool anywhere)
    {
        double W = _fieldSize.Width, H = _fieldSize.Height;
        return new Spark
        {
            X = Rnd() * W,
            Y = anywhere ? Rnd() * H : H + 10 * _s,
            Size = Math.Max(1, (0.6 + Rnd() * 1.8) * _s),
            Vy = (0.2 + Rnd() * 0.9) * _s,
            Vx = (Rnd() - 0.5) * 0.4 * _s,
            A = 0.2 + Rnd() * 0.6,
            Z = 0.3 + Rnd(),
            Accent = Rnd() < 0.25,
        };
    }

    void StepField(double frames)
    {
        double W = _fieldSize.Width;
        for (int i = 0; i < _lines.Length; i++)
        {
            _lines[i].X -= _lines[i].V * frames;
            if (_lines[i].X + _lines[i].Len < -W * 0.3) _lines[i] = NewLine(false);
        }
        for (int i = 0; i < _sparks.Length; i++)
        {
            _sparks[i].Y -= _sparks[i].Vy * frames;
            _sparks[i].X += _sparks[i].Vx * frames;
            if (_sparks[i].Y < -10 * _s) _sparks[i] = NewSpark(false);
        }
    }

    static readonly double Cos14 = Math.Cos(-14 * Math.PI / 180), Sin14 = Math.Sin(-14 * Math.PI / 180);

    static Color Alpha(Color c, double a) => Color.FromArgb((byte)Math.Clamp(a * 255, 0, 255), c.R, c.G, c.B);

    void DrawField(DrawingContext ctx, double W, double H)
    {
        foreach (var l in _lines)
        {
            double px = l.X + _tx * 30 * l.Z * _s, py = l.Y + _ty * 20 * l.Z * _s;
            double x2 = px + Cos14 * l.Len, y2 = py + Sin14 * l.Len;
            if (px > W + 4 || x2 < -4 || Math.Max(py, y2) < -4 || Math.Min(py, y2) > H + 4) continue;
            var pen = new Pen(new SolidColorBrush(Alpha(l.Accent ? Accent : Colors.White, l.A * 200 / 255)), l.W);
            ctx.DrawLine(pen, new Point(px, py), new Point(x2, y2));
        }
        foreach (var sp in _sparks)
        {
            var color = sp.Accent ? Alpha(Accent, sp.A) : Alpha(Colors.White, sp.A * 0.8);
            ctx.FillRectangle(new SolidColorBrush(color),
                new Rect(sp.X + _tx * 50 * sp.Z * _s, sp.Y + _ty * 30 * sp.Z * _s, sp.Size, sp.Size));
        }
    }

    void DrawSlashes(DrawingContext ctx, double W, double H, double t)
    {
        double ox = _tx * 24 * _s, oy = _ty * 14 * _s;
        var transform = Matrix.CreateTranslation(-W / 2, -H / 2) * Matrix.CreateRotation(-14 * Math.PI / 180)
                        * Matrix.CreateTranslation(W / 2 + ox, H / 2 + oy);
        using var _ = ctx.PushTransform(transform);
        double cw = W * 1.2, ch = H * 1.4, x0 = -W * 0.1, y0 = -H * 0.2;
        double left = x0 - 0.1 * cw, full = 1.3 * cw;
        foreach (var sl in Slashes)
        {
            double e = Ease(Clamp01((t - sl.Delay) / 0.9));
            if (e <= 0) continue;
            double y = y0 + sl.Top * ch, h = Math.Max(1, sl.H * _s), w = full * e;
            Color c = sl.Accent ? Accent : Foreground;

            // the glow: a soft band above and below the bar
            double glow = 40 * _s, ga = (sl.Accent ? 0.6 : 0.35) * sl.Op;
            var glowRect = new Rect(left, y - glow, w, h + glow * 2);
            double mid = 0.5, half = h / 2 / glowRect.Height;
            var brush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Alpha(c, 0), 0),
                    new GradientStop(Alpha(c, 40 * ga / 255), Clamp01(mid - half - 0.22)),
                    new GradientStop(Alpha(c, 150 * ga / 255), Clamp01(mid - half)),
                    new GradientStop(Alpha(c, 150 * ga / 255), Clamp01(mid + half)),
                    new GradientStop(Alpha(c, 40 * ga / 255), Clamp01(mid + half + 0.22)),
                    new GradientStop(Alpha(c, 0), 1),
                },
            };
            ctx.FillRectangle(brush, glowRect);
            ctx.FillRectangle(new SolidColorBrush(Alpha(c, sl.Op)), new Rect(left, y, w, h));

            // the glint: a light that runs along the bar every 4.5 s
            if (t > 1.6)
            {
                double ph = (t - 1.6) % 4.5 / 4.5;
                if (ph < 0.7)
                {
                    double op = ph < 0.1 ? ph / 0.1 : ph > 0.6 ? (0.7 - ph) / 0.1 : 1;
                    double gw = full * 0.25, gx = left + gw * (-0.3 + 4.5 * (ph / 0.7));
                    var glint = new RadialGradientBrush
                    {
                        GradientStops =
                        {
                            new GradientStop(Alpha(Colors.White, 230 * op * sl.Op / 255), 0),
                            new GradientStop(Alpha(Colors.White, 0), 1),
                        },
                    };
                    var r = new Rect(gx, y - 10 * _s, gw, h + 20 * _s);
                    ctx.DrawEllipse(glint, null, r.Center, r.Width / 2, r.Height / 2);
                }
            }
        }
    }
}
