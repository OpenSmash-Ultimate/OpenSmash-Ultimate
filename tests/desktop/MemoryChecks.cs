using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;
using SkiaSharp;

// --memory [large] [detail]: what the launcher's memory goes to in a real window, at rest on Play and after each page (about 60 s).
// "large": the window fills the screen. "little": as on a PC with little memory (Memory.cs). "detail": every picture the graphics card holds. A measurement for a person to read, not a check:
// it has no limit to pass. On a PC whose graphics chip shares the memory, "private" has a part of the card's pictures in it as well.
static class MemoryChecks
{
    public static void Run(string[] args)
    {
        if (args.FirstOrDefault(a => a.StartsWith("draw=")) is { } draw) Environment.SetEnvironmentVariable("OPENSMASH_RENDERER", draw[5..]);   // (as --frame-rate)
        if (args.Contains("little")) ClassicSurface.LittleMemory = true;
        var thread = new Thread(() => Measure(args.Contains("large"), args.Contains("detail")));
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
    }

    // what Skia holds on the card, asked on the thread that draws
    sealed class Kinds : SKTraceMemoryDump
    {
        public readonly Dictionary<string, (string Type, string Category, ulong Size, bool Purgeable)> All = [];
        public Kinds() : base(true, true) { }
        (string Type, string Category, ulong Size, bool Purgeable) Of(string name) => All.TryGetValue(name, out var one) ? one : ("", "", 0, false);
        protected override void OnDumpNumericValue(string dumpName, string valueName, string units, ulong value)
        {
            var one = Of(dumpName);
            if (valueName == "size") one.Size = value; else if (valueName == "purgeable_size") one.Purgeable = value > 0;
            All[dumpName] = one;
        }
        protected override void OnDumpStringValue(string dumpName, string valueName, string value)
        {
            var one = Of(dumpName);
            if (valueName == "type") one.Type = value; else if (valueName == "category") one.Category = value;
            All[dumpName] = one;
        }
    }
    sealed class Asking(Rect bounds, Action<GRContext?> ask) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }
        public void Render(ImmediateDrawingContext context) { using var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>()?.Lease(); ask(lease?.GrContext); }
    }
    sealed class Asker : Control
    {
        public Action<GRContext?>? Ask;
        public override void Render(DrawingContext context) { if (Ask is { } ask) { Ask = null; context.Custom(new Asking(new Rect(Bounds.Size), ask)); } }
    }

    static readonly int Wait = OperatingSystem.IsLinux() ? 5000 : 2500;   // (Mesa's software card is slow)
    static void Measure(bool large, bool detail)
    {
        string root = Path.Combine(Path.GetTempPath(), "OpenSmash memory " + Guid.NewGuid().ToString("N"));
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(root, "display.ini"), "volume = 4\n");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        MenuSounds.Heard = _ => { };
        if (Environment.GetEnvironmentVariable("OPENSMASH_RENDERER") == "cpu") OpenSmash.Program.Builder().SetupWithoutStarting();
        else OpenSmash.Program.Builder().With(new X11PlatformOptions { GlxRendererBlacklist = [] }).SetupWithoutStarting();   // (Linux without a graphics card: Mesa's software one counts as one here)
        var window = new MainWindow([], root, enableBackgroundActions: false); var s = window.Surface; using var stop = new CancellationTokenSource();
        var asker = new Asker { IsHitTestVisible = false, Width = 1, Height = 1, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var content = (Control)window.Content!; window.Content = null; var both = new Panel(); both.Children.Add(content); both.Children.Add(asker); window.Content = both;
        var me = Process.GetCurrentProcess();
        async Task Report(string name)
        {
            var answer = new TaskCompletionSource<string>(); Kinds? kinds = null;
            asker.Ask = card =>
            {
                if (card == null) { answer.TrySetResult("no graphics card"); return; }
                card.GetResourceCacheUsage(out int count, out long bytes); kinds = new Kinds(); card.DumpMemoryStatistics(kinds);
                answer.TrySetResult($"Skia on the card {bytes >> 20} of {card.GetResourceCacheLimit() >> 20} MB in {count}, " + string.Join(", ", kinds.All.Values.GroupBy(v => v.Type + "/" + v.Category).OrderByDescending(g => g.Sum(v => (long)v.Size)).Take(6).Select(g => $"{g.Key} {g.Sum(v => (long)v.Size) >> 20} ({g.Count()})")));
            };
            asker.InvalidateVisual(); string card = await Task.WhenAny(answer.Task, Task.Delay(3000)) == answer.Task ? answer.Task.Result : "no answer from the card";
            me.Refresh(); var gc = GC.GetGCMemoryInfo();
            Console.WriteLine($"{name,-18} {s.Painted,4} frames, {me.PrivateMemorySize64 >> 20,5} MB private, {me.WorkingSet64 >> 20,5} in memory, {Resident(),5} own; .NET {GC.GetTotalMemory(false) >> 20} used, {gc.TotalCommittedBytes >> 20} held; {card}");
            var kept = Kept(s); Console.WriteLine($"      kept pictures on the card: {kept.Count(k => k.On)} of {kept.Count}, {kept.Where(k => k.On).Sum(k => k.Size) >> 20} MB" + (CardMemory() is { } used ? $"; the card for this program: {used.Own >> 20} MB of its own, {used.Shared >> 20} shared" : ""));
            // (what "private" is made of: .NET by generation, Skia's own caches beside the card, and Windows' count of the blocks by size)
            Console.WriteLine($"      .NET held by generation: {string.Join(" ", gc.GenerationInfo.ToArray().Select(g => $"{g.SizeAfterBytes / 1048576.0:0.0}"))} MB, free in it {gc.FragmentedBytes / 1048576.0:0.0}; Skia beside the card: pictures {SKGraphics.GetResourceCacheTotalBytesUsed() / 1048576.0:0.0} MB, letters {SKGraphics.GetFontCacheUsed() / 1048576.0:0.0} MB; threads {me.Threads.Count}{Blocks()}");
            if (detail) foreach (var one in kept.OrderByDescending(k => k.Size).Where(k => k.Size > 1 << 20)) Console.WriteLine($"      {one.Size / 1048576.0,7:0.0} {(one.On ? "on the card" : "written down")}, shown {one.Ago / 1000.0:0.0} s ago: {one.Name}");
            if (detail && kinds != null) foreach (var one in kinds.All.OrderByDescending(v => v.Value.Size).Take(25)) Console.WriteLine($"      {one.Value.Size / 1048576.0,7:0.0} {one.Value.Type}/{one.Value.Category}{(one.Value.Purgeable ? " (not in use)" : "")} {one.Key}");
        }
        async void Go()
        {
            try
            {
                if (large) window.WindowState = WindowState.Maximized;
                window.Activate(); await Task.Delay(1000);
                double k = window.RenderScaling; Console.WriteLine($"{window.ClientSize.Width * k:0} x {window.ClientSize.Height * k:0} pixels, scale {k}, on a card: {WindowFrame.OnCard}");
                await Report("Play, after 1 s"); await Task.Delay(2 * Wait); await Report("Play");
                foreach (string menu in s.HdrSupported ? new[] { "vanilla", "mods", "hdr", "arena" } : ["vanilla", "mods"]) { s.OpenPlayMenu(menu); s.InvalidateVisual(); await Task.Delay(Wait); await Report("Play, " + menu); }
                s.OpenPlayMenu("");
                foreach (string page in new[] { "mods_home", "mods", "news", "settings", "profile", "play" }) { s.Navigate(page); await Task.Delay(Wait); await Report(page); }
                await Task.Delay(20000); await Report("20 s later");
                s.StartingGame = true; s.InvalidateVisual(); await Task.Delay(Wait); await Report("a game starts");
                s.GameRunning = true; s.GameOpened(); await Task.Delay(300); await s.LetGoOfCard(); await Report("behind the game");   // (as it is hidden: BehindGame.cs)
                s.RestBehindGame(); await Task.Delay(1500); await Report("and at rest there");   // (what follows Hide(): the window itself stays here, so that the card can be asked)
                s.BackInSight(); s.GameRunning = false;
            }
            catch (Exception error) { Console.WriteLine(error); }
            finally { stop.Cancel(); }
        }
        if (large && OperatingSystem.IsLinux()) (window.Width, window.Height) = (2560, 1540);   // (without a window manager nothing maximizes it)
        try { window.Show(); Go(); Dispatcher.UIThread.MainLoop(stop.Token); }
        finally { MenuSounds.Heard = _ => { }; window.Close(); try { Directory.Delete(root, true); } catch (IOException) { } }
    }
    // the pictures a page keeps, by their names (PlayScenes.cs), and whether the card has them now
    static List<(string Name, long Size, bool On, long Ago)> Kept(ClassicSurface s)
    {
        var scenes = (System.Collections.IDictionary)typeof(ClassicSurface).GetField("_scenes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(s)!; var all = new List<(string, long, bool, long)>();
        foreach (System.Collections.DictionaryEntry one in scenes)
        {
            var ((name, w, h), (image, _)) = (((string, int, int))one.Key, ((OpenSmash.Visuals.Bitmap, long))one.Value!);
            all.Add(($"{name} {w}x{h}", 4L * w * h, image.OnCard != null, Environment.TickCount64 - image.Shown));
        }
        return all;
    }

    // Windows: what the graphics cards hold for this program, as the Task Manager counts it (dedicated and shared)
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(in Guid what, out IntPtr factory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumAdapters1(IntPtr self, uint at, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QueryVideoMemoryInfo(IntPtr self, uint node, int segment, out VideoMemory info);
    struct VideoMemory { public ulong Budget, Used, Free, Reserved; }
    static T Method<T>(IntPtr self, int at) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(self), at * IntPtr.Size));
    internal static (long Own, long Shared)? CardMemory()
    {
        if (!OperatingSystem.IsWindows() || CreateDXGIFactory1(new Guid("770aae78-f26f-4dba-a829-253c83d1b387"), out var factory) != 0) return null;
        (long own, long shared) = (0, 0); var three = new Guid("645967A4-1392-4310-A798-8053CE3E93FD");   // (IDXGIFactory1, IDXGIAdapter3)
        for (uint i = 0; Method<EnumAdapters1>(factory, 12)(factory, i, out var adapter) == 0; i++)
        {
            if (Marshal.QueryInterface(adapter, ref three, out var third) == 0)
            {
                var ask = Method<QueryVideoMemoryInfo>(third, 14);
                if (ask(third, 0, 0, out var a) == 0) own += (long)a.Used; if (ask(third, 0, 1, out var b) == 0) shared += (long)b.Used;
                Marshal.Release(third);
            }
            Marshal.Release(adapter);
        }
        Marshal.Release(factory); return (own, shared);
    }
    // Windows: the program's own committed memory by the size of the block it lies in (a block is what was set aside in one piece:
    // a picture's points are one of 16 MB, the heaps grow in small ones), and what is mapped from files
    [StructLayout(LayoutKind.Sequential)] struct Region { public nint Base, AllocationBase; public uint AllocationProtect; public ushort Partition; public nint Size; public uint State, Protect, Type; }
    [DllImport("kernel32.dll")] static extern nint VirtualQuery(nint address, out Region region, nint length);
    static string Blocks()
    {
        if (!OperatingSystem.IsWindows()) return "";
        long[] edges = [1 << 16, 1 << 20, 4 << 20, 16 << 20, long.MaxValue]; var sums = new long[edges.Length]; long image = 0, mapped = 0;
        var blocks = new Dictionary<nint, long>();
        for (nint at = 0; VirtualQuery(at, out var r, Marshal.SizeOf<Region>()) != 0 && r.Size > 0; at = r.Base + r.Size)
        {
            if (r.State != 0x1000) continue;   // (MEM_COMMIT)
            if (r.Type == 0x20000) blocks[r.AllocationBase] = blocks.GetValueOrDefault(r.AllocationBase) + r.Size; else if (r.Type == 0x1000000) image += r.Size; else mapped += r.Size;
        }
        foreach (long size in blocks.Values) sums[Array.FindIndex(edges, e => size <= e)] += size;
        return $"; own blocks up to 64 KB / 1 / 4 / 16 MB / larger: {string.Join(" / ", sums.Select(v => $"{v / 1048576.0:0.0}"))} MB in {blocks.Count}, programs {image >> 20}, mapped {mapped >> 20}";
    }
    // (Linux: what is really in memory and nobody else's, for PrivateMemorySize64 counts what was only set aside there)
    static long Resident()
    {
        if (!OperatingSystem.IsLinux()) return 0;
        return File.ReadLines("/proc/self/smaps_rollup").Where(l => l.StartsWith("Private_")).Sum(l => long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])) >> 10;
    }
}
