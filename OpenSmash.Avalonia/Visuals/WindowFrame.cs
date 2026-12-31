// How what is painted reaches the window. With a graphics card a frame is only written down (an SKPicture) and the card draws it,
// on Avalonia's own render thread: the menus then keep the screen's pace, however large the window is. Without one it is painted
// into a bitmap by the processor. The window opens on one black frame that finds out which it is. OPENSMASH_RENDERER=cpu or gpu
// chooses by hand.
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;
namespace OpenSmash.Visuals;

/// <summary>a frame written down; gone once nobody holds it (the window's render thread does, for a while)</summary>
sealed class Shot(SKPicture picture, bool nested)
{
    int _held = 1;
    public SKPicture Picture => picture;
    /// <summary>whether another frame lies in it: one that lay in this one too would make a chain without an end</summary>
    public bool Nested => nested;
    public Shot Hold() { Interlocked.Increment(ref _held); return this; }
    public void Release() { if (Interlocked.Decrement(ref _held) == 0) { picture.Dispose(); CardPictures.End(this); } }
}

sealed class WindowFrame(PixelSize size) : IDisposable
{
    static readonly string Asked = (Environment.GetEnvironmentVariable("OPENSMASH_RENDERER") ?? "").ToLowerInvariant();
    /// <summary>whether the window is to be painted without a graphics card from its first frame on: asked for by hand, or Windows has only its own
    /// stand-in for one (NoCard.cs)</summary>
    public static readonly bool ByProcessor = Asked is "cpu" or "skia" || Asked != "gpu" && NoCard.OnWindows();
    static volatile int _card = Asked switch { "gpu" => 1, "cpu" or "skia" => -1, _ => ByProcessor ? -1 : 0 };   // (0: not known yet)
    internal static void UseCard(bool yes) => _card = yes ? 1 : -1;   // (tests/desktop)

    public static bool OnCard => _card > 0;

    public PixelSize PixelSize => size;
    WriteableBitmap? _pixels, _before; Shot? _shot;   // (_before: the frame that the window may still be drawing. Painting into that one waited for it)
    internal WriteableBitmap Pixels => _pixels!;   // (tests/desktop: what the processor painted)
    internal IEnumerable<WriteableBitmap> Both => new[] { _pixels, _before }.OfType<WriteableBitmap>();   // (tests/desktop)

    // (what waits for the answer: the page's pictures, painted by the processor for a frame that the card then draws, held the launcher up
    // for a fifth of a second as it opened. No answer in half a second: it is painted without one)
    static long _askedAt, _tidiedAt;
    internal static volatile bool Wait;   // (tests/desktop --handover wait: the card's own work on a frame is waited for, to time it)
    internal static volatile int Unused = 10_000;   // (ms after which what Skia made for itself on the card goes: Memory.cs)

    /// <summary>false when the page was not painted yet: only black, to be painted again at the next frame of the screen</summary>
    public bool Paint(DrawingContext context, Rect bounds, double scale, Action<Graphics> paint, bool mayWait = false)
    {
        int w = size.Width, h = size.Height;
        if (_card == 0 && mayWait)
        {
            if (_askedAt == 0) _askedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            if (System.Diagnostics.Stopwatch.GetElapsedTime(_askedAt).TotalSeconds < .5)
            {
                context.FillRectangle(Avalonia.Media.Brushes.Black, bounds); context.Custom(new Operation(null, bounds, scale, size));
                return false;
            }
        }
        if (_card > 0)
        {
            using var recorder = new SKPictureRecorder(); bool nested; CardPictures.Begin(w, h);
            using (var g = Graphics.ForCard(recorder.BeginRecording(new SKRect(0, 0, w, h)))) { paint(g); nested = g.HoldsShot; }
            _shot?.Release(); _shot = new Shot(recorder.EndRecording(), nested); CardPictures.Written(_shot); _pixels?.Dispose(); _before?.Dispose(); _pixels = _before = null;
            context.Custom(new Operation(_shot.Hold(), bounds, scale, size));
            return true;
        }
        (_pixels, _before) = (_before, _pixels);
        _pixels ??= new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = _pixels.Lock())
        using (var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), fb.Address, fb.RowBytes))
        using (var g = Graphics.ForFrame(surface.Canvas, w, h, fb.Address, fb.RowBytes)) { paint(g); surface.Canvas.Flush(); }
        // Avalonia takes DrawImage's source rect as pixels but derives it from the DPI-scaled size; at 96 DPI both agree.
        context.DrawImage(_pixels, bounds);
        if (_card == 0) context.Custom(new Operation(null, bounds, scale, size));
        return true;
    }

    /// <summary>the window as it was last drawn</summary>
    public Bitmap Copy()
    {
        if (_shot != null) return new Bitmap(_shot.Hold(), size.Width, size.Height);
        var copy = new Bitmap(size.Width, size.Height);
        if (_pixels == null) return copy;
        using var from = _pixels.Lock();
        using var pixels = new SKPixmap(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul), from.Address, from.RowBytes);
        pixels.ReadPixels(copy.Native.Info, copy.Native.GetPixels(), copy.Native.RowBytes);
        return copy;
    }

    public void Dispose() { _pixels?.Dispose(); _before?.Dispose(); _shot?.Release(); (_pixels, _before, _shot) = (null, null, null); }

    sealed class Operation(Shot? shot, Rect bounds, double scale, PixelSize size) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Avalonia.Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() => Interlocked.Exchange(ref shot, null)?.Release();
        public void Render(ImmediateDrawingContext context)
        {
            using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease();
            if (shot == null) { if (_card == 0) { _card = lease?.GrContext != null ? 1 : -1; StartTimes.Mark(_card > 0 ? "card" : "no-card"); } return; }
            if (lease == null) return;
            FrameLog.Note?.Invoke("draw");
            CardPictures.Give(lease.GrContext); FrameLog.Note?.Invoke("gave");
            var canvas = lease.SkCanvas; int save = canvas.Save(); canvas.Scale((float)(1 / scale));
            // (point for point: a window scaled by 125 % comes out as good as 1, which would soften every edge)
            var m = canvas.TotalMatrix;
            if (Math.Abs(m.ScaleX - 1) < .002f && Math.Abs(m.ScaleY - 1) < .002f && m.SkewX == 0 && m.SkewY == 0) canvas.SetMatrix(SKMatrix.CreateTranslation(MathF.Round(m.TransX), MathF.Round(m.TransY)));
            canvas.ClipRect(new SKRect(0, 0, size.Width, size.Height)); canvas.DrawPicture(shot.Picture); canvas.RestoreToCount(save); StartTimes.Drawn();
            if (FrameLog.Note is { } note) { note("drawn"); if (Wait) { lease.GrContext?.Flush(); note("flushed"); lease.GrContext?.Submit(true); note("card done"); } }
            // (what Skia made for itself on the card and has not used for a while goes, not only when its room is full)
            if (lease.GrContext is { } card && Environment.TickCount64 - _tidiedAt > Math.Min(2000, Unused)) { _tidiedAt = Environment.TickCount64; card.PurgeUnusedResources(Unused); }
            // (the last frame before the window hides for a game: BehindGame.cs)
            if (CardPictures.Resting is { } drawn && lease.GrContext is { } all) { all.Flush(); all.PurgeUnusedResources(0); drawn(); }
        }
    }
}
