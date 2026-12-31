using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// The window itself: it opens as large as it was closed, the mouse's back button goes back, and the wheel leaves the
// page under a question box alone.
static class WindowChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception("FAIL " + message); Console.WriteLine("PASS " + message); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "window-checks");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        var project = new Project(root, Project.CurrentPlatform); string ini = project.ConfigFile("launcher.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        static void Jobs() => Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        MainWindow Open() { var w = new MainWindow([], root, enableBackgroundActions: false); w.Show(); Jobs(); if (OperatingSystem.IsMacOS()) { using var over = new CancellationTokenSource(300); Avalonia.Threading.Dispatcher.UIThread.MainLoop(over.Token); Jobs(); } return w; }   // (maximized a moment later there, by a timer: they go off only in the loop)

        var window = Open(); double usual = window.Width; window.Close();
        Check(!File.Exists(ini) || !File.ReadAllText(ini).Contains("window_"), "window: a size nobody chose is not kept");
        window = Open(); window.Width = 960; window.Height = 540; Jobs(); window.Close();
        window = Open(); Check(usual != 960 && window.Width == 960 && window.Height == 540, $"window: it opens as large as it was closed: {window.Width} x {window.Height}");
        window.WindowState = WindowState.Maximized; Jobs(); window.Close();
        window = Open(); Check(window.WindowState == WindowState.Maximized && IniFile.Value(ini, "opensmash", "window_width") == "960", "window: closed maximized, it opens maximized and still knows its size: " + window.WindowState + " " + IniFile.Value(ini, "opensmash", "window_width"));
        window.WindowState = WindowState.Normal; (window.Width, window.Height) = (1440, 810); Jobs();   // (as Windows does: it comes out with the size it was made with)
        for (var end = DateTime.UtcNow.AddSeconds(5); window.Width != 960 && DateTime.UtcNow < end;) { using var over = new CancellationTokenSource(100); Avalonia.Threading.Dispatcher.UIThread.MainLoop(over.Token); }   // (timers go off only in the loop)
        Check(window.Width == 960 && window.Height == 540, $"window: taken out of maximized, it has the kept size: {window.Width} x {window.Height}"); Jobs(); window.Close();
        Check(IniFile.Value(ini, "opensmash", "window_maximized") == "off" && IniFile.Value(ini, "opensmash", "window_width") == "960", "window: taken out of maximized, it stays so, and its size is still kept");
        foreach (var (w, h, scale, small) in new[] { (1280, 800, 1.0, true), (1280, 800, 1.5, true), (1366, 768, 1, true), (1920, 1080, 1, false), (1920, 1080, 1.5, false), (1920, 1080, 1.75, true), (2560, 1600, 1.5, false), (3840, 2160, 2, false) })
            Check(MainWindow.Small(new PixelSize(w, h), scale) == small, $"window: {w} x {h} at {scale:P0} opens {(small ? "maximized" : "as a window")} at first");
        IniFile.Set(ini, "opensmash", "window_width", "99999");
        window = Open(); var area = window.Screens.Primary!.WorkingArea;
        Check(window.WindowState == WindowState.Normal && window.Width <= area.Width && window.Height <= area.Height, $"window: a size from a larger screen is fitted to this one: {window.Width} x {window.Height}");
        window.Width = 1280; window.Height = 720; Jobs();

        // Linux with scaling: the desktop maximizes the window, and it stays small in the corner (here the stand-in screen leaves it as small as it is)
        Check(!MainWindow.Fills(new(1580, 889), new(1920, 1011)) && MainWindow.Fills(new(1920, 1011), new(1920, 1011)) && MainWindow.Fills(new(1920, 980), new(1920, 1011)) && MainWindow.Fills(new(1850, 1011), new(1920, 1011)), "window: 1580 x 889 does not fill a screen of 1920 x 1011; without a title bar or a panel it does");
        var states = new List<WindowState>(); window.PropertyChanged += (_, e) => { if (e.Property == Window.WindowStateProperty) states.Add(window.WindowState); };
        void Loop(int ms) { using var over = new CancellationTokenSource(ms); Avalonia.Threading.Dispatcher.UIThread.MainLoop(over.Token); }
        void Look() { states.Clear(); typeof(MainWindow).GetMethod("FillWhenMaximized", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [1]); }
        if (OperatingSystem.IsLinux()) Loop(3500);   // (there the window looks by itself four times in the two seconds after it opens: one of those right after ours took it out of maximized once more)
        Look(); Loop(900); Check(states.Count == 0, "window: one that is not maximized is left alone");
        IniFile.Set(ini, "opensmash", "window_maximized", "");   // (nobody has chosen yet)
        window.WindowState = WindowState.Maximized; Jobs(); bool little = window.ClientSize.Width < area.Width * .9; Look();
        for (var end = DateTime.UtcNow.AddSeconds(10); states.Count < 2 && DateTime.UtcNow < end;) Loop(100);
        Check(little && states.SequenceEqual([WindowState.Normal, WindowState.Maximized]), $"window: maximized and still small, it is maximized once more ({little}: {string.Join(", ", states)})");
        IniFile.Set(ini, "opensmash", "window_maximized", "off"); typeof(MainWindow).GetField("_openedMaximized", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, false); Look(); Loop(1500);
        Check(states.SequenceEqual([WindowState.Normal]), $"window: closed as a window last time, it is one again ({string.Join(", ", states)})");
        window.WindowState = WindowState.Normal; window.Width = 1280; window.Height = 720; Loop(300);

        var s = window.Surface; s.FrozenTime = 50;
        void Frame() { s.FrozenTime += 5; s.InvalidateVisual(); Jobs(); using (window.CaptureRenderedFrame()) { } }
        void Back() { window.MouseDown(new Point(640, 400), MouseButton.XButton1); window.MouseUp(new Point(640, 400), MouseButton.XButton1); Frame(); }
        float Value(string field) => (float)typeof(ClassicSurface).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)!;
        float Scrolled() => Value("_settingsScroll");
        s.Navigate("settings"); Frame();
        s.Confirm("Question", "Text", () => { }); Frame(); Back();
        Check(!s.HasPrompt && s.CurrentView == "settings", "window: the mouse's back button closes the question first");
        Back(); Check(s.CurrentView == "play", "window: then it leaves the page: " + s.CurrentView);
        var rowsWere = ClassicSurface.RowsOf; ClassicSurface.RowsOf = DesktopPlatform.Windows;   // (the longest Graphics page, as in TouchChecks.cs: on macOS, without Renderer, Graphics card and Aspect ratio, no page is long enough to scroll)
        s.Navigate("settings"); for (int tab = 0; tab < 8; tab++) { s.Activate("tab:" + tab); Frame(); if (Value("_settingsMaxScroll") > 0) break; }
        window.MouseWheel(new Point(900, 400), new Vector(0, -2)); Frame(); float at = Scrolled();
        Check(at > 0, $"window: the wheel scrolls Settings: {at} of {Value("_settingsMaxScroll")}, {window.ClientSize}, {s.CurrentView}, question {s.HasPrompt}");
        s.SetMods("{\"mods\":[" + string.Join(",", Enumerable.Range(1, 60).Select(i => $"{{\"name\":\"m{i}\",\"title\":\"Mod {i}\",\"enabled\":true}}")) + "]}"); s.Navigate("mods"); Frame();
        int Mods() => (int)typeof(ClassicSurface).GetField("_modScroll", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)!;
        void Stroke(double by, int parts) { for (int i = 0; i < parts; i++) { s.FrozenTime += .01; window.MouseWheel(new Point(500, 500), new Vector(0, by)); } Jobs(); }
        Stroke(-.02, 100); Check(Mods() is >= 79 and <= 80, "window: a slow stroke on a trackpad moves the mods by as much as a wheel's two steps: " + Mods());
        Stroke(.02, 100); Check(Mods() is 0 or 1, "window: and back: " + Mods()); window.MouseWheel(new Point(500, 500), new Vector(0, -1)); Check(Mods() is 40 or 41, "window: a wheel's step is what it was: " + Mods());
        foreach (var (edge, dx, dy, w) in new[] { (WindowEdge.SouthEast, 160.0, 0.0, 1120), (WindowEdge.SouthEast, -160, -40, 889), (WindowEdge.West, -80, 500, 1040), (WindowEdge.North, 300, 90, 800), (WindowEdge.NorthWest, 900, 900, 640) })
            Check(MainWindow.Sized(new Size(960, 540), edge, dx, dy, 640) is var now && now.Width == w && Math.Abs(now.Width * 9 / 16 - now.Height) <= .5, $"window: {edge} dragged by {dx}, {dy}: {now}");
        s.Navigate("settings"); Frame();
        s.Confirm("Question", "Text", () => { }); Frame(); window.MouseWheel(new Point(900, 400), new Vector(0, -2)); Frame();
        Check(Scrolled() == at, "window: under a question the page stays where it is"); s.Activate("modal:no"); ClassicSurface.RowsOf = rowsWere;

        // Linux: Downloads by the name it has in the desktop's language
        string home = Path.Combine(root, "home é"); Directory.CreateDirectory(Path.Combine(home, "Téléchargements"));
        Check(MainWindow.NamedDownloads(home, home) == null, "folders: no list of names, none taken");
        File.WriteAllText(Path.Combine(home, "user-dirs.dirs"), "# x\nXDG_DESKTOP_DIR=\"$HOME/Bureau\"\nXDG_DOWNLOAD_DIR=\"$HOME/Téléchargements\"\n");
        Check(MainWindow.NamedDownloads(home, home) == home + "/Téléchargements", "folders: Downloads is found under its own name: " + MainWindow.NamedDownloads(home, home));

        // on a very wide screen the picture of an opened post ends above the count of the posts, as everywhere
        s.SetNews(Enumerable.Range(0, 3).Select(i => new Notice { Id = "w" + i, Title = "Post", Text = "Words." }).ToList());
        foreach (var (w, h) in new[] { (1280, 720), (3440, 1392), (5120, 1392), (960, 1032) })
        {
            (window.Width, window.Height) = (w, h); s.Navigate("news"); Frame(); s.Activate("news:0"); Frame(); Frame();
            var picture = ((bool Wide, float W, float H))typeof(ClassicSurface).GetMethod("NewsPostPicture", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, [w])!;
            var next = ((List<(string Id, System.Drawing.RectangleF R)>)typeof(ClassicSurface).GetField("_hits", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)!).Single(x => x.Id == "news:after").R;
            Check(!picture.Wide || (64 + 96 + 36) * h / 720f + picture.H <= next.Top + 1, $"window: a post's picture leaves the count of the posts free at {w} x {h}");
            s.Navigate("play");
        }
        window.Close();
    }
}
