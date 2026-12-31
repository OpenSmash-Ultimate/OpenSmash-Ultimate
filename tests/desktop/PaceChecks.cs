using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// How often the window is painted (Visuals/Pace.cs): every frame while something happens, next to never once it rests.
static class PaceChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "pace-checks");
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        window.Show(); window.Activate(); var s = window.Surface;
        var woken = typeof(ClassicSurface).GetField("_wokenAt", Any)!;
        int Painted(double seconds)
        {   // (the test's own screen: 60 frames a second)
            int before = s.Painted; var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); s.PollMenuPads(); Thread.Sleep(10); }   // (the pads by hand: at rest no timer goes off here)
            return s.Painted - before;
        }
        void Rest() { woken.SetValue(s, (double)woken.GetValue(s)! - 60); Painted(.2); }
        try
        {
            s.Navigate("play"); int moving = Painted(1);
            Check(moving > 8, $"a page that opens is painted all the while ({moving} times in a second)");
            Rest(); int resting = Painted(1.5);
            Check(resting <= 1, $"a page that nobody touches is hardly painted ({resting} times in a second and a half)");
            var at = new Avalonia.Point(640, 700); window.MouseMove(at); Painted(.3); Rest(); int still0 = Painted(.5); window.MouseMove(at); window.MouseMove(at); int same = Painted(.5); window.MouseMove(at + new Avalonia.Vector(4, 0)); int moved = Painted(.5);
            Check(still0 + same <= 1 && moved > 4, $"a move of the mouse that nobody made does not wake it, a real one does ({same}, {moved})"); Rest();
            s.Navigate("settings"); int woke = Painted(.5);
            Check(woke > 4, $"it moves again at once ({woke} times in half a second)");
            var pads = new PadMenuChecks.FakePads(); pads.List.Add(new OpenSmash.Launcher.PadDevice(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801"));
            s.PadSourceFactory = () => pads; typeof(ClassicSurface).GetMethod("DropMenuPads", Any)!.Invoke(s, []); s.Navigate("play"); Painted(1.2);
            foreach (string control in new[] { "dpright", "dpdown" })
            {
                Rest(); int still = Painted(1);
                pads.Held.Add(control); int pressed = Painted(.5); pads.Held.Clear(); Painted(.1);
                Check(still <= 1 && pressed > 4, $"a controller wakes it at once ({control}: {still} times in the second before, {pressed} in the half second after)");
            }
            s.InvalidateVisual(); int used = s.MenuPadsWait(); Rest(); int idle = s.MenuPadsWait();
            void Pads(PadMenuChecks.FakePads of) { s.PadSourceFactory = () => of; typeof(ClassicSurface).GetMethod("DropMenuPads", Any)!.Invoke(s, []); Painted(.2); }
            Pads(new()); int none = s.MenuPadsWait(); Pads(pads);
            Check(used == 16 && idle == 32 && none == 250, $"the controllers are read every frame in use, less at rest, and next to never without one ({used}, {idle}, {none} ms)");
            s.Navigate("remap"); Painted(1); Rest(); int quiet = Painted(1); pads.L = (12000, 0); int stirred = Painted(.4); pads.L = (0, 0);
            Check(quiet <= 1 && stirred > 3, $"the button layout wakes when a stick moves ({quiet}, {stirred})"); pads.L = (780, 0); Painted(.3); Rest();
            int trembling = 0; for (int i = 0; i < 16; i++) { pads.L = (i % 2 == 0 ? 980 : 620, 0); trembling += Painted(.06); } pads.L = (0, 0);
            Check(trembling <= 1, $"but not when a worn one trembles ({trembling})");
            // (files: counted over painting alone, not by the clock)
            void Frames(int n) { for (int i = 0; i < n; i++) { s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(DispatcherPriority.Input); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
            s.StopMenuPads(); int from = s.Painted, looks = PadFile.Looked; Frames(20); int frames = s.Painted - from; looks = PadFile.Looked - looks; s.StartMenuPads();
            Check(frames >= 10 && looks <= frames * 6, $"the controls page looks at its file a few times a frame, not for each button ({looks} times in {frames} frames)");
            int asked = 0; var pending = s.ShadersPending; s.ShadersPending = () => { asked++; return pending(); };
            s.Navigate("settings"); Frames(5); asked = 0; from = s.Painted; Frames(20); frames = s.Painted - from; s.ShadersPending = pending;
            Check(frames >= 10 && asked <= 2, $"Settings does not read the shaders' files for every frame ({asked} times in {frames})"); s.Navigate("play");
            // (asked, not waited for: without a real screen nothing slows the frames down, and they would never end)
            double Pace() => (double)typeof(ClassicSurface).GetMethod("Pace", Any)!.Invoke(s, null)!;
            void Since(double seconds) => woken.SetValue(s, (double)typeof(ClassicSurface).GetProperty("Now", Any)!.GetValue(s)! - seconds);
            Since(.5); Check(Pace() == 0, "what has just been touched moves at the screen's pace");
            Since(5); WindowFrame.UseCard(true); double floats = Pace(); WindowFrame.UseCard(false); Check(floats is > 0 and < .02 && Pace() is > .03 and < .04, "what floats goes on at 60 frames a second at most, and at 30 without a graphics card");
            Since(60); typeof(ClassicSurface).GetMethod("KeepsMoving", Any)!.Invoke(s, null);
            Check(Pace() is > 0 and < .04, "a bar that runs by itself goes on when the page rests"); typeof(ClassicSurface).GetField("_movesAt", Any)!.SetValue(s, -9.0);
            // (SSBU Arena's install, its shaders too: the light over its tile passes at 60 frames a second, or is not there at all)
            var moves = typeof(ClassicSurface).GetField("_movesAt", Any)!; var arena = s.Arena.State; bool plain = s.Plain;
            double Install(bool card, bool slowPc, string phase)
            {
                s.Arena.State = OpenSmash.Core.Arena.ArenaCard.Begin(arena, "install", new() { Phase = phase, Percent = 40 });
                WindowFrame.UseCard(card); typeof(ClassicSurface).GetProperty("Plain", Any)!.SetValue(s, slowPc); Since(60); moves.SetValue(s, -9.0);
                using var paper = new Bitmap(200, 100); using var g = Graphics.FromImage(paper);
                typeof(ClassicSurface).GetMethod("WorkingLight", Any)!.Invoke(s, [g, new[] { (0f, 0f), (200f, 0f), (200f, 100f), (0f, 100f) }, 40f, false]); return Pace();
            }
            foreach (string phase in new[] { "build", "shaders" })
            {
                double seen = Install(true, false, phase), byProcessor = Install(false, false, phase); bool lit = (double)moves.GetValue(s)! > 0; double slowly = Install(true, true, phase);
                Check(seen is > .016 and < .017 && byProcessor == .5 && slowly == .5 && !lit && (double)moves.GetValue(s)! < 0, $"Ranked, {phase}: the light moves at 60 frames a second, and is left out where the page is painted twice a second ({seen:0.000}, {byProcessor}, {slowly})");
            }
            Install(true, false, "build"); moves.SetValue(s, -9.0); Check(Pace() == .5, "Ranked: with nothing that moves the page rests beside the install");
            s.Arena.State = arena; WindowFrame.UseCard(false); typeof(ClassicSurface).GetProperty("Plain", Any)!.SetValue(s, plain); moves.SetValue(s, -9.0);
            var running = typeof(ClassicSurface).GetField("_running", Any)!; var installer = typeof(ClassicSurface).GetProperty("IsInstaller")!; running.SetValue(s, true); installer.SetValue(s, true); double left = Pace(); Since(5); double working = Pace(); WindowFrame.UseCard(true); bool plainWas = s.Plain; typeof(ClassicSurface).GetProperty("Plain", Any)!.SetValue(s, false); double goesOn = Pace(); float livelyThen = (float)typeof(ClassicSurface).GetProperty("Life", Any)!.GetValue(s)!; typeof(ClassicSurface).GetProperty("Plain", Any)!.SetValue(s, true); double slowPcToo = Pace(); typeof(ClassicSurface).GetProperty("Plain", Any)!.SetValue(s, plainWas); WindowFrame.UseCard(false); running.SetValue(s, false); installer.SetValue(s, false);
            Check(working == 1 && left == 1, "a build beside its page has the processor where that paints the page: one frame a second as soon as it is left alone");
            Check(goesOn is > .016 and < .017 && livelyThen == 1 && slowPcToo == 1, $"with a graphics card the page of a build moves on by itself, minutes long, and rests on a slow PC ({goesOn:0.000}, {livelyThen}, {slowPcToo})");
            // (the shaders are told of once a second, for minutes: neither the setup's page nor the Play page is kept awake by it)
            var gate = new ShaderGate(root); gate.Answered(new("running", 1, 100, 300, "", "", "", 0, 1), DateTime.UtcNow); var gateOf = s.ShaderGate; s.ShaderGate = () => gate;
            void Told(int from, int n, bool moves) { for (int i = 0; i < n; i++) { gate.Answered(new("running", moves ? from + i : from, 100, 300 - (moves ? i : 0) * 10, "", "", "", 0, from + i + 2), DateTime.UtcNow); s.ShowShaderProgress(); s.SetupShaders(); Painted(.5); } }
            s.ShowShaderProgress(); Painted(.5); Rest(); from = s.Painted; Told(2, 4, false); int same2 = s.Painted - from; from = s.Painted; Told(10, 4, true); int counted = s.Painted - from;
            Check(same2 <= 2 && counted is >= 3 and <= 6, $"Play page: shaders being prepared are painted with each new number and not between ({same2}, {counted} in 2 s each)");
            typeof(ClassicSurface).GetProperty("SetupWaits")!.SetValue(s, true); installer.SetValue(s, true); s.SetupShaders(); Painted(.5); Rest(); from = s.Painted; Told(20, 6, true); int prepared = s.Painted - from;
            Check(prepared <= 4 && s.SetupWaits, $"setup page: shaders being prepared leave it at rest ({prepared} times in 3 s)");   // (its own timer does not go off here)
            gate.Answered(new("ready", 0, 0, null, "", "", "", 0, 99), DateTime.UtcNow); s.ShowShaderProgress(); bool over = s.SetupShaders(); int landed = Painted(.5); installer.SetValue(s, false); s.ShaderGate = gateOf; s.ShowShaderProgress(); Painted(3);
            Check(over && landed > 4, $"and their end wakes it ({landed} times in half a second)");
            Since(60); double rest = Pace(); s.StartingGame = true; Since(60);
            Check(rest >= 2 && Pace() == 0, "at rest there is no frame of its own; the starting screen always moves"); s.StartingGame = false;
            // (a PC that cannot keep up: frames as late as they come there, judged as if the screen had asked for them)
            object? Of(string name) => typeof(ClassicSurface).GetProperty(name, Any)!.GetValue(s); var at0 = typeof(ClassicSurface).GetField("_frameAt", Any)!; var judge = typeof(ClassicSurface).GetMethod("Judge", Any, Type.EmptyTypes)!;
            void Come(int frames, double apart) { for (int i = 0; i < frames; i++) { at0.SetValue(s, (double)Of("Now")! - apart); judge.Invoke(s, null); } }
            void Fresh() { typeof(ClassicSurface).GetField("_frames", Any)!.SetValue(s, 0); typeof(ClassicSurface).GetField("_late", Any)!.SetValue(s, 0); }
            typeof(ClassicSurface).GetField("_shownAt", Any)!.SetValue(s, (double)Of("Now")! - 10); ClassicSurface.Motion = ""; Fresh();
            s.Arena.State = OpenSmash.Core.Arena.ArenaCard.Begin(arena, "install"); Come(80, .03); Check(!s.Plain, "nor is a PC judged while it builds SSBU Arena"); s.Arena.State = arena; Fresh();
            Come(40, .008); bool quick = s.Plain; for (int i = 0; i < 10; i++) { Come(3, .008); Come(1, .06); } bool some = s.Plain; Come(40, .03); bool slow = s.Plain;
            Check(!quick && !some && slow, "only a PC whose frames nearly all come late does without what floats");
            Since(5); double still5 = Pace(); Since(.5); Check(still5 >= 2 && Pace() == 0 && (float)Of("Life")! == 0, "there a page rests as soon as its moves are done, and they still move");
            Come(120, .008); bool back = !s.Plain; Come(40, .03); Come(120, .008); Check(back && s.Plain, "it comes back once, if the PC was only busy with something else"); ClassicSurface.Motion = "full";
            byte[] About(uint maker, uint model, uint flags) { var one = new byte[312]; BitConverter.GetBytes(maker).CopyTo(one, 256); BitConverter.GetBytes(model).CopyTo(one, 260); BitConverter.GetBytes(flags).CopyTo(one, IntPtr.Size == 8 ? 304 : 292); return one; }
            Check(NoCard.Software(About(0x1414, 0x8c, 0)) && NoCard.Software(About(0x1234, 1, 2)) && !NoCard.Software(About(0x8086, 0x1916, 0)), "Windows' stand-in for a graphics card is known from a real one");
            byte[] Screen(string card, uint flags) { var one = new byte[840]; System.Text.Encoding.Unicode.GetBytes(card).CopyTo(one, 68); BitConverter.GetBytes(flags).CopyTo(one, 324); return one; }
            Check(NoCard.RealCard(Screen("AMD Radeon 780M Graphics", 5)) && !NoCard.RealCard(Screen("NVIDIA GeForce RTX 4060", 0)) && !NoCard.RealCard(Screen("Some mirror", 9)) && !NoCard.RealCard(Screen("Microsoft Basic Display Adapter", 5)) && !NoCard.RealCard(Screen("", 1)), "a screen on a real card is answer enough, without the longer question");
        }
        finally { window.Close(); }
    }
}
