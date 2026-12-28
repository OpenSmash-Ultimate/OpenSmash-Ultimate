using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// --setup-weight: what the setup pages take from the processor in a real window (about 80 s; it has to stay in front). A build runs
// for up to hours beside this window and needs the processor itself. A measurement for a person to read, not a check.
static class SetupWeight
{
    public static void Run()
    {
        var thread = new Thread(Measure);
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
    }

    static void Measure()
    {
        string root = Path.Combine(Path.GetTempPath(), "OpenSmash setup weight " + Guid.NewGuid().ToString("N"));
        foreach (string d in new[] { "tools", "runtime" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        MenuSounds.Heard = _ => { };
        AppBuilder.Configure<App>().UsePlatformDetect().With(OpenSmash.Program.OwnFont).SetupWithoutStarting();
        var first = new MainWindow(["--first-run"], root, enableBackgroundActions: false); var setup = new MainWindow(["--project", root], root, enableBackgroundActions: false);
        using var stop = new CancellationTokenSource(); var self = Process.GetCurrentProcess();
        async Task Scene(string name, ClassicSurface s, double wait, double seconds, Action<int>? every = null, int apart = 100)
        {
            var clock = Stopwatch.StartNew(); int i = 0, painted = 0; TimeSpan used = default; double from = 0;
            for (; clock.Elapsed.TotalSeconds < wait + seconds; i++)
            {
                if (from == 0 && clock.Elapsed.TotalSeconds >= wait) { self.Refresh(); (painted, used, from) = (s.Painted, self.TotalProcessorTime, clock.Elapsed.TotalSeconds); }
                every?.Invoke(i); await Task.Delay(apart);
            }
            self.Refresh(); double took = clock.Elapsed.TotalSeconds - from;
            Console.WriteLine($"{name,-34} {(s.Painted - painted) / took,6:0.0} frames a second   {(self.TotalProcessorTime - used).TotalSeconds / took * 100,6:0.0} % of one core");
        }
        async void Go()
        {
            try
            {
                first.Show(); first.Activate(); await Task.Delay(2500); var s = first.Surface;
                await Scene("folder, just opened", s, 0, 3); await Scene("folder, left alone", s, 14, 4);
                s.StartBootstrap(); await Scene("download", s, 2, 4, i => s.BootstrapProgress(new BootstrapProgress("download", i * 900_000L, 90_000_000)));
                first.Hide(); setup.Show(); setup.Activate(); await Task.Delay(1500); s = setup.Surface;
                s.BeginInstall(); for (int n = 1; n < 9; n++) s.ReceiveInstallLine($"[{n}/9] Step {n}"); s.ReceiveInstallLine("[9/9] Build the game");
                void Line(int i) { if (i % 10 == 0) s.ReceiveInstallLine($"[####--------------------------]  {15 + i / 40}%  about 25 min left  (compiling the game: {1200 + i} of 2,660 files)"); }
                await Scene("build, just started", s, .5, 2, Line); await Scene("build, 2 to 7 s later", s, 1.5, 5, Line); await Scene("build, left alone", s, 6, 5, Line);
                // (as MainWindow.GateTick tells it, once a second)
                var gate = new ShaderGate(root); void Shaders(int i) { if (i % 10 != 0) return; gate.Answered(new("running", 100 + i, 1000, 300 - i / 10, "", "", "", 0, i + 1), DateTime.UtcNow); s.ShowShaderProgress(); s.SetupShaders(); }
                string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");   // (else the build has failed)
                s.ShaderGate = () => gate; Shaders(0); s.EndInstall(0); await Scene("shaders, setup page left alone", s, 4, 5, Shaders);
                var play = new MainWindow([], root, enableBackgroundActions: false); setup.Hide(); play.Show(); play.Activate(); s = play.Surface; s.ShaderGate = () => gate; s.Navigate("play");
                await Scene("shaders, Play page left alone", s, 15, 5, Shaders); play.Close();
            }
            catch (Exception error) { Console.WriteLine(error); }
            finally { stop.Cancel(); }
        }
        try { Dispatcher.UIThread.Post(Go); Dispatcher.UIThread.MainLoop(stop.Token); }
        finally { MenuSounds.Heard = _ => { }; first.Close(); setup.Surface.EndInstall(1); setup.Close(); try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
