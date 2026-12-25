using System.Reflection;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Play and what it opens, pressed at random with a controller, fast and slow, while starts, installs and everything Play remembers come and
// go under it. What a press asks the launcher for is acted out here, nothing is really started. After every press: a start only from
// confirm (or Start on a preset), and only when nothing runs; no download without its menu having been seen, none stopped without a yes;
// back always leads out. The same order in every run of a seed. Longer: --play-tries <first seed> <seeds> <presses>
static class PlayTriesChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly PadDevice Pad = new(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801");

    public static void Longer(string[] args)
    {
        int Given(int at, int usual) => args.Length > at && int.TryParse(args[at], out int n) ? n : usual;
        int from = Given(1, 1), seeds = Given(2, 4), presses = Given(3, 1500), failed = 0;
        for (int seed = from; seed < from + seeds; seed++)
        {
            string folder = Directory.CreateTempSubdirectory("opensmash-tries-").FullName;
            try { if (args.Contains("starts")) Starts(folder, seed, presses); else Run(folder, seed, presses); } catch (Exception e) { failed++; Console.WriteLine(e.Message); } finally { Directory.Delete(folder, true); }
        }
        if (failed > 0) Environment.ExitCode = 1;
    }

    // Real starts, with the stand-in game of StartChecks.cs, pressed at all the while: confirm and back, several times, at any moment. Each
    // one has to end with the launcher there, idle, and no game left; one that back was pressed in changes nothing after it.
    // --play-tries <first seed> <seeds> <starts> starts
    public static void Starts(string temporary, int seed = 1, int starts = 4)
    {
        if (!OperatingSystem.IsLinux()) return;
        string root = Path.Combine(temporary, "play-tries-starts"); string In(string file) => Path.Combine(root, file); void Put(string file, string text) => File.WriteAllText(In(file), text);
        foreach (string d in new[] { "tools/linux", "runtime", "build", "mods/example", "config", "dump/modules" }) Directory.CreateDirectory(In(d));
        Put("tools/os_mods.py", StartChecks.Mods); Put("tools/linux/play.sh", StartChecks.Game); Put("mods/mods.json", "{\"mods\":{\"example\":{}}}"); Put("data.arc", ""); Put("dump/modules/romfs.cfg", In("data.arc") + "\n0\n");
        Put("status.json", "{\"mods\":[{\"name\":\"example\",\"title\":\"Example\",\"enabled\":true}],\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}");
        var project = new Project(root, Project.CurrentPlatform); Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        var random = new Random(seed); var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 640, Height = 360 }; window.Show();
        var s = window.Surface; var pads = new PadMenuChecks.FakePads(); pads.List.Add(Pad); s.PadSourceFactory = () => pads; var asked = new List<string>(); var log = new List<string>();
        s.ActionRequested += id => { asked.Add(id); log.Add(id); _ = (Task)typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [id])!; };
        // (the clock stands still but for what is added here: the starts themselves take their real time)
        s.FrozenTime = 50; var clock = System.Diagnostics.Stopwatch.StartNew(); double was = 0;
        void Turn(bool paint) { double now = clock.Elapsed.TotalSeconds; s.FrozenTime += now - was; was = now; Dispatcher.UIThread.RunJobs(); if (paint && window.IsVisible) { s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } } Thread.Sleep(5); }
        void For(double seconds) { double end = clock.Elapsed.TotalSeconds + seconds; do Turn(true); while (clock.Elapsed.TotalSeconds < end); }
        void Press(string control) { log.Add(control); pads.Held.Add(control); s.PollMenuPads(); pads.Held.Remove(control); s.PollMenuPads(); }
        bool Idle() => !s.StartingGame && !s.GameRunning && !s.OperationRunning && window.IsVisible;
        void Until(Func<bool> done, string what) { double end = clock.Elapsed.TotalSeconds + 30; while (!done()) { Turn(true); if (clock.Elapsed.TotalSeconds > end) throw new Exception($"FAIL Play's starts {seed}: {what} after {string.Join(", ", log.TakeLast(30))}"); } }
        int stopped = 0, sooner = 0, later = 0;
        try
        {
            s.Navigate("play"); For(.8);
            for (int i = 0; i < starts; i++)
            {
                string game = new[] { "plays", "hangs", "stops" }[random.Next(3)]; Put("game", game); Put("slow", (random.NextDouble() * 1.2).ToString(System.Globalization.CultureInfo.InvariantCulture)); Put("slow-apply", (random.NextDouble() * 1.2).ToString(System.Globalization.CultureInfo.InvariantCulture)); File.Delete(In("calls.txt")); File.Delete(In("child"));
                s.OpenPlayMenu(random.Next(2) == 0 ? "vanilla" : "mods"); For(.1); asked.Clear(); log.Add("[" + game); Press("south"); if (random.Next(2) == 0) Press("south");
                if (asked.Count(a => a == "play") != 1 || !s.StartingGame) throw new Exception($"FAIL Play's starts {seed}: confirm asked for {string.Join(", ", asked)}");
                int more = random.Next(1, 7); bool back = false;
                for (int n = 0; n < more && s.StartingGame; n++) { For(random.NextDouble() * .5); if (!s.StartingGame) break; string control = random.Next(3) == 0 ? "east" : "south"; bool shown = s.Hints().Any(h => h.What == "Cancel"), stopping = s.StartStopping; int had = asked.Count; Press(control);
                    if (control != "east") continue;
                    if (!stopping && asked.Count > had != shown) throw new Exception($"FAIL Play's starts {seed}: the help bar {(shown ? "offers" : "does not offer")} Cancel, back {(shown ? "does nothing" : "stops")} after {string.Join(", ", log.TakeLast(30))}");
                    if (!stopping) (sooner, later) = shown ? (sooner + 1, later) : (sooner, later + 1);
                    Press(random.Next(2) == 0 ? "south" : "east"); back |= shown;
                }
                // (the game has the controllers by then: Esc stops one that never opens its window)
                if (game == "hangs" && !back && s.StartingGame) { For(1); log.Add("Esc"); s.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape, Source = s }); back = true; }
                Until(Idle, "it does not come to rest"); For(.1); log.Add("]");
                if (asked.Count(a => a == "play") != 1 && !s.HasPrompt) throw new Exception($"FAIL Play's starts {seed}: started again by itself after {string.Join(", ", log.TakeLast(30))}");
                if (File.Exists(In("child")) && File.Exists("/proc/" + File.ReadAllText(In("child")).Trim()) && !File.ReadAllText($"/proc/{File.ReadAllText(In("child")).Trim()}/status").Contains("State:\tZ")) throw new Exception($"FAIL Play's starts {seed}: a game was left behind after {string.Join(", ", log.TakeLast(30))}");
                if (back) stopped++;
                for (int n = 0; n < 6 && s.HasPrompt; n++) { Press("east"); For(.1); }
                if (s.HasPrompt || s.StartStopping || !s.StartCanStop) throw new Exception($"FAIL Play's starts {seed}: not as before after {string.Join(", ", log.TakeLast(30))}");
                For(.5);
            }
            Console.WriteLine($"PASS Play's starts {seed}: {starts}, {stopped} of them stopped (back {sooner} times before the game had the controllers, {later} after), the launcher is as before after each");
        }
        finally { s.GameRunning = s.StartingGame = false; window.Close(); }
    }

    public static void Run(string temporary, int seed = 1, int presses = 400)
    {
        string root = Path.Combine(temporary, "play-tries");
        string At(params string[] parts) => Path.Combine([root, .. parts]);
        void Put(string text, params string[] parts) { Directory.CreateDirectory(Path.GetDirectoryName(At(parts))!); File.WriteAllText(At(parts), text); }
        foreach (string d in new[] { "runtime", "build/work", "mods", "config", "dump/hdr", "skyline/plugins" }) Directory.CreateDirectory(At(d));
        Put("", "tools", "os_mods.py"); Put("{\"version\": \"v0.50.12\", \"package\": {\"size\": 1000, \"sha256\": \"AA\"}, \"deltas\": []}", "tools", "hdr_pin.json");
        var project = new Project(root, Project.CurrentPlatform); Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        var random = new Random(seed); T One<T>(IReadOnlyList<T> of) => of[random.Next(of.Count)];
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 960, Height = 540 }; window.Show();
        var s = window.Surface; s.FrozenTime = 50; s.HdrSupported = s.ArenaSupported = true; s.Community.HasApp = true;
        var pads = new PadMenuChecks.FakePads(); pads.List.Add(Pad); s.PadSourceFactory = () => pads;
        var page = typeof(ClassicSurface).GetMethod("PollPads", Any)!;   // (what Controls waits for)
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        void Hdr(bool there)
        {
            if (!there) { File.Delete(At("dump", "hdr", "installed.json")); foreach (string m in new[] { "hdr", "hdr-assets", "hdr-stages" }) if (Directory.Exists(At("mods", m))) Directory.Delete(At("mods", m), true); }
            else { foreach (string m in new[] { "hdr-assets", "hdr-stages" }) Directory.CreateDirectory(At("mods", m)); Put("v0.50.12-beta\n", "mods", "hdr", "ui", "hdr_version.txt"); Put("{\"version\": \"v0.50.12\", \"pin\": \"aa\"}", "dump", "hdr", "installed.json"); }
            s.HdrFiles?.Forget();
        }
        void Mods(int n) => s.SetMods(JsonSerializer.Serialize(new { mods = Enumerable.Range(0, n).Select(i => new { name = "Mod " + i, title = "Mod " + i, enabled = random.Next(2) == 0, category = "Stages", author = "Ann" }) }));
        var arena = ArenaChecks.States(); var last = new Queue<string>();
        void Did(string what) { last.Enqueue(what); if (last.Count > 40) last.Dequeue(); }
        Exception Wrong(string what) => new($"FAIL Play's tries {seed}: {what}, on {s.CurrentView} \"{Get("_playOpen")}\" (tab {Get("_settingsTab")}, column {s.InColumn}, row {Get("_sel")}, held {Get("_editRow")}, chosen {Get("_hover")}, prompt {s.HasPrompt}, starting {s.StartingGame}) after: {string.Join(", ", last)}");

        // ---- the launcher's part, acted out: what is asked for takes a few presses, and ends ----
        var asked = new List<string>(); var later = new List<(int In, Action Do)>(); int starts = 0, stops = 0, installs = 0;
        void Later(Action then) => later.Add((random.Next(1, 14), then));
        s.ActionRequested += id =>
        {
            asked.Add(id);
            switch (id)
            {
                case "play" or "hdr:play" or "hdr:skip" or "arena:play" or "arena:offline":
                    starts++; s.StartRanked = id.StartsWith("arena"); s.HdrLaunch = id.StartsWith("hdr"); s.StartStopping = false; s.StartingGame = true;
                    if (id != "play" && !s.StartRanked) s.SetLaunchMode("hdr");
                    Later(() =>
                    {
                        if (!s.StartingGame) return;
                        void Over() { s.GameRunning = s.StartingGame = s.StartRanked = s.HdrLaunch = s.StartStopping = false; s.StartCanStop = true; }
                        if (s.StartStopping || random.Next(4) == 0) { bool failed = !s.StartStopping; Over(); if (failed) s.ShowGameFailure(new("The game didn't start", "Words", ""), () => { }); return; }
                        s.GameRunning = true; s.GameOpened(); Later(Over);
                    });
                    break;
                case "play:stop": stops++; s.StartStopping = true; break;
                case "hdr:install":
                    installs++; s.HdrJobStart("Installing HDR", true); s.HdrJobPercent(random.Next(100)); Later(() => { if (s.HdrJob == "") return; if (!s.HdrStopping) Hdr(true); s.HdrJobEnd(); }); break;
                case "hdr:cancel": s.HdrStopping = true; break;
                case "hdr:uninstall": s.Confirm("Uninstall HDR?", "Words", () => { s.HdrJobStart("Removing HDR", false); Later(() => { Hdr(false); s.HdrJobEnd(); }); }, "Uninstall"); break;
                case "arena:install" or "arena:update" or "arena:retry": installs++; s.Arena.State = arena["installing"]; Later(() => { if (s.Arena.State == arena["installing"]) s.Arena.State = arena["ready"]; }); break;
                case "arena:cancel": s.Arena.State = arena["incomplete"]; break;
                case "room:host": _ = s.RoomWarn("The room", "Words", "Try again", "Go on", main: true); break;
            }
        };
        void World()
        {
            var presets = (LaunchPresets?)Get("_presets");
            switch (random.Next(11))
            {
                case 0: Did("(HDR there)"); if (s.HdrJob == "") Hdr(true); break;
                case 1: Did("(HDR gone)"); if (s.HdrJob == "") Hdr(false); break;
                case 2: string state = One(arena.Keys.ToArray()); Did($"(SSBU Arena {state})"); if (!s.StartingGame) s.Arena.State = arena[state]; break;
                case 3: Did("(mods)"); Mods(One([0, 1, 3, 12])); break;
                case 4: Did("(preset gone)"); if (presets?.Presets.Count > 0) { presets.Remove((presets.Default ?? presets.Presets[0].Id)); presets.Save(root); } break;
                case 5: Did("(preset)"); if (presets != null) { presets.Default = presets.Add("p", ["Mod 0"], null).Id; presets.Save(root); } break;
                case 6 or 7:
                    if (s.StartingGame || s.GameRunning || s.HdrJob != "") break;
                    Did("(opened again)"); Put(One(["vanilla", "mods", "hdr", "", "x"]) + "\n", "build", "launch_mode.txt");
                    if (random.Next(2) == 0) { Put("9", "build", "work", "start_seconds_ranked.txt"); File.SetLastWriteTimeUtc(At("build", "work", "start_seconds_ranked.txt"), DateTime.UtcNow.AddHours(random.Next(-1, 2))); }
                    s.Navigate("play"); s.OpenPlayMenu(""); s.SetProject(null); s.SetProject(project); break;
                case 8: Did("(work)"); if (s.HdrJob == "" && !s.OperationRunning) { s.OperationRunning = true; Later(() => { if (s.HdrJob == "") s.OperationRunning = false; }); } break;
                case 9: Did("(presets file gone)"); File.Delete(At("config", "launch_presets.json")); break;
                default: (window.Width, window.Height) = One([(960, 540), (640, 700), (1280, 720)]); break;
            }
        }
        void Paint(double t) { s.FrozenTime += t; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
        void Press(string control, double wait)
        {
            bool busy = s.StartingGame || s.GameRunning || s.HdrJob != "" || s.OperationRunning, starting = s.StartingGame, arenaInstalls = s.Arena.State.Kind == ArenaStateKind.Installing;
            string focus = (string)Get("_hover")!, open = (string)Get("_playOpen")!, view = s.CurrentView; bool prompt = s.HasPrompt; double shown = s.FrozenTime!.Value - (double)Get("_playOpenAt")!;
            asked.Clear(); Did(control + (wait < .2 ? "" : ".")); pads.Held.Add(control); s.PollMenuPads(); page.Invoke(s, null); pads.Held.Remove(control); s.PollMenuPads(); page.Invoke(s, null); Dispatcher.UIThread.RunJobs();
            var want = asked.Where(a => a is "play" or "play:stop" || a.StartsWith("hdr:") || a.StartsWith("arena:") && a != "arena:look").ToArray();
            if (want.Length > 1) throw Wrong("one press asked for " + string.Join(" and ", want));
            foreach (string a in want)
            {
                bool start = a is "play" or "hdr:play" or "hdr:skip" or "arena:play" or "arena:offline";
                if (start && busy) throw Wrong(a + " while something runs");
                if (start && !(control == "south" || control == "start" && view == "presets")) throw Wrong($"{a} from {control}");
                if (a is "hdr:install" or "arena:install" or "arena:update" && (control != "south" || !prompt && shown < .5)) throw Wrong($"{a} {shown:0.00} s after its menu opened, from {control}");
                if (a == "hdr:cancel" || a == "arena:cancel" && arenaInstalls) { if (!prompt || focus != "modal:yes" || control != "south") throw Wrong(a + " without a yes"); }
                if (starting && !prompt && a != "play:stop") throw Wrong(a + " under the starting screen");
            }
            Paint(wait);
        }
        try
        {
            Mods(3); s.Navigate("play"); Paint(1);
            string[] often = ["south", "south", "south", "east", "dpup", "dpdown", "dpleft", "dpright", "dpdown", "dpright"], seldom = ["north", "west", "start", "leftshoulder", "rightshoulder", "lefttrigger", "righttrigger"];
            for (int i = 0; i < presses; i++)
            {
                double wait = random.Next(3) switch { 0 => .05, 1 => .15, _ => .9 };
                string control = random.Next(9) == 0 ? One(seldom) : One(often); Press(control, wait);
                if (random.Next(5) == 0) Press(control, .05);
                if (random.Next(12) == 0) { World(); if (random.Next(2) == 0) Paint(.05); }
                for (int n = later.Count - 1; n >= 0; n--) { later[n] = (later[n].In - 1, later[n].Do); if (later[n].In <= 0) { var then = later[n].Do; later.RemoveAt(n); then(); if (random.Next(2) == 0) Paint(.03); } }
                if (s.CurrentView is not ("play" or "presets" or "mods" or "mods_home") && random.Next(4) == 0 || i % 50 == 49)
                {   // (back, and nothing else, leads to the panels)
                    foreach (var (_, then) in later.ToArray()) then(); foreach (var (_, then) in later.Skip(0).ToArray()) then(); later.Clear();
                    s.StartingGame = s.GameRunning = false; Paint(1); Did("out:"); string start = s.CurrentView;
                    int most = Get("_board") is { } ? 40 : 14;
                    for (int n = 0; n < most && (s.CurrentView != "play" || (string)Get("_playOpen")! != "" || s.HasPrompt || Get("_board") != null); n++) Press(Get("_board") != null && n > 20 ? "start" : "east", 1);
                    if (s.CurrentView != "play" || (string)Get("_playOpen")! != "" || s.HasPrompt) throw Wrong("back does not lead out of " + start);
                }
            }
            Console.WriteLine($"PASS Play's tries {seed}: {presses} presses, {starts} starts, {stops} of them stopped, {installs} installs");
        }
        catch (Exception e) when (!e.Message.StartsWith("FAIL")) { throw new Exception(Wrong("it threw").Message + "\n" + e); }
        finally { window.Close(); }
    }
}
