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
        Check(cal.Now == StickCalibration.Step.Done && cal.Result("xboxone") == (null, null), "sticks: a good pad needs no changes");
        Measure(cal, ref now, 0.06, 0.9, 1);
        Check(cal.DriftPercent(0) == 6 && cal.ReachPercent(0) == 90 && cal.Result("xboxone") == (9, 88), "sticks: drift 6% -> dead zone 9; reach 90% -> outer zone 88");
        Measure(cal, ref now, 0.02, 0.7, 0.8);
        Check(cal.Result("ps5") == (null, 68), "sticks: the shorter stick's reach decides the outer zone");
        Measure(cal, ref now, 0.06, 0.995, 0.995);
        Check(cal.Result("gamecube") == (null, null), "sticks: a GameCube pad keeps its 10 / 98 when they cover it");
        Measure(cal, ref now, 0.2, 0.52, 0.6);
        Check(cal.Result("gamecube") == (23, 50), "sticks: limits: outer zone 50 at least");
        cal.Start(now); cal.Cancel();
        Check(cal.Now == StickCalibration.Step.Idle, "sticks: cancel goes back to idle");
        Check(StickCalibration.Saved(null, null).Contains("no changes") && StickCalibration.Saved(9, null) == "Saved. Dead zone 9%, outer zone default.", "sticks: what Save wrote, in one line");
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
        Check(page.Selected?.Id == 7 && page.SavedValues() == ("default", "default"), "sticks: the pad chosen, nothing saved yet");
        page.Save();
        Check(!File.ReadAllText(file).Contains("deadzone"), "sticks: Save does nothing before a measurement");
        page.Calibrate();
        for (int i = 0; i < 20; i++) { now = now.AddSeconds(0.1); pads.L = At(i * 40, 0.05); pads.R = (0, 0); page.Poll(); }
        Check(page.Cal.Now == StickCalibration.Step.Roll && page.Measuring, "sticks: let go, then roll");
        for (int a = 0; a <= 720; a += 5) { now = now.AddSeconds(0.016); pads.L = At(a, 0.92); pads.R = At(a, 1); page.Poll(); }
        Check(page.Cal.Now == StickCalibration.Step.Done && !page.Measuring, "sticks: both rolled round: done");
        page.Save();
        string text = File.ReadAllText(file);
        Check(text.StartsWith("; the game's file\n[general]\nkeyboard_player = 1\n") &&
              text.Contains("[device " + guid + "]\n; XInput Controller #1 (xboxone)\ndeadzone = 8\nouter_zone = 90\n"), "sticks: dead zone and outer zone in the pad's GUID section, the rest kept");
        Check(page.SavedValues() == ("8%", "90%") && page.Status == "Saved. Dead zone 8%, outer zone 90%.", "sticks: the page says what it saved");
        page.Calibrate();
        Check(page.Cancel() && page.Cal.Now == StickCalibration.Step.Idle && !page.Cancel(), "sticks: Esc stops a measurement, once");
        page.Reset();
        text = File.ReadAllText(file);
        Check(!text.Contains("deadzone =") && !text.Contains("outer_zone =") && page.SavedValues() == ("default", "default"), "sticks: reset takes the keys out again");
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
            Action("settings:sticks");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Check(surface.CurrentView == "sticks" && surface.Sticks?.Selected?.Name == "Pro Controller #2", "sticks: settings:sticks opens the page with the pads listed");
            window.CaptureRenderedFrame();
            surface.Activate("sticks:calibrate");
            Check(surface.Sticks?.Measuring == true, "sticks: CALIBRATE starts measuring");
            surface.Focus();
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Escape, Avalonia.Input.RawInputModifiers.None);
            Check(surface.CurrentView == "sticks" && surface.Sticks?.Measuring == false, "sticks: Esc stops the measurement first");
            // (a picture mid-measurement: the left stick drifting, rolled most of the way round)
            pads.L = At(130, 0.88); pads.R = At(130, 0.98);
            var st = surface.Sticks!;
            var cal = st.Cal;
            var t = DateTime.UtcNow;
            st.Calibrate();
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
            Check(surface.CurrentView == "settings" && surface.Sticks == null && pads.Disposed, "sticks: back returns to settings and closes SDL");

            // Arrows and Enter work the buttons, as on the remap page.
            void Key(Avalonia.Input.PhysicalKey key) { window.KeyPressQwerty(key, Avalonia.Input.RawInputModifiers.None); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            Action("settings:sticks");
            using (window.CaptureRenderedFrame()) { }
            surface.Focus();
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            Key(Avalonia.Input.PhysicalKey.ArrowDown);
            Check(surface.RemapFocus == "sticks:calibrate", "sticks: Down reaches CALIBRATE");
            Key(Avalonia.Input.PhysicalKey.Enter);
            Check(surface.Sticks?.Measuring == true, "sticks: Enter presses it");
            Key(Avalonia.Input.PhysicalKey.Escape);
            Key(Avalonia.Input.PhysicalKey.Escape);
            Check(surface.CurrentView == "settings", "sticks: Esc twice goes back");
        }
        finally
        {
            window.Close();
            if (saved == null) File.Delete(ini); else File.WriteAllText(ini, saved);
            if (!built) File.Delete(project.GameExecutable);
        }
    }
}
