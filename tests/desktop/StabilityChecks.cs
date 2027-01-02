using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// What once ended the launcher or held it, one check for each. StressChecks.cs found them, and looks for more.
static class StabilityChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool condition, string message) { if (!condition) throw new Exception("FAIL " + message); Console.WriteLine("PASS " + message); }

    static Project Install(string root)
    {
        foreach (string d in new[] { "tools", "runtime", "build", "config" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(root, "config", "version.ini"), "1");
        var project = new Project(root, Project.CurrentPlatform); Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        return project;
    }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "stability-checks");
        var project = Install(root);
        Presets(); Keyboard(Path.Combine(root, "keys.ini")); Silence();
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 960, Height = 540 }; var pads = new StressChecks.Pads(); window.Surface.PadSourceFactory = () => pads; window.Show();
        var s = window.Surface; s.FrozenTime = 50; s.HdrSupported = s.ArenaSupported = true;
        void Frame() { s.FrozenTime += .6; s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } }
        try
        {
            // a screen turned upright, and one narrower still: every page is drawn
            s.SetNews([new Notice { Id = "a", Title = "Post", Text = "Text", Button = "Open the page", Url = "https://ssbuarena.com/" }, new Notice { Id = "b", Title = "Post", Text = "Text" }]);
            foreach (var (w, h) in new[] { (1080, 1920), (640, 1440), (400, 1500), (640, 360), (3000, 400) })
            {
                (window.Width, window.Height) = (w, h);
                foreach (string page in new[] { "play", "mods_home", "mods", "news", "settings", "remap", "profile", "presets", "mods_downloads", "progress", "rooms", "setup_modding", "setup" }) { s.Navigate(page); Frame(); Frame(); if (page == "news") { s.Activate("news:0"); Frame(); Frame(); } }
                Check(true, $"every page is drawn at {w}x{h}");
            }
            (window.Width, window.Height) = (960, 540);

            // Controls, narrower than its columns have room for: the arrows from every button, with each kind of controller
            var parts = typeof(ClassicSurface).GetMethod("PadItems", Any)!; int presses = 0;
            void Focus(string id) { foreach (var (field, value) in new (string, object)[] { ("_remapFocus", id), ("_keys", true), ("_sideColumn", false), ("_hover", "") }) typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value); }
            foreach (var (w, h) in new[] { (960, 540), (640, 360), (400, 1500), (200, 200), (1, 1) })
                foreach (var kind in StressChecks.Pads.Kinds)
                {
                    pads.List = [kind]; (window.Width, window.Height) = (w, h); s.Navigate("play"); Frame(); s.Navigate("remap"); s.PollMenuPads(); typeof(ClassicSurface).GetMethod("PollPads", Any)!.Invoke(s, null); Frame(); Frame();
                    var items = (List<(string Id, System.Drawing.RectangleF R)>)parts.Invoke(s, null)!;
                    foreach (var (id, _) in items) foreach (var key in new[] { Key.Up, Key.Down, Key.Left, Key.Right }) { Focus(id); s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); presses++; if (!s.OnPadPage) { s.Navigate("remap"); Frame(); } }
                }
            Check(presses > 500, $"the arrows go on from every button of Controls at any size ({presses} presses)");
            pads.List = []; (window.Width, window.Height) = (960, 540);

            // a post without a space, as in Japanese
            var clock = Stopwatch.StartNew(); s.Navigate("news"); s.SetNews([new Notice { Id = "c", Title = "Post", Text = new string('漢', Notices.MaxText) }]); Frame(); s.Activate("news:0"); Frame(); Frame();
            Check(clock.Elapsed.TotalSeconds < 5, $"a long post without spaces is laid out at once ({clock.ElapsedMilliseconds} ms)");

            // a build's tool that writes something else than it should
            s.Navigate("setup"); s.BeginInstall();
            foreach (string line in new[] { "##ssbu []", "##ssbu 5", "##ssbu null", "##ssbu {\"ev\":\"plan\",\"steps\":[null,3,[],{\"id\":\"a\"}]}", "##ssbu {\"ev\":\"progress\",\"id\":\"a\",\"done\":\"x\",\"total\":0}" }) { s.ReceiveInstallLine(line); Frame(); }
            s.EndInstall(1); Check(true, "odd lines from a build are passed over"); s.SetProject(project);

            // a list whose choices have become fewer since one was pointed at
            s.Navigate("settings"); Frame(); s.ChangeSetting("window", "windowed"); void Set(string field, object value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
            void Choose(int at) { Set("_settingsTab", 0); Set("_sideColumn", false); Set("_openDropdownKey", "window"); Set("_dropdownHoverIndex", at); s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = s }); }
            Choose(1); string chosen = s.GetSetting("window"); Choose(99);
            Check(chosen != "windowed" && s.GetSetting("window") == chosen, "a choice that a list no longer has chooses nothing");

            // files that another program holds, or that a folder stands in the place of: the launcher opens, every page does, and what is asked goes away
            string[] files = ["config/display.ini", "config/controllers.ini", "config/launcher.ini", "config/online_server.txt", "config/online_name.txt", "config/online_direct.txt", "config/online_rooms_relay.txt", "config/online_delay.txt", "config/online_max_ping.txt", "config/server_region.txt", "config/crash_reports.txt", "config/yuzu_client.json",
                "config/launch_presets.json", "config/news_read.txt", "config/notices_seen.txt", "config/save_disk.txt", "version.txt", "build/launch_mode.txt", "build/menu_sounds.txt", "build/work/launcher_mods.json", "dump/build_folders.txt"];
            void Open()
            {
                var other = new MainWindow([], root, enableBackgroundActions: false) { Width = 960, Height = 540 }; other.Show(); var t = other.Surface; t.FrozenTime = 50;
                try
                {
                    void Settle() { Dispatcher.UIThread.RunJobs(); t.Activate("modal:yes"); if (t.HasPrompt) throw new Exception("a question stays open on " + t.CurrentView); }
                    Settle();
                    foreach (string page in new[] { "play", "mods_home", "mods", "news", "settings", "remap", "profile", "presets", "rooms", "setup" }) { t.Navigate(page); t.FrozenTime += .6; t.InvalidateVisual(); using (other.CaptureRenderedFrame()) { } Settle(); }
                    t.Navigate("play"); _ = t.ShowUpdatePrompt(); t.Activate("update_prompt:dont"); t.Activate("update_prompt:later"); if (t.HasPrompt) throw new Exception("the update question stays");
                    t.Navigate("settings"); t.SetProject(new Project(root, Project.CurrentPlatform)); Settle();
                }
                finally { t.StopMenuPads(); other.Close(); }
            }
            foreach (string name in files)
            {
                string file = Path.Combine(root, name); Directory.CreateDirectory(Path.GetDirectoryName(file)!); if (!File.Exists(file)) File.WriteAllText(file, "");
                try { using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Open(); File.Delete(file); Directory.CreateDirectory(file); Open(); Directory.Delete(file); } catch (Exception e) { throw new Exception("FAIL with " + name + " held: " + e, e); }
            }
            string settings = Path.Combine(root, "config", "display.ini"); File.WriteAllText(settings, "volume=40\n"); s.Navigate("play"); s.Navigate("settings"); File.SetLastWriteTimeUtc(settings, DateTime.UtcNow.AddMinutes(1));
            using (new FileStream(settings, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) s.ReloadSettingsIfChanged();
            Check(s.GetSetting("volume") == "40", "settings that can't be read again keep their values");
            Check(true, $"{files.Length} files held by another program, or a folder in their place: the launcher opens and so do its pages");

            // a mods tool that never ends: most of what is clicked meanwhile is passed over, so the launcher must come back by itself
            string tool = Path.Combine(root, "tools", "os_mods.py"); File.WriteAllText(tool, "import time\nprint('{', flush=True)\ntime.sleep(20)\n");
            var patience = MainWindow.ModStatusPatience; MainWindow.ModStatusPatience = TimeSpan.FromSeconds(1); s.Navigate("mods");
            try
            {
                var check = (Task)typeof(MainWindow).GetMethod("CheckExternalChanges", Any)!.Invoke(window, [false, true])!;
                foreach (var (press, page) in new[] { ("act:browse", "mods_browser"), ("act:setup", "setup_modding") }) { s.Navigate("mods_home"); typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [press]); Check(!check.IsCompleted && s.CurrentView == page, $"{press} opens its page while the mods are looked at ({s.CurrentView})"); }
                var told = new List<string>(); s.MarketplaceTold = told.Add; s.Navigate("mods_browser");
                void Ask(string type) => typeof(MainWindow).GetMethod("MarketplaceMessage", Any)!.Invoke(window, [System.Text.Json.JsonSerializer.Serialize(new { type, modId = "77", fileId = "770", name = "Red Suit" }), false, false]);
                Ask("install"); Check(!check.IsCompleted && s.ModQueue.Count == 1 && told.Any(l => l.Contains("waiting")) && !told.Any(l => l.Contains("error")), "a mod asked for while the mods are looked at waits for its turn, and is not refused");
                s.ModQueue.Clear(); told.Clear(); Ask("remove"); Check(!s.HasPrompt && told.Any(l => l.Contains("waiting")) && !told.Any(l => l.Contains("error")), "one to be removed waits as well");
                for (var waited = Stopwatch.StartNew(); !check.IsCompleted && waited.Elapsed.TotalSeconds < 10;) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
                Check(check.IsCompleted && s.HasPrompt && !(bool)typeof(MainWindow).GetField("_checkingChanges", Any)!.GetValue(window)!, "a mods tool that hangs is ended, and said");
                var never = OpenSmash.Visuals.ClassicSurface.NotForEver(new TaskCompletionSource<string>().Task, TimeSpan.FromMilliseconds(100));
                for (var waited = Stopwatch.StartNew(); !never.IsCompleted && waited.Elapsed.TotalSeconds < 5;) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
                Check(never.IsCompletedSuccessfully, "a web view that never answers does not hold the look at the mods");
            }
            finally { MainWindow.ModStatusPatience = patience; File.WriteAllText(tool, ""); s.Activate("modal:yes"); }
            {   // the look ends well: the question comes, and the mod no longer waits on the page, whatever is answered
                var told = new List<string>(); s.MarketplaceTold = told.Add; var looking = typeof(MainWindow).GetField("_checkingChanges", Any)!; looking.SetValue(window, true);
                typeof(MainWindow).GetMethod("MarketplaceMessage", Any)!.Invoke(window, [System.Text.Json.JsonSerializer.Serialize(new { type = "remove", modId = "77", fileId = "770", name = "Red Suit" }), false, false]);
                bool asked = s.HasPrompt; looking.SetValue(window, false);
                for (var waited = Stopwatch.StartNew(); !s.HasPrompt && waited.Elapsed.TotalSeconds < 5;) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
                Check(!asked && s.HasPrompt && told.Count > 1 && told[0].Contains("waiting") && told[^1].Contains("gone"), "a mod to be removed is asked about after the look, and Cancel leaves nothing waiting"); s.Activate("modal:no"); s.MarketplaceTold = null;
            }

            // a folder that the system opens with nothing (no xdg-open, or it is gone)
            if (!OperatingSystem.IsMacOS()) { string gone = Path.Combine(root, "no such folder"), was = Environment.GetEnvironmentVariable("PATH")!; try { if (OperatingSystem.IsLinux()) Environment.SetEnvironmentVariable("PATH", ""); s.OpenOrSay(gone); } finally { Environment.SetEnvironmentVariable("PATH", was); } Check(s.HasPrompt, "a folder that can't be opened is named"); s.Activate("modal:yes"); }

            // left open for days, with an error now and then; and an error with every picture
            long now = 0; bool closed = false; for (int i = 0; i < 100; i++) closed |= LauncherCrash.TooMany(now += 10_000); bool loop = false; for (int i = 0; i < 30; i++) loop |= LauncherCrash.TooMany(now += 16);
            Check(!closed && loop, "single errors never add up to closing the launcher, one that keeps coming back does");
        }
        finally { window.Close(); }
    }

    // Every page, at sizes that change, again and again: what is kept to draw them has a limit. (Only when asked for: --stress memory)
    public static void Memory(string root, int rounds)
    {
        var read = new List<long>(); Install(root);
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 960, Height = 540 }; window.Show(); var s = window.Surface; s.FrozenTime = 50; s.HdrSupported = s.ArenaSupported = true;
        s.SetNews([new Notice { Id = "a", Title = "Post", Text = "Text", Button = "Open the page", Url = "https://ssbuarena.com/" }, new Notice { Id = "b", Title = "Post", Text = "Text" }]);
        for (int r = 0; r < rounds; r++)
        {
            (window.Width, window.Height) = r % 3 == 0 ? (960, 540) : r % 3 == 1 ? (1440, 810) : (640 + r * 37 % 900, 360 + r * 23 % 500);
            foreach (string page in new[] { "play", "mods_home", "mods", "news", "settings", "remap", "profile", "presets", "mods_downloads", "rooms", "setup_modding" }) { s.Navigate(page); for (int f = 0; f < 6; f++) { s.FrozenTime += .15; s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } Dispatcher.UIThread.RunJobs(); } }
            foreach (string menu in new[] { "vanilla", "modded", "hdr", "arena" }) { s.Navigate("play"); s.Activate("play:open:" + menu); for (int f = 0; f < 6; f++) { s.FrozenTime += .15; s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } } }
            if (r % 5 == 4) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); read.Add(Private()); Console.WriteLine($"  round {r + 1}: {read[^1]} MB"); }
        }
        window.Close(); int third = read.Count / 3; double early = read.Skip(third).Take(third).Average(), late = read.TakeLast(third).Average();   // (single readings differ by 40 MB)
        Check(late - early < 40, $"memory stays level over {rounds} rounds through every page: {early:0} MB in the middle third, {late:0} MB in the last");
        static long Private() => !OperatingSystem.IsLinux() ? Process.GetCurrentProcess().PrivateMemorySize64 >> 20 : long.Parse(File.ReadLines("/proc/self/smaps_rollup").First(l => l.StartsWith("Private_Dirty")).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024;
    }

    // A network that drops in the middle of a download: the connection stays, and nothing comes any more.
    static void Silence()
    {
        var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); server.Start(); var usual = Releases.Silence; Releases.Silence = TimeSpan.FromSeconds(1);
        string address = "http://127.0.0.1:" + ((System.Net.IPEndPoint)server.LocalEndpoint).Port + "/file"; var held = new List<System.Net.Sockets.TcpClient>();
        try
        {
            var answers = Task.Run(async () => { while (true) { var c = await server.AcceptTcpClientAsync(); held.Add(c); await c.GetStream().ReadAsync(new byte[4096]); await c.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\nhalf"u8.ToArray()); } });
            var got = Task.Run(() => Releases.GetAsync(address));   // (this thread waits, so not on it)
            bool ended = Task.WhenAny(got, Task.Delay(8000)).Result == got;
            Check(ended && got.Exception?.InnerException is HttpRequestException, "a download whose network drops ends, and says so");
            using var stop = new CancellationTokenSource(200); Releases.Silence = usual; var stopped = Task.Run(() => Releases.GetAsync(address, stop.Token));
            Check(Task.WhenAny(stopped, Task.Delay(8000)).Result == stopped && stopped.IsCanceled, "one that the player stops is no error");
        }
        finally { Releases.Silence = usual; server.Stop(); foreach (var c in held) c.Dispose(); }
    }

    static void Presets()
    {
        var task = Task.Run(() => { var p = new LaunchPresets(); for (int i = 0; i < 11; i++) p.Add(new string('w', LaunchPresets.MaxName), [], null); return p.Presets.Select(q => q.Name).ToArray(); });
        Check(task.Wait(5000) && task.Result.Distinct().Count() == 11 && task.Result.All(n => n.Length <= LaunchPresets.MaxName) && task.Result[10].EndsWith("w 11"), "a preset named like another, in the longest name there is, gets a number");
    }

    static void Keyboard(string ini)
    {
        File.WriteAllText(ini, "[keyboard]\nA = 0xffffffffff, , num\nB = f, 0x, f99\n");
        var map = new KeyMap(ini); Check(map.Keys("A").Length == 0 && map.Keys("B").SequenceEqual([(int)'F']), "keyboard settings with nothing between two commas are read");
        // (held by another program while a button is changed: its other lines were lost)
        var pads = new PadFile(ini); string was = pads.Text(); bool refused = false;
        using (new FileStream(ini, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { File.SetLastWriteTimeUtc(ini, DateTime.UtcNow.AddMinutes(1)); if (pads.Text() != was) throw new Exception("FAIL a held file reads as empty"); }
        using (new FileStream(ini, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { pads.Text(); }
        try { pads.Write("[keyboard]\n"); } catch (IOException) { refused = true; }
        Check(refused && File.ReadAllText(ini) == was, "controller settings that can't be read are not written over");
        pads.Text(); pads.Write("[keyboard]\nA = G\n"); Check(pads.Text() == "[keyboard]\nA = G\n" && !File.Exists(ini + ".tmp"), "and are written once they can be");
    }
}
