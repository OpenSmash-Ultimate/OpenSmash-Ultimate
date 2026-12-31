using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// RandomChecks.cs with everything else that happens to a launcher that is left open: controllers that come, go and are held, text,
// windows of any size, settings files damaged, locked or gone while a page shows them, news and mods with odd contents, games and
// jobs that start and end, installs. After every 60 steps the way out has to work: Esc (or the pad's back button) leads to Play.
// The order is the same in every run of a seed. Longer: dotnet run -c Release -- --stress <first seed> <seeds> <steps>
static class StressChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly Key[] Keys = [Key.Up, Key.Down, Key.Left, Key.Right, Key.Up, Key.Down, Key.Left, Key.Right, Key.Enter, Key.Enter, Key.Enter, Key.Escape, Key.PageUp, Key.PageDown, Key.Tab, Key.Space, Key.Back, Key.Delete, Key.Home, Key.End, Key.A, Key.F10, Key.V];
    static readonly string[] Controls = ["south", "east", "west", "north", "dpup", "dpdown", "dpleft", "dpright", "leftshoulder", "rightshoulder", "lefttrigger", "righttrigger", "start", "back", "leftstick", "rightstick"];
    static readonly string[] Texts = ["a", "Mario", "é", "漢字", "😀", "\0", "\t", "   ", "0", "-1", "99999999999999999999", "%s{0}", "a:b", "\\", new string('w', 400), "[general]", "=", "1920x1080", "0x0"];

    // Controllers that are plugged in and pulled out, any number of them; one that is gone answers as SDL does, with nothing.
    internal sealed class Pads : IPadSource
    {
        public static readonly PadDevice[] Kinds = [new(1, "Xbox Wireless Controller", "xboxone", "030000005e040000130b000009050000"), new(2, "Pro Controller", "switchpro", "030000007e0500000920000000006800"),
            new(3, "DualShock 4", "ps4", "030000004c050000cc09000000006800"), new(4, "GameCube Controller Adapter", "gamecube", "030000007e0500003703000000007200"), new(5, "", "", ""), new(6, "Ünïcode [Pad] = ;#", "standard", "x")];
        public List<PadDevice> List = []; public HashSet<string> Held = []; public (int X, int Y) L, R;
        public string Problem => "";
        IReadOnlyList<PadDevice> IPadSource.Pads() => List.ToList();
        public ISet<string> Pressed(uint id) => List.Count > 0 && id == List[0].Id ? new HashSet<string>(Held) : new HashSet<string>();
        public (int X, int Y) Stick(uint id, bool right) => List.Count == 0 || id != List[0].Id ? (0, 0) : right ? R : L;
        public void Dispose() { }
    }

    public static void Longer(string[] args)
    {
        int Given(int at, int usual) => args.Length > at && int.TryParse(args[at], out int n) ? n : usual;
        int from = Given(1, 1), seeds = Given(2, 10), steps = Given(3, 600), failed = 0;
        var said = new Dictionary<string, int>();
        for (int seed = from; seed < from + seeds; seed++)
        {
            string folder = Directory.CreateTempSubdirectory("opensmash-stress-").FullName;
            try { Run(folder, seed, steps); }
            catch (Exception e) { failed++; string where = string.Join(" < ", e.ToString().Split('\n').Where(l => l.Contains(" at OpenSmash.")).Take(3).Select(l => l.Trim().Split(" in ")[0])); if (said.TryAdd(where, seed)) Console.WriteLine(e.Message); }
            finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
        }
        Console.WriteLine($"{(failed == 0 ? "PASS" : "FAIL")} seeds {from} to {from + seeds - 1}, {steps} steps each: {failed} failed"); foreach (var (where, seed) in said) Console.WriteLine($"  first at seed {seed}: {where}");
        if (failed > 0) Environment.ExitCode = 1;
    }

    public static void Run(string temporary, int seed = 1, int steps = 240)
    {
        string root = Path.Combine(temporary, "stress-checks");
        foreach (string d in new[] { "tools", "runtime", "build", "build/work", "config", "mods/one", "dump", "skyline/plugins" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(root, "config", "version.ini"), "1");
        var project = new Project(root, Project.CurrentPlatform); Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        var random = new Random(seed); var last = new Queue<string>(); var pads = new Pads();
        T One<T>(IReadOnlyList<T> of) => of[random.Next(of.Count)];
        string[] files = ["display.ini", "controllers.ini", "launcher.ini", "online_server.txt", "online_name.txt", "online_direct.txt", "online_rooms_relay.txt", "online_delay.txt", "online_max_ping.txt", "server_region.txt", "yuzu_client.json", "launch_presets.json", "news_read.txt", "notices_seen.txt", "save_disk.txt", "crash_reports.txt", "../version.txt", "../build/launch_mode.txt", "../build/menu_sounds.txt", "../build/work/launcher_mods.json", "../dump/build_folders.txt", "../mods/one/info.toml"];
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 960, Height = 540 }; var s = window.Surface; s.PadSourceFactory = () => pads; window.Show();
        s.FrozenTime = 50; s.WipeWhenFrozen = true; s.HdrSupported = s.ArenaSupported = true;
        var hits = typeof(ClassicSurface).GetField("_hits", Any)!; var tick = typeof(ClassicSurface).GetMethod("Tick", Any)!; var ticked = typeof(ClassicSurface).GetField("_lastTick", Any)!; var pollPage = typeof(ClassicSurface).GetMethod("PollPads", Any)!;
        var clock = new Stopwatch(); double slowest = 0; string slow = "";
        void Did(string what) { last.Enqueue(s.CurrentView + ": " + what); if (last.Count > 32) last.Dequeue(); }
        void Frame(double later)
        {
            clock.Restart(); s.FrozenTime += later; ticked.SetValue(s, s.FrozenTime!.Value - later); s.PollMenuPads(); pollPage.Invoke(s, null); tick.Invoke(s, null); s.InvalidateVisual();
            using (window.CaptureRenderedFrame()) { } Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (clock.Elapsed.TotalSeconds > slowest) (slowest, slow) = (clock.Elapsed.TotalSeconds, last.LastOrDefault() ?? "");
        }
// (through the window, as a real key: to whatever has the focus, a text box too)
        void Press(Key key) { var with = random.Next(12) == 0 ? RawInputModifiers.Control : RawInputModifiers.None; window.KeyPress(key, with, PhysicalKey.None, null); window.KeyRelease(key, with, PhysicalKey.None, null); }
        (string Id, System.Drawing.RectangleF R)[] Spots() => ((List<(string Id, System.Drawing.RectangleF R)>)hits.GetValue(s)!).Where(h => h.Id is not ("close" or "min" or "max")).ToArray();
        Avalonia.Point In(System.Drawing.RectangleF r) => new(r.X + r.Width * random.NextDouble(), r.Y + r.Height * random.NextDouble());
        bool locked = false, gone = false; FileStream? held = null;
        bool small = new DriveInfo(root).TotalSize < 64 << 20;
        void Back() { if (!gone) return; if (Directory.Exists(root)) Directory.Delete(root, true); Directory.Move(root + " unplugged", root); gone = false; }
        void Damage()
        {
            string name = One(files), file = Path.Combine(root, "config", name); int how = random.Next(12); Did($"{name} damaged ({how})");
            if (how == 8 && !gone && !OperatingSystem.IsWindows())
            {   // (a folder that can't be written to, or not even read, until the next time. Root may do both all the same: run this as another user)
                locked = !locked; foreach (string folder in new[] { "config", "build", "mods" }) File.SetUnixFileMode(Path.Combine(root, folder), locked ? One([(UnixFileMode)0, UnixFileMode.UserRead | UnixFileMode.UserExecute]) : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); return;
            }
            if (locked) return;
            held?.Dispose(); held = null;
            if (gone) { Back(); return; }
            string ballast = Path.Combine(root, "ballast"); if (File.Exists(ballast)) { File.Delete(ballast); return; }
            if (how == 11)
            {   // (no room left, until the next time. Only where the temporary folder is a small drive of its own, as in: mount -t tmpfs -o size=8m tmpfs /tmp/small, then TMPDIR=/tmp/small)
                if (small) try { using var all = File.Create(ballast); for (; ; ) { all.Write(new byte[512]); all.Flush(); } } catch (IOException) { }
                return;
            }
            if (how == 10 && !OperatingSystem.IsWindows()) { Directory.Move(root, root + " unplugged"); gone = true; return; }   // (the drive it is on, until the next time)
            if (how == 9) { if (File.Exists(file)) held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return; }   // (another program holds it, until the next time)
            if (Directory.Exists(file)) { Directory.Delete(file); return; }
            byte[] noise = new byte[random.Next(1, 3000)]; random.NextBytes(noise);
            string junk = name.EndsWith(".json") ? One(["{", "[]", "null", "{\"presets\":null}", "{\"presets\":[null,1,{}]}", "\"\"", "{\"Server\":null,\"Nickname\":null}"])
                : One(["[", "]", "=", "[general", "volume = NaN\nwidth = -5\nheight = 99999999999999\nrender_scale = x", "window = \nui_language = zz\nlanguage = \naspect = 0:0", "[device default]\nA = \nstyle=\ndeadzone_left = 1e999\nouter_left = -4", "keyboard_player = 77\n[keyboard]\nA = 0xffffffffff, , num\n[general]\nkeyboard_player = -1", "host:", ":::", "\n\n\n"]);
            if (how == 0) File.Delete(file); else if (how == 1) File.WriteAllText(file, ""); else if (how <= 3) File.WriteAllBytes(file, noise); else if (how == 4) { File.Delete(file); Directory.CreateDirectory(file); } else File.WriteAllText(file, junk);
            if (File.Exists(file)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(random.Next(-100000, 100000)));
        }
        string Short(string text) => text.Length > Notices.MaxTitle ? text[..Notices.MaxTitle] : text;
        string Json(string text) => System.Text.Json.JsonSerializer.Serialize(text);
        void Around()
        {
            switch (random.Next(13))
            {
                case 0: Did("news"); s.SetNews(Enumerable.Range(0, random.Next(0, 25)).Select(i => new Notice { Id = "n" + random.Next(30), Title = Short(One(Texts)), Subtitle = Short(One(Texts)), Text = string.Join(" ", Enumerable.Range(0, random.Next(200)).Select(_ => One(Texts))) is var t && t.Length > Notices.MaxText ? t[..Notices.MaxText] : t, Button = random.Next(2) == 0 ? "Open" : "", Url = random.Next(2) == 0 ? "https://ssbuarena.com/" : "" }).ToList()); break;
                case 1: Did("mods"); s.SetMods("{\"mods\":[" + string.Join(",", Enumerable.Range(0, One([0, 1, 3, 40])).Select(i => $"{{\"name\":{Json("m" + i)},\"title\":{Json(One(Texts))},\"enabled\":{(random.Next(2) == 0 ? "true" : "false")}{(random.Next(3) == 0 ? $",\"group\":\"g{random.Next(4)}\",\"group_title\":{Json(One(Texts))}" : "")}{(random.Next(4) == 0 ? ",\"online\":\"unsafe\"" : "")}}}")) + "]}"); break;
                case 2: Did("job"); s.OperationRunning = !s.OperationRunning; if (s.OperationRunning) s.SetOperationLabel("Working"); break;
                case 3: Did("shaders"); if (random.Next(2) == 0) ShaderBar.Show(s, (float)random.NextDouble(), One(Texts)); else ShaderBar.Hide(s); break;
                case 4: Did("plugins"); s.PluginActivity(random.Next(2) == 0, One(Texts), random.Next(3) == 0); break;
                case 5: Did("game"); s.StartingGame = s.GameRunning = true; Frame(.1); s.StartingGame = false; Frame(1); window.Hide(); Frame(.5); s.GameRunning = false; window.Show(); if (random.Next(2) == 0) s.ShowGameFailure(new(One(Texts), One(Texts), One(Texts)), () => { }); break;
                case 6: Did("a question"); s.Confirm(One(Texts), One(Texts), () => { }); break;
                case 7: Did("a message"); s.Alert(One(Texts), One(Texts)); break;
                case 8: Did("a prompt"); _ = random.Next(5) switch { 0 => s.ShowPluginPrompt(true, One(Texts)), 1 => s.ShowRebuildPrompt(), 2 => s.ShowShaderPrompt(), 3 => s.ShowUpdatePrompt(), _ => s.ChooseModImport() }; break;
                case 9: Did("check"); s.ShowModCheck(One(Texts), []); break;
                case 10: Did("back in front"); s.ReloadSettingsIfChanged(); s.NewsReadReload(); break;
                case 11: Did("the project again"); s.SetProject(project); break;
                default:
                    Did("an install"); s.Navigate("setup"); s.BeginInstall(); Frame(.1);
                    foreach (string line in new[] { "[1/9] Check the tools", "##ssbu {", "##ssbu []", "##ssbu {\"ev\":\"plan\",\"steps\":[{\"id\":\"build\",\"title\":\"Build\",\"est_s\":0}]}", "##ssbu {\"ev\":\"progress\",\"id\":\"build\",\"done\":5,\"total\":0}", "[####------]  4% about 25 min left", "SHADER_PRIORITY?", "ERROR: " + One(Texts) }) if (random.Next(3) > 0) { s.ReceiveInstallLine(line); Frame(.05); }
                    s.EndInstall(random.Next(3)); Frame(.3); s.SetProject(project); break;
            }
        }
        // Whatever is open: the keys lead back to Play, and Play still answers. (On Controls opened with the mouse a controller
        // is only tried out: there it is the keyboard's Esc.)
        void WayOut()
        {
            bool byPad = random.Next(2) == 0 && !s.IsInstaller; pads.L = pads.R = (0, 0); pads.Held = []; s.OperationRunning = false; Frame(1.1); Frame(.1);
            if (s.IsInstaller) { s.Navigate("play"); Frame(.5); }
            if (byPad) { pads.List = [Pads.Kinds[0]]; Frame(1.1); Frame(.1); }
            for (int i = 0; i < 14 && (s.HasPrompt || s.CurrentView != "play" || i < 3); i++) { Did("out"); if (byPad && !s.OnPadPage) { pads.Held = ["east"]; Frame(.05); pads.Held = []; Frame(.5); } else { Press(Key.Escape); Frame(.5); } }
            if (s.HasPrompt || s.CurrentView != "play") throw new Exception($"no way out by {(byPad ? "controller" : "keyboard")}: still on {s.CurrentView}, question {s.HasPrompt}{(s.BoardText != null ? ", the keyboard on the screen is open with \"" + s.BoardText + "\"" : "")}");
            s.Activate("nav:settings"); Frame(.5); if (s.CurrentView != "settings") throw new Exception("the top bar does not answer: still on " + s.CurrentView);
        }
        try
        {
            Frame(.1);
            for (int i = 0; i < steps; i++)
            {
                if (i % 60 == 59) WayOut();
                if (i % 30 == 0) { string to = One(["play", "mods_home", "mods", "news", "settings", "profile", "presets", "remap", "sticks", "rooms", "mods_browser", "setup_modding"]); Did("to " + to); s.Navigate(to); }
                int what = random.Next(100);
                if (what < 30) { var key = One(Keys); Did(key.ToString()); Press(key); }
                else if (what < 58)
                {
                    var spots = Spots(); if (spots.Length == 0) { Frame(.1); continue; }
                    var (id, at) = One(spots); var to = random.Next(5) == 0 ? In(One(spots).R) : In(at); Did("click " + id);
                    window.MouseMove(In(at)); window.MouseDown(In(at), MouseButton.Left); if (random.Next(2) == 0) Frame(.02); if (random.Next(20) == 0) Around(); window.MouseMove(to); window.MouseUp(to, MouseButton.Left);
                }
                else if (what < 60) { var spots = Spots(); if (spots.Length > 0) { string id = One(spots).Id; Did("does " + id); s.Activate(id); } }
                else if (what < 63) { Did("wheel"); window.MouseWheel(new(random.Next(900), random.Next(500)), new Avalonia.Vector(0, random.Next(-40, 41) / 4.0)); }
                else if (what < 67) { string text = One(Texts); Did("text"); window.KeyTextInput(text); }
                else if (what < 72) { pads.List = Pads.Kinds.Where(_ => random.Next(3) == 0).ToList(); Did($"{pads.List.Count} controllers"); Frame(1.1); }
                else if (what < 84) { string c = One(Controls); Did("controller " + c); pads.Held = random.Next(5) == 0 ? [c, One(Controls)] : [c]; Frame(.02); if (random.Next(3) == 0) Frame(.7); if (random.Next(15) == 0) pads.List = []; pads.Held = []; }
                else if (what < 88) { pads.L = (random.Next(-32768, 32768), random.Next(-32768, 32768)); pads.R = (random.Next(-32768, 32768), random.Next(-32768, 32768)); Did("sticks"); Frame(.4); if (random.Next(2) == 0) pads.L = pads.R = (0, 0); }
                else if (what < 91) { (window.Width, window.Height) = One([(960, 540), (560, 700), (640, 360), (1280, 720), (1, 1), (3000, 400), (400, 1500), (1920, 1080), (random.Next(200, 2200), random.Next(200, 1300))]); Did($"{window.Width}x{window.Height}"); }
                else if (what < 95) Damage();
                else Around();
                Frame(random.Next(4) switch { 0 => .016, 1 => .05, 2 => .5, _ => random.Next(20) == 0 ? 4000 : .2 });
            }
        }
        catch (Exception e) { throw new Exception($"FAIL stress {seed} after: {string.Join(", ", last)}\n{(e as TargetInvocationException)?.InnerException ?? e}"); }
        finally { held?.Dispose(); Back(); if (!OperatingSystem.IsWindows()) foreach (string folder in new[] { "config", "build", "mods" }) File.SetUnixFileMode(Path.Combine(root, folder), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); s.GameRunning = s.StartingGame = s.OperationRunning = false; s.StopMenuPads(); try { window.Close(); } catch (Exception) when (last.Count > 0) { } }
        Console.WriteLine($"PASS stress {seed}: {steps} steps with controllers, damaged files, games and jobs; slowest {slowest * 1000:0} ms ({slow})");
    }
}
