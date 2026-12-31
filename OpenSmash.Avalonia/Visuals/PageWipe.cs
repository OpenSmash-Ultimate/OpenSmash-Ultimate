// From one page to the next: a slanted band in the new page's colour runs across, the page before it still ahead of the band
// and the new one behind it. Within Play, the menus are flown into instead (PlayArtwork.cs).
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    const float WipeTime = .22f;
    Bitmap? _leaving;   // (the page before, as it was last drawn)
    bool _wipeBack;
    float _wiped;   // (how far the band has come, 0 to 1; read once a frame, for the clock goes on while a frame is painted)
    /// <summary>pictures taken at a stopped clock show the page itself; the ones of the move ask for it</summary>
    internal bool WipeWhenFrozen;

    static float PagePlace(string view) => view switch { "play" => 0, ModsHome => 1, "mods" or "mods_browser" or "setup_modding" or "presets" or DownloadsPage => 1.5f, "news" => 2, "friends" or "friends_blocked" => 2.5f, "settings" => 3, "profile" => 4, "replay" => 4.5f, _ => 3.5f };

    void KeepPage(string next)
    {
        _leaving?.Dispose(); _leaving = null;
        if (_frame == null || IsInstaller || next == "setup" || next == _view || _calm || FrozenTime != null && !WipeWhenFrozen) return;
        _leaving = CopyFrame(); _wipeBack = PagePlace(next) < PagePlace(_view);
    }

    Bitmap CopyFrame() => _frame!.Copy();   // (WindowFrame.cs)

    // Where the band is, measured from the side that it runs to: the right one on the way back to an earlier page.
    (float At, float Wide, float Lean) Band(int W)
    {
        float p = _wiped, lean = 150 * _s, e = p * p * (3 - 2 * p);
        return (W + lean - e * (W + 2 * lean + 40 * _s), 420 * _s * MathF.Sin(MathF.PI * Clamp01(p)), lean);
    }

    // While a page comes in, only the part that shows is painted: what lies under the band and the page before it is lost work,
    // and a 4K window has a lot of it.
    void ClipToComing(Graphics g, int W, int H)
    {
        if (_leaving == null || IsInstaller) return;
        _wiped = (float)(Now - _viewAt) / WipeTime;
        if (_wiped >= 1 || _leaving.Width != W || _leaving.Height != H) { _leaving.Dispose(); _leaving = null; return; }
        var (at, wide, _) = Band(W); float from = Math.Clamp(MathF.Floor(at + wide), 0, W);
        g.SetClip(new RectangleF(_wipeBack ? 0 : from, 0, W - from, H));
    }

    void PaintWipe(Graphics g, int W, int H)
    {
        if (_leaving == null) return;
        float s = _s, top = HeaderH * s, bottom = H - StatusH * s;
        var (at, wide, lean) = Band(W);
        (float X, float Y) V(float x, float y) => (_wipeBack ? W - x : x, y);
        (float X, float Y)[] Slant(float from, float to) => [V(from + lean, top), V(to + lean, top), V(to, bottom), V(from, bottom)];
        var clip = g.Save(); g.SetClip(new RectangleF(0, top, W, bottom - top));
        var st = g.Save();
        // (a straight edge is many times faster than a slanted one, and a wide band covers the difference)
        if (wide > lean) g.SetClip(new RectangleF(_wipeBack ? W - at - lean : 0, top, at + lean, bottom - top));
        else using (var ahead = PolyPath(Slant(-2 * W, at))) g.SetClip(ahead, CombineMode.Intersect);
        g.DrawImage(_leaving, new RectangleF(0, 0, W, H), 1); g.Restore(st);
        Color c = PageColor();
        Poly(g, Color.Black, Slant(at - 16 * s, at + wide + 16 * s));
        Poly(g, c, Slant(at, at + wide));
        Poly(g, ArtworkTheme.Mix(c, Color.White, .3f), Slant(at + wide * .16f, at + wide * .3f));
        Poly(g, Color.White, Slant(at + wide * .84f, at + wide));
        g.Restore(clip);
    }
}
