using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The controller remap page (main's test_launcher_settings.cs Profiles/Remap), with simulated pads: no controller needed.
static class RemapChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    sealed class FakePads : IPadSource
    {
        public string Problem { get; set; } = "";
        public List<PadDevice> List = new();
        public HashSet<string> Held = new();
        public bool Disposed;
        public IReadOnlyList<PadDevice> Pads() => List.ToList();
        public ISet<string> Pressed(uint id) => new HashSet<string>(Held);
        public void Dispose() => Disposed = true;
    }

    /// <summary>the first page, before a folder is chosen (29/12: on a Mac it wrote a crash log): a source of pads on every
    /// system, with a reason when there is none, never an error</summary>
    public static void NoFolder(string root)
    {
        string none = Path.Combine(root, "no project here"); Directory.CreateDirectory(none); if (OpenSmash.Core.Project.IsProject(none)) throw new Exception("not the case to look at");
        foreach (string at in new[] { none, Path.Combine(root, "gone"), AppContext.BaseDirectory })
            using (var pads = PadSources.ForProject(at)) Check(pads.Problem != "" || pads.Pads().Count >= 0, "remap: controllers with no OpenSmash folder: " + (pads.Problem == "" ? "read" : "a reason"));
        var window = new MainWindow([], none, enableBackgroundActions: false); window.Show(); var s = window.Surface;
        try
        {   // (the window's own way to them, without the tests' pads)
            s.FrozenTime = 5; for (int i = 0; i < 3; i++) { s.FrozenTime += 2; s.PollMenuPads(); }
            Check(true, "remap: the first page reads the controllers without a folder");
        }
        finally { s.StopMenuPads(); window.Close(); }
    }

    public static void Run(string root)
    {
        NoFolder(root);
        Profiles();
        Fit();
        State(Path.Combine(root, "remap"));
        Page(root);
        using (var missing = new SdlPadSource(Path.Combine(root, "nowhere", "SDL3.dll"), root))
            Check(missing.Problem != "" && missing.Pads().Count == 0, "remap: no SDL3: a reason, no pads");
        using (var missing2 = new Sdl2PadSource(Path.Combine(root, "nowhere", "libSDL2-2.0.so.0"), root))
            Check(missing2.Problem != "" && missing2.Pads().Count == 0, "remap: no SDL2: a reason, no pads");
        Check(Sdl2PadSource.TypeName(2) == "xboxone" && Sdl2PadSource.TypeName(7) == "ps5" && Sdl2PadSource.TypeName(5) == "switchpro" && Sdl2PadSource.TypeName(0) == "standard",
              "remap: SDL2 types named as hle_pad.c's sdl2_type");
        Check(PadSources.GuidText(0x0807060504030201, 0x100f0e0d0c0b0a09) == "0102030405060708090a0b0c0d0e0f10", "remap: GUID text as SDL_GUIDToString writes it");
        // (a real SDL, when one is given: it loads and lists the pads, none needed)
        string? sdl = Environment.GetEnvironmentVariable("LAUNCHER_TEST_SDL_DIR");
        if (!string.IsNullOrEmpty(sdl))
        {
            using var real = PadSources.ForProject(sdl);
            Check(real.Problem == "", "remap: the game's SDL loads: " + real.Problem);
            var list = real.Pads();
            Console.WriteLine($"SDL lists {list.Count} pad(s): " + string.Join("; ", list.Select(p => $"{p.Name} ({p.Type}, GUID {p.Guid})")));
            foreach (var p in list) Check(p.Guid.Length == 32, "remap: GUID as SDL writes it");
        }
    }

    static void Profiles()
    {
        string ini = "[general]\nkeyboard_player = 1\n[device default]\ndpad_moves = off\n" +
                     "[device XInput  Controller #1]   ; the menu's\nA = leftshoulder\n[device xboxone]\nB = north\nrumble = 50 # half\n";
        var all = PadProfile.Sections(ini);
        Check(all.ContainsKey("device XInput Controller #1"), "remap: a section named with a '#' is whole");
        Check(all["device xboxone"]["rumble"] == "50", "remap: '# half' is a comment");
        Check(PadProfile.Effective(ini, "guid", "XInput Controller #1", "xboxone", "A") == ("leftshoulder", "device XInput Controller #1"), "remap: name's section for this pad");
        Check(PadProfile.Effective(ini, "guid", "XInput Controller #1", "xboxone", "B") == ("north", "device xboxone"), "remap: type's section under it");
        Check(PadProfile.Effective(ini, "guid", "XInput Controller #2", "xboxone", "A").From == "", "remap: another port's name: default A");
        string g = "0300fa67c82d00000631000014017801";
        string w = PadProfile.Set(ini, PadProfile.SectionFor(g), "A", "south", "XInput Controller #1 (xboxone)");
        Check(w.StartsWith(ini) && w.EndsWith("\n[device " + g + "]\n; XInput Controller #1 (xboxone)\nA = south\n"), "remap: a new GUID section at the end, with the pad's name");
        Check(PadProfile.Effective(w, g, "XInput Controller #1", "xboxone", "A") == ("south", "device " + g), "remap: GUID's section over the name's");
        w = PadProfile.Set(w, PadProfile.SectionFor(g), "dpad_moves", "on");
        w = PadProfile.Set(w, PadProfile.SectionFor(g), "A", "east");
        Check(w.Contains("[device " + g + "]\n; XInput Controller #1 (xboxone)\nA = east\ndpad_moves = on\n"), "remap: keys replaced in place, added after the last");
        w = PadProfile.Set(w, PadProfile.SectionFor(g), "A", null);
        Check(!w.Contains("A = east") && PadProfile.Effective(w, g, "XInput Controller #1", "xboxone", "A").Value == "leftshoulder", "remap: removed: the name's again");
        Check(PadProfile.Set("x = 1\r\n", "device a", "A", "south") == "x = 1\r\n\r\n[device a]\r\nA = south\r\n", "remap: CRLF files stay CRLF");
        Check(PadProfile.NewlyPressed(new HashSet<string> { "south" }, new HashSet<string> { "south", "righttrigger" }) == "righttrigger", "remap: a newly pressed control");
        Check(PadProfile.NewlyPressed(new HashSet<string> { "south" }, new HashSet<string> { "south" }) == null, "remap: a held button does not count");
        Check(PadProfile.Buttons.All(PadProfile.Positional.ContainsKey) && PadProfile.Positional.Values.All(PadProfile.Sources.Contains), "remap: every button has a default control");
    }

    // A long pad name ran past its button into the next one: it is cut with dots to the button's width.
    static void Fit()
    {
        using var bitmap = new OpenSmash.Visuals.Bitmap(600, 100);
        using var g = OpenSmash.Visuals.Graphics.FromImage(bitmap);
        var theme = new ArtworkTheme();
        using var font = theme.Body(12, true);
        string cut = theme.FitText(g, "XBOX SERIES X CONTROLLER WITH A VERY LONG NAME", font, 1.2f, 200);
        Check(cut.EndsWith("...") && cut.StartsWith("XBOX") && theme.TextWidth(g, cut, font, 1.2f, false) <= 200, "remap: a long pad name is cut to its button");
        Check(theme.FitText(g, "PRO CONTROLLER #2", font, 1.2f, 200) == "PRO CONTROLLER #2", "remap: a short pad name is whole");
    }

    static void State(string repo)
    {
        string config = Path.Combine(repo, "config"), file = Path.Combine(config, "controllers.ini");
        Directory.CreateDirectory(config);
        File.WriteAllText(file, "; the game's file\n[general]\nkeyboard_player = 1\n");
        var pads = new FakePads();
        pads.List.Add(new PadDevice(7, "XInput Controller #1", "xboxone", "0300fa67c82d00000631000014017801"));
        pads.List.Add(new PadDevice(9, "DualSense Wireless Controller", "ps5", "050000004c050000e60c000000016800"));
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var page = new RemapState(file, () => pads, () => now);
        page.Start();
        Check(page.Selected?.Id == 7 && page.Pads.Count == 2, "remap: pads listed, the first chosen");
        page.Choose(1);
        Check(page.Selected?.Id == 9, "remap: choosing the DualSense");
        page.Choose(0);
        pads.Held.Add("south");   // (held when SET is pressed: not the answer)
        page.BeginCapture("A");
        Check(page.Capturing == "A", "remap: waiting for a press");
        page.Poll();
        Check(page.Capturing == "A", "remap: a button already held is not taken");
        pads.Held.Add("leftshoulder");
        page.Poll();
        string text = File.ReadAllText(file);
        Check(page.Capturing == null && text.Contains("[device 0300fa67c82d00000631000014017801]\n; XInput Controller #1 (xboxone)\nA = leftshoulder\n"), "remap: A = leftshoulder in the pad's GUID section");
        Check(text.StartsWith("; the game's file\n[general]\nkeyboard_player = 1\n"), "remap: the rest of the file kept");
        pads.Held.Clear();
        foreach (var (button, control) in new[] { ("B", "east"), ("ZR", "rightshoulder") })
        {
            page.BeginCapture(button); pads.Held.Add(control); page.Poll(); pads.Held.Clear();
        }
        text = File.ReadAllText(file);
        Check(text.Contains("A = leftshoulder\nB = east\nZR = rightshoulder\n"), "remap: a capture per console button, in the same section");
        page.BeginCapture("X");
        now = now.AddSeconds(9); page.Poll();
        Check(page.Capturing == null && page.Status.StartsWith("No button pressed"), "remap: a capture gives up after 8 s");
        page.BeginCapture("X");
        Check(page.CancelCapture() && page.Capturing == null, "remap: Esc cancels a capture");
        page.Toggle("dpad_moves");
        Check(File.ReadAllText(file).Contains("dpad_moves = on") && page.Effective("dpad_moves") == "on", "remap: D-pad moves on for this pad");
        page.Write("A", null);
        Check(!File.ReadAllText(file).Contains("A = leftshoulder"), "remap: A back to its default");
        // layering: default < type < name < GUID, as the game reads it
        File.AppendAllText(file, "\n[device default]\nY = south\nX = south\n[device xboxone]\nY = east\nX = east\n[device XInput  Controller #1]\nX = north\n");
        Check(PadProfile.Effective(page.IniText(), "0300fa67c82d00000631000014017801", "XInput Controller #1", "xboxone", "Y").Value == "east" &&
              PadProfile.Effective(page.IniText(), "0300fa67c82d00000631000014017801", "XInput Controller #1", "xboxone", "X").Value == "north" &&
              page.Effective("B") == "east", "remap: sections layer default < type < name < GUID");
        page.ResetPad();
        text = File.ReadAllText(file);
        Check(!text.Contains("ZR = rightshoulder") && !text.Contains("dpad_moves = on") && text.Contains("[device xboxone]\nY = east\nX = east\n") &&
              PadProfile.Effective(text, "0300fa67c82d00000631000014017801", "XInput Controller #1", "xboxone", "ZR").From == "", "remap: reset clears only the pad's own keys");
        page.BeginCapture("X"); pads.List.RemoveAt(0);
        now = now.AddSeconds(2); page.Poll();
        Check(page.Selected?.Id == 9 && page.Capturing == null, "remap: unplugged while it waits for a button: it stops waiting, and the next pad is chosen");
        page.Stop();
        Check(pads.Disposed, "remap: SDL closed when the page goes");
        var none = new RemapState(file, () => new FakePads { Problem = "no SDL3.dll" });
        none.Start();
        Check(none.Status == "no SDL3.dll" && none.Selected == null, "remap: without SDL the page says why");
    }

    static void Page(string root)
    {
        var project = new Project(root, Project.CurrentPlatform);
        bool built = project.IsBuilt;
        if (!built) { Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic test fixture"); }
        string ini = project.ConfigFile("controllers.ini");
        string? saved = File.Exists(ini) ? File.ReadAllText(ini) : null;
        var window = new MainWindow([], root, enableBackgroundActions: false);
        try
        {
            window.Show(); window.Width = 1280; window.Height = 720;
            var surface = window.Surface; surface.FrozenTime = 5;
            var pads = new FakePads();
            pads.List.Add(new PadDevice(3, "Pro Controller #2", "switchpro", "030000007e0500000920000000006800"));
            surface.PadSourceFactory = () => pads;
            surface.Navigate("settings");
            void Action(string id) => ((Task)typeof(MainWindow).GetMethod("Action", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, [id])!).GetAwaiter().GetResult();
            Action("settings:remap");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Check(surface.OnPadPage && !surface.InColumn && surface.Remap?.Selected?.Name == "Pro Controller #2", "remap: settings:remap opens the page with the pads listed");
            surface.FrozenTime = 10;
            using (var frame = window.CaptureRenderedFrame())
                if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is string shot) frame!.Save(Path.Combine(Path.GetDirectoryName(shot)!, "launcher-settings-remap.png"));
            surface.Activate("remap:set:PLUS");
            pads.Held.Add("start");
            surface.Remap!.Poll();
            Check(File.ReadAllText(ini).Contains("[device 030000007e0500000920000000006800]\n; Pro Controller #2 (switchpro)\nPLUS = start\n"), "remap: the page writes [device <GUID>] into config/controllers.ini");
            window.CaptureRenderedFrame();
            surface.Activate("nav:back");
            Check(surface.OnPadPage && surface.InColumn, "remap: back returns to the categories, the controller stays beside them");
            Action("settings:remap");
            surface.Activate("remap:set:A");
            surface.Focus();
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Escape, Avalonia.Input.RawInputModifiers.None);
            Check(surface.OnPadPage && !surface.InColumn && surface.Remap?.Capturing == null, "remap: Esc cancels the capture first");
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Escape, Avalonia.Input.RawInputModifiers.None);
            Check(surface.OnPadPage && surface.InColumn, "remap: Esc again goes back to the categories");

            // Arrows and Enter: the page had only Esc.
            void Key(Avalonia.Input.PhysicalKey key) { window.KeyPressQwerty(key, Avalonia.Input.RawInputModifiers.None); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            Action("settings:remap");
            using (window.CaptureRenderedFrame()) { }
            surface.Focus();
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            string first = surface.RemapFocus;
            Check(first != "", "remap: the first arrow shows the focus on a part of the page");
            for (int i = 0; i < 12 && surface.RemapFocus != "remap:set:ZL"; i++) Key(Avalonia.Input.PhysicalKey.ArrowUp);
            void To(string id) => typeof(OpenSmash.Visuals.ClassicSurface).GetField("_remapFocus", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(surface, id);
            // (Windows tells of a move for a pointer that rests, when the page under it has changed)
            bool ByKeys() => (bool)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_keys", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
            var rest = new Avalonia.Point(window.Width * .8, window.Height * .5); window.MouseMove(rest); To("remap:set:X"); Key(Avalonia.Input.PhysicalKey.ArrowDown); string chosen = surface.RemapFocus;
            window.MouseMove(rest); Check(ByKeys() && surface.RemapFocus == chosen, "remap: a pointer that rests does not take the highlight from the arrows");
            window.MouseMove(rest + new Avalonia.Vector(3, 0)); Check(!ByKeys(), "remap: one that moves does"); Key(Avalonia.Input.PhysicalKey.ArrowDown);
            To("remap:pads"); Key(Avalonia.Input.PhysicalKey.ArrowRight); Check(surface.RemapFocus == "remap:set:ZR", "remap: Right from the list of controllers: the shoulders beside it (" + surface.RemapFocus + ")");
            To("remap:pads"); Key(Avalonia.Input.PhysicalKey.ArrowLeft); Check(surface.RemapFocus == "remap:set:ZL" && !surface.InColumn, "remap: Left from it: the left ones (" + surface.RemapFocus + ")");
            To("remap:set:X");
            Key(Avalonia.Input.PhysicalKey.ArrowRight);
            Check(surface.RemapFocus == "remap:set:A", "remap: Right from X: A (" + surface.RemapFocus + ")");
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            Check(surface.RemapFocus == "remap:set:B", "remap: Down: B (" + surface.RemapFocus + ")");
            surface.Remap!.Write("B", "east"); surface.InvalidateVisual();
            using (window.CaptureRenderedFrame()) { }
            Key(Avalonia.Input.PhysicalKey.Delete);
            Check(!File.ReadAllText(ini).Contains("B = east") && surface.RemapFocus == "remap:set:B", "remap: Delete puts the chosen button, B, back to its default");
            Key(Avalonia.Input.PhysicalKey.Enter);
            Check(surface.Remap?.Capturing == "B", "remap: Enter waits for B's button");
            Key(Avalonia.Input.PhysicalKey.Escape);
            // (Left from the first column goes back to the categories, and Right returns to where it was)
            string Chosen() { if (surface.InColumn) Key(Avalonia.Input.PhysicalKey.ArrowRight); return surface.RemapFocus; }
            foreach (var (w, h) in new[] { (window.Width, window.Height), (1000.0, 700.0) })
            {
                var size = (window.Width, window.Height); (window.Width, window.Height) = (w, h); To("remap:set:A"); using (window.CaptureRenderedFrame()) { }
                To("remap:set:LEFT"); Key(Avalonia.Input.PhysicalKey.ArrowLeft); Check(surface.InColumn && Chosen() == "remap:set:LEFT", "remap: Left from the first column goes to the categories, Right comes back to it");
                MoveChecks.Walk(window, Chosen, $"Controls at {w:0} x {h:0}"); (window.Width, window.Height) = size;
            }
            To("remap:pads");
            using (window.CaptureRenderedFrame()) { }
            Key(Avalonia.Input.PhysicalKey.ArrowDown); Check(surface.RemapFocus == "sticks:open", "remap: Down from the list of controllers: the sticks (" + surface.RemapFocus + ")");
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            Check(surface.RemapFocus == "remap:reset" && surface.OnPadPage && !surface.InColumn, "remap: then Reset at the bottom (" + surface.RemapFocus + ")");
            Key(Avalonia.Input.PhysicalKey.Escape);
            Check(surface.OnPadPage && surface.InColumn, "remap: Esc goes back after the arrows");

            // What the game makes of a pad: by position, by its letters, or as a GameCube controller (runtime/hle_pad.c dev_configure).
            var pro = new PadLayout("", new PadDevice(1, "Pro Controller", "switchpro", "aa"));
            Check(!pro.GameCube && pro.Pressed("A", new HashSet<string> { "east" }) && pro.Shown("A") == "A" && pro.Shown("ZL") == "ZL", "remap: a Pro Controller by position");
            var cube = new PadLayout("", new PadDevice(1, "GameCube Controller Adapter", "gamecube", "bb"));
            Check(cube.GameCube && cube.Shown("A") == "A" && cube.Shown("X") == "X" && cube.Pressed("L", new HashSet<string> { "lefttrigger" }) && cube.Pressed("ZR", new HashSet<string> { "rightshoulder" }), "remap: a GameCube controller by its letters, L and R its triggers, Z the console's ZR");
            Check(!new PadLayout("[device gamecube]\nstyle = pro\n", new PadDevice(1, "GameCube Controller Adapter", "gamecube", "bb")).GameCube, "remap: style = pro makes it a Pro Controller");
            var ask = PadNames.Ask; PadNames.Forget(); (int, int) asked = default; PadNames.Ask = (v, p) => { if (p == 0x4726) asked = (v, p); return p == 0x4726 ? "Pico" : null; };
            PadDevice pico = new(1, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801"), other = new(2, "XInput Controller #2", "xbox360", "030000005e0400008e02000000007200");
            Check(PadNames.Of(pico, [pico, other]) == "Pico" && asked == (0x0738, 0x4726) && PadNames.Of(other, [pico, other]) == "XInput Controller #2", "remap: a controller that XInput has no name for goes by its own, where it has one");
            Check(PadNames.Of(pico, [pico, pico with { Id = 3, Name = "XInput Controller #3" }]) == "Pico #1" && PadNames.Of(new(4, "Pro Controller", "switchpro", pico.Guid), []) == "Pro Controller", "remap: two of the same keep their numbers, and a name that is one stays");
            PadNames.Ask = ask; PadNames.Forget();
            var xbox = new PadLayout("[device default]\nX = south\n", new PadDevice(1, "Xbox Wireless Controller", "xboxone", "dd"));
            Check(xbox.Kind == PadKind.Xbox && xbox.Itself && xbox.Has("X", "south") && !xbox.Has("X", "north"), "remap: an Xbox pad is drawn as itself, and X points at the button that presses it");
            Check(new PadLayout("", new PadDevice(1, "DualSense", "ps5", "ee")).Kind == PadKind.Sony && new PadLayout("", new PadDevice(1, "Wireless Controller", "ps4", "ff")).Kind == PadKind.SonyBlack && pro.Kind == PadKind.Pro && cube.Kind == PadKind.Cube && !cube.Itself, "remap: so are the others");
            Check(new PadLayout("[device default]\nlayout = labels\n", new PadDevice(1, "XInput Controller #1", "xbox360", "cc")).Shown("A") == "A", "remap: layout = labels: an Xbox pad's A is A");

            // No pad connected: the keyboard (KeyboardChecks.cs).
            pads.List.Clear();
            Action("settings:remap");
            using (window.CaptureRenderedFrame()) { }
            surface.Focus();
            foreach (var k in new[] { Avalonia.Input.PhysicalKey.ArrowDown, Avalonia.Input.PhysicalKey.ArrowUp, Avalonia.Input.PhysicalKey.ArrowLeft, Avalonia.Input.PhysicalKey.ArrowRight })
                Key(k);
            Check(surface.Remap?.Selected == null && surface.OnKeyboard && surface.RemapFocus.StartsWith("keys:"), "remap: no pads: the page is about the keyboard, and the arrows move there (" + surface.RemapFocus + ")");
            Key(Avalonia.Input.PhysicalKey.Escape);
            Check(surface.CurrentView == "settings", "remap: no pads: Esc goes back");
        }
        finally
        {
            window.Close();
            if (saved == null) File.Delete(ini); else File.WriteAllText(ini, saved);
            if (!built) File.Delete(project.GameExecutable);
        }
    }
}
