using System.Drawing;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// The Play page's HDR menu (OpenSmash.Core/HdrInstall.cs, MainWindow.Hdr.cs, Visuals/HdrArtwork.cs), with stand-ins for
// tools/os_mods.py and tools/hdr.py that write the files the real ones do: no download, no game files.
static class HdrChecks
{
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    const string Tool = """
        import json, os, shutil, sys, time
        root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        at = lambda *p: os.path.join(root, *p)
        name, args = os.path.basename(__file__), sys.argv[1:]
        fake = json.load(open(at("fake.json")))
        with open(at("calls.txt"), "a") as f:
            f.write(" ".join([name] + args) + "\n")
        def put(path, text):
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "w") as f:
                f.write(text)
        def mods(**change):
            path = at("mods", "mods.json")
            state = json.load(open(path)) if os.path.exists(path) else {"mods": {}}
            for key, value in change.items():
                state.pop(key, None)
                if value is not None:
                    state[key] = value
            put(path, json.dumps(state))
        def install():
            for m in ("hdr", "hdr-assets", "hdr-stages"):
                os.makedirs(at("mods", m), exist_ok=True)
            put(at("mods", "hdr", "ui", "hdr_version.txt"), "v0.50.12-beta\n")
            put(at("dump", "hdr", "installed.json"), json.dumps({"version": "v0.50.12", "pin": "aa"}))
        if name == "hdr.py":
            if args == ["status"] and os.path.exists(at("dump", "hdr", "replace.json")):
                os.remove(at("dump", "hdr", "replace.json"))
                install()
            if args == ["remove"]:
                if fake.get("remove"):
                    print("error: " + fake["remove"], file=sys.stderr)
                    sys.exit(1)
                shutil.rmtree(at("dump", "hdr"))
                for m in ("hdr", "hdr-assets", "hdr-stages"):
                    shutil.rmtree(at("mods", m))
            print("{}")
            sys.exit(0)
        if args[0] == "status":
            print(json.dumps({"mods": [], "needs_build": fake.get("needs_build", "")}))
            sys.exit(0)
        out = {"ok": True}
        if args[0] in ("hdr-download", "hdr-update"):
            print("LOG percent 50", flush=True)
            if fake.get("wait"):
                time.sleep(60)
            if fake.get("download"):
                out = {"ok": False, "error": fake["download"]}
            else:
                install()
        if args[0] == "build":
            print("LOG plugin 1 of 2, 50%, about 1 min left", flush=True)
            if fake.get("build"):
                out = {"ok": False, "error": fake["build"]}
        if args[0] == "hdr-ready":
            off = [] if os.path.exists(at("dump", "hdr", "on.txt")) else fake.get("off", [])
            out.update(ready=fake.get("ready", True) and not off, reason="HDR's plugin isn't translated for this game yet", off=off)
        if args[0] == "hdr-turn-on":
            put(at("dump", "hdr", "on.txt"), "")
        if args[0] == "hdr-only":
            mods(hdr_only={"workspace": True} if args[1] == "on" else None)
        print("RESULT " + json.dumps(out), flush=True)
        sys.exit(0 if out["ok"] else 1)
        """;

    public static void Run(string temporary, string? screenshotDir)
    {
        string root = Path.Combine(temporary, "hdr-card");
        string At(params string[] parts) => Path.Combine([root, .. parts]);
        void Put(string text, params string[] parts) { Directory.CreateDirectory(Path.GetDirectoryName(At(parts))!); File.WriteAllText(At(parts), text); }
        Directory.CreateDirectory(At("runtime"));
        Put(Tool, "tools", "os_mods.py"); Put(Tool, "tools", "hdr.py");
        void Pin(string version, string sha) => Put($$"""{"version": "{{version}}", "package": {"size": 1395750546, "sha256": "{{sha}}"}, "deltas": [{"from": "v0.50.12", "size": 73400320}]}""", "tools", "hdr_pin.json");
        void Fake(string json = "{}") => Put(json, "fake.json");
        Pin("v0.50.12", "AA"); Fake();
        var project = new Project(root, Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic fixture");
        string[] Calls()
        {
            var calls = File.Exists(At("calls.txt")) ? File.ReadAllLines(At("calls.txt")).Where(l => !l.StartsWith("os_mods.py status")).ToArray() : [];
            File.Delete(At("calls.txt"));
            return calls;
        }

        // ---- the state, from the files ----
        HdrInfo Look() => new HdrInstall(root).Look(null);
        Check(Look() is { Phase: HdrPhase.NotInstalled, PinnedVersion: "v0.50.12", DownloadBytes: 1395750546 }, "HDR: not installed, with the pinned version and its size");
        Check(HdrInstall.SameVersion("v0.50.12-beta", "v0.50.12") && !HdrInstall.SameVersion("v0.50.1", "v0.50.12") && !HdrInstall.SameVersion("", ""), "HDR: versions are compared by their numbers");
        Check(HdrInstall.Percent("LOG percent 42") == 42 && HdrInstall.Percent("LOG plugin 1 of 2, 50%, about 1 min left") == 50 && HdrInstall.Percent("42%") == null, "HDR: progress is read from the download's and the build's lines");
        Check(HdrInstall.ReadReady(0, "RESULT {\"ok\": true, \"ready\": false, \"reason\": \"why\"}") == (true, false, "why") && !HdrInstall.ReadReady(1, "Traceback").Known
            && HdrInstall.ReadOff("RESULT {\"ok\": true, \"off\": [\"smashline\", \"nro_hook\"]}").SequenceEqual(["Smashline", "nro_hook"]) && HdrInstall.ReadOff("RESULT {\"ok\": true}").Length == 0 && HdrInstall.ReadOff("Traceback").Length == 0, "HDR: whether its plugins are ready, or not known");

        var window = new MainWindow([], root, enableBackgroundActions: false);
        window.Show(); window.Width = 1440; window.Height = 810;
        var surface = window.Surface; surface.FrozenTime = 10; surface.HdrSupported = true; surface.ArenaSupported = true;
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var hits = (List<(string Id, RectangleF R)>)typeof(ClassicSurface).GetField("_hits", Hidden)!.GetValue(surface)!;
        void Frame(string? name = null)
        {
            surface.FrozenTime += 5; surface.InvalidateVisual();
            if (name != null && screenshotDir != null) { using (window.CaptureRenderedFrame()) { } surface.FrozenTime += 1; surface.InvalidateVisual(); }   // (after the flash of a new selection)
            using var frame = window.CaptureRenderedFrame();
            if (name != null && screenshotDir != null) frame!.Save(Path.Combine(screenshotDir, name + ".png"));
        }
        string[] Card() { surface.HdrFiles!.Forget(); surface.OpenPlayMenu("hdr"); Frame(); return hits.Where(h => h.Id.StartsWith("hdr:")).Select(h => h.Id).Distinct().Order().ToArray(); }
        // every size the launcher is looked at in: the buttons there, in the window, clear of each other
        void Sizes(string name, params string[] ids)
        {
            foreach (var (w, h) in new[] { (1440, 810), (1280, 720), (960, 540), (1100, 720), (960, 1040), (800, 1000) })
            {
                window.Width = w; window.Height = h; surface.OpenPlayMenu(""); Frame($"play-hdr-{name}-{w}x{h}-panels");
                var panels = hits.Where(x => x.Id.StartsWith("play:open:")).ToList();
                Check(panels.Select(x => x.Id).Distinct().Count() == 4 && panels.All(a => panels.All(b => a.Id == b.Id || !a.R.IntersectsWith(b.R))), $"HDR, {name}: Play's four panels are clear of each other at {w}x{h}");
                surface.OpenPlayMenu("hdr"); Frame($"play-hdr-{name}-{w}x{h}");
                var cards = hits.Where(x => x.Id.StartsWith("play:") || x.Id.StartsWith("hdr:")).ToList();
                Check(ids.All(id => cards.Any(c => c.Id == id)) && cards.All(a => a.R.Left >= 0 && a.R.Right <= w && a.R.Bottom <= h && cards.All(b => a.Id == b.Id || !a.R.IntersectsWith(b.R))),
                    $"HDR card, {name}: its buttons are there, in the window and clear of each other at {w}x{h}");
            }
            window.Width = 1440; window.Height = 810;
        }
        void Wait(Func<bool> until)
        {
            var end = DateTime.UtcNow.AddSeconds(40);
            while (!until()) { Dispatcher.UIThread.RunJobs(); if (DateTime.UtcNow > end) throw new TimeoutException(); Thread.Sleep(10); }
        }
        Task<bool> Ask(string method, params object[] args) => (Task<bool>)typeof(MainWindow).GetMethod(method, Hidden)!.Invoke(window, args)!;
        void Do(string id) { var task = (Task)typeof(MainWindow).GetMethod("HdrAction", Hidden)!.Invoke(window, [id])!; Wait(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
        bool Answer(Task<bool> task) { Wait(() => task.IsCompleted); return task.GetAwaiter().GetResult(); }

        // ---- install, cancel, repair, update ----
        Sizes("install", "hdr:install", "hdr:about", "play:back");
        Fake("""{"download": "HDR's package did not download: made-up reason"}""");
        Do("hdr:install");
        Check(surface.HdrStatus() is { Phase: HdrPhase.Error, Error: "HDR's package did not download: made-up reason" } && !surface.OperationRunning, "HDR: a failed install says why and leaves the launcher usable");
        Sizes("error", "hdr:install", "hdr:details");
        Do("hdr:details"); Check(surface.HasPrompt, "HDR: Details shows the reason as it was given"); surface.Activate("modal:no");
        foreach (var (said, advice) in new[] { ("HDR didn't download (GitHub said 503 Busy): try again later", "GitHub did not answer. Try again in a few minutes."), ("HDR didn't download (<urlopen error>): try again", "Check your internet connection, then try again."),
            ("not enough disk space for HDR: it needs about 5.2 GB, 1.0 GB is free", "There is not enough free space on the disk."), ("made-up reason", "") })
            Check(ClassicSurface.HdrAdvice(said) == advice, $"HDR: what to do about \"{said}\"");
        Fake("""{"wait": true}"""); Calls();
        var stopped = (Task)typeof(MainWindow).GetMethod("HdrAction", Hidden)!.Invoke(window, ["hdr:install"])!;
        Wait(() => surface.HdrPercent == 30);
        Check(surface.HdrStatus().Phase == HdrPhase.Installing && surface.OperationRunning, "HDR: the download is the first 60% of the bar, and other mod work waits for it");
        Sizes("installing", "hdr:cancel");
        Do("hdr:cancel"); Wait(() => stopped.IsCompleted);
        Check(surface.HdrStatus() is { Phase: HdrPhase.NotInstalled, Error: null } && !surface.OperationRunning && !Calls().Contains("os_mods.py build"), "HDR: Cancel stops the download without an error");
        Fake();
        Do("hdr:install");
        Check(surface.HdrStatus().Phase == HdrPhase.Ready && Calls().SequenceEqual(["os_mods.py hdr-download", "os_mods.py build"]), "HDR: Install downloads it, then builds its plugins");
        Check(surface.HdrFiles!.ShownVersion("v0.50.12") == "v0.50.12-beta", "HDR: the card shows the version as the game's title does");
        Sizes("ready", "hdr:play", "hdr:room", "hdr:uninstall");
        foreach (var id in new[] { "vanilla", "mods" }) { surface.OpenPlayMenu(id); Frame("play-menu-" + id); }
        Check(new ModChanges(project).Scan().Length == 0, "HDR's folders are not offered as new mods");
        Directory.CreateDirectory(At("mods", "by-hand"));
        Check(new ModChanges(project).Scan().SequenceEqual(["by-hand"]), "a mod copied in by hand still is");
        new ModChanges(project).Remember(["by-hand"]);
        Put("{}", "dump", "hdr", "replace.json");
        Check(Card().SequenceEqual(["hdr:about", "hdr:install"]) && Look().Phase == HdrPhase.Incomplete, "HDR: an install stopped half way offers Repair");
        Sizes("repair", "hdr:install"); Calls();
        Do("hdr:install");
        Check(surface.HdrStatus().Phase == HdrPhase.Ready && Calls().SequenceEqual(["hdr.py status"]), "HDR: Repair downloads nothing when the files are there");
        Pin("v0.50.13", "BB");
        var newer = new HdrInstall(root).Look(null);
        Check(newer is { Phase: HdrPhase.UpdateAvailable, DownloadBytes: 73400320 }, "HDR: another pinned version is an update, by its smaller package");
        typeof(ClassicSurface).GetField("_hdrFiles", Hidden)!.SetValue(surface, null);
        Sizes("update", "hdr:play", "hdr:skip", "hdr:room");
        Pin("v0.50.12", "AA"); typeof(ClassicSurface).GetField("_hdrFiles", Hidden)!.SetValue(surface, null);

        // ---- the keys: across the cards, and down to Ranked ----
        surface.Navigate("play"); Frame();
        var choice = typeof(ClassicSurface).GetField("_sel", Hidden)!;
        var choices = typeof(ClassicSurface).GetProperty("PlayChoices", Hidden)!;
        string Selected() => ((string[])choices.GetValue(surface)!)[(int)choice.GetValue(surface)!];
        void Press(Key key) => surface.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        choice.SetValue(surface, 0);
        Press(Key.Down); Check(Selected() == "play:open:hdr", "Down goes from Ranked to the panel under it");
        Press(Key.Right); Check(Selected() == "play:open:vanilla", "Right goes to Vanilla");
        Press(Key.Up); Check(Selected() == "play:open:mods", "Up goes to the panel above");
        Press(Key.Left); Press(Key.Down); Press(Key.Enter); Check(Selected() == "hdr:play", "Enter opens HDR's menu on Play");
        Press(Key.Right); Check(Selected() == "hdr:room", "Right goes to the choices beside Play");
        Press(Key.Escape); Check(Selected() == "play:open:hdr", "Esc goes back to the panels, on the one it came from");
        window.Width = 800; window.Height = 1000; Frame();
        Press(Key.Up); Check(Selected() == "play:open:mods", "in a narrow window Up goes panel by panel");
        window.Width = 1440; window.Height = 810;

        // a menu that changes by itself: Cancel became Play, and a press meant for Cancel starts nothing
        var wanted = new List<string>(); surface.ActionRequested += wanted.Add;
        surface.HdrJobStart("Updating HDR", true); surface.OpenPlayMenu("hdr"); Frame(); Check(Selected() == "hdr:cancel", "HDR: Cancel is selected during a job");
        surface.HdrStopping = true; Press(Key.Enter); Check(wanted.Count == 0, "HDR: a choice that is off does nothing");
        surface.HdrJobEnd(); Frame(); Press(Key.Enter); Check(Selected() == "hdr:play" && wanted.Count == 0, "HDR: a press just after the job's end is not taken as Play");
        Press(Key.Right); surface.HdrJobStart("Removing HDR", false); Frame(); Check(hits.All(h => !h.Id.StartsWith("hdr:")), "HDR: nothing to press while it is removed");
        surface.HdrJobEnd(); Frame(); surface.FrozenTime += 1; Press(Key.Enter); Check(Selected() == "hdr:play" && wanted.SequenceEqual(["hdr:play"]), "HDR: a moment later Enter plays again");
        surface.ActionRequested -= wanted.Add; surface.OpenPlayMenu(""); Frame();

        // ---- starts: HDR's workspace on for HDR, off for every other one ----
        string Mode() => File.ReadAllText(At("build", "launch_mode.txt")).Trim();
        bool Prepare(bool hdr) { surface.HdrLaunch = hdr; try { return Answer(Ask("PrepareExternalChanges", true, false)); } finally { surface.HdrLaunch = false; } }
        surface.SetLaunchMode("vanilla"); surface.SetLaunchMode("hdr");
        Check(Mode() == "hdr" && surface.LaunchMode == "vanilla", "HDR is remembered as the last started, and Play's own mode stays");
        Calls();
        Check(Prepare(true) && Calls().SequenceEqual(["os_mods.py hdr-only on", "os_mods.py hdr-ready"]) && surface.HdrFiles.MustLeave, "an HDR start turns HDR's workspace on and checks its plugins");
        Check(Prepare(false) && Calls().SequenceEqual(["os_mods.py hdr-only off"]) && !surface.HdrFiles.MustLeave, "any other start puts the workspace from before back");
        Check(Prepare(false) && Calls().Length == 0, "without HDR on, a start runs nothing for it");
        Fake("""{"ready": false}""");
        Check(Prepare(true) && Calls().Last() == "os_mods.py build", "an HDR start builds its plugins when they aren't ready");
        Fake("""{"ready": false, "build": "the plugin build stopped"}""");
        Check(!Prepare(true) && surface.HasPrompt, "HDR doesn't start on old plugins, and says why");
        surface.Activate("modal:yes"); Fake(); Prepare(false); Calls();
        // (a plugin HDR needs, turned off by the player: asked, and turned on only with a yes)
        bool Asked(string answer)
        {
            surface.HdrLaunch = true;
            try { var start = Ask("PrepareExternalChanges", true, false); Wait(() => surface.HasPrompt || start.IsCompleted); Check(surface.HasPrompt, "HDR: a plugin turned off by hand is asked about"); surface.Activate(answer); return Answer(start); }
            finally { surface.HdrLaunch = false; }
        }
        Fake("""{"off": ["smashline"]}""");
        Check(!Asked("modal:no") && !Calls().Contains("os_mods.py hdr-turn-on") && !surface.HasPrompt, "HDR: with a no it isn't started, and the plugin stays off");
        Check(Asked("modal:yes") && Calls().SequenceEqual(["os_mods.py hdr-only on", "os_mods.py hdr-ready", "os_mods.py hdr-turn-on", "os_mods.py hdr-ready"]), "HDR: with a yes the plugin is turned on for HDR, and it starts");
        Fake(); Prepare(false); Calls();

        var environment = typeof(MainWindow).GetMethod("WithHdr", Hidden)!;
        IReadOnlyDictionary<string, string>? With() => (IReadOnlyDictionary<string, string>?)environment.Invoke(window, [null]);
        surface.HdrLaunch = true;
        Check(With()!["SSBU_NET_PROTOCOL"] == "2" && surface.LaunchMode == "mods", "an HDR start plays on HDR's netplay version");
        surface.PrivatePlay = new(); Check(With() == null, "an HDR private room keeps the players' netplay version");
        surface.PrivatePlay = null; surface.HdrLaunch = false;
        Check(With() == null, "other starts keep their netplay version");
        if (OperatingSystem.IsLinux())
        {   // (the whole start, with a stand-in for the game; on Windows the game's program can't be one)
            string script = Commands.Play(project, true).Arguments[0];
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.WriteAllText(script, "echo \"PROTOCOL=${SSBU_NET_PROTOCOL-none}\"\necho \"[gfx] window ready (stand-in)\"\n");
            // (a start looks first whether what the game needs is there: Core/GameFiles.cs)
            foreach (string file in new[] { project.GameExecutable, At("data.arc"), At("dump", "modules", "romfs.cfg") }) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, file.EndsWith("romfs.cfg") ? At("data.arc") + "\n0\n" : "stand-in"); }
            string log = At("build", "opensmash-play.log");
            Do("hdr:play");
            Check(File.ReadAllText(log).Contains("PROTOCOL=2") && Calls().SequenceEqual(["os_mods.py hdr-only on", "os_mods.py hdr-ready"]), "HDR's Play starts the game in HDR's workspace, with no apply of the player's mods");
            var play = (Task)typeof(MainWindow).GetMethod("Play", Hidden)!.Invoke(window, null)!; Wait(() => play.IsCompleted); play.GetAwaiter().GetResult();
            Check(File.ReadAllText(log).Contains("PROTOCOL=none") && Calls().First() == "os_mods.py hdr-only off", "the next Play is without HDR");
        }

        // ---- HDR's folders are not among the player's mods (by-hand: put there above) ----
        foreach (string m in HdrInstall.Folders.Append("My Skin")) Directory.CreateDirectory(At("mods", m));
        string Row(string name) => $$"""{"name": "{{name}}", "title": "{{name}}", "enabled": false}""";
        string listed = "{\"mods\": [" + string.Join(", ", new[] { "hdr", "hdr-assets", "hdr-stages", "hdr-motion", "by-hand", "My Skin" }.Select(Row)) + "]}";
        surface.SetMods(listed);
        Check(surface.InstalledMods().Keys.Order().SequenceEqual(["by-hand", "My Skin"]), "HDR's folders are not in Your mods, also when older tools list them");
        var saved = typeof(ClassicSurface).GetMethod("ShowSavedMods", Hidden)!;
        Put(listed.Replace("\"title\": \"My Skin\"", "\"title\": \"Saved title\""), "build", "work", "launcher_mods.json"); saved.Invoke(surface, [project]);
        Check(surface.InstalledMods().Keys.Order().SequenceEqual(["by-hand", "My Skin"]) && surface.ModFoldersOf("", "").Length == 0
            && ((IEnumerable<object>)typeof(ClassicSurface).GetField("_mods", Hidden)!.GetValue(surface)!).Any(m => (string)m.GetType().GetField("Title")!.GetValue(m)! == "Saved title"), "the list from the last time still shows at once with HDR installed");
        File.Delete(At("build", "work", "launcher_mods.json")); saved.Invoke(surface, [project]);
        Check(surface.InstalledMods().Keys.Order().SequenceEqual(["by-hand", "My Skin"]), "nor in the list before the first check");
        Put("""{"schema": 1, "default": "p1", "presets": [{"id": "p1", "name": "Old", "mods": ["hdr", "My Skin", "hdr-assets"]}]}""", "config", "launch_presets.json");
        Check(surface.PresetsReload().Find("p1").Mods.SequenceEqual(["My Skin"]), "a preset that had HDR's folders keeps the other mods");
        File.Delete(At("config", "launch_presets.json")); surface.PresetsReload();
        Directory.Delete(At("mods", "My Skin")); surface.SetMods("{\"mods\": []}");
        File.Move(At("dump", "hdr", "installed.json"), At("dump", "hdr", "away.json"));
        surface.SetMods(listed); Check(surface.InstalledMods().ContainsKey("hdr"), "without HDR installed a folder of that name is a mod like any other");
        File.Move(At("dump", "hdr", "away.json"), At("dump", "hdr", "installed.json")); surface.SetMods("{\"mods\": []}"); surface.HdrFiles!.Forget();

        // ---- uninstall ----
        Fake("""{"remove": "a file is in use"}""");
        Do("hdr:uninstall"); Check(surface.HasPrompt && Calls().Length == 0, "Uninstall asks first");
        surface.Activate("modal:yes"); Wait(() => !surface.OperationRunning && surface.HasPrompt);
        Check(surface.HdrStatus().Phase == HdrPhase.Ready, "an uninstall that failed says so and HDR stays");
        surface.Activate("modal:yes"); Fake(); Calls();
        Do("hdr:uninstall"); surface.Activate("modal:yes"); Wait(() => !surface.OperationRunning);
        Check(surface.HdrStatus().Phase == HdrPhase.NotInstalled && Calls().SequenceEqual(["hdr.py remove", "os_mods.py apply"]), "Uninstall removes HDR, then applies the player's mods again");
        surface.HdrSupported = false; Check(Card().Length == 0, "HDR's card offers nothing where it isn't supported");
        window.Close();
    }
}
