using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Settings > Controls > Sticks > Calibrate (StickCalibration.cs, Visuals/StickArtwork.cs), with simulated pads and a
// clock: no controller needed.
static class StickChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    sealed class FakePads : IPadSource
    {
        public string Problem { get; set; } = "";
        public List<PadDevice> List = new();
        public (int X, int Y) L, R;
        public bool Disposed;
        public IReadOnlyList<PadDevice> Pads() => List.ToList();
        public ISet<string> Pressed(uint id) => new HashSet<string>();
        public (int X, int Y) Stick(uint id, bool right) => right ? R : L;
        public void Dispose() => Disposed = true;
    }

    static (int, int) At(double degrees, double length) =>
        ((int)Math.Round(Math.Cos(degrees * Math.PI / 180) * length * 32767), (int)Math.Round(-Math.Sin(degrees * Math.PI / 180) * length * 32767));

    // A full measurement: let go (drifting this far), then both sticks rolled round twice at this reach.
    static void Measure(StickCalibration cal, ref DateTime now, double drift, double reachLeft, double reachRight)
    {
        cal.Start(now);
        for (int i = 0; i < 20; i++) { now = now.AddSeconds(0.1); cal.Feed(now, At(i * 40, drift), (0, 0)); }
        for (int a = 0; a <= 720; a += 5) { now = now.AddSeconds(0.016); cal.Feed(now, At(a, reachLeft), At(a, reachRight)); }
    }

    public static void Run(string root)
    {
        Calibration();
        State(Path.Combine(root, "sticks"));
        Page(root);
    }

    static void Calibration()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cal = new StickCalibration();
        Check(cal.Now == StickCalibration.Step.Idle && StickCalibration.Prompt(cal.Now).StartsWith("Press Calibrate"), "sticks: idle until Calibrate");
        cal.Start(now);
        cal.Feed(now.AddSeconds(0.5), At(0, 0.02), (0, 0));
        Check(cal.Now == StickCalibration.Step.LetGo, "sticks: let go first");
        cal.Feed(now.AddSeconds(1.6), (0, 0), (0, 0));
        Check(cal.Now == StickCalibration.Step.Roll, "sticks: then roll");
        for (int a = 0; a < 180; a += 5) cal.Feed(now.AddSeconds(2), At(a, 1), At(a, 1));
        Check(cal.Now == StickCalibration.Step.Roll && cal.Covered(0) is > 0.4 and < 0.6, "sticks: half way round is not done");

        Measure(cal, ref now, 0.01, 1, 1);
        Check(cal.Now == StickCalibration.Step.Done && cal.Result("xboxone", 0) == (null, null) && cal.Result("xboxone", 1) == (null, null), "sticks: a good pad needs no changes");
        Measure(cal, ref now, 0.06, 0.9, 1);
        Check(cal.DriftPercent(0) == 6 && cal.ReachPercent(0) == 90 && cal.Result("xboxone", 0) == (9, 88) && cal.Result("xboxone", 1) == (null, null), "sticks: drift 6% -> dead zone 9; reach 90% -> outer zone 88; the right stick, fine, needs nothing");
        Measure(cal, ref now, 0.02, 0.7, 0.8);
        Check(cal.Result("ps5", 0) == (null, 68) && cal.Result("ps5", 1) == (null, 78), "sticks: each stick's own reach sets its outer zone");
        Measure(cal, ref now, 0.06, 0.995, 0.995);
        Check(cal.Result("gamecube", 0) == (null, null) && cal.Result("gamecube", 1) == (null, null), "sticks: a GameCube pad keeps its 10 / 98 when they cover it");
        Measure(cal, ref now, 0.2, 0.52, 0.6);
        Check(cal.Result("gamecube", 0) == (23, 50), "sticks: limits: outer zone 50 at least");
        // A box controller: its "stick" only ever points 8 ways, all the way out; the right one is never used.
        cal.Start(now);
        for (int i = 0; i < 20; i++) { now = now.AddSeconds(0.1); cal.Feed(now, (0, 0), (0, 0)); }
        for (int round = 0; round < 2; round++)
            for (int a = 0; a < 360; a += 45) for (int f = 0; f < 10; f++) { now = now.AddSeconds(0.016); cal.Feed(now, At(a, 1), (0, 0)); }
        Check(cal.Now == StickCalibration.Step.Roll, "sticks: a box controller's 8 directions are not all of them");
        for (int f = 0; f < 200; f++) { now = now.AddSeconds(0.016); cal.Feed(now, At(90, 1), (0, 0)); }
        Check(cal.Now == StickCalibration.Step.Done && cal.Moved(0) && !cal.Moved(1) && cal.Result("xboxone", 0) == (null, null), "sticks: ... but once no new direction comes it is done, the unused stick left out");
        Check(StickCalibration.SliderValue("default", "gamecube") == 10 && StickCalibration.SliderValue("default", "ps5") == 0 && StickCalibration.SliderValue("12%", "ps5") == 12
              && StickCalibration.DeadzoneToWrite(10, "gamecube") == null && StickCalibration.DeadzoneToWrite(12, "gamecube") == 12, "sticks: the slider starts at the saved or default dead zone; the default is not written");
        Check(StickCalibration.Percent(0, 0) == 0 && StickCalibration.Percent(At(30, 0.87).Item1, At(30, 0.87).Item2) == 87 && StickCalibration.Percent(32767, 0) == 100, "sticks: how far a stick is pushed, in percent");
        // One stick at a time: the other one is not looked at.
        cal.Start(now, 1);
        for (int i = 0; i < 20; i++) { now = now.AddSeconds(0.1); cal.Feed(now, At(i * 40, 0.3), (0, 0)); }
        for (int a = 0; a <= 720; a += 5) { now = now.AddSeconds(0.016); cal.Feed(now, At(a, 0.6), At(a, 0.9)); }
        Check(cal.Now == StickCalibration.Step.Done && cal.Stick == 1 && !cal.Moved(0) && cal.DriftPercent(0) == 0 && cal.Result("xboxone", 1) == (null, 88), "sticks: calibrating the right stick measures it alone");
        cal.Start(now); cal.Cancel();
        Check(cal.Now == StickCalibration.Step.Idle, "sticks: cancel goes back to idle");
    }

    static void State(string repo)
    {
        string config = Path.Combine(repo, "config"), file = Path.Combine(config, "controllers.ini");
        Directory.CreateDirectory(config);
        File.WriteAllText(file, "; the game's file\n[general]\nkeyboard_player = 1\n");
        var pads = new FakePads();
        string guid = "0300fa67c82d00000631000014017801";
        pads.List.Add(new PadDevice(7, "XInput Controller #1", "xboxone", guid));
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var page = new StickState(file, () => pads, () => now);
        page.Start();
        Check(page.Selected?.Id == 7 && page.Deadzone.SequenceEqual(new[] { 0, 0 }) && page.Range.SequenceEqual(new[] { 100, 100 }), "sticks: the pad chosen, nothing saved yet, the sliders on its defaults");
        Check(!File.ReadAllText(file).Contains("deadzone"), "sticks: nothing written before a change");
        page.Calibrate(0);
        for (int i = 0; i < 20; i++) { now = now.AddSeconds(0.1); pads.L = At(i * 40, 0.05); pads.R = (0, 0); page.Poll(); }
        Check(page.Cal.Now == StickCalibration.Step.Roll && page.Measuring, "sticks: let go, then roll");
        for (int a = 0; a <= 720; a += 5) { now = now.AddSeconds(0.016); pads.L = At(a, 0.92); pads.R = At(a, 1); page.Poll(); }
        string text = File.ReadAllText(file);
        Check(!page.Measuring && text.StartsWith("; the game's file\n[general]\nkeyboard_player = 1\n") &&
              text.Contains("[device " + guid + "]\n; XInput Controller #1 (xboxone)\ndeadzone = 8\nouter_zone = 90\ndeadzone_right = 0\nouter_zone_right = 100\n"), "sticks: the left stick rolled round: saved straight away in the pad's GUID section, the right one's kept, the rest of the file kept");
        Check(page.Status == "Saved." && page.Deadzone.SequenceEqual(new[] { 8, 0 }) && page.Range.SequenceEqual(new[] { 90, 100 }), "sticks: the page says what it saved, each stick's sliders on it");
        page.SetDeadzone(0, 15);
        Check(File.ReadAllText(file).Contains("deadzone = 15\nouter_zone = 90\n"), "sticks: the left Dead zone slider saves as it moves");
        page.SetRange(1, 82);
        Check(File.ReadAllText(file).Contains("outer_zone_right = 82\n") && page.Range[1] == 82 && page.Range[0] == 90, "sticks: so does the right Range slider, on its own");
        page.SetDeadzone(1, 15); page.SetRange(1, 90);
        text = File.ReadAllText(file);
        Check(!text.Contains("deadzone_right") && !text.Contains("outer_zone_right"), "sticks: a right stick set as the left needs no keys of its own");
        page.SetRange(0, 20);
        Check(page.Range[0] == StickCalibration.MinOuter, "sticks: Range stops at 50%");
        page.Calibrate(1);
        page.SetDeadzone(0, 30);
        Check(page.Deadzone[0] == 15, "sticks: no slider while measuring");
        Check(page.Cancel() && page.Cal.Now == StickCalibration.Step.Idle && !page.Cancel(), "sticks: Esc stops a measurement, once");
        page.Reset();
        text = File.ReadAllText(file);
        Check(!text.Contains("deadzone") && !text.Contains("outer_zone") && page.Deadzone.SequenceEqual(new[] { 0, 0 }) && page.Range.SequenceEqual(new[] { 100, 100 }), "sticks: reset takes the keys out again, the sliders back on the defaults");
        // Calibrating one stick leaves the other as it was, however it moves.
        page.SetRange(1, 82);
        page.Calibrate(0);
        for (int i = 0; i < 20; i++) { now = now.AddSeconds(0.1); pads.L = At(i * 40, 0.05); pads.R = At(i * 40, 0.4); page.Poll(); }
        for (int a = 0; a <= 720; a += 5) { now = now.AddSeconds(0.016); pads.L = At(a, 0.92); pads.R = At(a, 0.7); page.Poll(); }
        Check(!page.Measuring && page.Deadzone.SequenceEqual(new[] { 8, 0 }) && page.Range.SequenceEqual(new[] { 90, 82 }), "sticks: calibrating the left stick leaves the right one's values");
        page.Reset();
        // A second pad: its own section, its own values (a GameCube pad's defaults 10 / 98).
        pads.List.Add(new PadDevice(8, "GameCube Adapter Port 1", "gamecube", "03000000790000004418000000000000"));
        now = now.AddSeconds(2); page.Poll();
        page.Choose(1);
        Check(page.Selected?.Id == 8 && page.Deadzone.SequenceEqual(new[] { 10, 10 }) && page.Range.SequenceEqual(new[] { 98, 98 }), "sticks: another pad from the list: its own defaults");
        var cube = pads.List[1]; page.Calibrate(0); pads.List.RemoveAt(1); now = now.AddSeconds(1.1); page.Poll();
        Check(!page.Measuring && page.Selected?.Id == 7, "sticks: unplugged while it is measured: the measurement ends"); pads.List.Add(cube); now = now.AddSeconds(2); page.Poll(); page.Choose(1);
        page.SetDeadzone(0, 14);
        page.Choose(0);
        Check(page.Deadzone[0] == 0 && File.ReadAllText(file).Contains("[device 03000000790000004418000000000000]") && !File.ReadAllText(file).Contains("[device " + guid + "]\n; XInput Controller #1 (xboxone)\ndeadzone"), "sticks: each pad keeps its own");
        page.Stop();
        Check(pads.Disposed, "sticks: SDL closed when the page goes");
        var none = new StickState(file, () => new FakePads { Problem = "no SDL3.dll" });
        none.Start();
        Check(none.Status == "no SDL3.dll" && none.Selected == null && !none.Ready, "sticks: without SDL the page says why");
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
            surface.Navigate("sticks");   // (the old page: now the Button layout page)
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Check(surface.OnPadPage && surface.Sticks?.Selected?.Name == "Pro Controller #2", "sticks: the Button layout page has the sticks, with the pads listed");
            pads.List.Add(new PadDevice(4, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801"));
            surface.Remap!.Poll(); surface.Sticks!.Poll();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(1100); surface.Remap!.Poll(); surface.Sticks!.Poll();
            using (window.CaptureRenderedFrame()) { }
            surface.Activate("remap:pads");
            surface.FrozenTime = 10;   // (past the page's fade-in)
            surface.InvalidateVisual();
            using (var frame = window.CaptureRenderedFrame())
                if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is string padsShot && frame != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(padsShot)!);
                    frame.Save(Path.Combine(Path.GetDirectoryName(padsShot)!, "launcher-settings-sticks-pads.png"));
                }
            surface.FrozenTime = 5;
            surface.Activate("remap:pad:1");
            Check(surface.Sticks?.Selected?.Name == "XInput Controller #1" && surface.Remap?.Selected?.Name == "XInput Controller #1", "sticks: the dropdown lists the connected pads and picks one");
            surface.Activate("remap:pads");
            surface.Activate("remap:pad:0");
            window.CaptureRenderedFrame();
            surface.Activate("sticks:calibrate:0");
            Check(surface.Sticks?.Measuring == true, "sticks: CALIBRATE starts measuring");
            surface.Focus();
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Escape, Avalonia.Input.RawInputModifiers.None);
            Check(surface.OnPadPage && surface.Sticks?.Measuring == false, "sticks: Esc stops the measurement first");
            // (a picture mid-measurement: the left stick drifting, rolled most of the way round)
            pads.L = At(130, 0.88); pads.R = At(130, 0.98);
            var st = surface.Sticks!;
            var cal = st.Cal;
            var t = DateTime.UtcNow;
            st.Calibrate(0);
            cal.Feed(t, At(20, 0.05), (0, 0));
            cal.Feed(t.AddSeconds(2), (0, 0), (0, 0));
            for (int a = 0; a <= 300; a += 5) cal.Feed(t.AddSeconds(2), At(a, 0.88 + 0.02 * Math.Sin(a / 30.0)), At(a, 0.98));
            st.Poll();
            surface.FrozenTime = 10;   // (past the page's fade-in)
            surface.InvalidateVisual();
            using (var frame = window.CaptureRenderedFrame())
                if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is string shot && frame != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(shot)!);
                    frame.Save(Path.Combine(Path.GetDirectoryName(shot)!, "launcher-settings-sticks.png"));
                }
            surface.Activate("nav:back");
            Check(surface.InColumn && surface.Sticks?.Measuring != true, "sticks: back returns to the categories");

            // Arrows and Enter work the buttons, as on the remap page.
            void Key(Avalonia.Input.PhysicalKey key) { window.KeyPressQwerty(key, Avalonia.Input.RawInputModifiers.None); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            Action("settings:remap");
            using (window.CaptureRenderedFrame()) { }
            surface.Focus();
            surface.Activate("sticks:open"); using (window.CaptureRenderedFrame()) { }
            void To(string id) { surface.Activate("remap:set:LSTICK"); surface.Remap!.CancelCapture(); typeof(OpenSmash.Visuals.ClassicSurface).GetField("_remapFocus", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(surface, id); }
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            To("remap:set:LSTICK");
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            Check(surface.RemapFocus == "sticks:calibrate:0", "sticks: Down from the left stick's button: its Calibrate (" + surface.RemapFocus + ")");
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            Check(surface.RemapFocus == "sticks:dz:0", "sticks: then its Dead zone (" + surface.RemapFocus + ")");
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            Check(surface.RemapFocus == "sticks:range:0", "sticks: its Range under it (" + surface.RemapFocus + ")");
            Key(Avalonia.Input.PhysicalKey.ArrowUp);
            int before = surface.Sticks!.Deadzone[0];
            Key(Avalonia.Input.PhysicalKey.Enter); Key(Avalonia.Input.PhysicalKey.ArrowRight); Key(Avalonia.Input.PhysicalKey.ArrowRight); Key(Avalonia.Input.PhysicalKey.Escape);
            Check(surface.OnPadPage && surface.RemapFocus == "sticks:dz:0" && surface.Sticks!.Deadzone[0] == before, "sticks: a slider that was chosen is put back by Esc, which stays on the page");
            Key(Avalonia.Input.PhysicalKey.Enter); Key(Avalonia.Input.PhysicalKey.ArrowRight);
            Check(surface.RemapFocus == "sticks:dz:0" && surface.Sticks!.Deadzone[0] == before + 1 && surface.Sticks!.Deadzone[1] == 0, "sticks: Up from its Range: back on the left Dead zone slider, Right moves it alone (" + surface.RemapFocus + ")");
            var heard = new List<MenuSound>(); (MenuSounds.Heard, surface.WipeWhenFrozen) = (heard.Add, true);
            try
            {
                for (int i = 0; i <= before; i++) { surface.FrozenTime += .2; Key(Avalonia.Input.PhysicalKey.ArrowLeft); }
                Check(surface.Sticks!.Deadzone[0] == 0 && heard.Count == before + 1 && heard.All(h => h == MenuSound.Step), "sticks: each step of a slider is heard");
                heard.Clear(); Key(Avalonia.Input.PhysicalKey.ArrowLeft);
                Check(surface.Sticks!.Deadzone[0] == 0 && heard.SequenceEqual([MenuSound.Edge]), "sticks: at its end there is the nudge");
                for (int i = 0; i <= before; i++) Key(Avalonia.Input.PhysicalKey.ArrowRight);
            }
            finally { (MenuSounds.Heard, surface.WipeWhenFrozen) = (_ => { }, false); }
            Key(Avalonia.Input.PhysicalKey.Enter);
            // (dragged: shown at once, written when it is let go)
            string written = File.ReadAllText(ini);
            surface.Sticks!.SetDeadzone(0, before + 9, save: false);
            Check(surface.Sticks.Deadzone[0] == before + 9 && File.ReadAllText(ini) == written, "sticks: a slider being dragged is not written yet");
            surface.Sticks.Drop();
            Check(File.ReadAllText(ini) != written, "sticks: letting go of it writes it");
            Key(Avalonia.Input.PhysicalKey.ArrowUp);
            Key(Avalonia.Input.PhysicalKey.Enter);
            Check(surface.Sticks?.Measuring == true && surface.Sticks.Cal.Stick == 0, "sticks: Enter presses Calibrate: the left stick measured");
            Key(Avalonia.Input.PhysicalKey.Escape);
            Key(Avalonia.Input.PhysicalKey.Escape); Check(surface.OnPadPage && !surface.InColumn && surface.RemapFocus == "sticks:open", "sticks: Esc stops it, then closes the sticks (" + surface.RemapFocus + ")");
            Key(Avalonia.Input.PhysicalKey.Escape); Check(surface.InColumn, "sticks: then goes back");
        }
        finally
        {
            window.Close();
            if (saved == null) File.Delete(ini); else File.WriteAllText(ini, saved);
            if (!built) File.Delete(project.GameExecutable);
        }
    }
}
