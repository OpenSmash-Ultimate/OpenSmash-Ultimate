using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// --page-change: that no change from page to page gives the graphics card more before one frame than fits into it (CardPictures.cs).
// --page-change real [size=3840x2160] [hold=600] [rounds=2] [apart=4] [ui] [render] [clears] [made]: what each change costs in a real window, for a
// person to read: the longest stretch of the window's thread and of the one that draws (Linux: by their own processor time, for a machine that
// is shared), pictures made and those the card worked out itself, what .NET made and cleared. "apart=4": the card is given as much at a time as on a screen
// that shows a frame every 4 ms. "ui", "render", "clears", "made": each longer stretch, one by one.
// Linux: OPENSMASH_RENDERER=gpu, Xvfb and openbox, as --memory. Measure what is published (compiled ahead): otherwise compiling is most of a first visit.
static class PageChangeChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    readonly record struct Event(long At, long Cpu, string What, int Cleared, double Jit, long Compiled);
    [DllImport("libc")] static extern int clock_gettime(int clock, long[] to);
    [ThreadStatic] static long[]? _cpu;
    static long Cpu() { if (!OperatingSystem.IsLinux()) return Stopwatch.GetTimestamp() * 1_000_000_000L / Stopwatch.Frequency; _cpu ??= new long[2]; clock_gettime(3, _cpu); return _cpu[0] * 1_000_000_000 + _cpu[1]; }
    static readonly List<Event> Events = new(4000);
    static void Note(string what) { long at = Stopwatch.GetTimestamp(), cpu = Cpu(); lock (Events) Events.Add(new(at, cpu, what, GC.CollectionCount(0), System.Runtime.JitInfo.GetCompilationTime(true).TotalMilliseconds, System.Runtime.JitInfo.GetCompiledMethodCount(true))); }
    static string Option(string[] args, string name, string otherwise) => args.FirstOrDefault(a => a.StartsWith(name + "="))?[(name.Length + 1)..] ?? otherwise;

    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "page-change");
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        WindowFrame.UseCard(true); CardPictures.Pretend = true; CardPictures.Apart = 4;   // (a stand-in for the card that keeps the points where they are, on a screen of 240 Hz)
        try
        {
            // one picture larger than what fits before one frame
            Bitmap Page() => Bitmap.ForCard(3840, 1824, g => { for (int i = 0; i < 48; i++) using (var b = new SolidBrush(System.Drawing.Color.FromArgb(i % 5 == 0 ? 90 : 255, i * 5, 255 - i * 5, i * 37 % 256))) g.FillEllipse(b, i * 70, i * 31, 500, 380); });
            (int Turns, SkiaSharp.SKColor[] Points, long Most) Sent(double apart)
            {
                CardPictures.Apart = apart; using var page = Page(); CardPictures.Give(null); CardPictures.Want(page); int turns = 0;
                for (int k = 0; k < 2000 && CardPictures.Painted == 0; k++) Thread.Sleep(5);   // (painted beside the window)
                CardPictures.Most = 0; while (page.OnCard == null && turns < 100) { CardPictures.Give(null); turns++; }
                using var all = SkiaSharp.SKBitmap.FromImage(page.OnCard); return (turns, all.Pixels, CardPictures.Most);
            }
            var fast = Sent(4); var slow = Sent(16); using var whole = Page();
            Check(fast.Turns > 4 && fast.Most < 1_800_000, $"a page of a 4K window goes to the card in bands on a fast screen ({fast.Turns} frames, {fast.Most} points at most)");
            Check(slow.Turns == 2 && slow.Most <= 4_600_000, $"and in two at 60 frames a second ({slow.Turns}, {slow.Most} points)");
            Check(fast.Points.AsSpan().SequenceEqual(slow.Points), "the bands meet: point for point the same picture, however high they were");
            // (against the same painted in one go. With 8 processors or more it is painted in parts, one below the other, and Skia then sets single points of an
            // outline otherwise near where two parts meet: 1,681 of 7,004,160 with 16 processors, never more than 33 in a row. A band a row off would be a whole row)
            var points = whole.Native.Pixels; int differ = 0, row = 0;
            for (int y = 0, at = 0; y < 1824; y++) { int n = 0; for (int x = 0; x < 3840; x++, at++) if (points[at] != fast.Points[at]) n++; differ += n; row = Math.Max(row, n); }
            Check(differ < 7_000 && row < 192, $"and the picture as it was painted ({differ} points differ, {row} at most in one row)");
            // every change of page in a 4K window
            CardPictures.Apart = 4;
            var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 3840, Height = 2160 }; window.Show(); window.Activate(); var s = window.Surface;
            int Settle()
            {
                int left = 0;
                for (int k = 0; k < 600 && left < 4; k++) { s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); if (CardPictures.Waiting == 0) left++; else { left = 0; Thread.Sleep(3); } }
                return CardPictures.Waiting;
            }
            try
            {
                Settle(); string worst = ""; long most = 0; int waiting = 0, given = CardPictures.Held;
                foreach (string page in new[] { "news", "settings", "profile", "play" })
                {
                    CardPictures.Most = 0; s.Navigate(page); waiting += Settle(); if (CardPictures.Most > most) (most, worst) = (CardPictures.Most, page);
                }
                Check(waiting == 0 && most is > 0 and < 1_800_000, $"no change from page to page gives the card more than fits before one frame ({most} points at most, to {worst})");
            }
            finally { window.Close(); }
        }
        finally { CardPictures.Apart = null; WindowFrame.UseCard(false); CardPictures.Pretend = false; }
    }

    public static void Real(string[] args)
    {
        ClassicSurface.Motion = "full";
        int hold = int.Parse(Option(args, "hold", "600")), rounds = int.Parse(Option(args, "rounds", "2")); var size = Option(args, "size", "1280x720").Split('x').Select(int.Parse).ToArray();
        string root = Path.Combine(Path.GetTempPath(), "OpenSmash page change " + Guid.NewGuid().ToString("N"));
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(root, "display.ini"), "volume = 4\n");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        MenuSounds.Heard = _ => { }; if (Option(args, "apart", "") is { Length: > 0 } apart) CardPictures.Apart = double.Parse(apart);   // (as on a screen that shows a frame every so many ms)
        OpenSmash.Program.Builder().With(new X11PlatformOptions { GlxRendererBlacklist = [] }).SetupWithoutStarting();
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = size[0], Height = size[1] }; var s = window.Surface; using var stop = new CancellationTokenSource();
        void Press(Key key) { Note("key"); s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); Note("acted"); }
        double Ms(long t) => t * 1000.0 / Stopwatch.Frequency;
        async Task One(string name, Action go)
        {
            lock (Events) Events.Clear(); FrameLog.Note = Note; int[] gc = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)]; long mine = GC.GetAllocatedBytesForCurrentThread(), all = GC.GetTotalAllocatedBytes(true); var pause = GC.GetTotalPauseDuration();
            long from = Stopwatch.GetTimestamp(); go(); await Task.Delay(hold);
            FrameLog.Note = null; Event[] e; lock (Events) e = [.. Events];
            mine = GC.GetAllocatedBytesForCurrentThread() - mine; all = GC.GetTotalAllocatedBytes(true) - all;
            // (each stretch by the processor time of its own thread: the machine is shared)
            var open = new Dictionary<string, Event>(); var ui = new List<(string What, double Ms, double At, double Jit, long Compiled)>(); var render = new List<(double Ms, double At)>(); int drawn = 0;
            foreach (var one in e)
            {
                if (one.What is "key" or "tick" or "paint" or "draw") { open[one.What] = one; continue; }
                string? of = one.What switch { "acted" => "key", "ticked" => "tick", "painted" => "paint", "drawn" => "draw", _ => null };
                if (of == null || !open.Remove(of, out var began)) continue;
                double ms = (one.Cpu - began.Cpu) / 1e6, at = Ms(began.At - from);
                if (of == "draw") { drawn++; render.Add((ms, at)); } else ui.Add((of, ms, at, one.Jit - began.Jit, one.Compiled - began.Compiled));
            }
            var worst = ui.OrderByDescending(u => u.Ms).First(); var slow = render.Count > 0 ? render.OrderByDescending(u => u.Ms).First() : default;
            var itself = e.Where(v => v.What.StartsWith("itself ")).Select(v => v.What[7..].Split('x')).Select(v => long.Parse(v[0]) * long.Parse(v[1])).ToArray();
            string Mb(long n) => (n / 1048576.0).ToString("0.0");
            Console.WriteLine($"{name,-26} window {worst.Ms,5:0.0} ms ({worst.What} at {worst.At,4:0}; key {ui.Where(u => u.What == "key").Sum(u => u.Ms),4:0.0}, first paint {ui.Where(u => u.What == "paint").Select(u => u.Ms).FirstOrDefault(),4:0.0}, over 4 ms {ui.Count(u => u.Ms > 4)}) | render {slow.Ms,5:0.0} at {slow.At,4:0}, over 4 ms {render.Count(u => u.Ms > 4)} of {drawn} | made {e.Count(v => v.What.StartsWith("made ")),3} itself {itself.Length,4} | UI alloc {Mb(mine),5} all {Mb(all),6} MB gc {GC.CollectionCount(0) - gc[0]}/{GC.CollectionCount(1) - gc[1]}/{GC.CollectionCount(2) - gc[2]} {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds,5:0.0} ms");
            if (args.Contains("clears")) for (int i = 1; i < e.Length; i++) if (e[i].Cleared != e[i - 1].Cleared) Console.WriteLine($"        cleared between '{e[i - 1].What}' and '{e[i].What}' at {Ms(e[i].At - from):0}, {(e[i].Cpu - e[i - 1].Cpu) / 1e6:0.0} ms");
            if (args.Contains("clears")) foreach (var c in e.Where(v => v.What.StartsWith("clear"))) Console.WriteLine($"        {c.What} at {Ms(c.At - from):0}");
            if (args.Contains("render"))
            {
                Event draw = default, last = default; string log = ""; bool inside = false;
                foreach (var one in e)
                {
                    if (one.What == "draw") { (draw, last, log, inside) = (one, one, "", true); continue; }
                    if (!inside || !(one.What.StartsWith("given ") || one.What is "gave" or "drawn")) continue;
                    log += $" {one.What} {(one.Cpu - last.Cpu) / 1e6:0.0}"; last = one;
                    if (one.What == "drawn") { inside = false; if ((one.Cpu - draw.Cpu) / 1e6 > 6) Console.WriteLine($"        turn at {Ms(draw.At - from):0}: {(one.Cpu - draw.Cpu) / 1e6:0.0} ms:{log}"); }
                }
            }
            if (args.Contains("ui")) foreach (var u in ui.Where(u => u.Ms > 3)) Console.WriteLine($"        {u.What} {u.Ms:0.0} at {u.At:0}, compiling {u.Jit:0.0} ({u.Compiled} methods)");
            if (args.Contains("made")) foreach (var one in e.Where(v => v.What.StartsWith("made "))) Console.WriteLine("        " + one.What);
        }
        string NameOf(object tab) => (tab.GetType().GetProperty("Name", Any)?.GetValue(tab) ?? tab.GetType().GetField("Name", Any)?.GetValue(tab) ?? "?").ToString()!;
        async void Go()
        {
            try
            {
                (window.Width, window.Height) = (size[0], size[1]); window.Activate(); await Task.Delay(3000);
                double k = window.RenderScaling; Console.WriteLine($"{window.ClientSize.Width * k:0} x {window.ClientSize.Height * k:0}, on a card: {WindowFrame.OnCard}, active {window.IsActive}, held {hold} ms");
                for (int r = 1; r <= rounds; r++)
                {
                    foreach (string p in new[] { "Mods", "News", "Settings", "Profile" }) await One($"{r} to {p}", () => Press(Key.PageDown));
                    foreach (string p in new[] { "Settings", "News", "Mods", "Play" }) await One($"{r} back to {p}", () => Press(Key.PageUp));
                    foreach (string m in s.HdrSupported ? new[] { "vanilla", "mods", "hdr", "arena" } : ["vanilla", "mods"])
                    {
                        typeof(ClassicSurface).GetField("_hover", Any)!.SetValue(s, "play:open:" + m); s.InvalidateVisual(); await Task.Delay(400);
                        await One($"{r} into {m}", () => Press(Key.Enter)); await One($"{r} out of {m}", () => Press(Key.Escape));
                    }
                    s.Navigate("settings"); await Task.Delay(1000); var tabs = (Array)typeof(ClassicSurface).GetField("_settingsTabs", Any | BindingFlags.Static)!.GetValue(s)!;
                    for (int t = 0; t < tabs.Length; t++) { int to = t; await One($"{r} category {NameOf(tabs.GetValue(t)!)}", () => { Note("key"); s.Activate("tab:" + to); Note("acted"); }); }
                    s.Navigate("play"); await Task.Delay(1500);
                }
                if (args.Contains("rest")) { await Task.Delay(16000); await One("Play, after a rest: Mods", () => Press(Key.PageDown)); await Task.Delay(16000); await One("after a rest: News", () => Press(Key.PageDown)); await Task.Delay(16000); await One("after a rest: Settings", () => Press(Key.PageDown)); await Task.Delay(16000); await One("after a rest: Profile", () => Press(Key.PageDown)); }
            }
            catch (Exception error) { Console.WriteLine(error); }
            finally { stop.Cancel(); }
        }
        try { window.Show(); Go(); Dispatcher.UIThread.MainLoop(stop.Token); }
        finally { FrameLog.Note = null; MenuSounds.Heard = _ => { }; window.Close(); try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
