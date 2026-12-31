using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// --handover [large] [cycles=40] [hold=2200] [pace=timer|render|every] [draw=gpu] [wait] [watch] [fine] [menu=vanilla]: looks for the rare frame that comes late
// in a real window. A menu of Play is opened and left again and again, each time held for so many milliseconds, and everything that
// happens to each frame is written down with its time (FrameLog): the screen's frame or the timer that asked for it, the painting, the
// render thread's turn (which begins when the screen's refresh has been waited for, and ends when the frame has been handed to Windows),
// the drawing on the card. Then: how far apart the drawn frames were, and for each that came late, what went on around it.
// "pace=timer": paced by a timer, as before (Pace.cs); "render": that timer before all else that waits; "every": what floats is painted in every frame of the screen. "wait": the card's own
// work on each frame is waited for and timed (it holds the render thread, so it is a measurement of its own). "fine": Windows'
// clock in steps of 1 ms. "watch": every frame of the screen is asked for as well, as --frame-rate does to count them. A measurement for a person to read, not a check: it has no limit to pass.
static class HandoverChecks
{
    readonly record struct Event(long At, int Thread, string What);
    static readonly List<Event> Events = new(1 << 20);
    static void Note(string what) { long at = Stopwatch.GetTimestamp(); lock (Events) Events.Add(new(at, Environment.CurrentManagedThreadId, what)); }
    static string Option(string[] args, string name, string otherwise) => args.FirstOrDefault(a => a.StartsWith(name + "="))?[(name.Length + 1)..] ?? otherwise;

    public static void Run(string[] args)
    {
        if (args.FirstOrDefault(a => a.StartsWith("draw=")) is { } draw) Environment.SetEnvironmentVariable("OPENSMASH_RENDERER", draw[5..]);
        ClassicSurface.Motion = Environment.GetEnvironmentVariable("OPENSMASH_MOTION") ?? ""; ClassicSurface.Pacing = Option(args, "pace", ClassicSurface.Pacing);
        var thread = new Thread(() => Measure(args));
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
    }

    // the render thread's turns: Avalonia's loop calls one delegate for each, which is wrapped here
    static bool WrapTurns()
    {
        try
        {
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var locator = typeof(Visual).Assembly.GetType("Avalonia.AvaloniaLocator")!.GetProperty("Current", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
            var loopType = typeof(Visual).Assembly.GetType("Avalonia.Rendering.IRenderLoop")!;
            var loop = locator.GetType().GetMethod("GetService", [typeof(Type)])!.Invoke(locator, [loopType]);
            if (loop == null) return false;
            var tick = loop.GetType().GetField("_tick", Any)!; var timer = loop.GetType().GetField("_timer", Any)!.GetValue(loop)!;
            var gate = loop.GetType().GetField("_timerLock", Any)!.GetValue(loop)!; var running = loop.GetType().GetField("_running", Any)!;
            var turn = (Action<TimeSpan>)tick.GetValue(loop)!;
            Action<TimeSpan> noted = t => { Note("turn"); turn(t); Note("turn over"); };
            lock (gate) { tick.SetValue(loop, noted); if ((bool)running.GetValue(loop)!) timer.GetType().GetProperty("Tick", Any)!.SetValue(timer, noted); }
            Console.WriteLine($"render loop: {timer.GetType().Name}");
            return true;
        }
        catch (Exception e) when (e is NullReferenceException or TargetInvocationException or ArgumentException or InvalidCastException) { Console.WriteLine("the render thread's turns are not noted: " + e.Message); return false; }
    }

    [DllImport("user32.dll")] static extern bool EnumDisplaySettingsW(string? device, int mode, byte[] settings);
    [DllImport("ntdll.dll")] static extern int NtQueryTimerResolution(out uint least, out uint most, out uint now);
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    /// <summary>the refreshes a second of the screen's mode, as Windows has it set (0: not Windows)</summary>
    static int Refresh()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var mode = new byte[220]; BitConverter.GetBytes((short)220).CopyTo(mode, 68);   // (DEVMODEW: dmSize; dmDisplayFrequency at 184)
        return EnumDisplaySettingsW(null, -1, mode) ? BitConverter.ToInt32(mode, 184) : -1;
    }
    static string Clock() { if (!OperatingSystem.IsWindows()) return ""; NtQueryTimerResolution(out _, out _, out uint now); return $", Windows' clock in steps of {now / 10000.0:0.0} ms"; }

    static void Measure(string[] args)
    {
        bool large = args.Contains("large"); int cycles = int.Parse(Option(args, "cycles", "40")), hold = int.Parse(Option(args, "hold", "2200"));
        string root = Path.Combine(Path.GetTempPath(), "OpenSmash handover " + Guid.NewGuid().ToString("N"));
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(root, "display.ini"), "volume = 4\n");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        MenuSounds.Heard = _ => { };
        if (args.Contains("fine") && OperatingSystem.IsWindows()) timeBeginPeriod(1);
        var app = OpenSmash.Program.Builder();
        if (Environment.GetEnvironmentVariable("OPENSMASH_RENDERER") == "gpu") app = app.With(new X11PlatformOptions { GlxRendererBlacklist = [] });   // (Mesa's software card stands for one, as in MemoryChecks.cs)
        app.SetupWithoutStarting();
        var window = new MainWindow([], root, enableBackgroundActions: false); var s = window.Surface; using var stop = new CancellationTokenSource();
        int inactive = 0; var refreshes = new List<double>(); int[] cleared = new int[3]; TimeSpan used = default; var clock = new Stopwatch();
        void Press(Key key) { Note("key " + key); s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); }
        async void Go()
        {
            try
            {
                if (large) window.WindowState = WindowState.Maximized;
                window.Activate(); await Task.Delay(2500);
                double k = window.RenderScaling; string menu = Option(args, "menu", s.HdrSupported ? "hdr" : "vanilla");
                Console.WriteLine($"{(WindowFrame.OnCard ? "on a card" : "by the processor")}, {Environment.ProcessorCount} processors, {window.ClientSize.Width * k:0} x {window.ClientSize.Height * k:0} pixels, screen {window.Screens.Primary?.Bounds}, set to {Refresh()} Hz{Clock()}, pace '{ClassicSurface.Pacing}', menu {menu}, {cycles} times, held {hold} ms{(args.Contains("wait") ? ", the card waited for" : "")}{(args.Contains("watch") ? ", watched as --frame-rate does" : "")}{(args.Contains("fine") ? ", fine clock asked for" : "")}");
                bool turns = WrapTurns();
                typeof(ClassicSurface).GetField("_hover", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(s, "play:open:" + menu); s.InvalidateVisual(); await Task.Delay(300);
                // (once before anything is noted: the first time the pictures are made)
                Press(Key.Enter); await Task.Delay(hold); Press(Key.Escape); await Task.Delay(hold);
                lock (Events) Events.Clear();
                WindowFrame.Wait = args.Contains("wait"); FrameLog.Note = Note; for (int g = 0; g < 3; g++) cleared[g] = GC.CollectionCount(g);
                Process.GetCurrentProcess().Refresh(); used = Process.GetCurrentProcess().TotalProcessorTime; clock.Start();
                for (int i = 0; i < cycles; i++)
                {
                    refreshes.Add(Refresh()); if (!window.IsActive) inactive++;
                    Press(Key.Enter); await Task.Delay(hold); Press(Key.Escape); await Task.Delay(hold);
                }
                FrameLog.Note = null; WindowFrame.Wait = false;
                Process.GetCurrentProcess().Refresh(); Console.WriteLine($"{(Process.GetCurrentProcess().TotalProcessorTime - used).TotalSeconds / clock.Elapsed.TotalSeconds * 100:0.0} % of one processor over the whole run, {s.Painted} frames painted");
                Report(turns, refreshes, inactive, cleared, cycles);
            }
            catch (Exception error) { Console.WriteLine(error); }
            finally { stop.Cancel(); }
        }
        // ("watch": as --frame-rate counts its frames, which asks for every frame of the screen itself and posts something after each)
        void Watch(TimeSpan _) { Dispatcher.UIThread.Post(() => { }, DispatcherPriority.Loaded); window.RequestAnimationFrame(Watch); }
        try { window.Show(); if (args.Contains("watch")) window.RequestAnimationFrame(Watch); Go(); Dispatcher.UIThread.MainLoop(stop.Token); }
        finally { FrameLog.Note = null; MenuSounds.Heard = _ => { }; window.Close(); try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    static void Report(bool turns, List<double> refreshes, int inactive, int[] cleared, int cycles)
    {
        Event[] all; lock (Events) all = [.. Events];
        double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
        Console.WriteLine($"{all.Length} notes; .NET cleared up {GC.CollectionCount(0) - cleared[0]}/{GC.CollectionCount(1) - cleared[1]}/{GC.CollectionCount(2) - cleared[2]} times; the screen's mode stayed between {refreshes.Min():0} and {refreshes.Max():0} Hz{Clock()}{(inactive > 0 ? $"; NOT IN FRONT at {inactive} of {cycles}" : "")}");
        // each drawn frame: when, what asked for it (the last such note before it), and how long after the last key
        var drawn = new List<(int At, string Asked, double SinceKey, string Key)>(); string asked = "", key = ""; long keyAt = 0;
        for (int i = 0; i < all.Length; i++)
        {
            string w = all[i].What;
            if (w.StartsWith("key ")) (key, keyAt) = (w[4..], all[i].At);
            else if (w is "frame" or "paced" or "timer") asked = w;
            else if (w == "drawn" && keyAt != 0) drawn.Add((i, asked, Ms(keyAt, all[i].At), key));
        }
        var gaps = new List<(double Ms, int From, int To, string Kind, double SinceKey, string Key)>();
        for (int i = 1; i < drawn.Count; i++)
        {
            // (a frame that a key came between is not counted: the key's own work is in it)
            if (drawn[i].SinceKey < drawn[i - 1].SinceKey) continue;
            gaps.Add((Ms(all[drawn[i - 1].At].At, all[drawn[i].At].At), drawn[i - 1].At, drawn[i].At, drawn[i].Asked == "frame" ? "every frame of the screen" : "paced (what floats)", drawn[i - 1].SinceKey, drawn[i].Key));
        }
        double[] edges = [8, 12, 15, 18, 21, 25, 30, 35, 40, 50, 75, 1e9];
        foreach (var kind in gaps.GroupBy(g => g.Kind))
        {
            var of = kind.Select(g => g.Ms).Order().ToArray(); if (of.Length < 5) continue;
            Console.WriteLine($"{kind.Key}: {of.Length} frames, {of.Length / (of.Sum() / 1000):0.0} a second; apart: middle {of[of.Length / 2]:0.0} ms, slowest 5% {of[of.Length * 95 / 100]:0.0}, slowest 1% {of[of.Length * 99 / 100]:0.0}, longest {of[^1]:0.0}");
            Console.WriteLine("   ms apart, up to: " + string.Join("  ", edges.Select((e, n) => $"{(e > 1e8 ? "more" : e.ToString("0"))}: {of.Count(v => v <= e && (n == 0 || v > edges[n - 1]))}")));
        }
        // late: more than twice what is usual for its kind, and 30 ms
        var usual = gaps.GroupBy(g => g.Kind).ToDictionary(g => g.Key, g => g.Select(v => v.Ms).Order().ElementAt(g.Count() / 2));
        var late = gaps.Where(g => g.Ms > 30 && g.Ms > 2 * usual[g.Kind]).ToList();
        Console.WriteLine($"LATE (over 30 ms and twice the usual): {late.Count} in {cycles * 2} menus opened or left" + (late.Count > 0 ? $"; ms after the key: {string.Join(" ", late.Select(l => $"{l.SinceKey:0}({l.Key[..2]})"))}" : ""));
        // where the time of a turn of the render thread goes, over all of them
        if (turns)
        {
            var waited = new List<double>(); var turn = new List<double>(); var ours = new List<double>(); var after = new List<double>(); long began = 0, over = 0, drawBegan = 0, drawEnd = 0;
            foreach (var e in all)
            {
                if (e.What == "turn") { if (over != 0) waited.Add(Ms(over, e.At)); began = e.At; drawBegan = drawEnd = 0; }
                else if (e.What == "draw") drawBegan = e.At;
                else if (e.What is "drawn" or "card done") drawEnd = e.At;
                else if (e.What == "turn over" && began != 0) { over = e.At; if (drawEnd != 0) { turn.Add(Ms(began, over)); ours.Add(Ms(drawBegan, drawEnd)); after.Add(Ms(drawEnd, over)); } }
            }
            // (how long the screen's next refresh was waited for, by how many turns in a row before it had shown nothing new)
            var by = new SortedDictionary<int, List<double>>(); { long last = 0; int empty = 0; bool drew = false;
                foreach (var e in all)
                {
                    if (e.What == "turn") { if (last != 0) { int n = Math.Min(empty, 3); if (!by.TryGetValue(n, out var l)) by[n] = l = []; l.Add(Ms(last, e.At)); } drew = false; }
                    else if (e.What == "drawn") drew = true;
                    else if (e.What == "turn over") { last = e.At; empty = drew ? 0 : empty + 1; }
                } }
            string Of(List<double> v) { if (v.Count == 0) return "none"; var o = v.Order().ToArray(); return $"middle {o[o.Length / 2]:0.00}, slowest 1% {o[o.Length * 99 / 100]:0.00}, longest {o[^1]:0.00} ms"; }
            Console.WriteLine($"render thread, {turn.Count} turns that drew: whole turn {Of(turn)}; the launcher's drawing in it {Of(ours)}; after it until the turn is over (Avalonia's flush and handing over to Windows) {Of(after)}");
            Console.WriteLine($"   between turns (asleep, or waiting for the screen's refresh): {Of(waited)}; over 25 ms: {waited.Count(v => v > 25)}");
            foreach (var (n, v) in by) Console.WriteLine($"   the wait for the next turn after {(n == 0 ? "a turn that drew" : n == 3 ? "three or more turns that drew nothing" : n + " that drew nothing")}: {v.Count} times, {Of(v)}; over 10 ms: {v.Count(x => x > 10)}, over 25 ms: {v.Count(x => x > 25)}");
        }
        int ui = all.FirstOrDefault(e => e.What.StartsWith("key ")).Thread;
        foreach (var l in late.Take(Math.Max(3, 12)))
        {
            Console.WriteLine($"--- {l.Ms:0.0} ms without a frame, {l.Kind}, from {l.SinceKey:0} ms after {l.Key}. What happened (ms from the frame before; R = render thread, W = window's thread, o = another):");
            long zero = all[l.From].At; int first = l.From; while (first > 0 && Ms(all[first - 1].At, zero) < 25) first--;
            int last = l.To; while (last < all.Length - 1 && all[last + 1].What != "turn" && Ms(all[l.To].At, all[last + 1].At) < 3) last++;
            var line = new System.Text.StringBuilder();
            for (int i = first; i <= last; i++) line.Append($"{Ms(zero, all[i].At):0.0}{(all[i].Thread == ui ? "W" : all[i].Thread == all[l.From].Thread ? "R" : "o")} {all[i].What} | ");
            Console.WriteLine(line.ToString());
        }
    }
}
