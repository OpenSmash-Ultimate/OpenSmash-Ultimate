using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// --real-window: the launcher in a real window on a Windows desktop, with what only Windows does: the game's window over it and
// gone again, real keys, files another program holds, the tools' and the installer's processes. About a minute; the PC should not
// be used meanwhile. Every check runs, and what failed is listed at the end. OPENSMASH_TEST_SCREENSHOT=<folder>/x.png keeps
// pictures of the screen. --real-window "<part>" runs only that part.
[SupportedOSPlatform("windows6.1")]
static class RealWindowChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    [StructLayout(LayoutKind.Sequential)] record struct Rect(int L, int T, int R, int B);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr w, out Rect r);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr w);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr w);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr w);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint process);
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int which);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();

    static readonly List<string> failed = [];
    internal static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failed.Add(what); }
    static string? pictures; static int pictured, unhandled; static bool closing;
    internal static void Picture(string name)
    {
        if (pictures == null) return; Directory.CreateDirectory(pictures);
        using var all = new System.Drawing.Bitmap(GetSystemMetrics(0), GetSystemMetrics(1)); using (var g = System.Drawing.Graphics.FromImage(all)) g.CopyFromScreen(0, 0, 0, 0, all.Size);
        all.Save(Path.Combine(pictures, $"real-{++pictured:00}-{name}.png"));
        if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_LOG_PICTURES") != "1") return;   // (in the log itself, for one who can't fetch the files)
        using var small = new MemoryStream(); all.Save(small, System.Drawing.Imaging.ImageFormat.Jpeg); Console.WriteLine($"PICTURE real-{pictured:00}-{name} {Convert.ToBase64String(small.ToArray())}");
    }

    // (measure: --real-pad's, RealPadChecks.cs)
    public static void Run(Action? measure = null)
    {
        if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is { } to) pictures = Path.GetDirectoryName(to);
        var thread = new Thread(() => (measure ?? Measure)()); thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failed.Count > 0) { Console.WriteLine($"{failed.Count} failed:\n  " + string.Join("\n  ", failed)); Environment.ExitCode = 1; }
    }

    static void Measure()
    {
        string? only = Environment.GetCommandLineArgs().SkipWhile(a => a != "--real-window").Skip(1).FirstOrDefault();
        string root = Path.Combine(Path.GetTempPath(), "OpenSmash real ' & é " + Guid.NewGuid().ToString("N")[..8]);
        foreach (string d in new[] { "tools", "runtime", "build", "config", "dump/modules" }) Directory.CreateDirectory(Path.Combine(root, d));
        string In(string file) => Path.Combine(root, file.Replace('/', '\\'));
        File.WriteAllText(In("tools/os_mods.py"), StartChecks.Mods); File.WriteAllText(In("status.json"), "{\"mods\":[],\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}"); File.WriteAllText(In("data.arc"), ""); File.WriteAllText(In("dump/modules/romfs.cfg"), In("data.arc") + "\n0\n");
        File.WriteAllText(In("config/version.ini"), "1");
        WindowsStandIn.Make(In("build/ssbu.exe")); if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SDL") is { Length: > 0 } sdl) File.Copy(sdl, In("build/SDL3.dll"));
        OpenSmash.Program.Builder().SetupWithoutStarting();
        var window = new MainWindow([], root, enableBackgroundActions: false); var s = window.Surface; using var stop = new CancellationTokenSource();
        Task Act(string id) => (Task)typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [id])!;
        s.ActionRequested += id => _ = Act(id);
        s.MarketplaceMessage += m => { if (m.Contains("\"ready\"")) s.MarketplaceLoaded(); };   // (MainWindow hears it only with its background work, which is off here)
        T Get<T>(string field) => (T)typeof(ClassicSurface).GetField(field, Any)!.GetValue(s)!;
        // (a question that stands: its title and text)
        string Said() { var m = typeof(ClassicSurface).GetField("_modalShown", Any)!.GetValue(s); return m == null ? "" : $"{m.GetType().GetField("Title")!.GetValue(m)} / {m.GetType().GetField("Body")!.GetValue(m)}"; }
        IntPtr hwnd = IntPtr.Zero; Rect Place() { GetWindowRect(hwnd, out var r); return r; }
        async Task<bool> Until(Func<bool> done, double seconds) { var c = Stopwatch.StartNew(); while (!done()) { if (c.Elapsed.TotalSeconds > seconds) return false; await Task.Delay(20); } return true; }
        void Key(byte k) { keybd_event(k, 0, 0, UIntPtr.Zero); keybd_event(k, 0, 2, UIntPtr.Zero); }
        async Task Part(string name, Func<Task> part)
        {
            if (only != null && name != only && name is not ("opening" or "closing")) return;
            var c = Stopwatch.StartNew(); Console.WriteLine("-- " + name);
            try { await part(); } catch (Exception e) { Check(false, name + ": " + e); }
            Console.WriteLine($"   ({c.Elapsed.TotalSeconds:0.0} s)");
        }
        async Task Game(string how, string name, bool toFront = true)
        {
            File.WriteAllText(In("game"), how); File.Delete(In("window")); bool zoomed = IsZoomed(hwnd); var before = Place();
            s.SetLaunchMode("vanilla"); var play = Act("play");
            Check(await Until(() => !IsWindowVisible(hwnd), 15), name + ": the launcher is out of the way of the game");
            if (how == "restarts") Check(await Until(() => File.Exists(In("window")), 8) && !IsWindowVisible(hwnd), name + ": and stays away when the game starts itself again");
            await Task.Delay(400); Picture(name + "-game");
            Check(await Until(() => IsWindowVisible(hwnd), 15), name + ": it comes back"); await play; await Task.Delay(700); Picture(name + "-back");
            Check(!s.HasPrompt, $"{name}: without a word ({Said()})"); if (s.HasPrompt) s.Activate("modal:no");
            Check(Place() == before && IsZoomed(hwnd) == zoomed && !IsIconic(hwnd), $"{name}: as large and where it was ({before}, zoomed {zoomed}; now {Place()}, zoomed {IsZoomed(hwnd)})");
            if (toFront) Check(GetForegroundWindow() == hwnd, name + ": in front");
        }
        async void Go()
        {
            try
            {
                await Task.Delay(2500); hwnd = window.TryGetPlatformHandle()!.Handle; window.Activate(); await Task.Delay(300);
                Console.WriteLine($"window {Place()}, scale {window.RenderScaling}, screen {window.Screens.Primary?.Bounds}, working area {window.Screens.Primary?.WorkingArea}");
                await Part("opening", async () =>
                {
                    Picture("open"); Check(IsWindowVisible(hwnd), "open: there"); Check(GetForegroundWindow() == hwnd, "open: in front");
                    var area = window.Screens.Primary!.WorkingArea; var at = Place(); Check(at.L >= area.X - 8 && at.T >= area.Y - 8 && at.R <= area.Right + 8 && at.B <= area.Bottom + 8, "open: whole on the screen");
                    s.Navigate("play"); s.Focus(); await Task.Delay(500); Key(0x0D); await Task.Delay(900); Check(Get<string>("_playOpen") != "", "keys: Enter opens a menu"); Key(0x1B); await Task.Delay(700); Check(Get<string>("_playOpen") == "", "keys: Esc leaves it");
                });
                await Part("game", async () =>
                {
                    await Game("window", "window");
                    window.WindowState = WindowState.Maximized; await Task.Delay(600); await Game("window", "maximized");
                    window.WindowState = WindowState.Normal; await Task.Delay(600); window.Width = 800; window.Height = 450; window.Position = new PixelPoint(40, 30); await Task.Delay(400); await Game("window", "moved");
                    await Game("restarts", "restarted"); await Game("plays", "log only");
                    File.WriteAllText(In("game"), "hangs"); File.Delete(In("child")); var play = Act("play"); Check(await Until(() => File.Exists(In("child")), 10), "hanging: started"); int child = int.Parse(File.ReadAllText(In("child"))); await Task.Delay(200);
                    s.Activate("play:stop"); await play; await Task.Delay(200); bool gone; try { gone = Process.GetProcessById(child).HasExited; } catch (ArgumentException) { gone = true; }
                    Check(gone && !s.HasPrompt && IsWindowVisible(hwnd), "hanging: Cancel ends it and what it started");
                    File.WriteAllText(In("game"), "crashes"); play = Act("play"); await play; await Task.Delay(600); Picture("crashed"); Check(s.HasPrompt && IsWindowVisible(hwnd) && GetForegroundWindow() == hwnd, "crash: said, in front"); s.Activate("modal:no"); await Task.Delay(300);
                    var before = Place(); File.WriteAllText(In("game"), "plays"); play = Act("play"); window.WindowState = WindowState.Minimized; await play; await Task.Delay(900); Picture("minimized-back"); Check(!IsIconic(hwnd) && IsWindowVisible(hwnd) && Place() == before, $"minimized while the game started: back in the open, where it was ({before}; now {Place()}, minimized {IsIconic(hwnd)})");
                });
                await Part("Browse mods left", async () =>
                {   // what the system's web view holds beside the launcher, and that it goes a while after its page is left (Visuals/Marketplace.cs)
                    typeof(ClassicSurface).GetMethod("CloseMarketplace", Any)!.Invoke(s, []); await Task.Delay(2500);   // (one of an earlier part)
                    var others = Process.GetProcessesByName("msedgewebview2").Select(p => { using (p) return p.Id; }).ToHashSet();
                    (int Count, long Private, long InMemory) Web() { int n = 0; long own = 0, set = 0; foreach (var p in Process.GetProcessesByName("msedgewebview2")) using (p) { try { if (others.Contains(p.Id)) continue; n++; own += p.PrivateMemorySize64; set += p.WorkingSet64; } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } } return (n, own, set); }
                    var rest = ClassicSurface.MarketplaceRest; ClassicSurface.MarketplaceRest = TimeSpan.FromSeconds(4);
                    try
                    {
                        s.Navigate("mods_browser"); s.EnsureMarketplace();
                        if (!await Until(() => s.MarketplaceIsReady, 15)) { Console.WriteLine("SKIP Browse mods left: no web view here (" + Get<string>("_marketplaceError") + ")"); s.Navigate("play"); return; }
                        await Task.Delay(3000); var open = Web(); Console.WriteLine($"   open: {open.Count} web view processes, {open.Private >> 20} MB private, {open.InMemory >> 20} in memory");
                        s.Navigate("mods"); await Task.Delay(1500); var left = Web(); Console.WriteLine($"   left: {left.Count} web view processes, {left.Private >> 20} MB private, {left.InMemory >> 20} in memory");
                        Check(left.Count > 0, "Browse mods left: the web view is kept at first");
                        s.Navigate("mods_browser"); await Task.Delay(5000); Check(Web().Count > 0 && s.MarketplaceIsReady, "Browse mods left: back in time, it is the same one");
                        s.Navigate("play"); Check(await Until(() => Web().Count == 0, 15), "Browse mods left: its processes end after the rest");
                        s.Navigate("mods_browser"); s.EnsureMarketplace(); Check(await Until(() => s.MarketplaceIsReady, 15), "Browse mods left: the page opens again"); s.Navigate("play"); await Until(() => Web().Count == 0, 15);
                    }
                    finally { ClassicSurface.MarketplaceRest = rest; }
                });
                await Part("behind the game", async () =>
                {   // what the launcher costs while a game runs (Visuals/BehindGame.cs)
                    using var me = Process.GetCurrentProcess();
                    var others = Process.GetProcessesByName("msedgewebview2").Select(p => { using (p) return p.Id; }).ToHashSet();
                    int Web() => Process.GetProcessesByName("msedgewebview2").Count(p => { using (p) return !others.Contains(p.Id); });
                    string Holds() { me.Refresh(); return $"{me.PrivateMemorySize64 >> 20} MB private, {me.WorkingSet64 >> 20} in memory, {Web()} web view processes" + (MemoryChecks.CardMemory() is { } card ? $", the card {card.Own >> 20} + {card.Shared >> 20}" : ""); }
                    s.Navigate("mods_browser"); s.EnsureMarketplace(); bool web = await Until(() => Web() > 0, 15); await Task.Delay(1500); s.Navigate("play"); await Task.Delay(2500); Console.WriteLine("   before: " + Holds());
                    File.WriteAllText(In("game"), "long"); File.Delete(In("window")); s.SetLaunchMode("vanilla"); var play = Act("play");
                    Check(await Until(() => !IsWindowVisible(hwnd), 15), "behind: out of the way"); await Task.Delay(2000);
                    GetWindowThreadProcessId(GetForegroundWindow(), out uint front); Check(File.Exists(In("window")) && front == uint.Parse(File.ReadAllText(In("window"))), "behind: the game has the keys");
                    me.Refresh(); var worked = me.TotalProcessorTime; var clock = Stopwatch.StartNew(); await Task.Delay(4000); me.Refresh();
                    double share = (me.TotalProcessorTime - worked).TotalMilliseconds / clock.ElapsedMilliseconds * 100; Console.WriteLine($"   behind: {Holds()}, {share:0.00} % of a processor");
                    Check(share < 2, $"behind: next to nothing is worked on ({share:0.00} %)"); if (web) Check(Web() == 0, "behind: the web view's processes are gone"); else Console.WriteLine("SKIP behind: no web view here");
                    Check(await Until(() => IsWindowVisible(hwnd), 15), "behind: back"); clock.Restart(); int painted = s.Painted; await Until(() => s.Painted > painted + 1, 5); Console.WriteLine($"   painted again after {clock.ElapsedMilliseconds} ms"); await play; await Task.Delay(1500); Picture("behind-back");
                    Key(0x0D); await Task.Delay(900); Check(Get<string>("_playOpen") != "", "behind: the keys work after the game"); Key(0x1B); await Task.Delay(700); Console.WriteLine("   after: " + Holds());
                    if (web) { s.Navigate("mods_browser"); s.EnsureMarketplace(); Check(await Until(() => Web() > 0, 15), "behind: Browse mods opens again"); await Task.Delay(2500); Picture("browse-again"); s.Navigate("play"); await Task.Delay(400); }
                });
                await Part("leaving", async () =>
                {   // Browse mods closed while the web view still builds itself, which takes it a second or so, and opened again at once
                    var close = typeof(ClassicSurface).GetMethod("CloseMarketplace", Any)!; var left = typeof(ClassicSurface).GetField("_marketplaceLeft", Any);
                    var others = Process.GetProcessesByName("msedgewebview2").Select(p => { using (p) return p.Id; }).ToHashSet();
                    int Web() => Process.GetProcessesByName("msedgewebview2").Count(p => { using (p) return !others.Contains(p.Id); });
                    void Open() { s.Navigate("mods_browser"); s.EnsureMarketplace(); }
                    void Leave() { s.Navigate("play"); close.Invoke(s, []); }
                    Open(); if (!await Until(() => s.MarketplaceIsReady, 15)) { Console.WriteLine("SKIP leaving: no web view here (" + Get<string>("_marketplaceError") + ")"); return; }
                    Leave(); int before = unhandled, rounds = 0;
                    foreach (bool again in new[] { false, true })
                        foreach (int ms in new[] { 0, 5, 15, 30, 50, 80, 120, 160, 200, 250, 300, 350, 400, 500, 600, 700, 850, 1000, 1200, 1500 })
                        {
                            Open(); if (ms > 0) await Task.Delay(ms); Leave(); rounds++;
                            if (again) { Open(); await Task.Delay(ms / 2 + 1); Leave(); }
                            // (every other time from nothing, as the first time after the launcher starts)
                            if (rounds % 2 == 0) await Until(() => Web() == 0, 6); else await Task.Delay(150);
                        }
                    await Task.Delay(1500); Check(unhandled == before, $"leaving: {rounds} times while it opens, {unhandled - before} errors");
                    Check(await Until(() => Web() == 0 && left?.GetValue(s) == null, 10), $"leaving: nothing of it stays ({Web()} processes)");
                    Open(); await Task.Delay(60); Leave(); Open(); var c = Stopwatch.StartNew();
                    Check(await Until(() => s.MarketplaceIsReady, 15) && Get<string>("_marketplaceError") == "", $"leaving: and opened again right after, the page is there after {c.Elapsed.TotalSeconds:0.0} s {Get<string>("_marketplaceError")}");
                    await Task.Delay(1500); Picture("browse-after-leaving"); Leave(); Check(await Until(() => Web() == 0, 10), $"leaving: and gone again ({Web()} processes)");
                });
                await Part("folders", async () =>
                {
                    Check(Directory.Exists(MainWindow.DownloadsFolder()), "folders: Downloads is found: " + MainWindow.DownloadsFolder());
                    var chosen = s.ChooseFolder("Game files"); await Task.Delay(700); Picture("folders-places"); Key(0x0D); await Task.Delay(700); string at = s.FolderAt ?? ""; Picture("folders-in"); Check(Directory.Exists(at), "folders: Enter opens the first place: " + at);
                    for (int i = 0; i < 9 && !chosen.IsCompleted; i++) { string was = s.FolderAt ?? ""; Key(0x1B); await Task.Delay(450); Console.WriteLine($"   up from \"{was}\" to \"{s.FolderAt}\""); }
                    Check(chosen.IsCompleted && await chosen == null, "folders: Esc goes up over the drive to the places, and out");
                });
                await Part("the game's SDL", async () =>
                {
                    s.Navigate("play"); await Task.Delay(1200); string dll = In("build/SDL3.dll"); if (!File.Exists(dll)) { Console.WriteLine("SKIP the game's SDL: not here"); return; }
                    var own = Process.GetCurrentProcess().Modules.Cast<ProcessModule>().FirstOrDefault(m => m.ModuleName.StartsWith("SDL3", StringComparison.OrdinalIgnoreCase))?.FileName; Console.WriteLine("   read from " + own);
                    Check(own != null, "SDL: controllers are read with it"); try { File.WriteAllBytes(dll, File.ReadAllBytes(dll)); Check(true, "SDL: a build can write it while the launcher runs"); } catch (IOException e) { Check(false, "SDL: a build can write it while the launcher runs: " + e.Message); }
                });
                await Part("private room", async () =>
                {
                    var c = Stopwatch.StartNew(); bool open = await Task.Run(PrivatePlay.RouterOpensPorts); Console.WriteLine($"   router asked in {c.Elapsed.TotalSeconds:0.0} s: {open}");
                    Check(c.Elapsed.TotalSeconds < 15, "room: asking the router does not take long");
                    string Code(int port) { ulong v = (ulong)0x7F000001 << 16 | (uint)port; var t = new char[10]; for (int i = 9; i >= 0; i--) { t[i] = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"[(int)(v & 31)]; v >>= 5; } return new string(t, 0, 5) + "-" + new string(t, 5, 5); }
                    using var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); int port = ((IPEndPoint)host.Client.LocalEndPoint!).Port;
                    _ = Task.Run(async () => { try { while (true) { var got = await host.ReceiveAsync(); await host.SendAsync("SN\0\x02xxxx"u8.ToArray(), 8, got.RemoteEndPoint); } } catch (Exception e) when (e is SocketException or ObjectDisposedException) { } });
                    Check(await PrivatePlay.AskHostAsync(Code(port)) == PrivatePlay.HostAnswer.Yes, "room: a host that answers");
                    c.Restart(); var silent = await PrivatePlay.AskHostAsync(Code(9)); Console.WriteLine($"   nobody there: {silent} after {c.Elapsed.TotalSeconds:0.0} s"); Check(silent == PrivatePlay.HostAnswer.Silent, "room: nobody there");
                    if (window.Clipboard is { } board)
                    {
                        s.Navigate("play"); s.OpenPlayMenu("vanilla/room/code"); await Task.Delay(700);
                        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(board, "join me: " + Code(port) + "\r\nnow!"); s.Focus();
                        keybd_event(0x11, 0, 0, UIntPtr.Zero); Key(0x56); keybd_event(0x11, 0, 2, UIntPtr.Zero); await Task.Delay(700); Picture("room-code"); Check(s.RoomCode.Replace("-", "") == Code(port).Replace("-", ""), $"room: Ctrl+V takes the code out of a message (\"{s.RoomCode}\")");
                    }
                });
                await Part("files another program holds", async () =>
                {
                    var held = new List<FileStream>();
                    foreach (string f in new[] { "display.ini", "controllers.ini", "launcher.ini", "online_name.txt", "news_read.txt" }) { string file = In("config/" + f); if (!File.Exists(file)) File.WriteAllText(file, f.EndsWith(".ini") ? "[x]\n" : "x\n"); held.Add(new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)); }
                    try { foreach (string page in new[] { "play", "mods", "news", "profile", "settings", "setup" }) { s.Navigate(page); await Task.Delay(350); } Check(true, "held files: every page opens"); }
                    finally { held.ForEach(h => h.Dispose()); }
                    if (s.HasPrompt) s.Activate("modal:no");
                });
                await Part("pages", async () =>
                {
                    window.Width = 960; window.Height = 540; window.Position = new PixelPoint(20, 20);
                    foreach (string page in new[] { "mods", "news", "profile", "setup", "settings" }) { s.Navigate(page); await Task.Delay(900); Picture("page-" + page); }
                    foreach (string menu in new[] { "vanilla", "mods", "hdr", "arena", "vanilla/room" }) { s.Navigate("play"); s.OpenPlayMenu(menu); await Task.Delay(900); Picture("menu-" + menu.Replace('/', '-')); }
                    var names = typeof(PadNames).GetField("Ask", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null) as Func<int, int, string?>; Check(names!(0x045E, 0x028E) is null or { Length: > 0 }, "controller names: Windows is asked without a fault");
                });
                await Part("processes", async () =>
                {
                    File.WriteAllText(In("tools/say.py"), "print('Pok\\u00e9mon \\u30dd\\u30b1\\u30e2\\u30f3')\n"); var p = new Project(root, DesktopPlatform.Windows);
                    var lines = new List<string>(); void Line(string l) { lock (lines) lines.Add(l); }
                    await ProcessRunner.Run(new Command("python", [In("tools/say.py")], root), Line, CancellationToken.None); Check(lines.Contains("Pokémon ポケモン"), $"tools: their words arrive whole ({string.Join("|", lines)})");
                    FreeConsole(); lines.Clear();   // (as in the launcher, a program with windows)
                    await ProcessRunner.Run(new Command("python", [In("tools/say.py")], root), Line, CancellationToken.None); Check(lines.Contains("Pokémon ポケモン"), $"tools: and without a console ({string.Join("|", lines)})");
                    File.WriteAllText(In("tools/install_opensmash.ps1"), "param([string]$Game,[string]$Keys,[string]$OnlineName,[int]$Jobs,[switch]$NoWizard,[switch]$NoFirmware,[switch]$Shortcut,[switch]$Firewall,[switch]$Shaders,[switch]$AcceptLicense)\nif ($env:SSBU_GUI_INSTALL -eq '1') { try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { } }\nWrite-Host \"game=$Game\"\nWrite-Host \"name=$OnlineName\"\nWrite-Host ('gui=' + $env:SSBU_GUI_INSTALL)\n$c = Start-Process ping -ArgumentList '-n','60','127.0.0.1' -PassThru -WindowStyle Hidden\nWrite-Host \"child=$($c.Id)\"\n$a = [Console]::In.ReadLine()\nWrite-Host \"answer=$a\"\nStart-Sleep 60\n");
                    lines.Clear(); StreamWriter? input = null; using var cancel = new CancellationTokenSource(); string folder = In("Jeux é & co");
                    var run = ProcessRunner.Run(Commands.Install(p, new(folder, "keys", "", "Zoë", 2)), Line, cancel.Token, logPath: In("build/logs/installer_window.log"), inputReady: w => input = w, environment: Commands.GuiEnvironment(p));
                    string Told() { lock (lines) return string.Join("|", lines); }
                    Check(await Until(() => Told().Contains("child="), 20), "installer: runs"); input?.WriteLine("high"); Check(await Until(() => Told().Contains("answer=high"), 5), "installer: hears an answer");
                    Check(Told().Contains("game=" + folder) && Told().Contains("name=Zoë") && Told().Contains("gui=1"), $"installer: folder and name arrive and come back whole ({Told()})");
                    int child = int.Parse(Told().Split("child=")[1].Split('|')[0]); var c = Stopwatch.StartNew(); cancel.Cancel(); try { await run; Check(false, "installer: stops"); } catch (OperationCanceledException) { Check(c.Elapsed.TotalSeconds < 5, $"installer: stops at once ({c.Elapsed.TotalSeconds:0.0} s)"); }
                    await Task.Delay(300); bool gone; try { gone = Process.GetProcessById(child).HasExited; } catch (ArgumentException) { gone = true; } Check(gone, "installer: and what it started stops with it");
                });
                await Part("mods from files", async () => await Mods(root, In));
                await Part("every page, maximized", async () =>
                {
                    // (a list as the tools give it: the real ones, copied in for the files before, want the game's data)
                    File.WriteAllText(In("tools/os_mods.py"), StartChecks.Mods); if (Directory.Exists(In("mods"))) Directory.Delete(In("mods"), true);
                    File.WriteAllText(In("status.json"), "{\"mods\":[{\"name\":\"a\",\"title\":\"Pok\\u00e9mon Skin\",\"enabled\":true},{\"name\":\"b\",\"title\":\"A stage with a rather long name for its row\",\"enabled\":false},{\"name\":\"c\",\"title\":\"\\u30de\\u30ea\\u30aa\",\"enabled\":true}],\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}");
                    window.WindowState = WindowState.Maximized; await Task.Delay(700);
                    async Task Look(string name) { await Task.Delay(1100); Picture("large-" + name); Check(!s.HasPrompt, $"{name}: opens without a question ({Said()})"); if (s.HasPrompt) s.Activate("modal:no"); }
                    foreach (string page in new[] { "play", "mods", "setup_modding", "presets", "mods_browser", "news", "profile", "rooms", "setup" }) { s.Navigate(page); if (page == "mods_browser") { s.EnsureMarketplace(); Check(await Until(() => s.MarketplaceIsReady, 20), "Browse mods: its page is there"); await Task.Delay(3000); } await Look(page); }
                    s.Navigate("profile"); s.Activate("comp:tab:mastery"); await Look("mastery");
                    foreach (string menu in new[] { "vanilla", "vanilla/room", "vanilla/room/code", "mods", "hdr", "arena" }) { s.Navigate("play"); s.OpenPlayMenu(menu); await Look("menu-" + menu.Replace('/', '-')); }
                    s.Navigate("settings"); await Task.Delay(300); var tabs = Get<Array>("_settingsTabs");
                    for (int i = 0; i < tabs.Length; i++) { typeof(ClassicSurface).GetMethod("OpenSettingsPage", Any)!.Invoke(s, [i]); await Look("settings-" + new string([.. $"{i}-{tabs.GetValue(i)!.GetType().GetProperty("Name")?.GetValue(tabs.GetValue(i)) ?? tabs.GetValue(i)!.GetType().GetField("Name")?.GetValue(tabs.GetValue(i))}".Where(c => char.IsLetterOrDigit(c) || c == '-')])); }
                    s.Navigate("sticks"); await Look("sticks"); s.Navigate("play"); await Task.Delay(500);
                });
                // (with Browse mods just opened: its web view loses its window, and says so to the window's thread)
                await Part("closing", async () => { s.Navigate("mods_browser"); s.EnsureMarketplace(); await Task.Delay(60); closing = true; window.Close(); await Task.Delay(2500); Check(!IsWindowVisible(hwnd), "close: gone"); });
            }
            catch (Exception error) { Check(false, error.ToString()); }
            finally { stop.Cancel(); }
        }
        // (strict, unlike the launcher itself: a page that is left must not bring the web view to throw at all)
        Dispatcher.UIThread.UnhandledException += (_, e) => { if (closing && ClassicSurface.IsWebViewStart(e.Exception)) { Console.WriteLine("   the web view's own error while closing: " + e.Exception.Message); return; /* (the launcher's to handle: this ends the test otherwise) */ } unhandled++; Check(false, "unhandled: " + e.Exception); e.Handled = true; };
        try { window.Show(); Go(); Dispatcher.UIThread.MainLoop(stop.Token); }
        finally { for (int i = 0; i < 20; i++) try { Directory.Delete(root, true); break; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (i == 19 && !e.Message.Contains("SDL3-")) Check(false, "the test's folder is still held: " + e.Message); Thread.Sleep(200); } }
    }

    // the real tools (tools/os_mods.py) with downloaded files as they come: .zip, .7z and .rar (made here or by 7-Zip, when it is installed)
    static async Task Mods(string root, Func<string, string> In)
    {
        string? repo = AppContext.BaseDirectory; while (repo != null && !File.Exists(Path.Combine(repo, "tools", "os_mods.py"))) repo = Path.GetDirectoryName(repo);
        if (repo == null) { Console.WriteLine("SKIP mods: not in the repository"); return; }
        Directory.CreateDirectory(In("tools/modmanager")); foreach (string part in new[] { "tools", "tools/modmanager" }) foreach (string f in Directory.GetFiles(Path.Combine(repo, part), "*.py")) File.Copy(f, Path.Combine(In(part), Path.GetFileName(f)), true);
        string mod = In("work/Pokémon Skin"); Directory.CreateDirectory(Path.Combine(mod, "fighter", "mario", "model")); File.WriteAllText(Path.Combine(mod, "fighter", "mario", "model", "a.nutexb"), "x"); File.WriteAllText(Path.Combine(mod, "info.toml"), "display_name = \"Pokémon Skin\"\n");
        var files = new List<string> { In("work/Un skin é.zip") }; ZipFile.CreateFromDirectory(mod, files[0], CompressionLevel.Fastest, true, Encoding.UTF8);
        string seven = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
        foreach (string name in File.Exists(seven) ? new[] { "Un skin é.7z", "マリオ.7z" } : []) { files.Add(In("work/" + name)); using var z = Process.Start(new ProcessStartInfo(seven, ["a", files[^1], mod]) { RedirectStandardOutput = true, CreateNoWindow = true })!; await z.StandardOutput.ReadToEndAsync(); }
        // (the last ones again as on a PC without 7-Zip: with the tar that comes with Windows alone)
        foreach (var (file, bare) in files.Select(f => (f, false)).Concat(files.Skip(1).Select(f => (f, true))))
        {
            var said = new List<string>(); int exit = await ProcessRunner.Run(new Command("python", [In("tools/os_mods.py"), "add", file], root) { Environment = bare ? new Dictionary<string, string> { ["ProgramFiles"] = "C:\\none", ["ProgramFiles(x86)"] = "C:\\none" } : null }, l => { lock (said) said.Add(l); }, CancellationToken.None);
            Check(said.Contains("LOG installed: " + Path.GetFileName(file)) && Directory.Exists(In("mods")) && Directory.GetFiles(In("mods"), "a.nutexb", SearchOption.AllDirectories).Length > 0, $"mods: {Path.GetFileName(file)} added{(bare ? " without 7-Zip" : "")} ({exit}: {string.Join("|", said.TakeLast(4))})");
            said.Clear(); await ProcessRunner.Run(new Command("python", [In("tools/os_mods.py"), "status"], root), l => { lock (said) said.Add(l); }, CancellationToken.None); Console.WriteLine("   " + string.Join("|", said)[..Math.Min(400, string.Join("|", said).Length)]);
            if (Directory.Exists(In("mods"))) foreach (string d in Directory.GetDirectories(In("mods"))) if (!Path.GetFileName(d).StartsWith('.')) try { Directory.Delete(d, true); } catch (IOException e) { Check(false, "mods: its folder is still held: " + e.Message); }
        }
    }
}
