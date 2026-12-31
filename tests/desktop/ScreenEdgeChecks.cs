using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;

// Unusual screens: small ones with much scaling, a second one of another scaling, one that goes away while the launcher is open, and a
// remembered size that makes no sense. Run() needs no screen. Real() (--screen-edges real [pictures folder] [one name]) opens the launcher
// on made-up screens: it needs Xvfb, openbox, xrandr, xdotool and ImageMagick, and starts a program of its own for each case.
static class ScreenEdgeChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static int failures;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }

    static string Install(string root, string launcherIni)
    {
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(root, "config", "version.ini"), "1");
        var project = new Project(root, Project.CurrentPlatform); Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        File.WriteAllText(project.ConfigFile("launcher.ini"), launcherIni); return root;
    }

    // (name, screens as "width x height + x + y @ scaling" with the main one first, launcher.ini, how it opens)
    static readonly (string Name, string[] Screens, string Ini)[] cases =
    [
        ("usual", ["1920x1080+0+0@1"], ""),
        ("laptop-150", ["1366x768+0+0@1.5"], ""),
        ("laptop-200", ["1366x768+0+0@2"], ""),
        ("laptop-200-window", ["1366x768+0+0@2"], "window_width = 640\nwindow_maximized = off\n"),
        ("deck", ["1280x800+0+0@1"], ""),
        ("gamescope", ["1280x800+0+0@1"], ""),   // (a Steam Deck's Gaming Mode: no desktop that makes a window larger. X alone stands in for it)
        ("gamescope-small-window", ["1280x800+0+0@1"], "window_width = 900\nwindow_maximized = off\n"),
        ("deck-200-window", ["1280x800+0+0@2.5"], "window_maximized = off\n"),
        ("hd-300", ["1920x1080+0+0@3.5"], "window_maximized = off\n"),
        ("4k-300", ["3840x2160+0+0@3"], ""),
        ("portrait", ["1080x1920+0+0@1"], ""),
        ("ultrawide", ["5120x1440+0+0@1"], "window_maximized = on\n"),
        ("tiny-width", ["1920x1080+0+0@1"], "window_width = 3\n"),
        ("huge-width", ["1920x1080+0+0@1"], "window_width = 1e300\n"),
        ("no-number", ["1920x1080+0+0@1"], "window_width = NaN\nwindow_maximized = perhaps\n"),
        ("second-left", ["1920x1080+1366+0@1", "1366x768+0+0@2"], ""),
        ("main-scaled", ["2560x1440+1920+0@2", "1920x1080+0+0@1"], ""),
        ("second-gone", ["1920x1080+0+0@1", "1920x1080+1920+0@1"], ""),
        ("second-gone-maximized", ["1920x1080+0+0@1", "1920x1080+1920+0@1"], ""),
        ("shrinks", ["1920x1080+0+0@1"], ""),
        ("second-gone-in-game", ["1920x1080+0+0@1", "1920x1080+1920+0@1"], ""),
    ];

    public static void Run(string temporary)
    {
        var main = (new PixelRect(0, 0, 1920, 1040), 1.0); var left = (new PixelRect(-1920, 0, 1920, 1080), 1.0); var above = (new PixelRect(0, -1080, 1920, 1080), 1.5);
        foreach (var (window, there, why) in new[]
        {
            (new PixelRect(240, 100, 1440, 810), true, "in the middle"), (new PixelRect(1400, 600, 1440, 810), true, "pushed over a corner by the player"),
            (new PixelRect(-1700, 100, 1440, 810), true, "on a screen left of the main one"), (new PixelRect(300, -900, 1440, 810), true, "on a screen above it"),
            (new PixelRect(1850, 100, 1440, 810), false, "a strip of 70 pixels left"), (new PixelRect(100, 1035, 1440, 810), false, "under the taskbar"),
            (new PixelRect(-32000, -32000, 1440, 810), false, "where Windows keeps a minimized window"), (new PixelRect(-757, -1500, 1280, 720), false, "its header above every screen"),
        }) Check(MainWindow.InReach(window, [main, left, above]) == there, $"screens: a window {why} {(there ? "stays" : "is brought back")}");
        Check(GameMode.Says(n => n == "GAMESCOPE_WAYLAND_DISPLAY" ? "gamescope-0" : null) && GameMode.Says(n => n == "XDG_CURRENT_DESKTOP" ? "gamescope" : null) && !GameMode.Says(n => n switch { "SteamGamepadUI" => "1", "XDG_CURRENT_DESKTOP" => "KDE", _ => "" }), "screens: Gaming Mode is known, and Big Picture on a desktop is not taken for it");
        Check(!MainWindow.InReach(new PixelRect(-1700, 100, 1440, 810), [main]), "screens: the left one gone, it is brought back");
        Check(MainWindow.Inside(new PixelRect(-1700, 100, 1440, 810), main.Item1) == new PixelRect(0, 100, 1440, 810), "screens: to the nearest edge");
        Check(MainWindow.Inside(new PixelRect(500, 900, 2400, 1350), main.Item1).Position == new PixelPoint(0, 0), "screens: one too large keeps its header in sight");
        foreach (string width in new[] { "1e300", "99999999999", "-5", "NaN", "Infinity", "wide", "" })
        {
            string root = Install(Path.Combine(temporary, "screen-edges"), $"[opensmash]\nwindow_width = {width}\nwindow_maximized = off\n");
            string? error = null; MainWindow? window = null;
            try { window = new MainWindow([], root, enableBackgroundActions: false); window.Show(); Dispatcher.UIThread.RunJobs(); } catch (Exception e) { error = e.Message; }
            var area = window!.Screens.Primary!.WorkingArea;
            Check(error == null && window.Width >= 640 && window.Width <= area.Width && window.Height <= area.Height, $"screens: a remembered width of \"{width}\" opens a usable window: {error ?? window.Width + " x " + window.Height}");
            window.Close();
        }
        Small(temporary);
        // the game's own window, from a file written by hand
        string game = Install(Path.Combine(temporary, "screen-edges"), ""), display = new Project(game, Project.CurrentPlatform).ConfigFile("display.ini");
        (string Window, string Pacing, string Size, int Sizes) Shown(params string[] lines)
        {
            MainWindow? w = null; int sizes = 0;
            foreach (string line in lines)
            {
                File.WriteAllText(display, line); if (w == null) { w = new MainWindow([], game, enableBackgroundActions: false); w.Surface.GetType().GetMethod("ReadSettings", Any)!.Invoke(w.Surface, null); } else w.Surface.GetType().GetMethod("ReadSettings", Any)!.Invoke(w.Surface, null);
                var row = ((Array)w.Surface.GetType().GetField("_settings", Any)!.GetValue(w.Surface)!).Cast<object>().Single(x => (string)x.GetType().GetField("Key")!.GetValue(x)! == "window_size"); sizes = ((string[])row.GetType().GetField("Values")!.GetValue(row)!).Length;
            }
            var s = w!.Surface; var all = (s.GetSetting("window"), s.GetSetting("pacing"), s.GetSetting("window_size"), sizes); w.Close(); return all;
        }
        void Game(string what, (string, string, string, int) now, (string, string, string, int) wanted) => Check(now == wanted, $"game window: {what}: {now}");
        Game("large letters are read as the game reads them", Shown("window = Fullscreen\npacing = VRR\nwidth = 1600\nheight = 900\n"), ("fullscreen", "vrr", "1600x900", 5));
        Game("what the game does not know is its default", Shown("window = maximized\npacing = 144\n"), ("windowed", "clock", "1280x720", 5));
        Game("a size without sense is the smallest the game makes", Shown("width = wide\nheight = -3\n"), ("windowed", "clock", "320x180", 6));
        Game("sizes of the in-game menu at 21:9 do not gather in the list", Shown("width = 1720\nheight = 720\n", "width = 2150\nheight = 900\n", "width = 2580\nheight = 1080\n"), ("windowed", "clock", "2580x1080", 6));
        if (failures > 0) throw new Exception($"{failures} of the checks of unusual screens failed");
    }

    // A window far smaller than the smallest the launcher asks for (a desktop, or a tool for windows, that makes it so): Play is drawn all the same.
    static void Small(string temporary)
    {
        var window = new MainWindow([], Install(Path.Combine(temporary, "screen-edges"), ""), enableBackgroundActions: false) { MinWidth = 1, MinHeight = 1 }; window.Show();
        var s = window.Surface; s.FrozenTime = 50; var wrong = new List<string>(); int drawn = 0;
        foreach (string menu in new[] { "", "vanilla", "mods" })
            foreach (var (w, h) in new[] { (640, 360), (400, 225), (240, 135), (136, 39), (120, 68), (64, 36), (640, 20), (30, 360), (8, 8), (1, 1) })
                try
                {
                    window.MinWidth = window.MinHeight = 1; window.Width = w; window.Height = h; s.Navigate("play"); if (menu != "") s.OpenPlayMenu(menu);
                    for (int i = 0; i < 2; i++) { s.FrozenTime += 5; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
                    drawn++;
                }
                catch (Exception e) { wrong.Add($"{(menu == "" ? "Play" : menu)} at {w} x {h}: {e.Message}"); }
        Check(wrong.Count == 0 && drawn == 30, $"screens: Play in a very small window is drawn ({drawn} of 30): {string.Join("; ", wrong.Take(3))}");
        window.Close();
    }

    static Process Start(string program, string display, IEnumerable<string> args, params (string, string)[] environment)
    {
        var info = new ProcessStartInfo(program, args) { RedirectStandardError = program != "dotnet", RedirectStandardOutput = program == "xrandr" };
        info.Environment["DISPLAY"] = display; foreach (var (name, value) in environment) info.Environment[name] = value;
        var p = Process.Start(info)!; if (program != "dotnet") p.BeginErrorReadLine(); return p;
    }
    static void Tool(string program, params string[] args) { using var p = Process.Start(program, args); p.WaitForExit(15000); }
    // (a screen as xrandr takes it; the scaling is Avalonia's, by the screen's name)
    static string Monitor(string screen) { var p = screen.Split('@')[0].Split('x', '+'); return $"{p[0]}/{p[0]}x{p[1]}/{p[1]}+{p[2]}+{p[3]}"; }

    public static void Real(string[] args)
    {
        int at = Array.IndexOf(args, "real"); string pictures = args.ElementAtOrDefault(at + 1) ?? Path.GetTempPath(); string? only = args.ElementAtOrDefault(at + 2);
        Directory.CreateDirectory(pictures); int number = 90, bad = 0;
        foreach (var (name, screens, _) in cases)
        {
            if (only != null && !name.StartsWith(only)) continue;
            while (File.Exists($"/tmp/.X{++number}-lock") || File.Exists($"/tmp/.X11-unix/X{number}")) { }
            string display = ":" + number; int w = 0, h = 0;
            foreach (string s in screens) { var p = s.Split('@')[0].Split('x', '+').Select(int.Parse).ToArray(); w = Math.Max(w, p[0] + p[2]); h = Math.Max(h, p[1] + p[3]); }
            Console.WriteLine($"-- {name}: {string.Join(", ", screens)}");
            using var x = Start("Xvfb", display, [display, "-screen", "0", $"{w}x{h}x24", "-noreset"]);   // (without it the screens are forgotten when the program that made them ends)
            for (int i = 0; i < 50 && !File.Exists("/tmp/.X11-unix/X" + display[1..]); i++) Thread.Sleep(100);
            Thread.Sleep(300);
            for (int i = 0; i < screens.Length; i++) { using var set = Start("xrandr", display, ["--setmonitor", (i == 0 ? "*" : "") + "S" + i, Monitor(screens[i]), i == 0 ? "screen" : "none"]); set.WaitForExit(); }
            bool gaming = name.StartsWith("gamescope"); using var desktop = gaming ? null : Start("openbox", display, []); Thread.Sleep(500);
            using var it = Start("dotnet", display, [typeof(ScreenEdgeChecks).Assembly.Location, "--screen-edges", "one", name, pictures],
                ("AVALONIA_SCREEN_SCALE_FACTORS", string.Join(";", screens.Select((s, i) => $"S{i}={s.Split('@')[1]}"))), ("GAMESCOPE_WAYLAND_DISPLAY", gaming ? Environment.GetEnvironmentVariable("OPENSMASH_TEST_GAMESCOPE") ?? "gamescope-0" : ""));
            if (!it.WaitForExit(60000)) { it.Kill(); Console.WriteLine("FAIL " + name + ": no end"); bad++; } else if (it.ExitCode != 0) bad++;
            desktop?.Kill(); x.Kill(); x.WaitForExit();
        }
        Console.WriteLine(bad == 0 ? "every screen passed" : $"{bad} cases failed"); Environment.ExitCode = bad == 0 ? 0 : 1;
    }

    public static void One(string name, string pictures)
    {
        var (_, screens, ini) = cases.Single(c => c.Name == name);
        string root = Install(Directory.CreateTempSubdirectory("opensmash-screens-").FullName, "[opensmash]\n" + ini);
        using var life = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        OpenSmash.Program.Builder().SetupWithLifetime(life);
        try
        {
            var window = new MainWindow([], root, enableBackgroundActions: false); life.MainWindow = window;
            Dispatcher.UIThread.UnhandledException += (_, e) => { Check(false, name + " unhandled: " + e.Exception); e.Handled = true; };
            bool begun = false; window.Opened += async (_, _) =>
            {
                if (begun) return; begun = true;
                try { await Go(window, name, screens, pictures); } catch (Exception e) { Check(false, name + ": " + e); } finally { life.TryShutdown(); }
            };
            life.Start([]);
            string kept = File.ReadAllText(new Project(root, Project.CurrentPlatform).ConfigFile("launcher.ini"));
            string? before = IniFileValue(ini), after = IniFileValue(kept); Check(before == after, $"{name}: a size the player did not choose is not kept ({before ?? "none"}; now {after ?? "none"})");
        }
        catch (Exception e) { Check(false, name + ": it does not open: " + e); }
        finally { Directory.Delete(root, true); }
        Environment.ExitCode = failures == 0 ? 0 : 1;
    }

    static string? IniFileValue(string text) => text.Split('\n').FirstOrDefault(l => l.StartsWith("window_width"))?.Split('=')[1].Trim();

    static async Task Go(MainWindow window, string name, string[] screens, string pictures)
    {
        int taken = 0;
        void Picture() => Tool("import", "-window", "root", "-quality", "80", Path.Combine(pictures, $"{name}-{++taken}.jpg"));
        string Place() => $"{window.Position} {window.ClientSize} x{window.RenderScaling}/{window.DesktopScaling} {window.WindowState}, at least {window.MinWidth} x {window.MinHeight}; screens {string.Join(" ", window.Screens.All.Select(s => $"{s.WorkingArea}x{s.Scaling}{(s.IsPrimary ? "*" : "")}"))}";
        bool Whole() { var at = new PixelRect(window.Position, PixelSize.FromSize(window.ClientSize, window.RenderScaling)); return window.Screens.All.Any(s => new PixelRect(s.Bounds.X - 2, s.Bounds.Y - 2, s.Bounds.Width + 4, s.Bounds.Height + 4) is var b && b.Contains(at.Position) && at.Right <= b.Right && at.Bottom <= b.Bottom); }
        bool Shape() => Math.Abs(window.ClientSize.Width * 9 / 16 - window.ClientSize.Height) < 2;
        void Say(bool ok, string what) => Check(ok, $"{name}: {what} ({Place()})");
        // (the programs are told of the last change of this kind; Avalonia learns of it a moment later)
        async Task Told(int width) { Tool("xrandr", "--output", "screen", "--primary"); Tool("xrandr", "--output", "screen", "--noprimary"); for (int i = 0; i < 60 && (window.Screens.All.Count != 1 || window.Screens.All[0].Bounds.Width != width); i++) await Task.Delay(100); await Task.Delay(1500); }
        await Task.Delay(name is "ultrawide" or "gamescope" ? 9000 : 2500); Picture();   // (the way in takes long without a graphics card)
        if (name.StartsWith("gamescope"))
        {
            Say(window.Position == default && window.ClientSize == new Size(1280, 800), "fills the screen by itself");
            Check(window.Surface.FoldersHere, name + ": folders and files are chosen in the launcher's own list, not in a second window"); return;
        }
        Say(Whole(), "opens whole on a screen");
        if (screens.Length > 1)
        {
            var main = window.MainScreen()!; var size = PixelSize.FromSize(window.ClientSize, window.DesktopScaling); double wide = Math.Min(main.WorkingArea.Height * .88, 810 * main.Scaling) * 16 / 9;
            Say(size.Width >= wide - 3 && main.Bounds.Contains(window.Position), "on the main screen, as large as it should be there");
        }
        Say(window.WindowState != WindowState.Normal || Shape(), "in its own shape");
        if (window.WindowState == WindowState.Maximized)
        {
            window.WindowState = WindowState.Normal; await Task.Delay(1200); Picture();
            Say(Whole() && Shape(), "taken out of maximized, it is whole on the screen in its shape");
        }
        if (name.StartsWith("second-gone"))
        {
            window.Position = new PixelPoint(2100, 120); await Task.Delay(600);
            if (name.EndsWith("maximized")) { window.WindowState = WindowState.Maximized; await Task.Delay(1000); }
            Say(window.Position.X >= 1900, "stands on the second screen");
            if (name.EndsWith("game")) { typeof(MainWindow).GetMethod("HideWindow", Any)!.Invoke(window, null); await Task.Delay(500); }
            Tool("xrandr", "--delmonitor", "S1"); await Told(1920);
            if (name.EndsWith("game")) { typeof(MainWindow).GetMethod("ShowAfterGame", Any)!.Invoke(window, null); await Task.Delay(1200); }
            Picture(); Say(window.Screens.All.Count == 1 && Whole(), "the second screen gone, it is whole on the other");
            if (window.WindowState == WindowState.Maximized) { window.WindowState = WindowState.Normal; await Task.Delay(1200); Say(Whole() && Shape(), "and out of maximized too"); }
        }
        if (name == "shrinks")
        {
            Tool("xrandr", "--delmonitor", "S0"); Tool("xrandr", "--setmonitor", "*S9", "1024/1024x768/768+0+0", "screen"); await Told(1024); Picture();
            Say(Whole() && Shape() && window.ClientSize.Width < 1024, "the screen smaller, it is still whole on it");
            Tool("xrandr", "--delmonitor", "S9"); Tool("xrandr", "--setmonitor", "*S0", Monitor(screens[0]), "screen"); await Told(1920); Picture();
            Say(window.ClientSize.Width == 1440 && window.Position == new PixelPoint(240, 135), "the screen as before (a monitor that slept), and so is the window");
        }
    }
}
