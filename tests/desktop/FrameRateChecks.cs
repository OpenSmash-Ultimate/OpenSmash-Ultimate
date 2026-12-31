using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// --frame-rate [sounds] [large]: how many frames the menus reach in a real window on this PC (about 30 s; it has to stay in front).
// A measurement for a person to read, not a check: it has no
// limit to pass. "sounds": they are played as well, silently. "large": the window fills the screen. "rest": what the launcher
// takes while nobody touches it instead (processor, memory), with and without reading the controllers (about 70 s).
// "only=Vanilla": just the scenes with that in their name. "draw=cpu" or "draw=gpu": as OPENSMASH_RENDERER;
// "both": the two in turn, twice; "two": with two processors only (both with "both").
static class FrameRateChecks
{
    public static void Run(string[] args)
    {
        if (args.Contains("both")) { InTurn(args); return; }
        if (args.FirstOrDefault(a => a.StartsWith("draw=")) is { } draw) Environment.SetEnvironmentVariable("OPENSMASH_RENDERER", draw[5..]);
        ClassicSurface.Motion = Environment.GetEnvironmentVariable("OPENSMASH_MOTION") ?? "";
        var thread = new Thread(() => Measure(args.Contains("sounds"), args.Contains("large"), args.Contains("rest"), args.Where(a => a.StartsWith("only=")).Select(a => a[5..]).ToArray()));
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
    }

    // (each in a program of its own, for how the window is drawn is settled once; "two": with two processors only, as in a weak PC)
    static void InTurn(string[] args)
    {
        // ("screen=1920x1080": Windows' screen is set to that first, and stays so until the user signs out; for a machine in the cloud, whose screen is small)
        if (args.FirstOrDefault(a => a.StartsWith("screen="))?[7..].Split('x') is [var wide, var high] && OperatingSystem.IsWindows())
        {
            var mode = new byte[220]; BitConverter.GetBytes((short)220).CopyTo(mode, 68);   // (DEVMODEW: dmSize, dmFields, dmPelsWidth, dmPelsHeight)
            BitConverter.GetBytes(0x180000).CopyTo(mode, 72); BitConverter.GetBytes(int.Parse(wide)).CopyTo(mode, 172); BitConverter.GetBytes(int.Parse(high)).CopyTo(mode, 176);
            Console.WriteLine($"screen {wide} x {high}: {(ChangeDisplaySettingsW(mode, 0) == 0 ? "set" : "refused")}");
        }
        foreach (string draw in new[] { "cpu", "gpu", "cpu", "gpu" })
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true };
            foreach (string a in args.Where(a => a != "both").Append("draw=" + draw)) start.ArgumentList.Add(a);
            using var one = Process.Start(start)!;
            if (args.Contains("two") && !OperatingSystem.IsMacOS()) one.ProcessorAffinity = 3;
            Console.WriteLine($"---- {draw}: {(NoCard.OnWindows() ? "no usable graphics card" : "a graphics card, or not Windows")}"); Console.WriteLine(one.StandardOutput.ReadToEnd()); one.WaitForExit();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int ChangeDisplaySettingsW(byte[] mode, uint flags);

    static void Measure(bool sounds, bool large, bool rest, string[] only)
    {
        string root = Path.Combine(Path.GetTempPath(), "OpenSmash frame rate " + Guid.NewGuid().ToString("N"));
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(root, "display.ini"), "volume = 4\n");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        int heard = 0; MenuSounds.Heard = sounds ? null : _ => heard++;
        var app = OpenSmash.Program.Builder();
        if (Environment.GetEnvironmentVariable("OPENSMASH_RENDERER") == "gpu") app = app.With(new X11PlatformOptions { GlxRendererBlacklist = [] });   // (Mesa's software card stands for one, as in MemoryChecks.cs)
        app.SetupWithoutStarting();
        var window = new MainWindow([], root, enableBackgroundActions: false); var s = window.Surface; using var stop = new CancellationTokenSource();
        var clock = Stopwatch.StartNew(); var frames = new List<double>(); var busy = new List<double>(); int inactive = 0; bool counting = false; double last = 0; TimeSpan used = default;
        void Frame(TimeSpan _)
        {
            double at = clock.Elapsed.TotalMilliseconds;
            if (counting) { if (last > 0) frames.Add(at - last); if (!window.IsActive) inactive++; }
            last = at;
            // (after the frame was drawn on this thread: the window's own work for it)
            Dispatcher.UIThread.Post(() => { if (counting) busy.Add(clock.Elapsed.TotalMilliseconds - at); }, DispatcherPriority.Loaded);
            window.RequestAnimationFrame(Frame);
        }
        async Task Scene(string name, double seconds, Action<int>? every = null, int apart = 250)
        {
            if (only.Length > 0 && !only.Any(name.Contains)) return;
            frames.Clear(); busy.Clear(); inactive = 0; last = 0; counting = true; int painted = s.Painted; Process.GetCurrentProcess().Refresh(); used = Process.GetCurrentProcess().TotalProcessorTime; double began = clock.Elapsed.TotalSeconds, end = clock.Elapsed.TotalSeconds + seconds;
            for (int i = 0; clock.Elapsed.TotalSeconds < end; i++) { every?.Invoke(i); await Task.Delay(apart); }
            double part = (Process.GetCurrentProcess().TotalProcessorTime - used).TotalSeconds / (clock.Elapsed.TotalSeconds - began); painted = s.Painted - painted;
            counting = false; var f = frames.Order().ToArray(); var b = busy.Order().ToArray();
            if (f.Length < 2 || b.Length < 2) { Console.WriteLine($"{name,-28} no frames"); return; }
            Console.WriteLine($"{name,-28} {1000 / f.Average(),6:0.0} fps   between frames: middle {f[f.Length / 2],6:0.0} ms, slowest 5% {f[f.Length * 95 / 100],6:0.0} ms, longest {f[^1],6:0.0} ms   own work: middle {b[b.Length / 2],6:0.0} ms, slowest 5% {b[b.Length * 95 / 100],6:0.0} ms   {part * 100:0}% of a processor, painted {painted} times{(s.Plain ? ", plain" : "")}" + (inactive > 0 ? $"   ({inactive} frames not in front)" : ""));
        }
        void Press(Key key) => s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s });
        async Task AtRest(string name)
        {
            const double Seconds = 15; var me = Process.GetCurrentProcess();
            Dictionary<int, double> Threads() { me.Refresh(); var of = new Dictionary<int, double>(); foreach (ProcessThread t in me.Threads) try { of[t.Id] = t.TotalProcessorTime.TotalMilliseconds; } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } return of; }
            var before = Threads(); var used = me.TotalProcessorTime; long made = GC.GetTotalAllocatedBytes(); int painted = s.Painted; double from = clock.Elapsed.TotalMilliseconds;
            await Task.Delay(TimeSpan.FromSeconds(Seconds));
            double took = clock.Elapsed.TotalMilliseconds - from; var after = Threads();
            var most = after.Select(t => (t.Key, Ms: t.Value - before.GetValueOrDefault(t.Key))).OrderByDescending(t => t.Ms).Take(5).Where(t => t.Ms > 0);
            Console.WriteLine($"{name,-28} {(me.TotalProcessorTime - used).TotalMilliseconds / took * 100,6:0.00} % of one core, painted {s.Painted - painted} times in {took / 1000:0} s, {(GC.GetTotalAllocatedBytes() - made) / took:0.0} KB made a second, {me.PrivateMemorySize64 >> 20} MB private{(window.IsActive ? "" : ", not in front")}   threads: {string.Join(", ", most.Select(t => $"{t.Key} {t.Ms / took * 100:0.00}"))}");
        }
        async void Go()
        {
            try
            {
                if (large) window.WindowState = WindowState.Maximized;
                window.Activate(); await Task.Delay(2500);
                double k = window.RenderScaling;
                Console.WriteLine($"drawn with Skia {(WindowFrame.OnCard ? "on a card" : "by the processor")}, {Environment.ProcessorCount} processors, {window.ClientSize.Width * k:0} x {window.ClientSize.Height * k:0} pixels, scale {k}, screen {window.Screens.Primary?.Bounds}, sounds {(sounds ? "played silently" : "off")}");
                if (rest)
                {
                    await Task.Delay(15000); await AtRest("Play");
                    s.StopMenuPads(); await AtRest("Play, no controllers read"); s.StartMenuPads();
                    s.OpenPlayMenu("vanilla"); await Task.Delay(15000); await AtRest("Vanilla");
                    return;
                }
                await Scene("Play, at rest", 4);
                await Scene("Play, moving about", 4, i => Press(i % 4 < 2 ? Key.Right : Key.Left));
                foreach (string menu in s.HdrSupported ? new[] { "hdr", "vanilla" } : ["vanilla"])   // (the panel is chosen first: the moves above may have ended on another)
                {
                    typeof(ClassicSurface).GetField("_hover", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(s, "play:open:" + menu); s.InvalidateVisual(); await Task.Delay(100);
                    await Scene($"into {(menu == "hdr" ? "HDR" : "Vanilla")} and back", 8, i => Press(i % 2 == 0 ? Key.Enter : Key.Escape), 1300)   /* (the picture beside a menu begins to float .85 s after Enter) */; await Task.Delay(500);
                }
                await Scene("a game's start and back", 6, i => { s.StartingGame = i % 2 == 0; s.InvalidateVisual(); }, 1000); s.StartingGame = false; await Task.Delay(500);   // (only its screen: no game is started)
                s.OpenPlayMenu("vanilla"); await Task.Delay(900);
                await Scene("Vanilla, at rest", 3);
                await Scene("Vanilla, moving about", 4, i => Press(i % 4 < 2 ? Key.Down : Key.Up)); s.OpenPlayMenu("");
                await Scene("page to page", 5, i => Press(i % 8 < 4 ? Key.PageDown : Key.PageUp), 600);
                foreach (string page in new[] { "mods", "settings" }) { s.Navigate(page); await Task.Delay(900); await Scene(page + ", at rest", 3); }
                // (the pages about mods, with as many mods as a keen player has, each with a picture of its own)
                string picture = Path.Combine(root, "picture.png");
                using (var made = new SkiaSharp.SKBitmap(1280, 720)) { made.Erase(new SkiaSharp.SKColor(40, 90, 160)); using var to = File.Create(picture); made.Encode(to, SkiaSharp.SKEncodedImageFormat.Png, 90); }
                s.SetMods(System.Text.Json.JsonSerializer.Serialize(new { mods = Enumerable.Range(1, 60).Select(i => new { name = "mod-" + i, title = "Example mod " + i, enabled = i % 3 != 0, author = "Ann", category = i % 2 == 0 ? "Skins" : "Stages", picture, about = "What this mod changes, in a sentence or two." }) }));
                s.Navigate("play"); await Task.Delay(900);
                await Scene("Mods: the menu, opened", 6, i => s.Navigate(i % 2 == 0 ? "mods_home" : "play"), 750);
                s.Navigate("mods_home"); await Task.Delay(900);
                await Scene("Mods: the menu, moving about", 4, i => Press(i % 4 < 2 ? Key.Right : Key.Left));
                await Scene("Mods: Your mods, opened", 6, i => s.Navigate(i % 2 == 0 ? "mods" : "mods_home"), 750);
                s.Navigate("mods"); await Task.Delay(900);
                await Scene("Mods: Your mods, down the list", 5, i => Press(i % 40 < 20 ? Key.Down : Key.Up), 120);
                s.Navigate("mods_home"); await Task.Delay(900);
                await Scene("Mods: Presets, opened", 6, i => s.Navigate(i % 2 == 0 ? "presets" : "mods_home"), 750);
                s.Navigate("mods_home"); await Task.Delay(900);
                // (a mod installs for minutes while the player waits on a page: what the launcher takes meanwhile, and whether it grows)
                foreach (string page in new[] { "play", "mods_home", "mods_downloads" })
                {
                    if (only.Length > 0 && !only.Any("Mods: while a mod installs".Contains)) break;
                    s.Navigate(page); s.OperationRunning = true; s.SetOperationLabel("Installing Dry Bowser"); await Task.Delay(3000);
                    var me = Process.GetCurrentProcess(); me.Refresh(); long was = me.PrivateMemorySize64, made = GC.GetTotalAllocatedBytes(); int held = CardPictures.Held, painted = s.Painted; var used = me.TotalProcessorTime; double from = clock.Elapsed.TotalSeconds;
                    for (int i = 0; i < 40; i++) { await Task.Delay(500); s.SetOperationProgress("Downloading Dry Bowser", i / 40f); }
                    me.Refresh(); double took = clock.Elapsed.TotalSeconds - from;
                    Console.WriteLine($"{"Mods: while a mod installs, " + page,-44} {took:0} s: {(me.TotalProcessorTime - used).TotalSeconds / took * 100:0}% of a processor, painted {(s.Painted - painted) / took:0} times a second, {(GC.GetTotalAllocatedBytes() - made) / took / 1024:0} KB made a second, private memory {(me.PrivateMemorySize64 - was) / 1048576.0:+0.0;-0.0} MB (now {me.PrivateMemorySize64 >> 20}), kept pictures {CardPictures.Held - held:+0;-0} (now {CardPictures.Held})");
                    s.OperationRunning = false; s.InvalidateVisual();
                }
                s.Navigate("mods_home"); await Task.Delay(900);
                // (Browse mods is a web page in a view of its own: from the press to the page being there, the first time and again)
                foreach (string time in new[] { "first", "again" })
                {
                    if (only.Length > 0 && !only.Any("Mods: Browse mods".Contains)) break;
                    frames.Clear(); busy.Clear(); last = 0; counting = true; double from = clock.Elapsed.TotalMilliseconds, ready = -1;
                    s.Navigate("mods_browser"); s.EnsureMarketplace();
                    while (clock.Elapsed.TotalMilliseconds - from < 15000 && ready < 0) { await Task.Delay(5); if (s.MarketplaceIsReady) ready = clock.Elapsed.TotalMilliseconds - from; }
                    await Task.Delay(500); counting = false;
                    Console.WriteLine($"{"Mods: Browse mods, " + time,-28} the page is there after {(ready < 0 ? "more than 15000" : $"{ready:0}")} ms; longest wait between frames {(frames.Count > 0 ? frames.Max() : 0):0} ms, the window's longest work at once {(busy.Count > 0 ? busy.Max() : 0):0} ms");
                    s.Navigate("mods_home"); await Task.Delay(1500);
                }
            }
            catch (Exception error) { Console.WriteLine(error); }
            finally { stop.Cancel(); }
        }
        try { window.Show(); if (!rest) window.RequestAnimationFrame(Frame); Go(); Dispatcher.UIThread.MainLoop(stop.Token); }
        finally { MenuSounds.Heard = _ => { }; window.Close(); try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
