using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenSmash.Core;

namespace OpenSmash;

// The window opens as it was closed: as large, and maximized or not (config/launcher.ini). Always in the middle of the
// main screen, and never larger than fits there: the screen may be another one than last time. On a small screen (a handheld,
// a small laptop) it opens maximized until the player chooses otherwise: every bit of the page's text counts there.
public sealed partial class MainWindow
{
    double _sizeToKeep, _openedSize;   // (the width when not maximized: the height follows, KeepAspect)
    WindowState _stateToKeep = WindowState.Normal;   // (the last one but minimized)
    bool _openedMaximized;
    Avalonia.Size? _comesBackTo;       // (opened maximized: the size it has once it is taken out of that)

    void OpenAtSize()
    {
        var screen = MainScreen();
        LeastFor(screen);
        if (GameMode.On && screen != null) { FillScreen(); Screens.Changed += (_, _) => DispatcherTimer.RunOnce(FillScreen, TimeSpan.FromMilliseconds(400)); return; }   // (docked, the screen is another one)
        var (width, maximized) = KeptSize();
        if (screen != null)
        {
            int h = Math.Min((int)(screen.WorkingArea.Height * .88), (int)(810 * screen.Scaling)), w = (int)(h * 16d / 9);
            if (width > 0) { w = (int)Math.Min(width * screen.Scaling, screen.WorkingArea.Width); h = (int)(w * 9d / 16); }
            if (h > screen.WorkingArea.Height) { h = screen.WorkingArea.Height; w = (int)(h * 16d / 9); }
            int widest = (int)(screen.WorkingArea.Width * (width > 0 ? 1 : .94));
            if (w > widest) { w = widest; h = (int)(w * 9d / 16); }
            if (w < MinWidth * screen.Scaling) (w, h) = ((int)(MinWidth * screen.Scaling), (int)(MinHeight * screen.Scaling));
            var at = new PixelPoint(screen.WorkingArea.X + (screen.WorkingArea.Width - w) / 2, screen.WorkingArea.Y + (screen.WorkingArea.Height - h) / 2);
            Width = w / screen.Scaling; Height = h / screen.Scaling; Position = at;
            _normal = (Width, Height, at);
            // The desktop may have made the window's first size (1440 x 810) fit its screen, or the other one of two with different scaling,
            // and say so only now: then this size is asked for again.
            if (1440 * screen.Scaling > screen.WorkingArea.Width || 810 * screen.Scaling > screen.WorkingArea.Height || Screens.All.Any(s => s.Scaling != screen.Scaling)) Settle(8);
        }
        else _normal = (Width, Height, Position);
        _sizeToKeep = _openedSize = _normal.Width;
        maximized ??= width <= 0 && screen != null && Small(screen.Bounds.Size, screen.Scaling);
        _openedMaximized = maximized.Value;
        if (_openedMaximized)
        {
            _stateToKeep = WindowState.Maximized; _comesBackTo = new(_normal.Width, _normal.Height);
            // (macOS: asked for while the window is still opening, it only moved to the screen's corner, as small as before)
            if (OperatingSystem.IsMacOS()) DispatcherTimer.RunOnce(() => { if (!_closed && WindowState == WindowState.Normal) WindowState = WindowState.Maximized; }, TimeSpan.FromMilliseconds(50));
            else WindowState = WindowState.Maximized;
        }
        if (OperatingSystem.IsLinux()) FillWhenMaximized(4);
        // Looked at a moment later: while it is being maximized, the size may change before the state does.
        Resized += (_, _) => Dispatcher.UIThread.Post(NoteSize, DispatcherPriority.Background);
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) Dispatcher.UIThread.Post(NoteSize, DispatcherPriority.Background); };
        // Linux: a window that was maximized as it opened, or as it came back after a game, can come out of it as large as the screen and
        // partly off it: the desktop never saw the smaller size. Then it gets that size here.
        // On every system: the place it comes back to may be on a screen that is gone.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty || WindowState != WindowState.Normal) return;
            bool large = e.OldValue is WindowState.Maximized && !OperatingSystem.IsWindows();
            DispatcherTimer.RunOnce(() => { if (large) SmallerThanScreen(); ComeBack(); ScreensChanged(); StayInReach(); }, TimeSpan.FromMilliseconds(120));
        };
        // A screen unplugged, or its resolution or scaling changed, while the launcher is open (looked at once the desktop is done with it)
        _screensWere = ScreensNow();
        Screens.Changed += (_, _) => DispatcherTimer.RunOnce(ScreensChanged, TimeSpan.FromMilliseconds(400));
    }

    // Windows: the window was made with its first size (1440 x 810) and maximized before it was told the kept one, so it came out of
    // that with the first size, and closing wrote it over the kept one. Another size is the desktop's or the player's (put to a side).
    void ComeBack()
    {
        if (_closed || WindowState != WindowState.Normal || _comesBackTo is not { } to) return;
        _comesBackTo = null;
        if (Math.Abs(ClientSize.Width - 1440) < 2 && Math.Abs(to.Width - 1440) >= 2) (Width, Height) = (to.Width, to.Height);
        else NoteSize();
    }

    // In Gaming Mode: nothing there makes a window as large as the screen, and a smaller one is blown up to it, its letters blurred.
    // The size kept for the desktop is neither used nor written.
    void FillScreen()
    {
        if (_closed || !IsVisible || MainScreen() is not { } screen) return;
        (Width, Height, Position) = (screen.Bounds.Width / screen.Scaling, screen.Bounds.Height / screen.Scaling, screen.Bounds.Position);
        WindowState = WindowState.FullScreen;
    }

    // Linux with scaling: a window made larger than the screen (1440 x 810 at 150 %) is maximized by the desktop itself, and the size it is
    // given above then only made it small, in the corner, still called maximized. Taken out of that and maximized again it fills the screen.
    void FillWhenMaximized(int times) => DispatcherTimer.RunOnce(() =>
    {
        if (_closed || !IsVisible) return;
        if (WindowState == WindowState.Maximized && OwnScreen() is { } screen && !Fills(PixelSize.FromSize(ClientSize, DesktopScaling), screen.WorkingArea.Size))
        {
            bool window = !_openedMaximized && KeptSize().Maximized == false;   // (the player closed it as a window: it is one again)
            if (!window) _openedMaximized = true;   // (nobody chose it: not kept as a choice)
            WindowState = WindowState.Normal;
            DispatcherTimer.RunOnce(() =>
            {
                if (_closed || WindowState != WindowState.Normal) return;
                if (window) { Position = _normal.At; Settle(4); } else WindowState = WindowState.Maximized;
            }, TimeSpan.FromMilliseconds(200));
        }
        if (times > 1) FillWhenMaximized(times - 1);
    }, TimeSpan.FromMilliseconds(500));
    /// <summary>(a title bar's or a panel's height may be missing)</summary>
    internal static bool Fills(PixelSize window, PixelSize area) => window.Width >= area.Width * .9 && window.Height >= area.Height * .85;

    void Settle(int times) => DispatcherTimer.RunOnce(() =>
    {
        if (_closed || _sizing != null || WindowState != WindowState.Normal) return;
        if (Position == _normal.At && Math.Abs(ClientSize.Width - _openedSize) > 1) { (Width, Height) = (ClientSize.Width, ClientSize.Height); UpdateLayout(); (Width, Height) = (_openedSize, _openedSize * 9 / 16); }
        if (times > 1) Settle(times - 1);
    }, TimeSpan.FromMilliseconds(100));

    // 640 x 360, or what the screen has if that is less (1920 x 1080 at 350 %): a window that can't be smaller than its screen can't be reached.
    void LeastFor(Avalonia.Platform.Screen? screen)
    {
        if (screen == null) return;
        double w = Math.Min(640, Math.Floor(Math.Min(screen.WorkingArea.Width, screen.WorkingArea.Height * 16d / 9) / screen.Scaling));
        if (w > 0 && w != MinWidth) (MinWidth, MinHeight) = (w, w * 9 / 16);
    }

    Avalonia.Platform.Screen? OwnScreen() => Screens.ScreenFromWindow(this) ?? MainScreen();
    string _screensWere = "";
    string ScreensNow() => string.Join(' ', Screens.All.Select(s => $"{s.Bounds}/{s.WorkingArea}/{s.Scaling}"));
    // Where the launcher put itself because of a screen, and where it had been: a monitor that only slept is gone for a moment, and
    // then the window goes back as it was, unless the player moved it meanwhile.
    (PixelRect Put, Avalonia.Size Size, PixelPoint At)? _pushed;
    PixelRect Rect(Avalonia.Size size, PixelPoint at) => new(at, PixelSize.FromSize(size, DesktopScaling));
    void ScreensChanged()
    {
        if (_closed || ScreensNow() is var screens && screens == _screensWere || OwnScreen() is not { } screen) return;   // (told of every little thing: nothing of size)
        LeastFor(screen);
        if (!IsVisible || WindowState != WindowState.Normal) return;   // (looked at again when it is a window: below, and ShowAfterGame)
        _screensWere = screens;
        var areas = Screens.All.Select(s => (s.WorkingArea, s.Scaling)).ToList(); var now = Rect(ClientSize, Position); var was = (Size: ClientSize, At: Position);
        if (_pushed is { } pushed && Near(now, pushed.Put))
        {
            var home = Rect(pushed.Size, pushed.At); was = (pushed.Size, pushed.At);
            if (InReach(home, areas) && Screens.All.Any(s => home.Width <= s.Bounds.Width && home.Height <= s.Bounds.Height && s.Bounds.Contains(home.Position)))
            {
                _pushed = null; _fitted = pushed.Size.Width; (Width, Height, Position) = (pushed.Size.Width, pushed.Size.Height, pushed.At); return;
            }
        }
        var to = now.Width > screen.Bounds.Width || now.Height > screen.Bounds.Height ? FitToArea(now, screen.WorkingArea) : now;
        if (!InReach(to, areas)) to = Inside(to, screen.WorkingArea);
        if (to == now) return;
        _pushed = (to, was.Size, was.At);
        if (to.Size != now.Size) { _fitted = to.Width / DesktopScaling; (Width, Height) = (_fitted, to.Height / DesktopScaling); }
        Position = to.Position;
    }
    static bool Near(PixelRect a, PixelRect b) => Math.Abs(a.X - b.X) < 4 && Math.Abs(a.Y - b.Y) < 4 && Math.Abs(a.Width - b.Width) < 4 && Math.Abs(a.Height - b.Height) < 4;
    double _fitted;   // (the width the launcher gave itself because the screen changed: not one the player chose)

    /// <summary>a window whose header can't be taken hold of comes back onto a screen; one the player only pushed over an edge stays</summary>
    void StayInReach()
    {
        if (_closed || !IsVisible || WindowState != WindowState.Normal || OwnScreen() is not { } screen) return;
        var now = Rect(ClientSize, Position);
        var areas = Screens.All.Select(s => (s.WorkingArea, s.Scaling)).ToList();
        if (InReach(now, areas)) return;
        var before = new PixelRect(_normal.At, now.Size);
        Position = InReach(before, areas) ? _normal.At : Inside(now, screen.WorkingArea).Position;
    }
    internal static bool InReach(PixelRect window, IEnumerable<(PixelRect Area, double Scaling)> screens) => screens.Any(s =>
    {
        var header = new PixelRect(window.X, window.Y, window.Width, (int)(30 * s.Scaling)); var seen = header.Intersect(s.Area);
        return seen.Height >= header.Height * 2 / 3 && seen.Width >= Math.Min(window.Width / 3, 200 * s.Scaling);
    });
    internal static PixelRect Inside(PixelRect window, PixelRect area) => new(
        Math.Max(area.X, Math.Min(window.X, area.Right - window.Width)), Math.Max(area.Y, Math.Min(window.Y, area.Bottom - window.Height)), window.Width, window.Height);
    (double Width, double Height, PixelPoint At) _normal;
    void SmallerThanScreen()
    {
        if (_closed || WindowState != WindowState.Normal || _normal.Width >= ClientSize.Width || OwnScreen() is not { } screen) return;
        var now = PixelSize.FromSize(ClientSize, DesktopScaling);   // (a panel's height may be missing)
        if (now.Width >= screen.WorkingArea.Width - 8 && now.Height >= screen.WorkingArea.Height * .85) (Width, Height, Position) = _normal;
    }

    // (Linux: many desktops name no screen as the main one, a Wayland desktop's XWayland among them. Then it is the one the window
    // is on. Without this the window stayed at 1440 x 810, larger than a small screen.)
    internal Avalonia.Platform.Screen? MainScreen() => Screens.Primary ?? Screens.ScreenFromWindow(this) ?? Screens.All.FirstOrDefault();

    /// <summary>800 lines or fewer, or so much scaling that no more than 640 are left: a window with a margin round it would be hard to read</summary>
    internal static bool Small(PixelSize screen, double scaling) => screen.Height <= 800 || screen.Height / scaling <= 640;

    void NoteSize()
    {
        if (_closed || !IsVisible || WindowState == WindowState.Minimized) return;
        _stateToKeep = WindowState;
        if (WindowState != WindowState.Normal || _comesBackTo != null) return;
        if (Math.Abs(ClientSize.Width - _fitted) > 1) { _sizeToKeep = ClientSize.Width; _fitted = 0; }
        if (OwnScreen() is not { } screen || ClientSize.Width * DesktopScaling < screen.WorkingArea.Width - 8) _normal = (ClientSize.Width, ClientSize.Height, Position);
    }

    // (Maximized: null as long as the player has not chosen)
    (double Width, bool? Maximized) KeptSize()
    {
        if (_project == null) return (0, null);
        string file = _project.ConfigFile("launcher.ini");
        try
        {
            double.TryParse(IniFile.Value(file, "opensmash", "window_width"), NumberStyles.Float, CultureInfo.InvariantCulture, out double width);
            return (width >= MinWidth && double.IsFinite(width) ? width : 0, IniFile.Value(file, "opensmash", "window_maximized") switch { "on" => true, "off" => false, _ => null });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (0, null); }   // (another program holds it: neither opening nor closing waits for that)
    }

    void KeepSize()
    {
        if (_project == null || _sizeToKeep <= 0) return;
        bool maximized = _stateToKeep == WindowState.Maximized, resized = Math.Abs(_sizeToKeep - _openedSize) > 1;
        // Only what the player changed: a size nobody chose goes on following the screen.
        if (!resized && maximized == _openedMaximized) return;
        string file = _project.ConfigFile("launcher.ini");
        try
        {
            if (resized) IniFile.Set(file, "opensmash", "window_width", Math.Round(_sizeToKeep).ToString(CultureInfo.InvariantCulture));
            IniFile.Set(file, "opensmash", "window_maximized", maximized ? "on" : "off");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }   // (then it opens as it did before)
    }
}
