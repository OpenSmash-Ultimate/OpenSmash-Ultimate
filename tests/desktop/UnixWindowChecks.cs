using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Visuals;

// --real-window on macOS and Linux: the launcher in a real window on a real desktop, with the system's own keys, mouse and pictures
// (macOS: System Events and screencapture; Linux: xdotool and ImageMagick's import, on X11 or a Wayland desktop's XWayland). About a
// minute; the computer should not be used meanwhile. Every check runs, and what failed is listed at the end.
// (a Wayland desktop shows import nothing: OPENSMASH_TEST_CAMERA names a program that writes a picture of the screen to the file it is given)
// OPENSMASH_TEST_SCREENSHOT=<folder>/x.png keeps pictures of the screen, OPENSMASH_TEST_LOG_PICTURES=1 writes them to the log.
static class UnixWindowChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    [StructLayout(LayoutKind.Sequential)] record struct Spot(double X, double Y);
    const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    [DllImport(Graphics)] static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint type, Spot at, uint button);
    [DllImport(Graphics)] static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint units, uint wheels, int by, int by2, int by3);
    [DllImport(Graphics)] static extern void CGEventPost(uint tap, IntPtr what);

    static readonly bool Mac = OperatingSystem.IsMacOS();
    // (OPENSMASH_TEST_MOUSE=0: without the mouse, where the desktop has none; XWayland ends when it is asked to move one there)
    static readonly bool Mouse = Environment.GetEnvironmentVariable("OPENSMASH_TEST_MOUSE") != "0";
    static readonly List<string> failed = [];
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failed.Add(what); }
    static string? pictures; static int pictured;

    static async Task<string> Tool(string program, params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var said = p.StandardOutput.ReadToEndAsync(); var wrong = p.StandardError.ReadToEndAsync();
        if (await Task.WhenAny(p.WaitForExitAsync(), Task.Delay(15000)) is { } && !p.HasExited) { p.Kill(); Console.WriteLine($"   {program} {string.Join(' ', args)}: no end"); return ""; }
        if (p.ExitCode != 0) Console.WriteLine($"   {program} {string.Join(' ', args)}: {p.ExitCode} {(await wrong).Trim()}");
        return (await said).Trim();
    }
    static async Task Picture(string name)
    {
        if (pictures == null) return; Directory.CreateDirectory(pictures); string file = Path.Combine(pictures, $"real-{++pictured:00}-{name}.jpg");
        if (Mac) await Tool("/usr/sbin/screencapture", "-x", "-t", "jpg", file); else if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_CAMERA") is { Length: > 0 } camera) await Tool(camera, file); else await Tool("import", "-window", "root", "-quality", "88", file);
        if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_LOG_PICTURES") == "1" && File.Exists(file)) Console.WriteLine($"PICTURE real-{pictured:00}-{name} {Convert.ToBase64String(File.ReadAllBytes(file))}");
    }

    // (macOS: a key's own number, with "command" and such)
    static async Task Key(string x11, int mac, string held = "")
    {
        if (Mac) await Tool("/usr/bin/osascript", "-e", $"tell application \"System Events\" to key code {mac}" + (held == "" ? "" : $" using {held} down"));
        else await Tool("xdotool", "key", x11);
        await Task.Delay(250);
    }
    static void MacMouse(uint type, Spot at) => CGEventPost(0, CGEventCreateMouseEvent(IntPtr.Zero, type, at, 0));
    static async Task Drag(double x, double y, double toX, double toY)
    {
        if (Mac)
        {
            MacMouse(5, new(x, y)); await Task.Delay(100); MacMouse(1, new(x, y)); await Task.Delay(60);
            for (int i = 1; i <= 12; i++) { MacMouse(6, new(x + (toX - x) * i / 12, y + (toY - y) * i / 12)); await Task.Delay(20); }
            MacMouse(2, new(toX, toY));
        }
        else
        {
            await Tool("xdotool", "mousemove", $"{x:0}", $"{y:0}", "sleep", "0.1", "mousedown", "1");
            for (int i = 1; i <= 12; i++) await Tool("xdotool", "mousemove", $"{x + (toX - x) * i / 12:0}", $"{y + (toY - y) * i / 12:0}");
            await Tool("xdotool", "mouseup", "1");
        }
        await Task.Delay(400);
    }

    public static void Run()
    {
        if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is { } to) pictures = Path.GetDirectoryName(to);
        string root = Path.Combine(Path.GetTempPath(), "OpenSmash real ' & é " + Guid.NewGuid().ToString("N")[..8]);
        string In(string file) => Path.Combine(root, file);
        foreach (string d in new[] { "tools/linux", "tools/mac", "runtime", "build", "config", "dump/modules", "build-mac/OpenSmash.app/Contents/MacOS", "build-linux" }) Directory.CreateDirectory(In(d));
        File.WriteAllText(In("tools/os_mods.py"), StartChecks.Mods); File.WriteAllText(In("status.json"), Mods()); File.WriteAllText(In("data.arc"), ""); File.WriteAllText(In("dump/modules/romfs.cfg"), In("data.arc") + "\n0\n");
        File.WriteAllText(In("config/version.ini"), "1"); File.WriteAllText(In("config/no_controller_ok.txt"), "");
        File.WriteAllText(In("build-mac/OpenSmash.app/Contents/MacOS/ssbu"), "stand-in"); File.WriteAllText(In("build-linux/ssbu"), "stand-in");
        const string game = "cd \"$(dirname \"$0\")/../..\"\nsay() { echo \"$1\"; [ \"$(uname)\" = Darwin ] && echo \"$1\" >> build/play.log; }\n: > build/play.log\nsleep .3; say '[gfx] window ready (stand-in)'; sleep 2.5\n";
        File.WriteAllText(In("tools/mac/launch.sh"), game); File.WriteAllText(In("tools/linux/play.sh"), game);
        using var life = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        OpenSmash.Program.Builder().SetupWithLifetime(life);
        var window = new MainWindow([], root, enableBackgroundActions: false); life.MainWindow = window;
        Dispatcher.UIThread.UnhandledException += (_, e) => { Check(false, "unhandled: " + e.Exception); e.Handled = true; };
        bool begun = false; window.Opened += First; void First(object? sender, EventArgs e) { if (begun) return; begun = true; _ = Go(window, life, In); }
        try { life.Start([]); }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        if (failed.Count > 0) { Console.WriteLine($"{failed.Count} failed:\n  " + string.Join("\n  ", failed)); Environment.ExitCode = 1; }
        if (OperatingSystem.IsLinux() && ClassicSurface.WebViewUsed) AppDomain.CurrentDomain.ProcessExit += (_, _) => { Console.Out.Flush(); OpenSmash.Program.EndNow(Environment.ExitCode); };
    }
    static string Mods() => "{\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\",\"mods\":[" + string.Join(",", Enumerable.Range(1, 30).Select(i => $"{{\"name\":\"mod-{i}\",\"title\":\"Example mod {i}\",\"enabled\":{(i % 3 != 0 ? "true" : "false")},\"author\":\"Ann\"}}")) + "]}";

    static async Task Go(MainWindow window, IClassicDesktopStyleApplicationLifetime life, Func<string, string> In)
    {
        var s = window.Surface; s.ActionRequested += id => _ = Act(id);
        s.MarketplaceMessage += m => { if (m.Contains("\"ready\"")) s.MarketplaceLoaded(); };   // (MainWindow hears it only with its background work, which is off here)
        Task Act(string id) => (Task)typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [id])!;
        T Get<T>(string field) => (T)typeof(ClassicSurface).GetField(field, Any)!.GetValue(s)!;
        async Task<bool> Until(Func<bool> done, double seconds) { var c = Stopwatch.StartNew(); while (!done()) { if (c.Elapsed.TotalSeconds > seconds) return false; await Task.Delay(20); } return true; }
        async Task Part(string name, Func<Task> part)
        {
            var c = Stopwatch.StartNew(); Console.WriteLine("-- " + name);
            try { await part(); } catch (Exception e) { Check(false, name + ": " + e); }
            Console.WriteLine($"   ({c.Elapsed.TotalSeconds:0.0} s)");
        }
        // (macOS counts the screen in points, X11 in pixels)
        Spot At(double x, double y) { var p = window.PointToScreen(new Avalonia.Point(x, y)); return Mac ? new(p.X / window.DesktopScaling, p.Y / window.DesktopScaling) : new(p.X, p.Y); }
        string Place() => $"{window.Position}, {window.ClientSize}, {window.WindowState}";
        try
        {
            await Task.Delay(2500); var screen = window.MainScreen()!;
            Console.WriteLine($"window {Place()}, scale {window.RenderScaling}, screen {screen.Bounds}, working area {screen.WorkingArea}, drawn by {(WindowFrame.OnCard ? "the graphics card" : "the processor")}, {window.TryGetPlatformHandle()?.HandleDescriptor}");
            await Part("opening", async () =>
            {
                Console.WriteLine($"   painted {s.Painted} times"); await Picture("open"); await Task.Delay(1500); await Picture("open-later"); Console.WriteLine($"   painted {s.Painted} times, {Place()}"); var area = screen.WorkingArea; var size = PixelSize.FromSize(window.ClientSize, window.DesktopScaling);
                Check(window.IsActive, "open: in front"); Check(window.Position.X >= area.X && window.Position.Y >= area.Y && window.Position.X + size.Width <= area.Right && window.Position.Y + size.Height <= area.Bottom, "open: whole on the screen");
                if (MainWindow.Small(screen.Bounds.Size, screen.Scaling)) Check(window.WindowState == WindowState.Maximized, "open: a small screen is filled"); else Check(Math.Abs(window.Position.X - area.X - (area.Width - size.Width) / 2) < 3, "open: in the middle");
                s.Navigate("play"); s.Focus(); await Task.Delay(500); await Key("Return", 36); await Task.Delay(700); Check(Get<string>("_playOpen") != "", "keys: Enter opens a menu"); await Key("Escape", 53); await Task.Delay(500); Check(Get<string>("_playOpen") == "", "keys: Esc leaves it");
                await Key("space", 49); await Task.Delay(700); Check(Get<string>("_playOpen") != "", "keys: Space opens it too"); await Key("Escape", 53); await Task.Delay(500);
                {   // (the Space that opens a text box is not typed into it; the next one is)
                    s.Navigate("settings"); var rows = ((Array)typeof(ClassicSurface).GetField("_settings", Any)!.GetValue(s)!).Cast<object>().Select(r => (string)r.GetType().GetField("Key")!.GetValue(r)!).ToArray(); int row = Array.IndexOf(rows, "name");
                    var tabs = ((Array)typeof(ClassicSurface).GetField("_settingsTabs", Any)!.GetValue(s)!).Cast<object>().ToList(); s.Activate("tab:" + tabs.FindIndex(t => ((string[])t.GetType().GetField("SettingKeys")!.GetValue(t)!).Contains("name"))); await Task.Delay(700); s.Focus(); await Key("Right", 124);
                    var visible = ((Array)typeof(ClassicSurface).GetMethod("GetVisibleSettings", Any)!.Invoke(s, [])!).Cast<object>().ToList(); typeof(ClassicSurface).GetField("_sel", Any)!.SetValue(s, visible.FindIndex(r => (string)r.GetType().GetField("Key")!.GetValue(r)! == "name")); await Task.Delay(200);
                    var box = Get<TextBox>("_settingEdit"); await Key("space", 49); await Task.Delay(300); Check(box.IsFocused && box.Text == s.GetSetting("name"), $"keys: Space opens a text box, and is not typed into it (\"{box.Text}\")");
                    await Key("a", 0); await Key("space", 49); await Key("b", 11); Check(box.Text == "a b", $"keys: Space is typed there (\"{box.Text}\")"); await Key("Escape", 53); await Task.Delay(300);
                }
                s.SetMods(Mods()); if (!Mouse) return; s.Navigate("mods"); await Task.Delay(900); var at = At(window.ClientSize.Width * .3, window.ClientSize.Height * .6); if (Mac) MacMouse(5, at); else await Tool("xdotool", "mousemove", $"{at.X:0}", $"{at.Y:0}"); await Task.Delay(300);
                if (Mac)
                {   // (as two fingers on a trackpad: a few points at a time)
                    int was = Get<int>("_modScroll"); for (int i = 0; i < 40; i++) { CGEventPost(0, CGEventCreateScrollWheelEvent2(IntPtr.Zero, 0, 1, -3, 0, 0)); await Task.Delay(10); }
                    await Task.Delay(500); Check(Get<int>("_modScroll") - was is > 40, $"trackpad: a slow stroke moves the list ({was} to {Get<int>("_modScroll")})");
                }
                else { int was = Get<int>("_modScroll"); await Tool("xdotool", "click", "--repeat", "3", "5"); await Task.Delay(500); Check(Get<int>("_modScroll") > was, "wheel: moves the list"); }
                await Picture("scrolled");
            });
            await Part("window", async () =>
            {
                s.Navigate("play"); await Task.Delay(500); bool small = window.WindowState == WindowState.Maximized;
                if (small) { await Act("max"); await Task.Delay(1200); await Picture("first-normal"); Check(window.WindowState == WindowState.Normal && window.ClientSize.Width * window.DesktopScaling < screen.WorkingArea.Width, $"opened maximized: smaller than the screen after it ({Place()})"); }
                string before = Place();
                await Act("max"); await Task.Delay(1200); Console.WriteLine("   maximized: " + Place()); await Picture("maximized");
                var full = PixelSize.FromSize(window.ClientSize, window.DesktopScaling); Check(window.WindowState == WindowState.Maximized && Math.Abs(full.Width - screen.WorkingArea.Width) < 9 && Math.Abs(full.Height - screen.WorkingArea.Height) < 9, "max: fills the working area");
                await Act("max"); await Task.Delay(1200); Check(Place() == before, $"max: back as it was ({before}; now {Place()})");
                await Act("min"); await Task.Delay(1500); Check(window.WindowState == WindowState.Minimized, "min: minimized"); await Picture("minimized");
                window.WindowState = WindowState.Normal; window.Activate(); await Task.Delay(1200); Check(Place() == before && window.IsActive, $"min: back as it was ({before}; now {Place()})");
                if (!Mouse) return;
                var corner = At(window.ClientSize.Width - 2, window.ClientSize.Height - 2); var was = window.ClientSize; double far = Mac ? 1 : window.DesktopScaling; await Drag(corner.X, corner.Y, corner.X - 160 * far, corner.Y - 90 * far); await Task.Delay(500);
                Check(window.ClientSize.Width < was.Width - 100 && Math.Abs(window.ClientSize.Width * 9 / 16 - window.ClientSize.Height) < 2, $"corner: smaller, in the same shape ({was} to {window.ClientSize})"); await Picture("smaller");
                var head = At(window.ClientSize.Width * .24, 24); var from = window.Position; await Drag(head.X, head.Y, head.X + 60, head.Y + 30); Check(window.Position != from, $"header: moves the window ({from} to {window.Position})");
            });
            await Part("game", async () =>
            {
                foreach (bool large in new[] { false, true })
                {
                    if (large) { await Act("max"); await Task.Delay(1200); }
                    string name = large ? "maximized" : "game", before = Place(); s.SetLaunchMode("vanilla"); var play = Act("play");
                    Check(await Until(() => !window.IsVisible, 15), name + ": out of the way of the game"); await Task.Delay(400); await Picture(name + "-hidden");
                    Check(await Until(() => window.IsVisible, 15), name + ": back"); await play; await Task.Delay(1200); await Picture(name + "-back");
                    Check(!s.HasPrompt && Place() == before && window.IsActive, $"{name}: as it was, in front, without a word ({before}; now {Place()}, active {window.IsActive}, {s.HasPrompt})"); if (s.HasPrompt) s.Activate("modal:no");
                    if (large) { await Act("max"); await Task.Delay(1000); }
                    s.Navigate("play"); s.Focus(); await Key("Return", 36); await Task.Delay(700); Check(Get<string>("_playOpen") != "", name + ": the keys work after it"); await Key("Escape", 53); await Task.Delay(500);
                }
            });
            await Part("system", async () =>
            {
                Console.WriteLine($"   Downloads {MainWindow.DownloadsFolder()}"); Check(Directory.Exists(MainWindow.DownloadsFolder()) || !Mac, "folders: Downloads is found");
                s.Navigate("play"); s.OpenPlayMenu("vanilla/room/code"); await Task.Delay(900);
                if (window.Clipboard is { } board) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(board, "join me: 7ZZZZ-ZZZZZ"); s.Focus(); await Key("ctrl+v", 9, "command"); await Task.Delay(400);
                Check(s.RoomCode.Replace("-", "") == "7ZZZZZZZZZ", $"clipboard: pasted (\"{s.RoomCode}\")"); await Picture("code"); s.Navigate("play"); await Task.Delay(300);
                if (Mac)
                {
                    Console.WriteLine("   menu bar: " + await Tool("/usr/bin/osascript", "-e", $"tell application \"System Events\" to tell (first process whose unix id is {Environment.ProcessId}) to get name of every menu bar item of menu bar 1"));
                    string items = await Tool("/usr/bin/osascript", "-e", $"tell application \"System Events\" to tell (first process whose unix id is {Environment.ProcessId}) to get name of every menu item of every menu of every menu bar item of menu bar 1");
                    Console.WriteLine("   menus: " + items); Check(!items.Contains("Avalonia"), "menu bar: nothing in it is called Avalonia");
                    await Key("", 43, "command"); await Task.Delay(500); Check(s.CurrentView == "settings", "Command+, opens Settings");
                    await Key("", 46, "command"); await Task.Delay(1200); Check(window.WindowState == WindowState.Minimized, "Command+M minimizes"); window.WindowState = WindowState.Normal; window.Activate(); await Task.Delay(900);
                    await Key("", 4, "command"); await Task.Delay(900); Check(!window.IsActive, "Command+H hides"); await Picture("hidden"); window.Activate(); await Task.Delay(900); Check(window.IsActive, "and it comes back");
                }
            });
            await Part("pages", async () =>
            {
                foreach (string page in new[] { "mods", "presets", "setup_modding", "news", "profile", "settings", "remap", "setup" }) { s.Navigate(page); await Task.Delay(1000); await Picture("page-" + page); }
                foreach (string menu in new[] { "", "vanilla", "mods", "vanilla/room" }) { s.Navigate("play"); if (menu != "") s.OpenPlayMenu(menu); await Task.Delay(1000); await Picture("menu-" + menu.Replace('/', '-')); }
                s.Navigate("mods_browser"); s.EnsureMarketplace(); if (await Until(() => s.MarketplaceIsReady, 14)) await Task.Delay(3000); else if (Mac)
                {   // (what the page itself says, and whether it comes after all: a slow machine, or one that never starts)
                    Check(false, "Browse mods: its page is there");
                    if (Get<NativeWebView?>("_marketplace") is { } view)
                        try { Console.WriteLine($"   web view: handle {view.TryGetPlatformHandle() != null}, page {await view.InvokeScript("document.readyState + ' ' + location.href + ' ' + typeof invokeCSharpAction + ' ' + typeof window.__osm").WaitAsync(TimeSpan.FromSeconds(5))}"); }
                        catch (Exception error) { Console.WriteLine("   web view: " + error.Message); }
                    var late = Stopwatch.StartNew(); Console.WriteLine($"   ready later: {await Until(() => s.MarketplaceIsReady, 45)} after {late.Elapsed.TotalSeconds:0.0} s more; {Get<string>("_marketplaceError")}");
                } await Picture("browse"); s.Navigate("play"); await Task.Delay(500);
            });
            await Part("closing", async () =>
            {
                bool closed = false, ended = false; window.Closed += (_, _) => closed = true; life.Exit += (_, _) => ended = true;
                // (a question on the way out keeps it open: as while the game is built)
                s.GameRunning = true; await Key("alt+F4", 12, "command"); await Task.Delay(700); await Picture("close-refused"); Check(!closed && !ended && s.HasPrompt, "close: refused with a word while the game runs"); s.GameRunning = false; if (s.HasPrompt) s.Activate("modal:yes"); await Task.Delay(300);
                await Key("alt+F4", 13, "command"); await Task.Delay(900); Check(closed, Mac ? "Command+W closes it" : "Alt+F4 closes it");
            });
        }
        catch (Exception error) { Check(false, error.ToString()); }
        finally { life.TryShutdown(); }
    }
}
