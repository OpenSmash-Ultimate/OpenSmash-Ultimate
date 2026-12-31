using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;
using static OfflineChecks;

// A launcher that stays open for days, on a PC that sleeps in between, and games that this launcher did not start or see end (alone:
// --long-run). The clock is moved by hand (SteadyClock.Pc), the services are OfflineChecks' stand-in, the game a small program.
// "--long-run opening" is only what comes first when the launcher is opened, "--long-run unseen" only the game that runs on without its window. "--long-run rest" also leaves a launcher alone for three days, 5000 times as fast, and measures what it holds: a minute.
static class LongRunChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly List<string> Failed = [];
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) Failed.Add(what); }

    static TimeSpan _gone; static double _fast = 1; static int _looks; static readonly Stopwatch Real = Stopwatch.StartNew(); static readonly DateTime Began = DateTime.UtcNow;
    static readonly string[] Variables = [Notices.Variable, "SSBU_OFFICIAL_LOBBY", "OPENSMASH_SUPABASE_URL", "OPENSMASH_SUPABASE_KEY", "OPENSMASH_GITHUB_API", "OPENSMASH_GITHUB_WEB", "OPENSMASH_UPDATE_CHANNEL", Account.TicketReuseVariable];
    const string Mine = "1111111111111111111111111111111111111111", Newer = "2222222222222222222222222222222222222222", Repo = "/repos/OpenSmash-Ultimate/OpenSmash-Ultimate";

    public static void Run(string temporary, string[]? args = null)
    {
        Failed.Clear(); var before = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable); var clock = SteadyClock.Pc; using var net = new StandIn();
        try
        {
            foreach (var (name, value) in new[] { (Notices.Variable, net.At + "/notices/launcher.json"), ("SSBU_OFFICIAL_LOBBY", "127.0.0.1:" + net.Port), ("OPENSMASH_SUPABASE_URL", net.At), ("OPENSMASH_SUPABASE_KEY", "test"),
                ("OPENSMASH_GITHUB_API", net.At), ("OPENSMASH_GITHUB_WEB", net.At), ("OPENSMASH_UPDATE_CHANNEL", "main"), (Account.TicketReuseVariable, "0") }) Environment.SetEnvironmentVariable(name, value);
            SteadyClock.Pc = () => { if (!Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref _looks); return Began + Real.Elapsed * _fast + _gone; };
            if (args?.Contains("unseen") == true && OperatingSystem.IsLinux()) { Unseen(Path.Combine(temporary, "unseen")); if (Failed.Count > 0) throw new Exception("FAIL " + string.Join("\nFAIL ", Failed)); return; }
            if (args?.Contains("opening") == true) { Opening(Path.Combine(temporary, "opening"), net); StoppedUpdate(Path.Combine(temporary, "stopped"), net); Steps(); if (Failed.Count > 0) throw new Exception("FAIL " + string.Join("\nFAIL ", Failed)); return; }
            Awake();
            Opening(Path.Combine(temporary, "opening"), net);
            StoppedUpdate(Path.Combine(temporary, "stopped"), net);
            Steps();
            Questions(Path.Combine(temporary, "questions"));
            Reports(Path.Combine(temporary, "reports of months"));
            Days(Path.Combine(temporary, "days"), net);
            Session(Path.Combine(temporary, "session"), net);
            if (OperatingSystem.IsLinux()) { Unseen(Path.Combine(temporary, "unseen")); Games(Path.Combine(temporary, "games")); UpdateBesideGame(Path.Combine(temporary, "update"), net); QuietLook(Path.Combine(temporary, "quiet"), net); UpdateFirst(Path.Combine(temporary, "first"), net); }
            else Console.WriteLine("note: games that another launcher started are checked on Linux");
            if (args?.Contains("rest") == true) Rest(Path.Combine(temporary, "rest"), net);
        }
        finally { SteadyClock.Pc = clock; foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value); }
        if (Failed.Count > 0) throw new Exception("FAIL " + string.Join("\nFAIL ", Failed));
    }

    static void Made(string root)
    {
        foreach (string d in new[] { "tools/linux", "runtime", "config", "build", "mods", "dump/modules", "save" }) Directory.CreateDirectory(Path.Combine(root, d));
        void Put(string file, string text) => File.WriteAllText(Path.Combine(root, file), text);
        Put("tools/os_mods.py", StartChecks.Mods); Put("status.json", "{\"mods\":[],\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}");
        Put("mods/mods.json", "{\"mods\":{}}"); Put("data.arc", ""); Put("dump/modules/romfs.cfg", Path.Combine(root, "data.arc") + "\n0\n"); Put("tools/source_version.txt", Mine);
        string exe = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        if (OperatingSystem.IsLinux()) File.Copy(File.Exists("/usr/bin/gnusleep") ? "/usr/bin/gnusleep" : "/bin/sleep", exe);   // (Ubuntu 26.04: its own sleep is one program with many names, and ssbu is none of them)
        else File.WriteAllText(exe, "stand-in SSBU-BUILD-COMMIT:" + Mine);   // (Windows asks the program which commit it was built from)   // (a game that runs for as many seconds as it is told)
        Put("tools/linux/play.sh", "cd \"$(dirname \"$0\")/../..\"\necho x >> started\necho \"[gfx] window ready (stand-in)\"\nexec build-linux/ssbu \"$(cat seconds)\"\n"); Put("seconds", "1");
    }
    static MainWindow Opened(string root) { var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 640, Height = 360 }; window.Show(); window.Surface.FrozenTime = 10; return window; }
    static bool Wait(Func<bool> done, double seconds = 60) { var clock = Stopwatch.StartNew(); while (!done()) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(4); if (clock.Elapsed.TotalSeconds > seconds) return false; } return true; }
    static object? Call(MainWindow window, string method, params object?[] with) { var m = typeof(MainWindow).GetMethod(method, Any)!; return m.Invoke(window, [.. with, .. m.GetParameters().Skip(with.Length).Select(p => p.DefaultValue)]); }   // (what is not given stays as the method has it)
    static void Do(MainWindow window, string method, params object?[] with) { var task = (Task)Call(window, method, with)!; if (!Wait(() => task.IsCompleted, 120)) throw new TimeoutException("FAIL " + method); task.GetAwaiter().GetResult(); }
    static T Field<T>(object of, string name) => (T)of.GetType().GetField(name, Any)!.GetValue(of)!;
    static string Says(ClassicSurface s, string part = "Title") => Field<object?>(s, "_modalShown") is { } m ? (string)m.GetType().GetField(part)!.GetValue(m)! : "";
    static void Still(double seconds) { var clock = Stopwatch.StartNew(); Wait(() => clock.Elapsed.TotalSeconds > seconds, seconds + 5); }
    // What the launcher asked by itself is answered; and the ticket's renewal waits by the clock again (it looks at it every OnlinePass.Look, off
    // the window's thread; one moved forward before that wait began would be no time gone by for it).
    static bool Asks(MainWindow window) { Call(window, "ConnectionTick"); return Field<bool>(window, "_askingAgain"); }
    static void Settled(MainWindow window) { if (!Wait(() => !Field<bool>(window, "_askingAgain"))) throw new TimeoutException("FAIL still asking"); }
    static void Dozes() { int from = Volatile.Read(ref _looks); if (!Wait(() => Volatile.Read(ref _looks) >= from + 5)) throw new TimeoutException("FAIL nothing waits by the clock"); }

    // Windows keeps one state for the whole launcher: a plugin build that ends must not take it from the download beside it. (The
    // counting alone, without Windows' own call.)
    static void Awake()
    {
        var told = new List<bool>(); var pc = new KeepAwake.Shared(told.Add); var first = new KeepAwake(pc); var second = new KeepAwake(pc);
        first.Dispose(); first.Dispose(); Check(told is [true], "awake: of two jobs the first one ends, twice even: the PC stays awake for the other (" + string.Join(", ", told) + ")");
        second.Dispose(); Check(told is [true, false], "awake: and may sleep after the last (" + string.Join(", ", told) + ")");
        new KeepAwake(pc).Dispose(); Check(told is [true, false, true, false], "awake: a job after that keeps it awake again");
        // (a merge once put a line between the two: the update went on without it)
        string here = AppContext.BaseDirectory; while (!Directory.Exists(Path.Combine(here, "OpenSmash.Avalonia"))) here = Path.GetDirectoryName(here)!;
        var held = Directory.GetFiles(Path.Combine(here, "OpenSmash.Avalonia"), "*.cs").Select(f => (Name: Path.GetFileName(f), After: System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"\busing ?\(WorksAlone\(\)\)[^\n]*\n\s*(\S+)").Select(m => m.Groups[1].Value).ToArray())).Where(f => f.After.Length > 0).ToArray();
        Check(held.Any(f => f.Name == "Updates.cs") && held.All(f => f.After.All(a => a == "try" || a.StartsWith("try{") || a == "{")), "awake: an update, and each job like it, is held awake to its end (" + string.Join(", ", held.Select(f => f.Name + ": " + string.Join(" ", f.After))) + ")");
    }

    static void Questions(string root)
    {
        Made(root); var window = Opened(root); var s = window.Surface;
        // the game's news asked for a page, a mod was being added there, and then the game crashed
        var asked = s.ChooseModImport(); s.ShowGameFailure(new("The game stopped", "Why.", ""), () => { }, again: true);
        Check(Says(s) == "Add mod", "ended: a question that is open keeps its place when the game crashes (\"" + Says(s) + "\")");
        s.Activate("modal:no"); Dispatcher.UIThread.RunJobs();
        Check(asked.IsCompleted, "ended: and its answer still counts"); Check(Says(s) == "The game stopped", "ended: what happened to the game is said after it"); s.Activate("modal:no");

        // Windows shuts down while a game runs: the hidden launcher is asked, and nobody sees what it says
        bool Close(string reason)
        {
            var close = typeof(Window).GetMethods(Any).First(m => m.Name == "CloseCore"); var parts = close.GetParameters();
            close.Invoke(window, parts.Select(p => p.ParameterType == typeof(WindowCloseReason) ? Enum.Parse<WindowCloseReason>(reason) : (object)false).ToArray()); Dispatcher.UIThread.RunJobs();
            return Field<bool>(window, "_closed");
        }
        s.GameRunning = true; Check(!Close("WindowClosing") && Says(s) == "Close the game", "closing: a click on X while the game runs is answered"); s.Activate("modal:yes");
        Check(Close("OSShutdown"), "closing: a launcher behind a game does not hold up the PC's shutdown"); if (window.IsVisible) { s.GameRunning = false; window.Close(); }
    }

    // The reports folder after months: only what is both older than 30 days and not among the newest 20 goes, and nothing that is no report.
    static void Reports(string root)
    {
        Made(root); string dir = Path.Combine(root, "reports"), log = Path.Combine(root, "build", "launcher_update.log"); var now = DateTime.UtcNow;
        string[] kinds = ["crash", "freeze", "rollback", "stopped"];
        string Put(string name, double days) { string file = Path.Combine(dir, name); File.WriteAllText(file, "x"); File.SetLastWriteTimeUtc(file, now.AddDays(-days)); return name; }
        string Name(int i, string kind, string ext = "txt") => kind + "_" + now.AddDays(-i).ToString("yyyyMMdd") + "_" + (100000 + i) + "." + ext;
        string[] Left() => Directory.EnumerateFileSystemEntries(dir).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
        void Tidied(MainWindow window) { if (typeof(MainWindow).GetMethod("TidyReports", Any)?.Invoke(window, null) is not Task task) return; if (!Wait(() => task.IsCompleted)) throw new TimeoutException("FAIL tidy"); task.GetAwaiter().GetResult(); }
        void Same(string[] wanted, string what) { var left = Left(); Check(left.SequenceEqual(wanted.Order(StringComparer.Ordinal)), what + $" ({left.Length} files, {wanted.Length} expected" + string.Concat(left.Except(wanted).Take(4).Select(f => ", there " + f)) + string.Concat(wanted.Except(left).Take(4).Select(f => ", gone " + f)) + ")"); }
        void Begin() { if (Directory.Exists(dir)) Directory.Delete(dir, true); Directory.CreateDirectory(dir); }

        // one every two days, the crashes with their minidumps: the 20 newest reach back 40 days
        Begin(); var keep = new List<string>();
        for (int i = 1; i <= 40; i++) { string kind = kinds[i % 4]; var files = new List<string> { Put(Name(2 * i, kind), 2 * i) }; if (kind == "crash") files.Add(Put(Name(2 * i, kind, "dmp"), 2 * i)); if (i <= 20) keep.AddRange(files); }
        // what is not the game's, however old
        foreach (string other in new[] { "perf_session.json", "notes.txt", "crash_notes.txt", "crash_20200101_000000.txt.bak", "my crash_20200101_000000.txt", "crash_20200101_000000 (1).txt", "crash_20200101_000000.zip", "crash_2020_1.txt", "replay_20200101_000000.txt" }) keep.Add(Put(other, 900));
        Directory.CreateDirectory(Path.Combine(dir, "crash_20200101_000001.txt")); keep.Add("crash_20200101_000001.txt");
        string outside = Path.Combine(root, "outside.txt"), folder = Path.Combine(root, "somewhere else"); File.WriteAllText(outside, "mine"); File.SetLastWriteTimeUtc(outside, now.AddDays(-900));
        if (!OperatingSystem.IsWindows()) { File.CreateSymbolicLink(Path.Combine(dir, "crash_20200101_000002.txt"), outside); keep.Add("crash_20200101_000002.txt"); }   // (Windows wants a right of its own for one)
        var window = Opened(root); Tidied(window);
        Same([.. keep], "reports: of 40 the newest 20 stay with their minidumps, and all that is no report"); Check(File.ReadAllText(outside) == "mine" && File.Exists(log) && File.ReadAllText(log).Contains("old reports: 20 deleted"), "reports: nothing behind a link is touched, and the log says what went");
        string again = Put("crash_20190101_000000.txt", 2000); Tidied(window); Check(Left().Contains(again), "reports: once a start"); window.Close();

        // more than 20 within 30 days: all of them stay, and the old ones go
        Begin(); keep.Clear(); for (int i = 0; i < 45; i++) { string file = Put(Name(i, "freeze"), i < 35 ? i * .8 : 31 + i); if (i < 35) keep.Add(file); }
        window = Opened(root); Tidied(window); window.Close(); Same([.. keep], "reports: 35 of the last 30 days all stay");
        Begin(); keep.Clear(); for (int i = 0; i < 20; i++) keep.Add(Put(Name(400 + i, "rollback"), 400 + i)); window = Opened(root); Tidied(window); window.Close(); Same([.. keep], "reports: the last 20 stay however old they are");

        // the folder itself is a link to another one, is a file, or is not there
        if (!OperatingSystem.IsWindows())
        {
            for (int i = 20; i < 30; i++) Put(Name(400 + i, "crash"), 400 + i); Directory.Move(dir, folder); Directory.CreateSymbolicLink(dir, folder); int had = Left().Length;
            window = Opened(root); Tidied(window); window.Close(); Check(Left().Length == had && had == 30, "reports: a folder that is a link is left alone (" + Left().Length + ")"); Directory.Delete(dir); Directory.Move(folder, dir);
        }
        if (OperatingSystem.IsLinux())
        {
            using var game = Process.Start(new ProcessStartInfo(Path.Combine(root, "build-linux/ssbu"), "300") { WorkingDirectory = root })!; Wait(() => CompleteSave.GameRunning(root)); int had = Left().Length;
            window = Opened(root); Tidied(window); window.Close(); Check(Left().Length == had, "reports: none goes while a game runs"); game.Kill(); game.WaitForExit();
            window = Opened(root); Tidied(window); window.Close(); Check(Left().Length == 20, "reports: and at the next start without one they do (" + Left().Length + ")");
        }
        Directory.Delete(dir, true); File.WriteAllText(dir, "x"); window = Opened(root); Tidied(window); window.Close(); File.Delete(dir); window = Opened(root); Tidied(window); Check(!Directory.Exists(dir) && !window.Surface.HasPrompt, "reports: no folder, or a file in its place, is nothing to say"); window.Close();
    }

    static string Posts(params string[] posts) => "{\"schema\":1,\"notices\":[" + string.Join(",", posts) + "]}";
    static string Post(string id, string more = "") => $$"""{"id":"{{id}}","title":"Post {{id}}","text":"Made up."{{more}}}""";

    static void Days(string root, StandIn net)
    {
        Made(root); net.Way = Way.Good;
        net.Text[Repo + "/commits/main"] = (Mine, ""); MainWindow window; DateTime until;
        for (int left = 6; ; left *= 2)   // (the news go by the PC's own date: a machine that needs longer to open gets a post that lasts longer)
        {
            until = DateTime.UtcNow.AddSeconds(left); net.Text["/notices/launcher.json"] = (Posts(Post("one"), Post("soon-over", $",\"until\":\"{until:O}\"")), "\"a" + left + "\"");
            window = Opened(root); Do(window, "NewsRefresh", false); if (DateTime.UtcNow < until || left > 200) break; window.Close();
        }
        var s = window.Surface; string Ids() => string.Join(",", Field<List<Notice>>(s, "_news").Select(n => n.Id)); string Update() => Field<string>(s, "_updateState");
        Do(window, "CheckUpdates", false, false); Call(window, "ConnectionTick"); Settled(window);
        Check(Ids() == "one,soon-over" && Update() == "uptodate", "days: opened with the news and no update");
        net.Asked.Clear(); _gone += TimeSpan.FromMinutes(20); bool asks = Asks(window); Still(.3); Check(!asks && net.Asked.IsEmpty, "days: after twenty minutes nothing is asked for again");

        // back at the PC after it slept
        Wait(() => DateTime.UtcNow > until, 500); _gone += TimeSpan.FromHours(9); Call(window, "ConnectionTick");
        Check(Wait(() => Ids() == "one"), "days: a post whose time is over is gone, although the news are the same (" + Ids() + ")");
        Settled(window); net.Text["/notices/launcher.json"] = (Posts(Post("two"), Post("one")), "\"b\""); net.Text[Repo + "/commits/main"] = (Newer, ""); net.Text[Repo + "/compare/" + Mine + "..." + Newer] = ("{\"status\":\"ahead\",\"ahead_by\":3}", "");
        window.WindowState = WindowState.Minimized; net.Asked.Clear(); _gone += TimeSpan.FromHours(30); asks = Asks(window); Still(.3); Check(!asks && net.Asked.IsEmpty, "days: a minimized launcher asks for nothing " + string.Join(" ", net.Asked));
        window.WindowState = WindowState.Normal; Call(window, "ConnectionTick");
        Check(Wait(() => Ids() == "two,one"), "days: a post of yesterday is there when the player comes back (" + Ids() + ")");
        Check(Wait(() => Update() == "available") && !s.OperationRunning, "days: and so is an update, which does not begin by itself (" + Update() + ")");

        net.Text["/notices/launcher.json"] = (Posts(Post("three")), "\"d\""); Settled(window); s.Navigate("settings"); _gone += TimeSpan.FromHours(9); asks = Asks(window); Still(.4); bool held = !asks && Ids() == "two,one"; s.Navigate("play"); Call(window, "ConnectionTick");
        Check(held && Wait(() => Ids() == "three"), "days: not while the settings are open, where Update is, but once they are left"); Settled(window);

        // the same without a connection: what was known stays
        net.Way = Way.Gone; string? commit = Field<string?>(window, "_releaseCommit"); _gone += TimeSpan.FromHours(9); asks = Asks(window); Settled(window);
        Check(asks && Ids() == "three" && Update() == "available", "days: without a connection what was known stays"); net.Way = Way.Good; window.Close();

        // the release whose commit was found is still the one that Update installs
        Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", null); net.Text[Repo + "/releases/latest"] = ("{\"tag_name\":\"v99.0.0\"}", ""); net.Text[Repo + "/commits/v99.0.0"] = (Newer, "");
        window = Opened(root); Do(window, "CheckUpdates", false, false); commit = Field<string?>(window, "_releaseCommit"); net.Way = Way.Gone; Do(window, "CheckUpdates", false, true);
        Check(commit == Newer && Field<string?>(window, "_releaseCommit") == Newer, "days: a look for updates that fails by itself forgets nothing of the last one"); net.Way = Way.Good; window.Close(); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", "main");
    }

    static void Session(string root, StandIn net)
    {
        Made(root); net.Way = Way.Good; long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); string file = Path.Combine(root, "config", "session.dat");
        if (OperatingSystem.IsWindows()) File.WriteAllBytes(file, System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes("first"), System.Text.Encoding.ASCII.GetBytes("opensmash session"), System.Security.Cryptography.DataProtectionScope.CurrentUser));   // (as Account keeps it there)
        else File.WriteAllText(file, "first");
        net.Text["/auth/v1/token"] = ("{\"access_token\":\"x\",\"refresh_token\":\"second\",\"expires_in\":3600,\"user\":{\"id\":\"id1\"}}", ""); net.Text["/rest/v1/profiles"] = ("[{\"username\":\"Tester\",\"tag\":1}]", "");
        net.Text["/rest/v1/rpc/lobby_ticket"] = ($"\"id1|Tester|{now + 14400}|{now}.x\"", ""); OnlinePass.Look = TimeSpan.FromMilliseconds(100);
        var window = Opened(root); var c = window.Surface.Community; window.AccountInit(root); var taken = window.AccountTakeUp(root);
        Check(Wait(() => c.SignedIn && net.Count("lobby_ticket") > 0 && taken.IsCompleted), "session: taken up"); Dozes(); int had = net.Count("lobby_ticket");
        _gone += TimeSpan.FromHours(8); Check(Wait(() => net.Count("lobby_ticket") > had), "session: after a night asleep the game's ticket is renewed at once, not an hour later");
        window.Surface.Navigate("profile"); DateTime Loaded() => Field<DateTime>(window, "_accountLoadedAt"); Do(window, "AccountLoadGsp", root); Call(window, "ConnectionTick"); Settled(window); var loaded = Loaded(); _gone += TimeSpan.FromHours(5); Call(window, "ConnectionTick");
        Check(Wait(() => Loaded() - loaded > TimeSpan.FromHours(4)) && SteadyClock.UtcNow - loaded < TimeSpan.FromHours(6), "session: Profile left open asks for the player's own points again"); Settled(window); window.Surface.Navigate("play");
        // the token was used by another program of this player (--online-pass), which wrote the next one: that is no end
        net.Codes["/auth/v1/token"] = 400; string good = net.Text["/auth/v1/token"].Body; net.Text["/auth/v1/token"] = ("{\"error\":\"invalid_grant\"}", "");
        net.Way = Way.Page; Dozes(); had = net.Count("/auth/v1/token"); _gone += TimeSpan.FromHours(8); bool tried = Wait(() => net.Count("/auth/v1/token") > had); Dozes(); Check(tried && c.SignedIn && File.Exists(file), "session: a network with a sign-in page of its own ends nothing");
        net.Way = Way.Good; _gone += TimeSpan.FromHours(8);
        Check(Wait(() => !c.SignedIn && !File.Exists(file)), "session: one that was ended elsewhere is seen while the launcher is open, not at its next start"); window.Close(); OnlinePass.Look = TimeSpan.FromMinutes(1);
        net.Codes.Clear(); net.Text["/auth/v1/token"] = (good, "");
    }

    static void Games(string root)
    {
        Made(root); string In(string file) => Path.Combine(root, file); string user = (string)typeof(CompleteSave).GetField("User", BindingFlags.Static | Any)!.GetValue(null)!, work = In("save/" + user + ".work.");
        // a game that ended with the power: its number is another program's since
        Directory.CreateDirectory(work + "0"); Thread.Sleep(3000); using var other = Process.Start("/bin/sleep", "300")!; Directory.Move(work + "0", work + other.Id);
        Check(!CompleteSave.GameRunning(root), "leftover: a crashed game's number that is another program's now is no open game"); Directory.Delete(work + other.Id);
        Directory.CreateDirectory(work + other.Id); Check(CompleteSave.GameRunning(root), "leftover: one that is younger than its program is"); Directory.Delete(work + other.Id); other.Kill();

        // the launcher is gone (crashed, or ended in Task Manager) and opened again while its game runs
        // (that game goes on until "over" is there, not for a time)
        string script = File.ReadAllText(In("tools/linux/play.sh")); File.WriteAllText(In("tools/linux/play.sh"), script.Replace("exec build-linux/ssbu \"$(cat seconds)\"", "build-linux/ssbu 300 &\nwhile [ ! -e over ] && kill -0 $!; do sleep .05; done\nkill $!\nwait $!\nexit 0")); var first = Opened(root); first.Surface.SetLaunchMode("mods"); var play = (Task)Call(first, "Play")!;
        Check(Wait(() => !first.IsVisible), "reopened: the first launcher's game runs");
        var second = Opened(root); second.Surface.SetLaunchMode("mods"); Do(second, "Play");
        Check(Says(second.Surface) == "The game is already open" && File.ReadAllLines(In("started")).Length == 1, "reopened: it starts no second game over the first (" + Says(second.Surface) + ", " + File.ReadAllLines(In("started")).Length + " started)"); second.Surface.Activate("modal:yes");
        File.WriteAllText(In("over"), ""); Wait(() => play.IsCompleted); File.Delete(In("over")); File.WriteAllText(In("tools/linux/play.sh"), script); File.WriteAllText(In("seconds"), "0.3"); int was = File.ReadAllLines(In("started")).Length; Do(second, "Play");
        Check(File.ReadAllLines(In("started")).Length == was + 1 && !second.Surface.HasPrompt, "reopened: and one once that is closed"); first.Close(); second.Close();

        // plugins are built for minutes, with nobody at the PC
        string bin = In("bin"), path = Environment.GetEnvironmentVariable("PATH")!; Directory.CreateDirectory(bin); File.WriteAllText(Path.Combine(bin, "systemd-inhibit"), "#!/bin/sh\necho x >> \"${0%/bin/*}/awake\"\n"); File.SetUnixFileMode(Path.Combine(bin, "systemd-inhibit"), (UnixFileMode)0b111_101_101);
        var builds = Opened(root); Environment.SetEnvironmentVariable("PATH", bin + ":" + path);
        try { Do(builds, "ModCommand", "build", null, true); Check(Wait(() => File.Exists(In("awake"))), "builds: the PC stays awake while plugins are built"); File.Delete(In("awake")); Do(builds, "ModCommand", "apply", null, false); Still(.3); Check(!File.Exists(In("awake")), "builds: the moment before each start asks for nothing"); }
        finally { Environment.SetEnvironmentVariable("PATH", path); builds.Close(); }

        // a month of evenings leaves what one did
        string[] Left() => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().ToArray(); File.WriteAllText(In("seconds"), "0.1"); var window = Opened(root); window.Surface.SetLaunchMode("mods");
        var took = Stopwatch.StartNew(); for (int i = 0; i < 20; i++) CompleteSave.GameRunning(root); Console.WriteLine($"MEASURED the look for a game that is open: {took.Elapsed.TotalMilliseconds / 20:0.0} ms, {Process.GetProcesses().Length} programs");
        var noise = new byte[1 << 20]; new Random(1).NextBytes(noise); using (var big = File.Create(In("build/play.log"))) for (int i = 0; i < 300; i++) big.Write(noise);
        took.Restart(); MainWindow.GameLog(new Project(root, Project.CurrentPlatform)); Console.WriteLine($"MEASURED the last game's log of 300 MB kept: {took.Elapsed.TotalMilliseconds:0} ms"); File.Delete(In("build/play.log")); File.Delete(In("build/play.prev.log"));
        Do(window, "Play"); Do(window, "Play"); var once = Left();
        for (int i = 0; i < 28; i++) Do(window, "Play"); Check(Left().Except(once).ToArray() is { Length: 0 }, "evenings: thirty games leave no more files than two: " + string.Join(", ", Left().Except(once))); window.Close();
    }

    // A game with a real window of X11: the word in "does" is what it does next, and "opened" is what it opened itself (a browser, say).
    const string WindowGame = """
import ctypes,os,subprocess,sys,time
x=ctypes.CDLL('libX11.so.6');p=ctypes.c_void_p;l=ctypes.c_ulong
x.XOpenDisplay.restype=p;x.XDefaultRootWindow.restype=l;x.XDefaultRootWindow.argtypes=[p];x.XInternAtom.restype=l;x.XInternAtom.argtypes=[p,ctypes.c_char_p,ctypes.c_int]
x.XCreateSimpleWindow.restype=l;x.XCreateSimpleWindow.argtypes=[p,l]+[ctypes.c_int]*2+[ctypes.c_uint]*3+[l,l];x.XSync.argtypes=[p,ctypes.c_int]
x.XChangeProperty.argtypes=[p,l,l,l,ctypes.c_int,ctypes.c_int,p,ctypes.c_int]
for f in (x.XMapWindow,x.XUnmapWindow,x.XDestroyWindow):f.argtypes=[p,l]
d=x.XOpenDisplay(None);w=0
def make():
 global w
 w=x.XCreateSimpleWindow(d,x.XDefaultRootWindow(d),0,0,64,36,0,0,0);pid=(ctypes.c_long*1)(os.getpid())
 x.XChangeProperty(d,w,x.XInternAtom(d,b'_NET_WM_PID',0),6,32,0,ctypes.cast(pid,p),1);x.XMapWindow(d,w);x.XSync(d,0)
def say(t):print(t,flush=True)
if open('does').read()!='no window':make()
open('pid','w').write(str(os.getpid()));s=subprocess.Popen(['/bin/sleep','300'],start_new_session=True,**({} if os.path.exists('holds') else dict(stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)));open('opened','w').write(str(s.pid));say('[gfx] window ready (stand-in)');was=''
while True:
 does=open('does').read()
 if does=='churn':
  for i in range(20):x.XDestroyWindow(d,w);make()
 if does!=was:
  was=does
  if does in('hide','gone','restart'):{'hide':x.XUnmapWindow}.get(does,x.XDestroyWindow)(d,w);x.XSync(d,0)
  if does=='restart':say('[settings] starting the game again')
  if does in('back','again'):make()
  if does=='end':sys.exit(0)
  if does!='':open('did','w').write(does)
 time.sleep(.02)
""";

    static void Unseen(string root)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) { Console.WriteLine("note: a game without its window needs an X server (xvfb-run)"); return; }
        Made(root); string In(string file) => Path.Combine(root, file); void Put(string file, string text) { File.WriteAllText(In(file + ".new"), text); File.Move(In(file + ".new"), In(file), true); }
        File.WriteAllText(In("game.py"), WindowGame); File.WriteAllText(In("tools/linux/play.sh"), "cd \"$(dirname \"$0\")/../..\"\nrm -f did pid opened\npython3 game.py 2>&1 | cat\nexit \"${PIPESTATUS[0]}\"\n");
        var every = typeof(GameLaunch).GetNestedType("Unseen", Any)?.GetField("Every", BindingFlags.Static | Any); var was = every?.GetValue(null); every?.SetValue(null, TimeSpan.FromMilliseconds(100)); const double enough = 2;   // (seven looks are .7 s)
        var window = Opened(root); var s = window.Surface; s.SetLaunchMode("mods"); Task play = Task.CompletedTask;
        bool Alive(string file) { try { string stat = File.ReadAllText("/proc/" + File.ReadAllText(In(file)) + "/stat"); return stat[(stat.LastIndexOf(')') + 2)] != 'Z'; } catch (IOException) { return false; } }
        void Start(string does = "") { Put("does", does); play = (Task)Call(window, "Play")!; if (!Wait(() => !window.IsVisible && File.Exists(In("opened"))) || does == "" && !Wait(() => File.Exists(In("pid")))) throw new TimeoutException("FAIL unseen: no game"); }
        void Now(string does) { Put("does", does); if (does != "end" && !Wait(() => File.Exists(In("did")) && File.ReadAllText(In("did")) == does)) throw new TimeoutException("FAIL unseen: " + does); }
        bool Asked() => Says(s) == "The game is still running"; bool Asks(double seconds = 30) => Wait(Asked, seconds);
        void Quiet(string what) { Still(enough); Check(!window.IsVisible && !s.HasPrompt && s.GameRunning, "unseen: " + what); }
        void Over(string what) { if (!Wait(() => play.IsCompleted)) throw new TimeoutException("FAIL unseen: still runs, " + what); play.GetAwaiter().GetResult(); using var opened = Process.GetProcessById(int.Parse(File.ReadAllText(In("opened")))); opened.Kill(); }
        try
        {
            Start(); Quiet("a game with its window is never asked about"); Now("hide"); Quiet("nor one whose window is only put away"); Now("churn"); Quiet("nor while windows come and go at every moment");
            Now("restart"); Quiet("nor one that starts itself again, while it has no window yet"); Now("back"); Still(.4); Now("end"); Over("ended"); Check(window.IsVisible && !s.HasPrompt, "unseen: a game that is closed as ever says nothing");
            Start("no window"); Quiet("a window that was never seen is not missed"); Now("back"); Still(.4); Now("gone"); bool asked = Asks(5);
            Check(asked && window.IsVisible && s.GameRunning && Says(s, "Yes") == "End it" && Says(s, "No") == "Leave it", "unseen: the window is gone and the game is not: the launcher is back, and asks (\"" + Says(s) + "\")"); if (!asked) { Now("end"); Over("not asked"); return; }
            Check(!(bool)typeof(ClassicSurface).GetProperty("PadsTaken", Any)!.GetValue(s)!, "unseen: a controller can answer"); using (var frame = window.CaptureRenderedFrame()) if (Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT")) is { } pictures) frame!.Save(Path.Combine(pictures, "unseen.png"));
            Now("again"); Check(Wait(() => !window.IsVisible, 10) && !s.HasPrompt && s.GameRunning, "unseen: its window comes back after all: nothing is asked any more, and the launcher makes way");
            Now("gone"); Asks(); Now("end"); Over("by itself"); Check(window.IsVisible && !s.HasPrompt && !s.GameRunning, "unseen: it ends by itself under the question: nothing is left to ask");

            Start(); Still(.4); Now("gone"); Asks(); s.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape, Source = s }); bool closed = !s.HasPrompt; Still(enough);
            Check(closed && !s.HasPrompt && s.GameRunning && Alive("pid") && window.IsVisible, "unseen: left (back does it too), the game goes on and is not asked about again"); Do(window, "Play"); Check(File.Exists(In("pid")) && Alive("pid") && !s.StartingGame, "unseen: and nothing is started over it");
            Now("again"); Still(.5); Now("gone"); Still(enough); Check(!s.HasPrompt, "unseen: not in that whole run"); Now("end"); Over("left");

            File.WriteAllText(In("holds"), ""); Start(); File.Delete(In("holds")); Still(.4); Now("gone"); Asks(); s.Activate("modal:yes");   // (what the game opened holds its log open)
            bool ended = Wait(() => play.IsCompleted, 20); Dispatcher.UIThread.RunJobs();
            Check(ended && !Alive("pid") && Alive("opened"), $"unseen: End it ends the game and nothing that it opened (game {(Alive("pid") ? "runs" : "over")}, the other {(Alive("opened") ? "runs" : "over")})");
            Check(ended && !s.HasPrompt && !s.GameRunning && window.IsVisible, "unseen: and no crash is told (\"" + Says(s) + "\")"); Over("ended here");
            Start(); Quiet("Play works again"); Now("end"); Over("last");
        }
        finally { every?.SetValue(null, was); if (!play.IsCompleted) { Put("does", "end"); Wait(() => play.IsCompleted, 10); } window.Close(); }
    }

    static void UpdateBesideGame(string root, StandIn net)
    {
        Made(root); string In(string file) => Path.Combine(root, file); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", null); net.Way = Way.Good;
        net.Text[Repo + "/releases/latest"] = ("{\"tag_name\":\"v99.0.0\"}", ""); net.Text[Repo + "/commits/v99.0.0"] = (Newer, ""); net.Text[Repo + "/compare/" + Mine + "..." + Newer] = ("{\"status\":\"ahead\",\"ahead_by\":3}", "");
        File.WriteAllText(In("tools/linux/install.sh"), "cd \"$(dirname \"$0\")/../..\"\necho x > updated\nexit 1\n");
        using var game = Process.Start(new ProcessStartInfo(In("build-linux/ssbu"), "300") { WorkingDirectory = root })!; Wait(() => CompleteSave.GameRunning(root));
        var window = Opened(root); Do(window, "CheckUpdates", true, false);
        Check(!File.Exists(In("updated")) && Field<string>(window.Surface, "_updateState") == "available" && !window.Surface.HasPrompt, "update: a launcher opened beside a running game shows it, and does not install it under the game"); window.Close();
        window = Opened(root); File.WriteAllText(In("tools/build_game.py"), "open('built','w')\n"); File.WriteAllText(In("tools/data_location.py"), "open('moved','w')\n");
        foreach (var (what, method, with, left) in new (string, string, object?[], string)[] { ("Update", "ApplyUpdate", [], "updated"), ("Rebuild", "RebuildAll", [], "built"), ("Move", "MoveStorage", [root], "moved") })
        { Do(window, method, with); Check(Says(window.Surface) == "Close the game" && !File.Exists(In(left)), "update: " + what + " beside a running game says to close it first"); window.Surface.Activate("modal:yes"); }
        window.Close(); game.Kill(); game.WaitForExit(); File.Delete(In("updated")); window = Opened(root); Do(window, "CheckUpdates", true, false);
        Check(File.Exists(In("updated")), "update: without a game it begins as before"); window.Close(); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", "main");
    }

    // The look for updates that nobody asked for is out, and GitHub takes its time over it: the player does not wait for it.
    static void QuietLook(string root, StandIn net)
    {
        Made(root); string In(string file) => Path.Combine(root, file); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", null); net.Way = Way.Good; TaskCompletionSource answer;
        net.Text[Repo + "/releases/latest"] = ("{\"tag_name\":\"v99.0.0\"}", ""); net.Text[Repo + "/commits/v99.0.0"] = (Newer, ""); net.Text[Repo + "/compare/" + Mine + "..." + Newer] = ("{\"status\":\"ahead\",\"ahead_by\":3}", "");
        File.WriteAllText(In("tools/linux/install.sh"), "cd \"$(dirname \"$0\")/../..\"\necho \"$OPENSMASH_UPDATE_COMMIT\" >> updated\nwhile [ -f hold ]; do sleep .05; done\nexit 1\n");
        File.WriteAllText(In("tools/build_game.py"), "open('built','w')\n"); File.WriteAllText(In("tools/data_location.py"), "open('moved','w')\n");
        var window = Opened(root); var s = window.Surface; string State() => Field<string>(s, "_updateState"); void Shut() { for (int i = 0; i < 5 && s.HasPrompt; i++) { s.Activate("modal:yes"); Dispatcher.UIThread.RunJobs(); } }
        Do(window, "CheckUpdates", false, false); Check(State() == "available", "quiet: an update was found before");
        Task Out() { answer = new(TaskCreationOptions.RunContinuationsAsynchronously); net.Hold = answer.Task; net.Asked.Clear(); var look = (Task)Call(window, "CheckUpdates", false, true)!; Wait(() => net.Asked.Count > 0, 5); return look; }
        answer = new(); var quiet = Out(); Do(window, "MoveStorage", root); string said = Says(s);
        Check(!quiet.IsCompleted && File.Exists(In("moved")) && said == "", "quiet: Move pressed in that moment moves (\"" + said + "\")"); Shut(); answer.SetResult(); Wait(() => quiet.IsCompleted); Check(State() == "available", "quiet: and its answer is taken after it");
        quiet = Out(); Do(window, "RebuildAll"); Check(!quiet.IsCompleted && File.Exists(In("built")), "quiet: so does Rebuild"); Shut(); answer.SetResult(); Wait(() => quiet.IsCompleted);
        // Update pressed: the release that was found is installed, and the late answer changes nothing under it
        File.WriteAllText(In("hold"), ""); quiet = Out(); var update = (Task)Call(window, "ApplyUpdate")!; bool began = Wait(() => File.Exists(In("updated")), 5);
        net.Text[Repo + "/commits/v99.0.0"] = (Mine, ""); answer.SetResult(); Wait(() => quiet.IsCompleted); Do(window, "ApplyUpdate"); Do(window, "CheckUpdates", false, false);
        Check(began && State() == "updating" && s.OperationRunning, "quiet: Update begins, and the late answer changes nothing under it (" + State() + ")");
        File.Delete(In("hold")); Wait(() => update.IsCompleted); string[] ran = began ? File.ReadAllLines(In("updated")) : [];
        Check(ran is [Newer], "quiet: once, with the release that was found before (" + string.Join(",", ran) + ")"); Shut();
        // Check for updates pressed while a quiet one is out: that one is shown
        net.Text[Repo + "/commits/v99.0.0"] = (Newer, ""); quiet = Out(); Do(window, "CheckUpdates", false, false); string shown = State(); answer.SetResult(); Wait(() => quiet.IsCompleted);
        Check(shown == "checking" && State() == "available", "quiet: Check for updates, pressed meanwhile, shows the one that is out (" + shown + ", " + State() + ")");
        net.Hold = null; window.Close(); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", "main");
    }

    // Opened with a game that must be rebuilt, and an update that is installed at the start anyway: no question with "Later" before it.
    static void UpdateFirst(string root, StandIn net)
    {
        Made(root); string In(string file) => Path.Combine(root, file); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", null); net.Way = Way.Good;
        net.Text[Repo + "/releases/latest"] = ("{\"tag_name\":\"v99.0.0\"}", ""); net.Text[Repo + "/compare/" + Mine + "..." + Newer] = ("{\"status\":\"ahead\",\"ahead_by\":3}", "");
        const string fine = "{\"mods\":[],\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}", stale = "{\"mods\":[],\"needs_build\":\"runtime/a.c is newer than the game\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}";
        // (it names what it reads the commit from, as every one since 0.5.6: without the word the launcher takes it for an older one, OldInstaller.SourcesFirst)
        File.WriteAllText(In("tools/linux/install_linux.py"), "def step_python(options): pass  # OPENSMASH_UPDATE_COMMIT\n"); File.WriteAllText(In("fine.json"), fine); File.WriteAllText(In("tools/shader_aot.py"), "");
        File.WriteAllText(In("tools/linux/install.sh"), "cd \"$(dirname \"$0\")/../..\"\necho \"$1\" >> updated\n[ -f fails ] && exit 1\ncase \"$1\" in --update-only) echo " + Newer + " > tools/source_version.txt;; *) cp fine.json status.json;; esac\nexit 0\n");
        // (what a start of the launcher shows, in order; the question is answered with Later)
        (string Shown, bool Before) Start(string head, bool fails = false, Action<MainWindow>? meanwhile = null)
        {
            File.WriteAllText(In("status.json"), stale); File.WriteAllText(In("tools/source_version.txt"), Mine); File.Delete(In("updated")); File.Delete(In("fails")); if (fails) File.WriteAllText(In("fails"), "");
            net.Text[Repo + "/commits/v99.0.0"] = (head, ""); net.Asked.Clear(); var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); net.Hold = answer.Task;
            var window = Opened(root); var s = window.Surface; var seen = new List<string>(); bool before = false; var boot = (Task)Call(window, "CheckExternalChanges", true, false)!;
            void Look() { string now = Field<bool>(s, "_pluginPrompt") ? "question" : Says(s); if (now == "") return; seen.Add(now); s.Activate(now == "question" ? "plugin_prompt:cancel" : "modal:yes"); }
            Wait(() => { bool first = seen.Count == 0 && net.Asked.IsEmpty; Look(); before |= first && seen.Count > 0; return net.Asked.Count > 0 || boot.IsCompleted; });
            meanwhile?.Invoke(window); Still(.2); Look(); answer.SetResult(); Wait(() => { Look(); return boot.IsCompleted; }); Still(.2); Look(); net.Hold = null; Wait(() => Field<Task?>(window, "_staleRelease") is not { IsCompleted: false }); window.Close(); return (string.Join(", ", seen), before);
        }
        var (shown, _) = Start(Newer); string[] ran = File.Exists(In("updated")) ? File.ReadAllLines(In("updated")) : [];
        Check(shown == "OpenSmash updated" && ran.SequenceEqual(["--update-only", "--yes"]), "first: an update that is installed anyway comes without the question, and rebuilds the game (" + shown + "; " + string.Join(" ", ran) + ")");
        (shown, _) = Start(Newer, meanwhile: w => Do(w, "CheckExternalChanges", false, false)); Check(shown == "OpenSmash updated", "first: nor does coming back to the window ask it while GitHub takes its time (" + shown + ")");
        (shown, _) = Start(Newer, fails: true); Check(shown == "Update did not finish", "first: an update that stops is said, and nothing is asked over it (" + shown + ")");
        (shown, _) = Start(Mine); Check(shown == "question" && !File.Exists(In("updated")), "first: with no update the question comes as before (" + shown + ")");
        net.Way = Way.Gone; (shown, _) = Start(Newer); Check(shown == "question", "first: and without a connection (" + shown + ")"); net.Way = Way.Good;
        foreach (var (name, value) in new[] { ("OPENSMASH_FORCED_UPDATE", "0"), ("OPENSMASH_UPDATE", "off"), ("OPENSMASH_UPDATE_CHANNEL", "main") })
        {
            string? was = Environment.GetEnvironmentVariable(name); Environment.SetEnvironmentVariable(name, value); (shown, bool before) = Start(Newer); Environment.SetEnvironmentVariable(name, was);
            Check(shown == "question" && before && !File.Exists(In("updated")), $"first: {name}={value}: asked at once, before GitHub is, and nothing is installed ({shown}, {before})");
        }
        Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", "main");
    }

    // Whatever a launcher that was just opened meets, GitHub is asked and the update begins (it stops at once here): before the shaders are
    // prepared, over a message, after an answer that the player owes. On GitHub's Windows the shaders of a made-up game could not be
    // prepared, the message about it came first, and no update began.
    static void Opening(string root, StandIn net)
    {
        Made(root); string In(string file) => Path.Combine(root, file); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", null); net.Way = Way.Good; string? auto = Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO");
        net.Text[Repo + "/releases/latest"] = ("{\"tag_name\":\"v99.0.0\"}", ""); net.Text[Repo + "/commits/v99.0.0"] = (Newer, ""); net.Text[Repo + "/compare/" + Mine + "..." + Newer] = ("{\"status\":\"ahead\",\"ahead_by\":3}", "");
        File.WriteAllText(In("tools/linux/install_linux.py"), "# OPENSMASH_UPDATE_COMMIT\n"); Directory.CreateDirectory(In("tools/mac"));
        foreach (string system in new[] { "linux", "mac" }) File.WriteAllText(In("tools/" + system + "/install.sh"), "cd \"$(dirname \"$0\")/../..\"\necho x > updated\nexit 1\n");   // (each system runs its own)
        File.WriteAllText(In("tools/install_opensmash.ps1"), "param([switch]$UpdateOnly)\n$InstallerRevision = 99\nfunction Expand-ZipShort {}\nSet-Content -Path (Join-Path $PSScriptRoot '../updated') -Value x\nexit 1\n");
        File.WriteAllText(In("tools/shader_aot.py"), "import sys\nif '--state' in sys.argv:\n open('shaders','a').write('x');print('{\"state\":\"needed\"}');sys.exit(0)\nsys.exit(10)\n");
        var patience = typeof(MainWindow).GetField("OpeningPatience", Any | BindingFlags.Static); object? usual = patience?.GetValue(null); bool Updated() => File.Exists(In("updated"));
        // first: before the launcher is there; meanwhile: once GitHub is asked, which answers after it
        void Start(string what, Action<MainWindow>? first = null, Action<MainWindow>? meanwhile = null, Action<MainWindow, Task>? then = null, double waits = 8, bool good = true)
        {
            foreach (string left in new[] { "updated", "shaders", "started" }) File.Delete(In(left)); net.Way = good ? Way.Good : Way.Gone; net.Asked.Clear(); patience?.SetValue(null, TimeSpan.FromSeconds(waits));
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); net.Hold = answer.Task; var window = Opened(root); Task boot = Task.CompletedTask;
            try
            {
                first?.Invoke(window); boot = (Task)Call(window, "CheckExternalChanges", true, false)!; if (!Wait(() => net.Asked.Count > 0, 10)) Console.WriteLine("note: GitHub is not asked: " + what);
                meanwhile?.Invoke(window); answer.TrySetResult();
                if (then != null) then(window, boot); else Check(Wait(Updated, 10), "opening: " + what + ": the update begins");
            }
            finally { answer.TrySetResult(); net.Hold = null; for (int i = 0; i < 500 && !boot.IsCompleted; i++) { if (window.Surface.HasPrompt) window.Surface.Activate("modal:no"); Dispatcher.UIThread.RunJobs(); Thread.Sleep(20); } window.Close(); }
        }
        void Ticks(MainWindow window, double seconds, Func<bool>? until = null) { var clock = Stopwatch.StartNew(); while (clock.Elapsed.TotalSeconds < seconds && until?.Invoke() != true) { Call(window, "GateTick"); Still(.02); } }
        Task Act(MainWindow window, string id) => (Task)Call(window, "Action", id)!;
        string Box(MainWindow window) => Says(window.Surface); const string Failure = "The shaders could not be prepared.";
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", null);
            Start("the shaders", meanwhile: w => { Ticks(w, 1.5); Check(!File.Exists(In("shaders")) && Box(w) == "", "opening: the shaders are not even asked about before GitHub has answered (\"" + Box(w) + "\")"); },
                then: (w, boot) => { Check(Wait(Updated, 10), "opening: and the update begins"); Wait(() => boot.IsCompleted, 20); w.Surface.Activate("modal:yes"); Ticks(w, 20, () => Box(w) == Failure); Check(File.Exists(In("shaders")) && Box(w) == Failure, "opening: they come after it (\"" + Box(w) + "\")"); });
            Start("their preparation failed while GitHub took too long", waits: .1, meanwhile: w => { Ticks(w, 20, () => Box(w) == Failure); Check(Box(w) == Failure, "opening: a GitHub that takes too long does not hold the shaders up (\"" + Box(w) + "\")"); },
                then: (w, _) => { Check(Wait(Updated, 10), "opening: the message that the shaders could not be prepared is on screen: the update begins all the same"); Check(Box(w) != Failure, "opening: and the message is gone, for they are prepared again after it (\"" + Box(w) + "\")"); });
            Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", "0");
            string pending = UpdateState.GameMarker(new Project(root, Project.CurrentPlatform)); string asked = Repo + "/compare/" + Mine + "..." + Newer; UpdateState.Mark(pending, Newer); net.Once[asked] = 503;
            Start("an update was stopped halfway, and GitHub answers the second time only"); Check(!net.Once.ContainsKey(asked), "opening: and the first time it did not"); File.Delete(pending);
            Start("a message is on screen", first: w => w.Surface.Alert("Not installed", "A mod."));
            Start("a message comes while GitHub is asked", meanwhile: w => w.Surface.Alert("Not installed", "A mod."));
            Start("a question is open", first: w => w.Surface.Confirm("Remove?", "A mod.", () => { }), then: (w, _) =>
            {
                Still(1.5); Check(!Updated() && Box(w) == "Remove?", "opening: a question that the player has open is not taken away (\"" + Box(w) + "\")"); w.Surface.Activate("modal:no"); Check(Wait(Updated, 10), "opening: once it is answered the update begins");
            });
            File.WriteAllText(In("slow"), "2"); Start("the window's own look at the mods has begun", first: w => { Call(w, "CheckExternalChanges", false, true); Still(.2); }); File.Delete(In("slow"));
            Start("a quiet look for an update is out", first: w => { Call(w, "CheckUpdates", false, true); Wait(() => net.Asked.Count > 0, 5); });
            Start("the player asked for one already", first: w => { Call(w, "CheckUpdates", false, false); Wait(() => net.Asked.Count > 0, 5); });
            Start("the window is left and seen again", meanwhile: w => Do(w, "CheckExternalChanges", false, false));
            Start("another folder is chosen meanwhile", meanwhile: w => Call(w, "CheckExternalChanges", true, false));
            Start("Play", meanwhile: w => { var play = Act(w, "play"); Still(.2); Check(play.IsCompleted && w.Surface.StartingGame, "opening: Play is seen to be pressed"); }, then: (w, _) =>
            {
                Check(Wait(Updated, 10), "opening: Play, pressed before GitHub answered, gives way to the update"); Check(!w.Surface.StartingGame && Field<string>(w, "_playQueued") == "" && !File.Exists(In("started")), "opening: and does not start the game after it");
            });
            if (OperatingSystem.IsLinux()) Start("Play without a connection", good: false, meanwhile: w => Act(w, "play"), then: (_, _) => Check(Wait(() => File.Exists(In("started")), 20) && !Updated(), "opening: without a connection the Play that was pressed goes on"));
            if (typeof(MainWindow).GetMethod("BetaAsk", Any) is { } beta) Start("a test version's message", meanwhile: w => { beta.Invoke(w, [root, "Words."]); Still(.5); Check(Box(w) == "", "opening: a test version's message waits for GitHub (\"" + Box(w) + "\")"); }, then: (w, boot) =>
            {
                Check(Wait(Updated, 10), "opening: the update begins before it"); Wait(() => boot.IsCompleted, 20); string after = Box(w); w.Surface.Activate("modal:yes"); Check(after == "Update did not finish" && Wait(() => Box(w) == "Test version", 5), "opening: and it comes once what happened was read (\"" + after + "\", \"" + Box(w) + "\")");
            }); else Check(false, "opening: a test version's message waits for GitHub");
            string? forced = Environment.GetEnvironmentVariable("OPENSMASH_FORCED_UPDATE"); Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE", "0");
            Start("switched off", first: w => w.Surface.Alert("Not installed", "A mod."), then: (w, boot) => { Wait(() => boot.IsCompleted, 20); Check(!Updated() && Field<string>(w.Surface, "_updateState") == "available", "opening: OPENSMASH_FORCED_UPDATE=0: asked for, shown and not begun");
                // (Play or a set-up, begun while Update still looks for a running game, goes on; Update can be pressed again)
                foreach (var (of, field) in new (object, string)[] { (w, "_playPreflight"), (w.Surface, "_running") })
                {
                    var begun = of.GetType().GetField(field, Any)!; var pressed = (Task)Call(w, "ApplyUpdate")!; bool looking = !pressed.IsCompleted; begun.SetValue(of, true); Wait(() => pressed.IsCompleted, 20); begun.SetValue(of, false);
                    Check(looking && !Updated() && Field<string>(w.Surface, "_updateState") == "available", "opening: Update gives way to what began in the same moment (" + field + ", " + Field<string>(w.Surface, "_updateState") + ")");
                }
                var again = (Task)Call(w, "ApplyUpdate")!; Check(Wait(Updated, 10), "opening: and does its work when pressed again"); Wait(() => again.IsCompleted, 20);
            }); Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE", forced);
        }
        finally { net.Way = Way.Good; patience?.SetValue(null, usual); Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", auto); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", "main"); }
    }

    // An update was ended while it built the game: the new sources are here, the game is the old one. The next opening goes on with it by itself,
    // on every system, but not again and again when the build fails.
    static void StoppedUpdate(string root, StandIn net)
    {
        Made(root); string In(string file) => Path.Combine(root, file); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", null); net.Way = Way.Good; net.Hold = null;
        string? auto = Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO"), forced = Environment.GetEnvironmentVariable("OPENSMASH_FORCED_UPDATE"); Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", "0");
        net.Text[Repo + "/releases/latest"] = ("{\"tag_name\":\"v99.0.0\"}", ""); net.Text[Repo + "/commits/v99.0.0"] = (Mine, "");
        File.WriteAllText(In("fine.json"), File.ReadAllText(In("status.json"))); string marker = In("config/update-game-build.pending"), tries = In("config/update-game-build.tries");
        Directory.CreateDirectory(In("tools/mac")); foreach (string system in new[] { "linux", "mac" })
        {
            File.WriteAllText(In("tools/" + system + "/install_" + system + ".py"), "def step_python(options): pass  # OPENSMASH_UPDATE_COMMIT\n");
            File.WriteAllText(In("tools/" + system + "/install.sh"), "cd \"$(dirname \"$0\")/../..\"\n[ \"$1\" = --update-only ] && exit 0\necho x >> built\n[ -f fails ] && { echo 'ERROR: it does not build'; exit 1; }\n[ -f steps ] && { cat steps; while [ -f steps ]; do sleep 0.1; done; }\ncp fine.json status.json\n");
        }
        File.WriteAllText(In("tools/install_opensmash.ps1"), "param([switch]$UpdateOnly, [switch]$BuildAfterUpdate)\n$InstallerRevision = 99\nfunction Expand-ZipShort {}\nif ($UpdateOnly) { exit 0 }\nSet-Location (Join-Path $PSScriptRoot '..')\nAdd-Content built x\nif (Test-Path fails) { 'ERROR: it does not build'; exit 1 }\nif (Test-Path steps) { Get-Content steps; while (Test-Path steps) { Start-Sleep -Milliseconds 100 } }\nCopy-Item fine.json status.json -Force\nexit 0\n");
        // (what an opening shows, in order, the question answered with Later; and how many builds it began)
        (string Shown, int Builds) Start(bool stopped = true)
        {
            File.Delete(In("built")); if (stopped) { UpdateState.Mark(marker, Mine); File.WriteAllText(In("status.json"), "{\"mods\":[],\"needs_build\":\"runtime/a.c is newer than the game\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}"); }
            var window = Opened(root); var s = window.Surface; var seen = new List<string>(); var boot = (Task)Call(window, "CheckExternalChanges", true, false)!;
            void Look() { string now = Field<bool>(s, "_pluginPrompt") ? "question" : Says(s); if (now == "") return; seen.Add(now); s.Activate(now == "question" ? "plugin_prompt:cancel" : "modal:yes"); }
            Wait(() => { Look(); return boot.IsCompleted; }); Still(.2); Look(); Wait(() => Field<Task?>(window, "_staleRelease") is not { IsCompleted: false }); window.Close();
            return (string.Join(", ", seen), File.Exists(In("built")) ? File.ReadAllLines(In("built")).Length : 0);
        }
        void Seen((string Shown, int Builds) was, string shown, int builds, string what) => Check(was == (shown, builds) && File.Exists(marker) == (shown != "OpenSmash updated" && shown != ""), "stopped: " + what + " (" + was.Shown + "; " + was.Builds + ")");
        try
        {
            Seen(Start(), "OpenSmash updated", 1, "an update that was ended while it built the game goes on by itself, without a question");
            Seen(Start(stopped: false), "", 0, "and the opening after it has nothing to do");
            Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE", "0"); Seen(Start(), "question", 0, "OPENSMASH_FORCED_UPDATE=0: it is asked"); Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE", forced);
            File.WriteAllText(In("fails"), ""); var first = Start(); Check(first.Shown.StartsWith("Update did not finish") && first.Builds == 1 && File.Exists(marker), "stopped: a build that fails is said (" + first.Shown + "; " + first.Builds + ")");
            Seen(Start(), "question", 0, "and the next opening does not begin it again: it is asked");
            File.Delete(In("fails")); Seen(Start(), "question", 0, "nor any later one"); var window = Opened(root); Do(window, "BuildGameOrPlugins"); window.Close();
            Check(File.Exists(In("built")) && !File.Exists(marker) && !File.Exists(tries), "stopped: the question's button builds it, and that is over with it");
            UpdateState.Mark(tries, Mine + " 2"); Seen(Start(), "OpenSmash updated", 1, "begun twice before, and neither built nor failed: it goes on");
            UpdateState.Mark(tries, Mine + " 3"); Seen(Start(), "question", 0, "three times: it is asked");
            UpdateState.Mark(tries, Newer + " 3"); Seen(Start(), "OpenSmash updated", 1, "another version's failures do not count");

            // GitHub refuses (403, too many questions from one address): the sources are here, and the game is built from them all the same
            string release = Repo + "/releases/latest", commit = Repo + "/commits/v99.0.0"; void Refuse(params string[] paths) { net.Codes.Clear(); foreach (string path in paths) net.Codes[path] = 403; }
            Refuse(commit); Seen(Start(), "OpenSmash updated", 1, "GitHub refuses the commit: the build goes on");
            Refuse(commit, release); Seen(Start(), "OpenSmash updated", 1, "GitHub refuses everything: the build goes on");
            Seen(Start(stopped: false), "", 0, "and with nothing left to build nothing begins");
            File.WriteAllText(In("fails"), ""); first = Start(); Check(first.Shown.StartsWith("Update did not finish") && first.Builds == 1, "stopped: GitHub refuses, and the build fails: it is said (" + first.Shown + "; " + first.Builds + ")");
            net.Codes.Clear(); File.Delete(In("fails")); Seen(Start(stopped: false), "OpenSmash updated", 1, "GitHub refused, and the build failed: the next opening, with GitHub's answer, goes on by itself");
            Refuse(commit, release); File.WriteAllText(In("fails"), ""); for (int n = 1; n <= 3; n++) { first = Start(); Check(first.Shown.StartsWith("Update did not finish") && first.Builds == 1 && File.ReadAllText(tries).Trim() == Mine + " " + n, "stopped: GitHub refuses, and the build fails, time " + n + " (" + first.Shown + "; " + first.Builds + ")"); }
            Seen(Start(), "question", 0, "after the third it is asked"); File.Delete(In("fails")); net.Codes.Clear(); Seen(Start(), "question", 0, "and with GitHub's answer too"); Refuse(commit, release);
            UpdateState.Mark(marker, Mine); window = Opened(root); Do(window, "CheckUpdates"); Check(Field<string>(window.Surface, "_updateState") == "available", "stopped: GitHub refuses, and Check for updates is pressed: the build is offered (" + Field<string>(window.Surface, "_updateState") + ")");
            File.Delete(In("built")); Do(window, "ApplyUpdate"); Check(File.Exists(In("built")) && !File.Exists(marker), "stopped: and Update builds it"); window.Close();
            // Play, pressed while GitHub is asked: the update comes first, and no old game starts
            UpdateState.Mark(marker, Mine); File.Delete(In("built")); File.Delete(In("started")); var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); net.Asked.Clear(); net.Hold = answer.Task;
            window = Opened(root); var boot = (Task)Call(window, "CheckExternalChanges", true, false)!; Wait(() => net.Asked.Count > 0, 10); Call(window, "Action", "play"); Still(.2); answer.TrySetResult(); net.Hold = null; Wait(() => boot.IsCompleted);
            Check(File.Exists(In("built")) && !File.Exists(marker) && !File.Exists(In("started")) && !window.Surface.StartingGame, "stopped: GitHub refuses, and Play was pressed: the game is built first, and no old one starts"); window.Close();
            // GitHub refuses before the files are here: after the new launcher was put in place, and (Linux, macOS) in the step that brings them, which ends well all the same
            string[] arguments = global::OpenSmash.Program.Arguments; global::OpenSmash.Program.Arguments = ["--updated"]; first = Start(stopped: false); global::OpenSmash.Program.Arguments = arguments;
            Check(first == ("Update did not finish", 0), "refused: the new launcher is here, the game's files are not: it is said (" + first.Shown + "; " + first.Builds + ")"); first = Start(stopped: false); Check(first == ("", 0), "refused: an opening without an update on its way says nothing (" + first.Shown + "; " + first.Builds + ")");
            net.Codes.Clear(); net.Text[commit] = (Newer, ""); net.Text[Repo + "/compare/" + Mine + "..." + Newer] = ("{\"status\":\"ahead\",\"ahead_by\":3}", ""); first = Start(stopped: false); net.Text[commit] = (Mine, "");
            Check(first == ("Update did not finish", 0), "refused: a step that brought no files is no update (" + first.Shown + "; " + first.Builds + ")"); File.Delete(tries);
            net.Way = Way.Gone; Seen(Start(), "OpenSmash updated", 1, "without a connection too");
            File.WriteAllText(In("fails"), ""); first = Start(); File.Delete(In("fails")); Check(first.Builds == 1 && File.ReadAllText(tries).Trim() == Mine + " 1", "stopped: without a connection a build that fails is tried again at the next opening (" + first.Shown + "; " + first.Builds + ")"); net.Way = Way.Good; File.Delete(tries);

            // while it is built the window's bottom says the step, how far it is and for how long
            File.WriteAllText(In("steps"), "[9/10] Build the game (build/ssbu)\n"); UpdateState.Mark(marker, Mine); window = Opened(root); var s = window.Surface; boot = (Task)Call(window, "CheckExternalChanges", true, false)!;
            string Strip() => Field<string>(s, "_operationLabel") + " " + (int)Math.Round(Field<float>(s, "_loadProgress") * 100) + " | " + (typeof(ClassicSurface).GetProperty("WorkSays", Any)?.GetValue(s) ?? "");
            Wait(() => Strip().StartsWith("Build the game"), 20); s.FrozenTime += 5; string soon = Strip(); s.FrozenTime += 190; Check(soon == "Build the game -100 | Elapsed 0:05" && Strip() == "Build the game -100 | Still working   Elapsed 3:15", "steps: a step that names no share: its name, and the time that goes by (" + soon + "; " + Strip() + ")");
            Shot(window, "steps-none"); s.SetOperationProgress("Compiling the game", .48f); Check(Strip() == "Compiling the game 48 | Elapsed 3:15", "steps: with a share (" + Strip() + ")"); Shot(window, "steps-share"); window.Width = 1280; window.Height = 720; Shot(window, "steps-share-wide"); s.Navigate("mods_downloads"); s.FrozenTime += 9; Shot(window, "steps-share-short"); s.SetOperationProgress("Compiling the game", -1); Shot(window, "steps-none-short"); s.Navigate("play"); s.FrozenTime += 9;
            foreach (string code in new[] { "de", "ja" }) { string language = OpenSmash.Launcher.UiLocale.Preference; OpenSmash.Launcher.UiLocale.Select(code); s.FrozenTime += 20; s.SetOperationProgress("Compiling the game", -1); Shot(window, "steps-none-wide-" + code); OpenSmash.Launcher.UiLocale.Select(language); }
            File.Delete(In("steps")); Wait(() => boot.IsCompleted); Check(Strip().EndsWith("| "), "steps: and it is over with the update (" + Strip() + ")"); window.Close();

            // "OpenSmash updated" is no word for a game that cannot be started yet: it comes when the shaders are prepared
            Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", null); File.WriteAllText(In("tools/shader_aot.py"), "import os,sys,time\nif '--state' in sys.argv:\n print('{\"state\":\"'+('ready' if os.path.exists('made') else 'needed')+'\"}');sys.exit(0)\nwhile not os.path.exists('go'): time.sleep(.05)\nif os.path.exists('bad'): sys.exit(10)\nopen('made','w').close()\n");
            foreach (bool bad in new[] { false, true })
            {   // (the first: just replaced by the new launcher, and GitHub refuses to the end. The game is updated all the same)
                if (!bad) { Refuse(commit); global::OpenSmash.Program.Arguments = ["--updated"]; } else { net.Codes.Clear(); global::OpenSmash.Program.Arguments = arguments; }
                File.Delete(In("made")); File.Delete(In("go")); if (bad) File.WriteAllText(In("bad"), ""); UpdateState.Mark(marker, Mine); window = Opened(root); s = window.Surface; Call(window, "WatchShaders"); boot = (Task)Call(window, "CheckExternalChanges", true, false)!; var seen = new List<string>();
                bool Look() { Call(window, "GateTick"); string now = Says(s); if (now != "" && (seen.Count == 0 || seen[^1] != now)) seen.Add(now); return false; }
                Wait(() => { Look(); return !File.Exists(marker) && boot.IsCompleted; }); var clock = Stopwatch.StartNew(); Wait(() => Look() || clock.Elapsed.TotalSeconds > 3); var gate = s.ShaderGate();
                Check(seen.Count == 0 && gate?.Now == OpenSmash.Core.ShaderGate.Phase.Preparing, "updated: nothing is said while the shaders are prepared (" + string.Join(", ", seen) + "; " + gate?.Now + ")"); if (seen.Count > 0) s.Activate("modal:yes"); seen.Clear();
                File.WriteAllText(In("go"), "");
                if (bad)
                {
                    Wait(() => { Look(); return seen.Count > 0; }, 15); Check(seen.SequenceEqual(["The shaders could not be prepared."]), "updated: their preparation failed: that is said, and nothing else (" + string.Join(", ", seen) + ")");
                    File.Delete(In("bad")); s.Activate("modal:yes"); seen.Clear();
                }
                Wait(() => { Look(); return seen.Count > 0; }, 15); Check(seen.SequenceEqual(["OpenSmash updated"]) && s.ShaderGate() is { Open: true }, "updated: once they are prepared it is (" + string.Join(", ", seen) + ")"); window.Close();
            }
        }
        finally { net.Codes.Clear(); net.Way = Way.Good; net.Hold = null; File.Delete(In("steps")); File.WriteAllText(In("go"), ""); Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", auto); Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE", forced); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", "main"); }
    }

    static void Shot(MainWindow window, string name)
    {
        if (Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT")) is not { Length: > 0 } to) return;
        window.Surface.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } window.Surface.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using var frame = window.CaptureRenderedFrame()!; frame.Save(Path.Combine(to, name + ".png"));
    }

    // How far an update is, from what its tools print (lines of real updates, one of each system).
    static void Steps()
    {
        if (typeof(MainWindow).Assembly.GetType("OpenSmash.UpdateProgress") is not { } type) { Check(false, "steps: what the tools print is read"); return; }
        void Read(string system, params (string Line, string Shown)[] lines)
        {
            object far = Activator.CreateInstance(type)!; var wrong = new List<string>();
            foreach (var (line, shown) in lines)
            {
                bool changed = (bool)type.GetMethod("Line", Any)!.Invoke(far, [line])!; float share = (float)type.GetProperty("Share", Any)!.GetValue(far)!;
                string now = !changed ? "" : type.GetProperty("Label", Any)!.GetValue(far) + (share < 0 ? "" : " " + (int)Math.Round(share * 100)); if (now != shown) wrong.Add(line + " -> " + now);
            }
            Check(wrong.Count == 0, "steps: " + system + (wrong.Count == 0 ? "" : ": " + string.Join("; ", wrong)));
        }
        Read("Windows", ("[1/10] Get the newest OpenSmash", "Get the newest OpenSmash"), ("[4/10] The compiler", "The compiler"), ("  the compiler on this PC: 48 files", ""), ("[9/10] Build the game (build\\ssbu.exe)", "Build the game"),
            ("[1/9] Check the tools", "Check the tools"), ("[9/9] Build the game (build\\ssbu.exe)", "Build the game"), ("[#-----------------------------]   3%  estimating the time left  (writing the C code: main, 1 of 106 modules)", "Writing the C code 3"),
            ("[#-----------------------------]   3%  estimating the time left  (writing the C code: main, 2 of 106 modules)", ""), ("[##############----------------]  48%  about 3 min left  (compiling the game: 14 of 817 files)", "Compiling the game 48"),
            ("[##############----------------]  47%  about 3 min left  (compiling the game: 13 of 817 files)", ""), ("[#############################-]  98%  under a minute left  (linking)", "Linking 98"), ("[##############################] 100%  done", "Linking 100"),
            ("testing the plugins in the game \u2014 40%, under a minute left", "Testing the plugins 40"), ("  another update of this folder is still running: waiting until it has ended. If no update is running, restart the PC, then open OpenSmash again.", "Waiting for another build to end"), ("[2/10] Check this PC", "Check this PC"), ("", ""));
        Read("Linux", ("[6/9] DXVK and vkd3d (Direct3D 11 and 12 on Vulkan)", "DXVK and vkd3d"), ("  DXVK 3.1.1: 5 of 18 MB", "DXVK and vkd3d 27"), ("  vkd3d-proton 3.0: 1 of 10 MB", "DXVK and vkd3d 10"), ("[8/9] Build the game", "Build the game"),
            ("[############------------------]  43%  about 9 min left  (writing the C code: main, 60 of 106 modules)", "Writing the C code 43"), ("[##----------------------------]   7%  about 6 min left  (compiling game: 58 of 844 files)", "Compiling the game 7"),
            ("game: 60/844 compiled, 8s", ""), ("game: 384/844 compiled, 75s", "Compiling the game 45"), ("[#-----------------------------]   5%  about 1 min left  (compiling plugins: 1 of 20 files)", "Compiling the game 5"));
        Read("Mac", ("[2/10] Check this Mac", "Check this Mac"), ("[8/10] Build the game", "Build the game"), ("game: 512/664 compiled, 325s", "Compiling the game 77"), ("  shaders: 12 of 40", "Preparing shaders 30"), ("[9/10] Launchers: skipped", "Launchers"));
    }

    // Three days on Play, with the lobby up: what is asked, and what is kept.
    static void Rest(string root, StandIn net)
    {
        Made(root); net.Way = Way.Good; net.Text["/notices/launcher.json"] = (Posts(Post("one")), "\"c\""); net.Text[Repo + "/commits/main"] = (Mine, "");
        var window = Opened(root); var s = window.Surface; s.FrozenTime = null; s.Navigate("play"); Call(window, "CommunityStart"); Still(1);
        var timer = Field<DispatcherTimer>(window, "_healTimer"); timer.Interval = TimeSpan.FromMilliseconds(1);
        (double Heap, double Private, int Files, int Threads) Held()
        {
            for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            using var me = Process.GetCurrentProcess(); double own = OperatingSystem.IsLinux() ? long.Parse(File.ReadLines("/proc/self/smaps_rollup").First(l => l.StartsWith("Private_Dirty")).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024.0 : me.PrivateMemorySize64 / 1048576.0;
            return (GC.GetTotalMemory(true) / 1048576.0, own, OperatingSystem.IsLinux() ? Directory.GetFiles("/proc/self/fd").Length : me.HandleCount, me.Threads.Count);
        }
        void Go(double hours)
        {
            var from = SteadyClock.UtcNow; _gone += Real.Elapsed * (_fast - 5000); _fast = 5000; int n = 0;
            while ((SteadyClock.UtcNow - from).TotalHours < hours)
            {
                net.Text["/status.json"] = ($"{{\"online\":{n % 997},\"open_rooms\":{n++ % 31}}}", ""); Dispatcher.UIThread.RunJobs(); Thread.Sleep(1);
                if (n % 20 == 0) { s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } }
            }
            _gone += Real.Elapsed * (_fast - 1); _fast = 1; Still(1);
        }
        Go(12); net.Asked.Clear(); var early = Held(); Go(72); var late = Held();
        Console.WriteLine($"MEASURED three days on Play: .NET {early.Heap:0.0} to {late.Heap:0.0} MB, private {early.Private:0} to {late.Private:0} MB, open files {early.Files} to {late.Files}, threads {early.Threads} to {late.Threads}");
        Console.WriteLine("MEASURED asked in three days: " + string.Join(", ", net.Asked.GroupBy(a => a).OrderByDescending(g => g.Count()).Select(g => g.Key + " " + g.Count())));
        Check(late.Heap - early.Heap < 4 && late.Files - early.Files < 10 && late.Threads - early.Threads < 6, "rest: three days hold no more than half a day"); window.Close();
    }
}
