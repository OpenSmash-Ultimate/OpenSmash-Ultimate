using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace OpenSmash.Launcher2.Controls;

/// <summary>A fighter on the Play page's stage: its key (Services/FighterArt.cs), its shape from the game (or none, for
/// the stage's own placeholder figure) and its name.</summary>
public sealed record StageFigure(string Key, Bitmap? Art, string Name = "");

/// <summary>
/// The Play page's background, played like a fighting game's attract mode (docs/launcher-refresh/Play-First.md): one
/// fighter at a time owns the stage, a silhouette in the mode's color with an aura breathing around it, sparks rising off
/// it, its name on a plate by its feet and as a wall of rows running behind it along the page's slant, over the mode's
/// stage (Backdrop) and a glowing floor, the camera slowly pushing in.
///
/// Every few seconds, a cut to the next: a slash of light rips across at the page's angle, the fighter is blasted off
/// along it, a burst of the rest of the roster streaks through, and the next one slams in: a white impact flash, a
/// shockwave along the floor, speed lines. A new mode cuts at once, to its own fighters, in its own color.
///
/// The figures are drawn from the art's own coverage, colored once per color (Tint) and scaled with high-quality filtering,
/// so their edges stay smooth at any size; each has a thin light rim (the lighter of the theme's text and background).
/// Behind the one on the stage, its after-images (its outline, peeling off back along the slant) in the theme's own
/// accent (Second), which a share of the sparks and streaks take too: the mode's color and the theme's, together.
///
/// It draws nothing it does not own: a figure without its art (no game set up, a DLC fighter) is one of the stage's own
/// placeholder poses, unnamed. Still (tests), Windows' "Show animations" off or OPENSMASH_REDUCED_MOTION=1: the first
/// fighter at rest, no cuts. It stops while IsPaused (the game running) or its window is minimized. The fighter stands
/// between the hero's words (Words) and the board (Reserve), dim where it runs behind the words; every fighter is sized
/// by the area its shape covers and stands by where its body is (Layout.Place, Shape), whatever its picture's box.
/// </summary>
public sealed class FighterStage : Control
{
    public static readonly StyledProperty<Color> AccentProperty = AvaloniaProperty.Register<FighterStage, Color>(nameof(Accent), Colors.Red);
    public static readonly StyledProperty<IReadOnlyList<StageFigure>?> FiguresProperty =
        AvaloniaProperty.Register<FighterStage, IReadOnlyList<StageFigure>?>(nameof(Figures));
    public static readonly StyledProperty<Bitmap?> BackdropProperty = AvaloniaProperty.Register<FighterStage, Bitmap?>(nameof(Backdrop));
    public static readonly StyledProperty<Color> GroundProperty = AvaloniaProperty.Register<FighterStage, Color>(nameof(Ground), Colors.Black);
    public static readonly StyledProperty<Color> SecondProperty = AvaloniaProperty.Register<FighterStage, Color>(nameof(Second), Colors.Transparent);
    public static readonly StyledProperty<double> ReserveProperty = AvaloniaProperty.Register<FighterStage, double>(nameof(Reserve));
    public static readonly StyledProperty<double> WordsProperty = AvaloniaProperty.Register<FighterStage, double>(nameof(Words));
    public static readonly StyledProperty<bool> IsPausedProperty = AvaloniaProperty.Register<FighterStage, bool>(nameof(IsPaused));

    /// <summary>The mode's color; a change crossfades.</summary>
    public Color Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    /// <summary>The roster, in the order they take the stage.</summary>
    public IReadOnlyList<StageFigure>? Figures { get => GetValue(FiguresProperty); set => SetValue(FiguresProperty, value); }
    /// <summary>The stage behind them: a picture whose coverage is its light (FighterArt.LoadStageAsync).</summary>
    public Bitmap? Backdrop { get => GetValue(BackdropProperty); set => SetValue(BackdropProperty, value); }
    /// <summary>The page's background: what the fighter's color deepens toward, and what the streaking roster fades toward.</summary>
    public Color Ground { get => GetValue(GroundProperty); set => SetValue(GroundProperty, value); }
    /// <summary>The theme's own accent, beside the mode's color: the after-images behind the fighter, and a share of the
    /// sparks and the streaks (not set: the mode's color).</summary>
    public Color Second { get => GetValue(SecondProperty); set => SetValue(SecondProperty, value); }
    /// <summary>Width at the right the fighter keeps clear of (the board).</summary>
    public double Reserve { get => GetValue(ReserveProperty); set => SetValue(ReserveProperty, value); }
    /// <summary>Width at the left the hero's words take (0: not known): the fighter stands right of them, and what runs
    /// behind them is dim.</summary>
    public double Words { get => GetValue(WordsProperty); set => SetValue(WordsProperty, value); }
    public bool IsPaused { get => GetValue(IsPausedProperty); set => SetValue(IsPausedProperty, value); }

    /// <summary>(tests) no movement: everything at rest, a change at once</summary>
    internal static bool Still;
    /// <summary>(tests) the stage's time in seconds, and movement on whatever the system says: frames of the motion</summary>
    internal static Func<double>? TestClock;
    /// <summary>(tests) told how long each Render took on the UI thread, in ms: what a frame of the stage holds the UI up</summary>
    internal static Action<double>? TestRenderMs;

    static readonly bool ReducedMotion = Environment.GetEnvironmentVariable("OPENSMASH_REDUCED_MOTION") == "1" || !SystemAnimations();

    // (seconds) a fighter's time on the stage; the cut before one lands; its slam; its flash
    const double Hold = 5.2, Lead = 0.5, Slam = 0.36, Flash = 0.28, ColorFade = 0.3, BackdropFade = 0.6, BandGlide = 0.4;
    const double Horizon = 0.70, FeetAt = 0.79, BurstDepth = 0.32, Dim = 0.3, EchoLife = 2.6;
    // a fighter's size: the square root of the area it covers, as a share of the page's height, and its box no taller
    // than this; the shares of its width that may run behind the hero's words and under the board
    const double Weight = 0.5, Tallest = 0.70, BehindWords = 0.38, UnderBoard = 0.12;
    // the page's slant (the tabs', the hero's words'): the cut runs along it, up and to the right
    static readonly Vector Slash = new(Math.Cos(16 * Math.PI / 180), -Math.Sin(16 * Math.PI / 180));
    // (the lean of the hero's words, and of the tabs)
    const double NameLean = 9 * Math.PI / 180, PlateLean = 14 * Math.PI / 180, SlashTurn = 16 * Math.PI / 180;

    sealed class Star
    {
        public required StageFigure Figure;
        public required int Index;
        public required Color Color;
        public required double Impact;   // when it lands
        public int Cut;
    }

    // a figure's art in one color: the figure with its rim, and its reflection fading out going down; or its aura
    sealed class Tinted
    {
        public required Bitmap Image;
        public Bitmap? Reflection;
        public double Pad;                // (the aura: its margin around the figure, as a share of the figure's height)
        public double Used;
    }

    IReadOnlyList<StageFigure> _roster = [];
    // (each roster's next fighter: a mode come back to goes on from where it was, not from its first again)
    readonly Dictionary<string, int> _next = new();
    Star? _star, _last;
    int _cuts;
    // (the theme's words' color, and the lighter of it and the background: the fighter's rim)
    Color _ink = Colors.White, _paper = Colors.White;
    readonly Dictionary<(Bitmap, Color, Color, Color, int), Tinted> _tints = new();
    static readonly ConditionalWeakTable<Bitmap, byte[]> Coverage = new();
    readonly Dictionary<(string, int), (Geometry Shape, Rect Box)> _names = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    TopLevel? _top;
    bool _frameAsked;
    Color _from, _to;
    double _colorAt = double.NegativeInfinity;
    (Bitmap? Art, double At) _backdrop, _oldBackdrop;
    // the free band's left and right and the words' end: gliding to where the page now has them
    (double Left, double Right, double Edge) _bandFrom, _bandTo;
    double _bandAt = double.NegativeInfinity, _bandWidth;
    Size _patchSize;
    Geometry? _patches;

    static FighterStage()
    {
        AffectsRender<FighterStage>(ReserveProperty, WordsProperty, GroundProperty, SecondProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<FighterStage>(false);
        ClipToBoundsProperty.OverrideDefaultValue<FighterStage>(true);
        FocusableProperty.OverrideDefaultValue<FighterStage>(false);
    }

    public FighterStage()
    {
        _from = _to = Accent;
    }

    bool Moves => TestClock != null || (!Still && !ReducedMotion);
    double Now => TestClock?.Invoke() ?? _clock.Elapsed.TotalSeconds;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AccentProperty)
        {
            _from = CurrentAccent();
            _to = Accent;
            _colorAt = Moves ? Now : double.NegativeInfinity;
            Wake();
        }
        else if (change.Property == FiguresProperty) SetFigures(Figures ?? []);
        else if (change.Property == BackdropProperty)
        {
            double now = Moves ? Now : double.NegativeInfinity;
            if (!ReferenceEquals(_backdrop.Art, Backdrop)) { _oldBackdrop = (_backdrop.Art, now); _backdrop = (Backdrop, now); }
            Wake();
        }
        else if (change.Property == IsPausedProperty) Wake();
    }

    void SetFigures(IReadOnlyList<StageFigure> figures)
    {
        var before = _roster;
        _roster = figures;
        // (the same fighters, their art come in: no cut)
        if (before.Select(f => f.Key).SequenceEqual(figures.Select(f => f.Key)))
        {
            if (_star != null && _star.Index < figures.Count) _star.Figure = figures[_star.Index];
            Wake();
            return;
        }
        double now = Now;
        // (a new mode: a cut at once, the one on the stage blasted off in its own color; the first one only slams in)
        if (_star != null && before.Count > 0) _next[Lineup(before)] = (_star.Index + 1) % before.Count;
        int first = figures.Count == 0 ? 0 : _next.GetValueOrDefault(Lineup(figures)) % figures.Count;
        _last = Moves && _star != null && now >= _star.Impact ? _star : null;
        _star = figures.Count == 0 ? null : new Star
        {
            Figure = figures[first], Index = first, Color = Accent, Cut = ++_cuts,
            Impact = !Moves ? double.NegativeInfinity : _last != null ? now + Lead : now + 0.1,
        };
        Wake();
    }

    static string Lineup(IReadOnlyList<StageFigure> figures) => string.Join(",", figures.Select(f => f.Key));

    Color CurrentAccent()
    {
        double k = Math.Clamp((Now - _colorAt) / ColorFade, 0, 1);
        return k >= 1 ? _to : Lerp(_from, _to, Ease(k));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _top = TopLevel.GetTopLevel(this);
        Wake();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _top = null;
        base.OnDetachedFromVisualTree(e);
    }

    void Wake()
    {
        InvalidateVisual();
        if (_frameAsked || _top == null) return;
        _frameAsked = true;
        _top.RequestAnimationFrame(OnFrame);
    }

    void OnFrame(TimeSpan _)
    {
        _frameAsked = false;
        if (_top == null) return;
        bool minimized = _top is Window { WindowState: WindowState.Minimized };
        if (IsEffectivelyVisible && !minimized && !IsPaused)
        {
            InvalidateVisual();
            // (at rest, nothing to move: no frames until something changes)
            if (Moves) { _frameAsked = true; _top.RequestAnimationFrame(OnFrame); }
            return;
        }
        // (hidden, minimized or paused: a look four times a second, not a frame each 16 ms)
        _frameAsked = true;
        Avalonia.Threading.DispatcherTimer.RunOnce(() => { _frameAsked = false; Wake(); }, TimeSpan.FromMilliseconds(250));
    }

    // ---------------------------------------------------------------- the picture

    // where a fighter stands at rest. The band is what the page leaves free: from the end of the hero's words (Edge; 0
    // when not known) to the board, or to the page's right edge.
    readonly record struct Layout(double Left, double Band, double Edge, bool Board, double W, double H)
    {
        public double Right => Left + Band;
        public double Middle => Left + Band / 2;
        /// <summary>The band, or a third of the page where it is narrower: what the movement and the light are sized by.</summary>
        public double Reach => Math.Max(Band, W * 0.34);

        // Every fighter is as big as the others by its weight (the area it covers), not by its picture's box: a small
        // one standing whole and a tall one's upper half with a sword held out come out as much of a figure each. It
        // stands with its body (not its box) in the middle of the band. In a band too narrow for it, it is as big as
        // keeps its body in the band; what is held out beyond may run behind the words, where it is dim, and a little
        // under the board. Art that is cut off at the bottom stands into the floor, its faded end lost in the glow.
        public Rect Place(StageFigure figure)
        {
            var shape = ShapeOf(figure);
            double aspect = shape.Aspect, body = Math.Max(0.2, shape.BodyRight - shape.BodyLeft);
            double under = Board ? UnderBoard : 0;
            double h = Math.Min(H * Tallest, H * Weight / Math.Sqrt(Math.Max(0.05, shape.Fill) * aspect));
            h = Math.Min(h, Band / (body * aspect));
            h = Math.Min(h, Band / ((1 - BehindWords - under) * aspect));
            double w = h * aspect;
            double x = Middle - (shape.BodyLeft + shape.BodyRight) / 2 * w;
            double least = Math.Max(Math.Min(8, Left), Left - BehindWords * w), most = Right + under * w - w;
            x = Math.Max(Math.Min(x, most), Math.Min(least, most));
            return new Rect(x, H * (FeetAt + 0.05 * shape.Cut) - h, w, h);
        }
    }

    // the free band the fighter stands in: right of the hero's words and left of the board; never narrower than a fifth
    // of the page, then reaching back behind the words, where it is dim. A change of the page's (another mode's words,
    // the board shown) is glided to, not jumped to.
    Layout Band(double W, double H, double t, bool moves)
    {
        double right = Reserve > 0 ? W - Reserve - 10 : W - W * 0.025;
        double left = Words > 0 ? Words : W * (Reserve > 0 ? 0.40 : 0.45);
        left = Math.Max(0, Math.Min(left, right - W * 0.22));
        var target = (left, right, Words);
        if (target != _bandTo)
        {
            bool glide = moves && W == _bandWidth;
            _bandFrom = glide ? BandNow(t) : target;
            _bandAt = glide ? t : double.NegativeInfinity;
            _bandTo = target;
            _bandWidth = W;
        }
        var (l, r, edge) = BandNow(t);
        return new Layout(l, r - l, edge, Reserve > 0, W, H);
    }

    (double Left, double Right, double Edge) BandNow(double t)
    {
        double k = Math.Clamp((t - _bandAt) / BandGlide, 0, 1);
        if (k >= 1) return _bandTo;
        k = Smooth(k);
        return (_bandFrom.Left + (_bandTo.Left - _bandFrom.Left) * k, _bandFrom.Right + (_bandTo.Right - _bandFrom.Right) * k,
                _bandFrom.Edge + (_bandTo.Edge - _bandFrom.Edge) * k);
    }

    // full strength right of the hero's words, dim behind them (not knowing them: dim over the page's left)
    static IBrush Behind(Layout layout, double dim)
    {
        if (layout.Edge <= 0) return Fade((byte)(dim * 255), 0.28, 0.5);
        double from = (layout.Edge - Math.Min(layout.W * 0.12, 170)) / layout.W, to = (layout.Edge + 12) / layout.W;
        return Fade((byte)(dim * 255), Math.Clamp(from, 0, 1), Math.Clamp(to, 0, 1));
    }

    public override void Render(DrawingContext ctx)
    {
        if (TestRenderMs is not { } told) { Draw(ctx); return; }
        long start = Stopwatch.GetTimestamp();
        Draw(ctx);
        told(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    void Draw(DrawingContext ctx)
    {
        double W = Bounds.Width, H = Bounds.Height;
        if (W < 1 || H < 1) return;
        double t = Now;
        bool moves = Moves;
        if (t - _colorAt >= ColorFade && _star != null) _star.Color = _to;
        var accent = CurrentAccent();
        var second = Other(accent);
        _ink = this.TryFindResource("TextColor", ActualThemeVariant, out object? found) && found is Color text ? Opaque(text) : Colors.White;
        _paper = Luma(Opaque(Ground)) > Luma(_ink) ? Opaque(Ground) : _ink;

        // the next one's turn: the cut starts Lead before it lands
        if (moves && _star != null && _roster.Count > 1 && t >= _star.Impact + Hold)
        {
            _last = _star;
            int next = (_star.Index + 1) % _roster.Count;
            _star = new Star { Figure = _roster[next], Index = next, Color = _to, Impact = _star.Impact + Hold + Lead, Cut = ++_cuts };
            if (_star.Impact < t) _star.Impact = t + Lead;   // (back from a pause: from now)
        }
        if (_last != null && _star != null && t > _star.Impact + 0.1) _last = null;
        // (the next cut's colorings, made off the UI thread while this one holds the stage; and this one's, a new mode's)
        if (moves && _star != null)
        {
            if (t < _star.Impact) WarmCut(_star, _last?.Index);
            else if (_roster.Count > 1 && t >= _star.Impact + Hold - 2.5)
            {
                int next = (_star.Index + 1) % _roster.Count;
                WarmCut(new Star { Figure = _roster[next], Index = next, Color = _to, Impact = 0, Cut = _cuts + 1 }, _star.Index);
            }
        }

        var layout = Band(W, H, t, moves);
        double horizon = H * Horizon;

        using var _ = ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality });

        DrawBackdrop(ctx, H, layout.Reach, new Point(layout.Middle, horizon), moves ? t : 0);
        DrawLight(ctx, accent, second, layout.Middle - layout.Reach * 0.52, layout.Reach, horizon, H);
        DrawPatches(ctx, W, H, accent);
        using (ctx.PushOpacityMask(Fade(70, 0.15, 0.5), new Rect(0, 0, W, H)))
            DrawStreaks(ctx, W, H, accent, second, moves ? t : 7.0);

        // the stage itself; dim where it runs behind the hero's words at the left
        using (ctx.PushOpacityMask(Behind(layout, Dim), new Rect(0, 0, W, H)))
        {
            double since = _star == null ? double.PositiveInfinity : moves ? t - _star.Impact : double.PositiveInfinity;
            if (_last != null) DrawName(ctx, _last, layout, t, leaving: true);
            if (_star != null && since >= 0) DrawName(ctx, _star, layout, t, leaving: false);
            if (_star != null && since is >= 0 and < 0.5) DrawSpeedLines(ctx, layout.Place(_star.Figure), accent, since / 0.5);
            if (_star != null && since < 0) DrawCut(ctx, layout, t, 1 + since / Lead);
            if (_star != null && since >= 0) DrawStar(ctx, _star, layout, t, since, moves);
            if (_star != null && since is >= 0 and < 0.55 && ShapeOf(_star.Figure).Cut < 0.5) DrawShockwave(ctx, layout.Place(_star.Figure), accent, since / 0.55);
            DrawEmbers(ctx, _star == null ? null : layout.Place(_star.Figure), accent, second, moves ? t : 3.0);
        }
        // its name plate, in front and never dimmed: it is only shown where it is clear of the words
        if (_last != null && _star != null && moves)
            DrawPlate(ctx, _last, layout, t - _last.Impact, true, 1 - Math.Clamp((1 + (t - _star.Impact) / Lead) / 0.3, 0, 1));
        if (_star != null && (!moves || t >= _star.Impact)) DrawPlate(ctx, _star, layout, moves ? t - _star.Impact : 1, moves, 1);
        Sweep(t);
    }

    static LinearGradientBrush Fade(byte from, double start, double end) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.FromArgb(from, 0, 0, 0), start), new GradientStop(Colors.Black, end) },
    };

    static Rect Scaled(Rect rest, double k, Vector shift) =>
        new(rest.Center.X - rest.Width * k / 2 + shift.X, rest.Bottom - rest.Height * k + shift.Y, rest.Width * k, rest.Height * k);

    // the one on the stage: slamming in (a touch too big, settling with a kick), then the camera slowly pushing in, its
    // aura breathing; a white flash as it lands
    void DrawStar(DrawingContext ctx, Star star, Layout layout, double t, double since, bool moves)
    {
        var rest = layout.Place(star.Figure);
        // (where it is, a moment s after it landed)
        Rect At(double s)
        {
            if (!moves) return rest;
            double p = Math.Clamp(s / Slam, 0, 1);
            double k = (1.24 - 0.24 * EaseOutBack(p)) * (1 + 0.05 * Smooth(Math.Clamp(s / (Hold + Lead), 0, 1)));
            return Scaled(rest, k, -Slash * layout.Reach * 0.16 * (1 - Ease(p)));
        }
        double alpha = moves ? Smooth(Math.Clamp(since / 0.07, 0, 1)) : 1;
        var rect = At(since);
        if (star.Figure.Art != null && Aura(star.Figure.Art, star.Color) is { } aura)
        {
            double breathe = moves ? 0.5 + 0.5 * Math.Sin(t * 2 * Math.PI / 2.6) : 0.5;
            for (int layer = 0; layer < 2; layer++)
            {
                double grow = 1 + layer * (0.035 + 0.02 * breathe), lift = layer * rect.Height * 0.012 * breathe;
                double pad = aura.Pad * rect.Height;
                var box = new Rect(rect.X - pad, rect.Y - pad, rect.Width + pad * 2, rect.Height + pad * 2);
                box = new Rect(box.Center.X - box.Width * grow / 2, box.Bottom - box.Height * grow - lift, box.Width * grow, box.Height * grow);
                using (ctx.PushOpacity(alpha * (layer == 0 ? 0.55 + 0.25 * breathe : 0.25)))
                    ctx.DrawImage(aura.Image, new Rect(aura.Image.Size), box);
            }
        }
        // its after-images, in the theme's own color: where it was on its way in, then peeling off behind it one after
        // another, back along the slant, fading as they go
        if (star.Figure.Art != null && Baked(star.Figure.Art, Lerp(Other(star.Color), Opaque(Ground), 0.1), EchoKind) is { } echo)
        {
            double trail = Slam + 0.3;
            for (int ghost = 3; moves && since < trail && ghost >= 1; ghost--)
            {
                double s = since - ghost * 0.05;
                if (s < 0) continue;
                using (ctx.PushOpacity(0.8 / ghost * (1 - since / trail)))
                    ctx.DrawImage(echo.Image, new Rect(echo.Image.Size), At(s));
            }
            double settled = moves ? Smooth(Math.Clamp((since - Slam) / 0.5, 0, 1)) : 1;
            for (int i = 0; settled > 0 && i < 3; i++)
            {
                double p = Frac((moves ? t : 1.2) / EchoLife + i / 3.0);
                double a = 0.75 * Math.Pow(1 - p, 1.5) * Smooth(Math.Min(1, p * 7));
                using (ctx.PushOpacity(alpha * settled * a))
                    ctx.DrawImage(echo.Image, new Rect(echo.Image.Size), Scaled(rect, 1 + 0.05 * p, -Slash * rect.Height * 0.19 * p));
            }
        }
        DrawFigure(ctx, star.Figure, star.Color, rect, alpha, true);

        if (moves && since < Flash && Tint(star.Figure.Art, star.Color) is { } tint)
        {
            double f = 1 - since / Flash;
            using (ctx.PushOpacityMask(new ImageBrush(tint.Image) { Stretch = Stretch.Fill }, rect))
                ctx.FillRectangle(new SolidColorBrush(Color.FromArgb((byte)(235 * f * f), 255, 255, 255)), rect);
        }
    }

    // the roster streaking through a cut: all but the two on the stage, a different few each cut
    List<StageFigure> Burst(int star, int? last, int cut)
    {
        var others = _roster.Where((f, i) => i != star && i != last && f.Art != null).ToList();
        return Enumerable.Range(0, Math.Min(6, others.Count)).Select(i => others[(i + cut * 2) % others.Count]).ToList();
    }

    Color BurstColor(Color star) => Lerp(Color.FromRgb(star.R, star.G, star.B), Opaque(Ground), BurstDepth);

    /// <summary>A cut's colorings, made before it comes (Warm): the one landing, in this color with its aura and
    /// after-images, and the roster streaking through.</summary>
    void WarmCut(Star star, int? last)
    {
        if (star.Figure.Art is { } art)
        {
            Warm(KeyOf(art, star.Color, FigureKind));
            Warm(KeyOf(art, star.Color, AuraKind));
            Warm(KeyOf(art, Lerp(Other(star.Color), Opaque(Ground), 0.1), EchoKind));
        }
        foreach (var who in Burst(star.Index, last, star.Cut))
            Warm(KeyOf(who.Art!, BurstColor(star.Color), FigureKind));
    }

    // the cut, before the next one lands (c: 0 to 1): a slash of light rips across, the one on the stage is blasted off
    // along it, and the rest of the roster streaks through behind it
    void DrawCut(DrawingContext ctx, Layout layout, double t, double c)
    {
        double W = layout.W, H = layout.H;
        if (_last != null)
        {
            var rest = layout.Place(_last.Figure);
            for (int ghost = 3; ghost >= 0; ghost--)
            {
                double p = Math.Clamp(c - ghost * 0.06, 0, 1);
                double alpha = (1 - Math.Pow(p, 1.6)) * (ghost == 0 ? 1 : 0.3 / ghost);
                var rect = Scaled(rest, 1 + 0.4 * p, Slash * layout.Reach * 1.4 * p * p);
                DrawFigure(ctx, _last.Figure, _last.Color, rect, alpha, ghost == 0);
            }
        }

        // (the roster but the two on the stage, a different few each cut)
        var star = _star!;
        var burst = Burst(star.Index, _last?.Index, star.Cut);
        for (int i = 0; i < burst.Count; i++)
        {
            var who = burst[i];
            double q = (c - 0.12 - i * 0.07) / 0.42;
            if (q is < 0 or > 1) continue;
            double h = H * (0.22 + 0.16 * Frac(i * 0.618 + star.Cut * 0.3)), w = h * Aspect(who);
            double laneY = H * (0.30 + 0.42 * Frac(i * 0.382 + star.Cut * 0.17));
            var color = BurstColor(star.Color);
            for (int ghost = 3; ghost >= 0; ghost--)
            {
                double x = -w + (W + w * 2) * Ease(Math.Max(0, q - ghost * 0.05));
                var at = new Point(x, laneY + (x - W * 0.5) * Slash.Y / Slash.X);
                double alpha = Math.Sin(Math.PI * q) * (ghost == 0 ? 0.9 : 0.3 / ghost);
                DrawFigure(ctx, who, color, new Rect(at.X - w / 2, at.Y - h / 2, w, h), alpha, false);
            }
        }

        // the slash: across the page through the fighter's chest, drawn fast, then fading
        var chest = new Point(layout.Middle, H * FeetAt - H * 0.38);
        double reach = W * 0.75, drawn = Ease(Math.Clamp(c / 0.4, 0, 1)), fade = 1 - Smooth(Math.Clamp((c - 0.45) / 0.55, 0, 1));
        var a = chest - Slash * reach;
        var b = a + Slash * reach * 2 * drawn;
        var core = Lerp(_to, Colors.White, 0.7);
        ctx.DrawLine(new Pen(new SolidColorBrush(WithAlpha(_to, 0.28 * fade)), 16, lineCap: PenLineCap.Round), a, b);
        ctx.DrawLine(new Pen(new SolidColorBrush(WithAlpha(core, 0.95 * fade)), 2.5, lineCap: PenLineCap.Round), a, b);
    }

    // the name as a wall behind the fighter: rows of it, huge and slanted, running along the page's slant, each row the
    // other way from the one above it; one row in outline, the next a faint fill. Where the fighter covers it in one
    // place it reads in another. It rushes in as the fighter lands, drifts after, and goes with the fighter.
    void DrawName(DrawingContext ctx, Star star, Layout layout, double t, bool leaving)
    {
        if (star.Figure.Art == null || string.IsNullOrWhiteSpace(star.Figure.Name)) return;
        double since = Moves ? t - star.Impact : 1;
        double alpha, rush;
        if (leaving)
        {
            double c = _star == null ? 1 : Math.Clamp(1 + (t - _star.Impact) / Lead, 0, 1);
            alpha = 1 - Smooth(c);
            rush = c * c;
        }
        else
        {
            alpha = Smooth(Math.Clamp(since / 0.3, 0, 1));
            rush = -Math.Pow(1 - Math.Clamp(since / 0.7, 0, 1), 3);
        }
        int size = (int)Math.Clamp(layout.H * 0.2, 60, 200);
        if (alpha <= 0 || Name(star.Figure.Name.ToUpperInvariant(), size) is not { } name) return;
        double step = name.Box.Width + size * 0.7, pitch = name.Box.Height * 1.45;
        var turn = Matrix.CreateRotation(-SlashTurn) * Matrix.CreateTranslation(layout.Middle, layout.H * 0.43);
        // (a row runs from a little behind the hero's words, where it is dim, to past the page's right)
        double from = -(layout.Middle - (layout.Edge > 0 ? layout.Edge - 240 : layout.W * 0.25)) / Math.Cos(SlashTurn);
        double to = (layout.W - layout.Middle) / Math.Cos(SlashTurn) + pitch;
        var color = Opaque(star.Color);
        var line = new Pen(new SolidColorBrush(WithAlpha(color, 0.34)), 1.5);
        var fill = new SolidColorBrush(WithAlpha(color, 0.075));
        double clock = Moves ? t : 1;
        // (gone behind the hero's words, not only dim: the words are read, not the wall)
        var clear = layout.Edge > 0
            ? Fade(0, Math.Clamp((layout.Edge - 200) / layout.W, 0, 1), Math.Clamp((layout.Edge + 60) / layout.W, 0, 1))
            : Fade(0, 0.3, 0.5);
        using (ctx.PushOpacityMask(clear, new Rect(0, 0, layout.W, layout.H)))
        using (ctx.PushOpacity(alpha))
            for (int row = -2; row <= 2; row++)
            {
                bool outlined = (row & 1) == 0;
                double travel = (outlined ? 1 : -1) * (clock * (14 + 5 * Math.Abs(row)) + rush * layout.Reach * 0.45) + row * step * 0.37;
                double first = from + ((travel - from) % step + step) % step - step;
                for (double x = first; x < to; x += step)
                {
                    var at = Matrix.CreateTranslation(-name.Box.X, -name.Box.Center.Y) * Matrix.CreateSkew(-NameLean, 0)
                             * Matrix.CreateTranslation(x, row * pitch) * turn;
                    using (ctx.PushTransform(at))
                        ctx.DrawGeometry(outlined ? null : fill, outlined ? line : null, name.Shape);
                }
            }
    }

    // its name plate, in front by its feet, made as the page's tabs are: a dark slanted plate edged in the color, a slab
    // of the color at its head, the name in the page's text color. It wipes in from its head just after the fighter
    // lands and out again before the cut (fade: a cut that came early, a new mode's). Not shown where there is no room
    // for it clear of the hero's words.
    void DrawPlate(DrawingContext ctx, Star star, Layout layout, double since, bool moves, double fade)
    {
        if (fade <= 0 || star.Figure.Art == null || string.IsNullOrWhiteSpace(star.Figure.Name)) return;
        double shown = moves ? Ease(Math.Clamp((since - 0.16) / 0.34, 0, 1)) : 1;
        double gone = moves ? Smooth(Math.Clamp((since - (Hold - 0.30)) / 0.26, 0, 1)) : 0;
        if (shown <= gone) return;
        double size = Math.Clamp(layout.H * 0.058, 20, 46);
        if (Name(star.Figure.Name.ToUpperInvariant(), (int)size) is not { } name) return;
        double height = Math.Round(size * 1.55), tan = Math.Tan(PlateLean), lean = height * tan;
        double slab = height * 0.24, gap = height * 0.09, sliver = height * 0.07, pad = size * 0.46;
        double head = slab + gap + sliver;
        // (across its shins, at the right of its body; inside the band, clear of the words and the board: a long name
        // in a narrow band is set smaller, and left out only when it would be too small to read)
        double least = Math.Max(layout.Left, layout.Edge > 0 ? layout.Edge + 16 : 0);
        double room = Math.Min(layout.Band * 0.8, layout.Right - least - 6);
        double fit = Math.Min(1, (room - head - pad * 1.85 - lean) / Math.Max(1, name.Box.Width));
        if (fit * size < 13) return;
        double width = head + pad + name.Box.Width * fit + pad * 0.85;
        var rest = layout.Place(star.Figure);
        double most = layout.Right - width - lean - 6;
        if (most < least) return;
        double bodyRight = rest.X + ShapeOf(star.Figure).BodyRight * rest.Width;
        double x = Math.Round(Math.Clamp(bodyRight - width * 0.55, least, most) - (1 - shown) * size * 0.6);
        double y = Math.Round(layout.H * FeetAt - height * 0.62);

        var color = Opaque(star.Color);
        var ground = Opaque(Ground);
        double from = x - 3 + (width + 6) * gone, to = x - 3 + (width + 6) * shown;
        using (ctx.PushOpacity(fade))
        using (ctx.PushGeometryClip(Slant(from - 3 * tan, y - 3, to - from, height + 6, tan)))
        {
            ctx.DrawGeometry(new SolidColorBrush(WithAlpha(ground, 0.92)), new Pen(new SolidColorBrush(WithAlpha(color, 0.6)), 1),
                Slant(x, y, width, height, tan));
            ctx.DrawGeometry(new SolidColorBrush(color), null, Slant(x, y, slab, height, tan));
            ctx.DrawGeometry(new SolidColorBrush(Other(color)), null, Slant(x + slab + gap, y, sliver, height, tan));
            var text = Matrix.CreateTranslation(-name.Box.X, -name.Box.Center.Y) * Matrix.CreateScale(fit, fit)
                       * Matrix.CreateSkew(-PlateLean, 0) * Matrix.CreateTranslation(x + lean / 2 + head + pad, y + height / 2);
            using (ctx.PushTransform(text))
                ctx.DrawGeometry(new SolidColorBrush(_ink), null, name.Shape);
        }
    }

    // a slanted box: its foot at x, its head leaning right by its height times tan
    static StreamGeometry Slant(double x, double y, double w, double h, double tan)
    {
        var shape = new StreamGeometry();
        using var g = shape.Open();
        g.BeginFigure(new Point(x + h * tan, y), true);
        g.LineTo(new Point(x + w + h * tan, y));
        g.LineTo(new Point(x + w, y + h));
        g.LineTo(new Point(x, y + h));
        g.EndFigure(true);
        return shape;
    }

    // (the name as outlines in the display face at this size, kept)
    (Geometry Shape, Rect Box)? Name(string text, int size)
    {
        if (_names.TryGetValue((text, size), out var kept)) return kept;
        var family = this.TryFindResource("DisplayFont", ActualThemeVariant, out object? found) && found is FontFamily f ? f : FontFamily.Default;
        var typeface = new Typeface(family, FontStyle.Normal, FontWeight.Bold);
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, Brushes.White);
        if (formatted.BuildGeometry(default) is not { } shape) return null;
        if (_names.Count > 48) _names.Clear();
        return _names[(text, size)] = (shape, shape.Bounds);
    }

    // lines bursting out from the fighter as it lands (q: 0 to 1)
    static void DrawSpeedLines(DrawingContext ctx, Rect rest, Color accent, double q)
    {
        var center = new Point(rest.Center.X, rest.Y + rest.Height * 0.48);
        var color = Lerp(accent, Colors.White, 0.45);
        for (int i = 0; i < 26; i++)
        {
            double angle = i * 2 * Math.PI / 26 + 0.12 * Frac(i * 0.37);
            double r0 = rest.Height * (0.42 + 0.55 * Ease(q)), length = rest.Height * 0.42 * (1 - q) * (0.5 + 0.5 * Frac(i * 0.71));
            var d = new Vector(Math.Cos(angle), Math.Sin(angle) * 0.8);
            ctx.DrawLine(new Pen(new SolidColorBrush(WithAlpha(color, 0.65 * (1 - q))), i % 3 == 0 ? 3 : 1.5),
                center + d * r0, center + d * (r0 + length));
        }
    }

    // a ring along the floor from its feet, and the floor lit up for a moment (q: 0 to 1)
    static void DrawShockwave(DrawingContext ctx, Rect rest, Color accent, double q)
    {
        var feet = new Point(rest.Center.X, rest.Bottom);
        double rx = rest.Height * (0.2 + 1.1 * Ease(q)), ry = rx * 0.14;
        var light = Lerp(accent, Colors.White, 0.4);
        ctx.DrawEllipse(new RadialGradientBrush
        {
            GradientStops = { new GradientStop(WithAlpha(light, 0.45 * (1 - q)), 0), new GradientStop(WithAlpha(accent, 0), 1) },
        }, null, feet, rx, ry);
        ctx.DrawEllipse(null, new Pen(new SolidColorBrush(WithAlpha(light, 0.85 * (1 - q))), 1 + 3 * (1 - q)), feet, rx, ry);
    }

    // sparks rising off the fighter (or the floor), brightening and fading as they go
    static void DrawEmbers(DrawingContext ctx, Rect? around, Color accent, Color second, double t)
    {
        if (around is not { } rest) return;
        var mine = Lerp(accent, Colors.White, 0.35);
        var other = Lerp(second, Colors.White, 0.25);
        double rise = rest.Height * 1.1;
        for (int i = 0; i < 30; i++)
        {
            double seed = Frac(i * 0.7548776662), speed = rest.Height * (0.05 + 0.10 * Frac(i * 0.5698402910));
            double travelled = (seed * rise + t * speed) % rise, p = travelled / rise;
            double x = rest.Center.X + (Frac(i * 0.3819660113) - 0.5) * rest.Width * 1.5 + Math.Sin(t * 0.9 + i) * rest.Width * 0.04;
            double r = 0.9 + 2.0 * Frac(i * 0.2360679775);
            ctx.DrawEllipse(new SolidColorBrush(WithAlpha(i % 3 == 1 ? other : mine, 0.7 * Math.Sin(Math.PI * p))), null,
                new Point(x, rest.Bottom - travelled), r, r);
        }
    }

    void DrawFigure(DrawingContext ctx, StageFigure figure, Color color, Rect rect, double opacity, bool reflect)
    {
        if (opacity <= 0.003 || rect.Width < 1) return;
        if (figure.Art == null)
        {
            DrawPlaceholder(ctx, figure, color, rect, opacity, reflect);
            return;
        }
        if (Tint(figure.Art, color) is not { } tint) return;
        using (ctx.PushOpacity(opacity))
        {
            ctx.DrawImage(tint.Image, new Rect(tint.Image.Size), rect);
            // the reflection: the feet's part, flipped below them and flattened
            if (reflect && tint.Reflection is { } mirror)
                ctx.DrawImage(mirror, new Rect(mirror.Size), new Rect(rect.X, rect.Bottom + 1, rect.Width, rect.Height * ReflectShare * 0.62));
        }
    }

    // ---------------------------------------------------------------- the stage, the light and the rest

    void DrawBackdrop(DrawingContext ctx, double H, double band, Point vp, double t)
    {
        foreach (var (art, at, coming) in new[] { (_oldBackdrop.Art, _oldBackdrop.At, false), (_backdrop.Art, _backdrop.At, true) })
        {
            if (art == null) continue;
            double p = Math.Clamp((Now - at) / BackdropFade, 0, 1), alpha = coming ? Smooth(p) : 1 - Smooth(p);
            if (alpha <= 0 || Tint(art, _to, backdrop: true) is not { } tint) continue;
            double w = Math.Max(band * 1.5, H * 1.5), h = w * tint.Image.Size.Height / tint.Image.Size.Width;
            // (slowly closer and back, slowly side to side: never still, never noticed moving)
            double k = 1.06 + 0.05 * Math.Sin(t * 2 * Math.PI / 41), drift = band * 0.03 * Math.Sin(t * 2 * Math.PI / 57);
            var rect = new Rect(vp.X - w * k / 2 + drift, vp.Y - h * k * 0.74, w * k, h * k);
            using (ctx.PushOpacity(0.30 * alpha)) ctx.DrawImage(tint.Image, new Rect(tint.Image.Size), rect);
        }
    }

    // the light behind the fighter: a glow high in the band and a bright floor it stands on
    static void DrawLight(DrawingContext ctx, Color accent, Color second, double left, double band, double horizon, double H)
    {
        var glow = new RadialGradientBrush
        {
            GradientStops = { new GradientStop(WithAlpha(accent, 0.24), 0), new GradientStop(WithAlpha(accent, 0.07), 0.55), new GradientStop(WithAlpha(accent, 0), 1) },
        };
        ctx.DrawEllipse(glow, null, new Point(left + band * 0.52, H * 0.44), band * 0.7, H * 0.46);

        var floor = new RadialGradientBrush
        {
            GradientStops = { new GradientStop(WithAlpha(accent, 0.45), 0), new GradientStop(WithAlpha(accent, 0.12), 0.45), new GradientStop(WithAlpha(accent, 0), 1) },
        };
        ctx.DrawEllipse(floor, null, new Point(left + band * 0.52, H * FeetAt), band * 0.75, H * 0.08);

        var line = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(WithAlpha(second, 0), 0), new GradientStop(WithAlpha(Lerp(second, Colors.White, 0.25), 0.6), 0.5),
                new GradientStop(WithAlpha(second, 0), 1),
            },
        };
        ctx.FillRectangle(line, new Rect(left - band * 0.25, horizon - 0.5, band * 1.5, 1.5));
    }

    // thin slashes at the page's angle, drifting up and right, as in the reference's motion
    static void DrawStreaks(DrawingContext ctx, double W, double H, Color accent, Color second, double t)
    {
        double cos = Slash.X, sin = Slash.Y;
        for (int i = 0; i < 8; i++)
        {
            double seed = Frac(i * 0.6180339887), len = W * (0.10 + 0.14 * Frac(i * 0.37));
            double speed = 14 + 10 * seed, span = W + len * 2;
            double x = ((seed * span + t * speed) % span) - len;
            double y = H * (0.08 + 0.84 * Frac(i * 0.4142)) - (x * -sin / cos) * 0.15;
            double a = 0.18 + 0.35 * Frac(i * 0.29);
            var color = i % 3 == 1 ? second : accent;
            var pen = new Pen(new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(WithAlpha(color, 0), 0), new GradientStop(WithAlpha(color, a), 0.7), new GradientStop(WithAlpha(color, 0), 1) },
            }, i % 3 == 0 ? 2.5 : 1.2);
            ctx.DrawLine(pen, new Point(x, y), new Point(x + cos * len, y + sin * len));
        }
    }

    // dots in two corners, large to small, kept as one geometry per size
    void DrawPatches(DrawingContext ctx, double W, double H, Color accent)
    {
        if (_patches == null || _patchSize != Bounds.Size)
        {
            _patchSize = Bounds.Size;
            var g = new StreamGeometry();
            using (var s = g.Open())
            {
                Patch(s, new Point(W * 0.66, H * 0.12), W * 0.17, H * 0.12, Math.Max(9, H / 70));
                Patch(s, new Point(W * 0.36, H * 0.93), W * 0.15, H * 0.10, Math.Max(9, H / 70));
            }
            _patches = g;
        }
        ctx.DrawGeometry(new SolidColorBrush(WithAlpha(accent, 0.20)), null, _patches);
    }

    static void Patch(StreamGeometryContext s, Point center, double rx, double ry, double step)
    {
        for (double y = center.Y - ry; y <= center.Y + ry; y += step)
            for (double x = center.X - rx; x <= center.X + rx; x += step)
            {
                double dx = (x - center.X) / rx, dy = (y - center.Y) / ry, d = Math.Sqrt(dx * dx + dy * dy);
                // (leaning with the slashes: the dots shrink toward the patch's lower left)
                double r = step * 0.34 * (1 - d) * (0.6 + 0.4 * (dx - dy + 2) / 4);
                if (r < 0.5) continue;
                s.BeginFigure(new Point(x + r, y), true);
                s.ArcTo(new Point(x - r, y), new Size(r, r), 0, false, SweepDirection.Clockwise);
                s.ArcTo(new Point(x + r, y), new Size(r, r), 0, false, SweepDirection.Clockwise);
                s.EndFigure(true);
            }
    }

    static void DrawPlaceholder(DrawingContext ctx, StageFigure figure, Color color, Rect rect, double opacity, bool reflect)
    {
        var geometry = Placeholder.Pose(figure.Key);
        var bounds = geometry.Bounds;
        var fit = Matrix.CreateTranslation(-bounds.X, -bounds.Y)
                  * Matrix.CreateScale(rect.Width / bounds.Width, rect.Height / bounds.Height)
                  * Matrix.CreateTranslation(rect.X, rect.Y);
        using (ctx.PushOpacity(opacity))
        {
            using (ctx.PushTransform(fit)) ctx.DrawGeometry(new SolidColorBrush(color), null, geometry);
            if (!reflect) return;
            var flip = Matrix.CreateTranslation(0, -rect.Bottom) * Matrix.CreateScale(1, -0.62) * Matrix.CreateTranslation(0, rect.Bottom + 1);
            using (ctx.PushTransform(fit * flip)) ctx.DrawGeometry(new SolidColorBrush(WithAlpha(color, 0.22)), null, geometry);
        }
    }

    static double Aspect(StageFigure figure) =>
        Math.Clamp(figure.Art is { } art ? art.Size.Width / Math.Max(1, art.Size.Height) : Placeholder.Aspect(figure.Key), 0.3, 2.2);

    // ---------------------------------------------------------------- the art in a color

    const double ReflectShare = 0.4;
    const int FigureKind = 0, BackdropKind = 1, AuraKind = 2, EchoKind = 3;

    /// <summary>The art in this color with its rim (or as a backdrop), made the first time it is asked (a few a frame),
    /// or null for now.</summary>
    Tinted? Tint(Bitmap? art, Color color, bool backdrop = false) =>
        Baked(art, color, backdrop ? BackdropKind : FigureKind);

    /// <summary>The glow around the art: its shape grown and blurred, lighter than the color.</summary>
    Tinted? Aura(Bitmap art, Color color) => Baked(art, color, AuraKind);

    (Bitmap, Color, Color, Color, int) KeyOf(Bitmap art, Color color, int kind) =>
        (art, Opaque(color), kind == FigureKind ? _paper : Colors.Transparent, kind == FigureKind ? Opaque(Ground) : Colors.Transparent, kind);

    // While it moves, a coloring is made off the UI thread (Warm): a few of them at a cut - the one landing, its aura and
    // after-images, the roster streaking through - each a pass or three over its picture, held the cut's frames up made
    // here. Until it is made the frame draws without it; the next cut's are made before it comes (Render). Still (tests,
    // animations off): made at once.
    Tinted? Baked(Bitmap? art, Color color, int kind)
    {
        if (art == null) return null;
        var key = KeyOf(art, color, kind);
        if (_tints.TryGetValue(key, out var tint)) { tint.Used = Now; return tint; }
        if (Moves) { Warm(key); return null; }
        tint = Make(key);
        if (tint != null) { tint.Used = Now; _tints[key] = tint; }
        return tint;
    }

    readonly HashSet<(Bitmap, Color, Color, Color, int)> _making = new(), _failed = new();
    // (one at a time: the stage is a background, and the rest of the launcher shares the machine with it)
    static readonly SemaphoreSlim Maker = new(1);

    /// <summary>A coloring made off the UI thread, if it is not there or being made; one there is kept from the sweep.</summary>
    void Warm((Bitmap Art, Color Color, Color Rim, Color Ground, int Kind) key)
    {
        if (_tints.TryGetValue(key, out var there)) { there.Used = Now; return; }
        if (_failed.Contains(key) || !_making.Add(key)) return;
        Task.Run(async () =>
        {
            await Maker.WaitAsync().ConfigureAwait(false);
            try { return Make(key); }
            finally { Maker.Release(); }
        }).ContinueWith(done => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _making.Remove(key);
            var made = done.IsCompletedSuccessfully ? done.Result : null;
            if (done.Exception is { } error)
            {
                // (not tried again each frame: drawn without it)
                _failed.Add(key);
                OpenSmash.Launcher2.Services.AppLog.Write("fighter stage: a coloring: " + error.GetBaseException().Message);
            }
            if (made == null) return;
            if (!_tints.TryAdd(key, made)) { made.Image.Dispose(); made.Reflection?.Dispose(); return; }
            made.Used = Now;
            Wake();
        }), TaskScheduler.Default);
    }

    /// <summary>A coloring of a picture (any thread): null when the picture cannot be read.</summary>
    static Tinted? Make((Bitmap Art, Color Color, Color Rim, Color Ground, int Kind) key)
    {
        var (art, color, rim, ground, kind) = key;
        try
        {
            var coverage = Coverage.GetValue(art, Read);
            int w = art.PixelSize.Width, h = art.PixelSize.Height;
            if (coverage.Length != w * h || w < 2 || h < 2) return null;
            var shape = Shapes.GetValue(art, _ => Measure(coverage, w, h));
            // (a fighter's shape as it is drawn: faded where its render is cut off)
            if (kind != BackdropKind && (shape.Cut > 0 || shape.Left || shape.Right || shape.Top))
            {
                var kept = new byte[coverage.Length];
                Parallel.For(0, h, y =>
                {
                    for (int x = 0; x < w; x++) kept[y * w + x] = (byte)(coverage[y * w + x] * shape.Keep((x + 0.5) / w, (y + 0.5) / h));
                });
                coverage = kept;
            }
            return kind switch
            {
                BackdropKind => new Tinted { Image = Bake(w, h, color, color, (x, y) => (coverage[y * w + x] / 255.0 * Vignette((x + 0.5) / w, (y + 0.5) / h), 0)) },
                AuraKind => Glow(coverage, w, h, Lerp(color, Colors.White, 0.25)),
                EchoKind => Echo(coverage, w, h, color),
                _ => Figure(coverage, w, h, color, rim, ground, reflect: shape.Cut < 0.2),
            };
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            // (a picture that cannot be read back: drawn as nothing, not asked again)
            Coverage.AddOrUpdate(art, []);
            return null;
        }
    }

    /// <summary>What a picture's shape is like, measured once: its box's width over its height; how much of the box it
    /// covers; where its body is across it (the middle 84% of its weight: a sword or a cape held out is not the body);
    /// how far it is cut off at the bottom (0: standing on its feet; 1: cut straight across, as the game's renders of the
    /// taller fighters are, at the waist or the knees); and the other sides its render runs out of the picture at.</summary>
    sealed record Shape(double Aspect, double Fill, double BodyLeft, double BodyRight, double Cut, bool Left, bool Right, bool Top)
    {
        const double Feather = 0.035;

        /// <summary>How much of the shape is kept at a place in its box (0 to 1 each way): fading out toward a bottom it
        /// is cut off at, and over a little at any other side it is cut off at, so no cut shows as a straight edge.</summary>
        public double Keep(double u, double v)
        {
            double k = 1, from = 1 - 0.3 * Cut;
            if (Cut > 0 && v > from) k *= 1 - Cut * Smooth(Math.Clamp((v - from) / (1 - from), 0, 1));
            if (Left && u < Feather) k *= Smooth(u / Feather);
            if (Right && u > 1 - Feather) k *= Smooth((1 - u) / Feather);
            if (Top && v < Feather) k *= Smooth(v / Feather);
            return k;
        }
    }

    static readonly ConditionalWeakTable<Bitmap, Shape> Shapes = new();

    static Shape ShapeOf(StageFigure figure)
    {
        if (figure.Art is not { } art) return new Shape(Aspect(figure), 0.5, 0.15, 0.85, 0, false, false, false);
        return Shapes.GetValue(art, a =>
        {
            try
            {
                var coverage = Coverage.GetValue(a, Read);
                int w = a.PixelSize.Width, h = a.PixelSize.Height;
                if (coverage.Length == w * h && w > 1 && h > 1) return Measure(coverage, w, h);
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException) { }
            return new Shape(Aspect(figure), 0.5, 0.15, 0.85, 0, false, false, false);
        });
    }

    static Shape Measure(byte[] coverage, int w, int h)
    {
        var columns = new double[w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) columns[x] += coverage[y * w + x];
        double weight = columns.Sum(), run = 0, bodyLeft = 0, bodyRight = 1;
        bool begun = false;
        for (int x = 0; x < w && weight > 0; x++)
        {
            run += columns[x];
            if (!begun && run >= weight * 0.08) { bodyLeft = (double)x / w; begun = true; }
            if (run >= weight * 0.92) { bodyRight = (x + 1.0) / w; break; }
        }
        int bottom = 0, top = 0, left = 0, right = 0;
        for (int x = 0; x < w; x++)
        {
            if (coverage[(h - 1) * w + x] > 128) bottom++;
            if (coverage[x] > 128) top++;
        }
        for (int y = 0; y < h; y++)
        {
            if (coverage[y * w] > 128) left++;
            if (coverage[y * w + w - 1] > 128) right++;
        }
        // (two feet on the ground touch a tenth of the width; a body cut across, a third and more)
        double cut = Math.Clamp(((double)bottom / w - 0.10) / 0.25, 0, 1);
        return new Shape(Math.Clamp((double)w / h, 0.3, 2.2), weight / 255 / ((double)w * h), bodyLeft, bodyRight, cut,
            left > h * 0.03, right > h * 0.03, top > w * 0.03);
    }

    // the shape as its outline, a breath of the color inside it: an after-image
    static Tinted Echo(byte[] coverage, int w, int h, Color color)
    {
        int reach = Math.Max(2, h / 240);
        var rim = Blur(Blur(coverage, w, h, reach), w, h, reach);
        return new Tinted
        {
            Image = Bake(w, h, color, color, (x, y) =>
            {
                double inside = coverage[y * w + x] / 255.0;
                double around = Smooth(Math.Clamp((rim[y * w + x] / 255.0 - 0.08) / 0.3, 0, 1));
                return (inside * 0.2, around * (1 - inside));
            }),
        };
    }

    static Tinted Figure(byte[] coverage, int w, int h, Color color, Color edge, Color ground, bool reflect)
    {
        // its rim, thin and light: the shape blurred and cut off low, so it runs round and smooth at an even width
        int reach = Math.Max(2, h / 280);
        var rim = Blur(Blur(coverage, w, h, reach), w, h, reach);
        // the light from the upper left: a thin bright edge where the shape meets it, a shaded one opposite, and darker
        // going down
        int d = Math.Max(2, h / 170);
        var soft = Blur(coverage, w, h, Math.Max(1, d / 2));
        double Edge(int x, int y, int dx, int dy)
        {
            int sx = x + dx, sy = y + dy;
            double outside = sx < 0 || sy < 0 || sx >= w || sy >= h ? 1 : 1 - soft[sy * w + sx] / 255.0;
            return soft[y * w + x] / 255.0 * outside;
        }
        return new Tinted
        {
            Image = Bake(w, h, color, edge, (x, y) =>
            {
                double around = Smooth(Math.Clamp((rim[y * w + x] / 255.0 - 0.08) / 0.3, 0, 1));
                return (coverage[y * w + x] / 255.0, around * 0.95);
            }, (x, y) =>
            {
                double v = (double)y / h;
                return 0.10 - 0.5 * v * v + 0.5 * Edge(x, y, -d, -d) - 0.35 * Edge(x, y, d, d);
            }, ground),
            Reflection = reflect ? Mirror(coverage, w, h, color) : null,
        };
    }

    static byte[] Read(Bitmap art)
    {
        int w = art.PixelSize.Width, h = art.PixelSize.Height;
        var pixels = new byte[w * h * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { art.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), pixels.Length, w * 4); }
        finally { handle.Free(); }
        // (the coverage is the fourth byte in every 32-bit layout a picture is read as)
        var coverage = new byte[w * h];
        for (int i = 0; i < coverage.Length; i++) coverage[i] = pixels[i * 4 + 3];
        return coverage;
    }

    // the feet's part of the figure, upside down at half size, fading out going down
    static Bitmap? Mirror(byte[] coverage, int w, int h, Color color)
    {
        int rows = (int)(h * ReflectShare);
        int mw = Math.Max(1, w / 2), mh = Math.Max(1, rows / 2);
        if (rows < 2) return null;
        return Bake(mw, mh, color, color, (x, y) =>
        {
            int sx = Math.Min(w - 2, x * 2), sy = Math.Max(0, h - 2 - y * 2);
            double a = (coverage[sy * w + sx] + coverage[sy * w + sx + 1] + coverage[(sy + 1) * w + sx] + coverage[(sy + 1) * w + sx + 1]) / 1020.0;
            double fade = 1 - (double)y / mh;
            return (a * 0.42 * fade * fade, 0);
        });
    }

    // the shape at a quarter size, with room around it, grown and blurred twice
    static Tinted Glow(byte[] coverage, int w, int h, Color color)
    {
        const int Down = 4;
        int sw = Math.Max(1, w / Down), sh = Math.Max(1, h / Down), pad = Math.Max(4, sh / 9);
        int gw = sw + pad * 2, gh = sh + pad * 2;
        var small = new byte[gw * gh];
        for (int y = 0; y < sh; y++)
            for (int x = 0; x < sw; x++)
            {
                int sum = 0;
                for (int j = 0; j < Down; j++)
                    for (int i = 0; i < Down; i++)
                        sum += coverage[Math.Min(h - 1, y * Down + j) * w + Math.Min(w - 1, x * Down + i)];
                small[(y + pad) * gw + x + pad] = (byte)(sum / (Down * Down));
            }
        var grown = Dilate(small, gw, gh, Math.Max(1, sh / 70));
        var soft = Blur(Blur(grown, gw, gh, pad / 2), gw, gh, pad / 2);
        return new Tinted
        {
            Image = Bake(gw, gh, color, color, (x, y) => (soft[y * gw + x] / 255.0 * 0.9, 0)),
            Pad = (double)pad / sh,
        };
    }

    // a box blur of r each way, row then column, as running sums
    static byte[] Blur(byte[] a, int w, int h, int r)
    {
        if (r < 1) return a;
        var rows = new byte[w * h];
        var result = new byte[w * h];
        int n = r * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int sum = 0;
            for (int x = -r; x <= r; x++) sum += a[y * w + Math.Clamp(x, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                rows[y * w + x] = (byte)(sum / n);
                sum += a[y * w + Math.Min(w - 1, x + r + 1)] - a[y * w + Math.Max(0, x - r)];
            }
        }
        for (int x = 0; x < w; x++)
        {
            int sum = 0;
            for (int y = -r; y <= r; y++) sum += rows[Math.Clamp(y, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                result[y * w + x] = (byte)(sum / n);
                sum += rows[Math.Min(h - 1, y + r + 1) * w + x] - rows[Math.Max(0, y - r) * w + x];
            }
        }
        return result;
    }

    // the coverage grown by r pixels each way (a square's most, row then column)
    static byte[] Dilate(byte[] coverage, int w, int h, int r)
    {
        var rows = new byte[w * h];
        var result = new byte[w * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                byte most = 0;
                for (int i = Math.Max(0, x - r); i <= Math.Min(w - 1, x + r); i++) most = Math.Max(most, coverage[y * w + i]);
                rows[y * w + x] = most;
            }
        });
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                byte most = 0;
                for (int j = Math.Max(0, y - r); j <= Math.Min(h - 1, y + r); j++) most = Math.Max(most, rows[j * w + x]);
                result[y * w + x] = most;
            }
        });
        return result;
    }

    // the stage's picture fades out to all its edges, most to the left, where the hero's words are
    static double Vignette(double u, double v) =>
        Smooth(Math.Clamp(u / 0.38, 0, 1)) * Smooth(Math.Clamp((1 - u) / 0.22, 0, 1))
        * Smooth(Math.Clamp(v / 0.3, 0, 1)) * Smooth(Math.Clamp((1 - v) / 0.3, 0, 1));

    // (light, if given: -1 to 1 per pixel, the fill taken toward the shade or toward white)
    static WriteableBitmap Bake(int w, int h, Color fill, Color rim, Func<int, int, (double Fill, double Rim)> coverage,
        Func<int, int, double>? light = null, Color shade = default)
    {
        var bright = Lerp(fill, Colors.White, 0.55);
        var dim = Lerp(fill, shade, 0.55);
        var paint = fill;
        var bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var buffer = bitmap.Lock();
        var row = new byte[w * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                // (the figure over its rim)
                var (a, r) = coverage(x, y);
                double under = r * (1 - a), total = a + under;
                double k = total > 0 ? a / total : 1;
                if (light != null)
                {
                    double l = Math.Clamp(light(x, y), -1, 1);
                    paint = l >= 0 ? Lerp(fill, bright, l) : Lerp(fill, dim, -l);
                }
                row[x * 4] = (byte)(paint.R * k + rim.R * (1 - k));
                row[x * 4 + 1] = (byte)(paint.G * k + rim.G * (1 - k));
                row[x * 4 + 2] = (byte)(paint.B * k + rim.B * (1 - k));
                row[x * 4 + 3] = (byte)Math.Clamp(total * 255 + 0.5, 0, 255);
            }
            Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, row.Length);
        }
        return bitmap;
    }

    // colorings not drawn for a while (a mode left, a color passed) are let go
    void Sweep(double t)
    {
        foreach (var key in _tints.Where(e => t - e.Value.Used > 3 || t < e.Value.Used - 1).Select(e => e.Key).ToList())
        {
            var gone = _tints[key];
            _tints.Remove(key);
            gone.Image.Dispose();
            gone.Reflection?.Dispose();
        }
    }

    // ---------------------------------------------------------------- helpers

    static double Ease(double k) => 1 - Math.Pow(1 - k, 3);
    static double Smooth(double k) => k * k * (3 - 2 * k);
    static double Frac(double v) => v - Math.Floor(v);
    static double EaseOutBack(double k)
    {
        const double c = 1.9;
        return 1 + (c + 1) * Math.Pow(k - 1, 3) + c * Math.Pow(k - 1, 2);
    }

    static Color Opaque(Color c) => Color.FromRgb(c.R, c.G, c.B);

    static Color Lerp(Color a, Color b, double k) => Color.FromArgb(
        (byte)(a.A + (b.A - a.A) * k), (byte)(a.R + (b.R - a.R) * k), (byte)(a.G + (b.G - a.G) * k), (byte)(a.B + (b.B - a.B) * k));

    static double Luma(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

    // (the theme's own accent; not given one, the mode's color)
    Color Other(Color mode) => Second.A == 0 ? Opaque(mode) : Opaque(Second);

    static Color WithAlpha(Color c, double a) => Color.FromArgb((byte)Math.Clamp(a * 255, 0, 255), c.R, c.G, c.B);

    // Windows' "Show animations in Windows" (SPI_GETCLIENTAREAANIMATION); elsewhere, on
    static bool SystemAnimations()
    {
        if (!OperatingSystem.IsWindows()) return true;
        try { return !SystemParametersInfo(0x1042, 0, out int on, 0) || on != 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return true; }
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SystemParametersInfo(uint action, uint param, out int value, uint winIni);

    /// <summary>The stage's own figures, for fighters without art: original angular poses, not any game's characters.</summary>
    static class Placeholder
    {
        // (points in a 100-wide box, y down; each pose a few polygons)
        static readonly string[] Poses =
        [
            // a leap, fist high
            "M58,2 L70,6 L72,18 L64,24 L66,34 L78,30 L74,14 L84,8 L92,14 L88,36 L70,46 L68,60 L76,74 L94,80 L100,92 L90,98 L70,90 L58,80 L50,96 L40,122 L46,134 L30,140 L22,132 L30,118 L36,92 L38,72 L30,62 L14,70 L4,64 L18,50 L34,42 L46,34 L50,22 Z",
            // a crouched stance, guard up
            "M44,0 L58,4 L60,16 L54,24 L66,28 L80,22 L88,30 L74,42 L70,58 L80,72 L92,96 L100,102 L84,106 L74,90 L60,78 L50,88 L44,104 L24,106 L32,92 L36,74 L30,60 L16,52 L8,40 L22,36 L30,44 L36,30 L40,22 L36,10 Z",
            // a stance with a blade held low
            "M46,0 L58,4 L60,16 L56,24 L68,30 L72,48 L66,62 L70,84 L78,118 L86,134 L72,140 L62,124 L54,96 L50,96 L44,126 L46,140 L30,140 L34,120 L36,86 L34,64 L28,52 L26,64 L8,120 L2,118 L18,58 L22,36 L36,26 L40,16 Z",
        ];

        static readonly Geometry[] Parsed = Poses.Select(p => (Geometry)Geometry.Parse(p)).ToArray();

        static int Of(string key) => (int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)Parsed.Length);
        public static Geometry Pose(string key) => Parsed[Of(key)];
        public static double Aspect(string key) { var b = Pose(key).Bounds; return b.Width / b.Height; }
    }
}
