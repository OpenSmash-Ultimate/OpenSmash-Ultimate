using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The account, the boards and the update pages with answers that are wrong instead of missing (alone: --odd-answers): another page in
// place of an answer, half of one, one of another shape, a session that ended elsewhere, names and numbers of every size. One
// stand-in on this computer takes the place of every service (plain "no connection" is OfflineChecks.cs).
static class OddAnswerChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly List<string> Failed = [];
    static void Check(bool ok, string what) { if (!ok) Failed.Add(what); Console.WriteLine((ok ? "PASS " : "FAIL ") + what); }

    sealed record Reply(int Code, byte[] Body, string Kind = "application/json", string Head = "", int Missing = 0, int PauseMs = 0);
    static Reply Text(string body, int code = 200, string kind = "application/json", string head = "") => new(code, Encoding.UTF8.GetBytes(body), kind, head);

    sealed class Service : IDisposable
    {
        public readonly ConcurrentQueue<string> Asked = new();
        public Func<string, string, Reply?> Odd = (_, _) => null;   // (path, body: what is sent in place of the good answer)
        public string Name = "Tester"; public object Tag = 1234;   // (a number, or text)
        readonly TcpListener _door = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        public int Port => ((IPEndPoint)_door.LocalEndpoint).Port;
        public string At => "http://127.0.0.1:" + Port;
        public const string Id = "00000000-0000-4000-8000-0000000000aa";
        int _n;
        public Service() { _door.Start(); _ = Task.Run(async () => { try { while (true) { var c = await _door.AcceptTcpClientAsync(_stop.Token); _ = Task.Run(() => Answer(c)); } } catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { } }); }
        public int Count(string part) => Asked.Count(a => a.Contains(part));
        public void Dispose() { _stop.Cancel(); _door.Stop(); }
        public static string Session(string refresh) => $$$"""{"access_token":"a-{{{refresh}}}","refresh_token":"{{{refresh}}}","expires_in":3600,"user":{"id":"{{{Id}}}","email":"x@example.org","identities":[]}}""";
        Reply Good(string path)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (path.StartsWith("/auth/v1/token")) return Text(Session("r" + Interlocked.Increment(ref _n)));
            if (path.StartsWith("/rest/v1/profiles")) return Text(JsonSerializer.Serialize(new[] { new { username = Name, tag = Tag } }));
            if (path.EndsWith("/rpc/lobby_ticket")) return Text($"\"{Id}|Tester|{now + 3600}|{now}.mac\"");
            if (path.EndsWith("my_opensmash_mastery")) return Text("""[{"fighter":"mario","points":300,"veteran":0,"total":300,"games":4,"wins":3}]""");
            if (path.EndsWith("my_opensmash_mastery_rank")) return Text("""[{"pos":2,"id":"me","total":300,"total_count":9,"main_fighter":"mario"}]""");
            if (path.EndsWith("opensmash_mastery_board")) return Text("""[{"pos":1,"id":"a","name":"Ann","tag":1,"main_fighter":"fox","total":5200,"games":40},{"pos":2,"id":"me","name":"Tester","tag":1234,"main_fighter":"mario","total":300,"games":4}]""");
            if (path.EndsWith("ranked_board")) return Text("""[{"rank":1,"username":"Ann","tag":1,"rating":1700,"games":9,"wins":6,"losses":3,"placed":true,"tier":"Gold","tier_color":"#FFCC00","region":"eu","region_rank":1,"fighters":[{"fighter":"Fox","games":9,"wins":6}]}]""");
            if (path.StartsWith("/status.json")) return Text("""{"online":7,"open_rooms":2}""");
            if (path.StartsWith("/leaderboard.json")) return Text("""{"ranked":1,"players":[{"rank":1,"id":"a","gsp":5,"fighter":2}]}""");
            if (path.StartsWith("/gsp/me")) return Text("""{"id":"a","rank":1,"ranked":1,"name":"Tester","show":true,"fighters":[{"fighter":2,"gsp":5,"rank":1}]}""");
            if (path.StartsWith("/gsp/profile") || path.StartsWith("/auth/v1/logout")) return Text("{}");
            return Text("{}", 404);
        }
        async Task Answer(TcpClient c)
        {
            using var client = c;
            try
            {
                var s = c.GetStream(); var head = new StringBuilder(); var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n")) { if (await s.ReadAsync(one, _stop.Token) == 0) return; head.Append((char)one[0]); }
                string[] lines = head.ToString().Split("\r\n"); string path = lines[0].Split(' ')[1];
                int length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } sent ? int.Parse(sent[15..]) : 0;
                var body = new byte[length]; await s.ReadExactlyAsync(body, _stop.Token);
                Asked.Enqueue(path);
                var r = Odd(path, Encoding.UTF8.GetString(body)) ?? Good(path);
                await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {r.Code} X\r\nContent-Type: {r.Kind}\r\nContent-Length: {r.Body.Length + r.Missing}\r\n{r.Head}Connection: close\r\n\r\n"), _stop.Token);
                if (r.PauseMs == 0) await s.WriteAsync(r.Body, _stop.Token);
                else foreach (byte b in r.Body) { await s.WriteAsync(new[] { b }, _stop.Token); await Task.Delay(r.PauseMs, _stop.Token); }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
    }

    // what may stand in place of an answer
    static IEnumerable<(string Name, Func<string, string, Reply?> Odd)> Odds()
    {
        (string, Func<string, string, Reply?>) All(string name, Reply r) => (name, (_, _) => r);
        yield return All("a sign-in page of the network", Text("<!doctype html><title>Hotel Wi-Fi</title>Sign in", kind: "text/html"));
        yield return All("that page called JSON", Text("<!doctype html><title>Hotel Wi-Fi</title>Sign in"));
        yield return All("half of an answer", Text("""[{"username":"Tes"""));
        yield return All("an answer cut off", new(200, "{\"online\":7"u8.ToArray(), Missing: 400));
        yield return All("a list where an object was", Text("[]"));
        yield return All("an object where a list was", Text("{}"));
        yield return All("a number", Text("7"));
        yield return All("null", Text("null"));
        yield return All("nothing", Text(""));
        yield return All("fields of another kind", Text("""{"access_token":7,"refresh_token":[],"expires_in":"3600","user":"x","online":"7","players":{},"total":"9","fighters":"none","id":{},"0":null}"""));
        yield return All("fields that are null", Text("""{"access_token":null,"refresh_token":null,"expires_in":null,"user":null,"online":null,"players":null,"total":null,"fighters":null}"""));
        yield return All("rows of another kind", Text("""[{"username":7,"tag":"x","rank":"1","pos":null,"id":5,"name":[],"total":{},"fighter":null,"points":"many","fighters":{},"rating":"high"},null,7,[]]"""));
        yield return All("letters cut in half", Text("""[{"username":"\ud83d","tag":1,"id":"\ud83d","name":"\ud83d","fighter":"\ud83d","tier":"\ud83d","pos":1,"rank":1,"total":3}]"""));
        yield return All("an object with letters cut in half", Text("""{"online":7,"players":[{"rank":1,"id":"\ud83d","name":"\ud83d"}],"id":"\ud83d","fighters":[{"fighter":"\ud83d"}],"total":[{"id":"\ud83d"}]}"""));
        yield return All("10 MB of it", Text("[" + new string(' ', 10_000_000) + "7]"));
        yield return All("a redirect to itself", Text("", 302, head: "Location: /again\r\n"));
        yield return All("too many requests", Text("{\"code\":429,\"msg\":\"slow down\"}", 429, head: "Retry-After: 3600\r\n"));
        yield return All("a broken server", Text("{\"message\":\"boom\"}", 500));
        yield return All("a server being repaired", Text("busy", 503, "text/plain", "Retry-After: 600\r\n"));
    }

    static readonly string[] Variables = [Notices.Variable, "SSBU_OFFICIAL_LOBBY", "OPENSMASH_SUPABASE_URL", "OPENSMASH_SUPABASE_KEY", "OPENSMASH_SIGNIN_PAGE", "OPENSMASH_GITHUB_API", "OPENSMASH_GITHUB_WEB", "OPENSMASH_UPDATE_CHANNEL"];
    static readonly List<Exception> Stray = [];

    public static void Run(string temporary, string? pictures)
    {
        var before = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        using var net = new Service();
        TaskScheduler.UnobservedTaskException += (_, e) => { lock (Stray) Stray.Add(e.Exception); };
        Dispatcher.UIThread.UnhandledException += (_, e) => { lock (Stray) Stray.Add(e.Exception); e.Handled = true; };
        try
        {
            foreach (var (name, value) in new[] { (Notices.Variable, net.At + "/notices/launcher.json"), ("SSBU_OFFICIAL_LOBBY", "127.0.0.1:" + net.Port), ("OPENSMASH_SUPABASE_URL", net.At), ("OPENSMASH_SUPABASE_KEY", "test"),
                ("OPENSMASH_SIGNIN_PAGE", null), ("OPENSMASH_GITHUB_API", net.At), ("OPENSMASH_GITHUB_WEB", net.At), ("OPENSMASH_UPDATE_CHANNEL", null) }) Environment.SetEnvironmentVariable(name, value);
            Resumed(Path.Combine(temporary, "resumed"), net);
            Boards(Path.Combine(temporary, "boards"), net);
            SignIn(Path.Combine(temporary, "sign-in"), net);
            Ends(Path.Combine(temporary, "ends"), net);
            Players(Path.Combine(temporary, "players"), pictures);
            Updates(Path.Combine(temporary, "updates"), net, pictures);
            HandsOver(Path.Combine(temporary, "hands-over"));
            LauncherItself(Path.Combine(temporary, "launcher-itself"), net, pictures);
            Slow(Path.Combine(temporary, "slow"), net);
            PcDates(Path.Combine(temporary, "dates"));
            Ranked(Path.Combine(temporary, "ranked"));
            GC.Collect(); GC.WaitForPendingFinalizers(); Dispatcher.UIThread.RunJobs();
            Check(Stray.Count == 0, "no answer became an error that nobody looks after" + string.Concat(Stray.Select(e => e.GetBaseException()).DistinctBy(e => e.ToString()).Take(6).Select(e => "\n     " + e.GetType().Name + ": " + e.Message + e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("OpenSmash")))));
        }
        finally { foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value); }
        if (Failed.Count > 0) throw new Exception(Failed.Count + " failed:\n" + string.Join("\n", Failed));
    }

    static void Made(string root)
    {
        foreach (string d in new[] { "tools", "runtime", "config", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string exe = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(exe)!); File.WriteAllText(exe, "stand-in");
    }
    // the stand-in for a game built from that commit (on Windows the program says it: OpenSmash.Core/BuildCommit.cs)
    static void BuiltFrom(string root, string commit) => File.WriteAllText(new Project(root, Project.CurrentPlatform).GameExecutable, "stand-in SSBU-BUILD-COMMIT:" + commit);
    static MainWindow Opened(string root, int w = 960, int h = 540)
    {
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = w, Height = h }; window.Show(); window.Surface.FrozenTime = 10; return window;
    }
    static bool Wait(Func<bool> done, double seconds = 30)
    {
        var clock = Stopwatch.StartNew();
        while (!done()) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); if (clock.Elapsed.TotalSeconds > seconds) return false; }
        return true;
    }
    // what a call of the window's threw, or null
    static Exception? Do(MainWindow window, string method, params object?[] with)
    {
        Task? task = null;
        Dispatcher.UIThread.InvokeAsync(() => task = (Task)typeof(MainWindow).GetMethod(method, Any)!.Invoke(window, with)!);
        if (!Wait(() => task is { IsCompleted: true })) return new TimeoutException(method);
        return task!.Exception?.GetBaseException();
    }
    static T Field<T>(object of, string name) => (T)of.GetType().GetField(name, Any)!.GetValue(of)!;
    // (on a busy machine the first asking can come before the frame is there)
    static Avalonia.Media.Imaging.Bitmap Frame(MainWindow window)
    {
        for (int i = 0; i < 20; i++) { if (window.CaptureRenderedFrame() is { } frame) return frame; Thread.Sleep(50); window.Surface.InvalidateVisual(); }
        throw new InvalidOperationException("no frame was drawn");
    }
    static Exception? Drawn(MainWindow window)
    {
        try { window.Surface.FrozenTime += 5; window.Surface.InvalidateVisual(); window.CaptureRenderedFrame()?.Dispose(); return null; } catch (Exception e) { return e; }
    }

    // A session kept from last time, taken up with an odd answer to the first question, or to the second: kept, "can't reach", and
    // there again with the next good answer.
    static void Resumed(string root, Service net)
    {
        Made(root); string session = Path.Combine(root, "config", "session.dat");
        foreach (var (name, odd) in Odds())
            foreach (string at in new[] { "/auth/v1/token", "/rest/v1/profiles" })
            {
                net.Odd = (_, _) => null; File.WriteAllText(session, "kept"); if (OperatingSystem.IsWindows()) continue;
                var window = Opened(root); var c = window.Surface.Community; window.AccountInit(root); window.Surface.Navigate("profile");
                net.Odd = (p, b) => p.StartsWith(at) || p == "/again" ? odd(p, b) : null; net.Asked.Clear();
                var threw = Do(window, "AccountTakeUp", root, false); var drew = Drawn(window);
                bool noProfile = at.Contains("profiles") && name is "a list where an object was" or "rows of another kind";   // (those are accounts without a profile, or without a name)
                Check(threw == null && drew == null && !c.SignedIn && (noProfile ? c.Error != "" : c.Unreachable && c.Error == "") && !c.Resuming && File.Exists(session) && File.ReadAllText(session).Length > 1,
                    $"a kept session, and {name} from {at}: kept, not reached ({threw?.GetType().Name ?? drew?.GetType().Name ?? "error \"" + c.Error + "\""}, unreachable {c.Unreachable}, {net.Asked.Count} asked)");
                net.Odd = (_, _) => null; threw = Do(window, "AccountTakeUp", root, true);
                Check(threw == null && c.SignedIn && c.ShownName == "Tester#1234", $"and signed in as before with the next answer ({c.ShownName})");
                window.Close();
            }
    }

    // Everything a signed-in player's Profile asks, answered oddly: what was there stays, and nothing falls.
    static void Boards(string root, Service net)
    {
        Made(root); if (OperatingSystem.IsWindows()) return;
        net.Odd = (_, _) => null; File.WriteAllText(Path.Combine(root, "config", "session.dat"), "kept");
        var window = Opened(root); var s = window.Surface; var c = s.Community; c.Enabled = true; window.AccountInit(root);
        typeof(MainWindow).GetField("_communityOn", Any)!.SetValue(window, true); typeof(MainWindow).GetField("_communityRoot", Any)!.SetValue(window, root); typeof(MainWindow).GetField("_profileSeen", Any)!.SetValue(window, true);
        s.Navigate("profile"); Do(window, "AccountTakeUp", root, false); Do(window, "AccountLoadGsp", root); Do(window, "ServiceRefresh"); Do(window, "RankedRefresh", true); Do(window, "CommunityRefresh"); Wait(() => c.Mastery != null, 5);
        Check(c.SignedIn && c.Mastery?.Total == 300 && c.TopMastery?.Count == 2 && c.RankedRows?.Count == 1 && c.Top.Count == 1, "Profile: everything there with good answers");
        foreach (var (name, odd) in Odds())
        {
            net.Odd = (_, _) => null; Again(); Do(window, "ServiceRefresh"); Do(window, "RankedRefresh", true); Do(window, "AccountLoadGsp", root);
            net.Odd = odd; net.Asked.Clear();
            Again();
            typeof(Account).GetField("ticketKept", Any)!.SetValue(window.AccountForTests!, null);
            var threw = new[] { Do(window, "AccountLoadGsp", root), Do(window, "ServiceRefresh"), Do(window, "RankedRefresh", true), Do(window, "CommunityRefresh"), Do(window, "AccountAction", "community:shown", root), Do(window, "AccountPassForGame", root), Drawn(window) }.Where(e => e != null).ToList();
            c.Error = "";
            Check(threw.Count == 0, $"Profile, open, and {name} to everything: nothing falls {string.Join("; ", threw.Select(e => e!.GetType().Name + " " + e.Message + e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("OpenSmash"))))}");
            Check(c.SignedIn && c.Mastery?.Total == (name is "a list where an object was" ? 0 : 300) && c.Top.Count == 1 && (c.Top[0].Id == "a" || name.StartsWith("an object with letters")) && c.TopMastery?.Count == (name is "a list where an object was" ? 0 : 2), $"and the points and the board stay ({c.Mastery?.Total}, top {c.Top.Count}, mastery {c.TopMastery?.Count}, ranked {c.RankedRows?.Count}; {net.Asked.Count} asked)");
            net.Odd = (_, _) => null;
            // (the session with odd tokens: the next good answer goes on)
            typeof(Account).GetField("accessUntil", Any)!.SetValue(window.AccountForTests!, DateTime.MinValue); net.Odd = (p, b) => p.StartsWith("/auth/v1/token") || p == "/again" ? odd(p, b) : null;
            var fell = Do(window, "AccountLoadGsp", root); net.Odd = (_, _) => null; typeof(Account).GetField("ticketKept", Any)!.SetValue(window.AccountForTests!, null);
            var after = Do(window, "AccountLoadGsp", root); string? ticket = null; try { ticket = Task.Run(() => window.AccountForTests!.LobbyTicketAsync()).Result; } catch { }
            Check(fell == null && after == null && ticket != null && c.SignedIn, $"and a renewal answered with {name}: signed in still, a ticket with the next answer ({fell?.GetType().Name} {after?.GetType().Name} ticket {ticket != null})");
        }
        window.Close();
        void Again() { typeof(MainWindow).GetField("_boardAt", Any)!.SetValue(window, DateTime.MinValue); foreach (string pace in Paces) typeof(MainWindow).GetField(pace, Any)!.SetValue(window, new AskPace()); Forget(window); }
    }

    static readonly string[] Paces = ["_boardPace", "_ownPace", "_matchesPace"];
    static void Forget(MainWindow window) { var kept = typeof(MainWindow).GetField("_rankedKept", Any)!.GetValue(window)!; kept.GetType().GetMethod("Clear")!.Invoke(kept, null); }

    // How often the ranked board, the player's own row and their matches are asked for: a good answer, a broken service, one that is
    // slow, a page that is left, a window that is minimized, a ranked match that ended. The clock is moved by hand.
    internal static void Ranked(string root)
    {
        using var net = new Service(); var pc = SteadyClock.Pc; var gone = TimeSpan.Zero; var old = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        try
        {
            SteadyClock.Pc = () => DateTime.UtcNow + gone;
            foreach (var (name, value) in new[] { (Notices.Variable, net.At + "/notices/launcher.json"), ("SSBU_OFFICIAL_LOBBY", "127.0.0.1:" + net.Port), ("OPENSMASH_SUPABASE_URL", net.At), ("OPENSMASH_SUPABASE_KEY", "test"), ("OPENSMASH_GITHUB_API", net.At), ("OPENSMASH_GITHUB_WEB", net.At) }) Environment.SetEnvironmentVariable(name, value);
            Made(root); string file = Path.Combine(root, "config", "session.dat");
            if (OperatingSystem.IsWindows()) File.WriteAllBytes(file, System.Security.Cryptography.ProtectedData.Protect("kept"u8.ToArray(), "opensmash session"u8.ToArray(), System.Security.Cryptography.DataProtectionScope.CurrentUser));
            else File.WriteAllText(file, "kept");
            const string Mine = """{"season":{"name":"Season 1"},"placement_games":5,"ranked_fighters":[],"recent":[{"fighter":"mario","opponent":"Ann","won":true,"rating_before":1500,"rating_after":1510}]}""";
            Func<string, string, Reply?> good = (p, _) => p.EndsWith("/my_ranked") ? Text(Mine) : null;
            net.Odd = good;
            var window = Opened(root); var s = window.Surface; var c = s.Community; c.Enabled = true; window.AccountInit(root);
            typeof(MainWindow).GetField("_communityOn", Any)!.SetValue(window, true); typeof(MainWindow).GetField("_communityRoot", Any)!.SetValue(window, root); typeof(MainWindow).GetField("_profileSeen", Any)!.SetValue(window, true);
            s.Navigate("settings"); Do(window, "AccountTakeUp", root, false); Wait(() => false, 0.5);
            int Mines() => net.Count("/my_ranked"); int Boards() => net.Count("/ranked_board"); int All() => Mines() + Boards();
            void Call(string name) => Dispatcher.UIThread.InvokeAsync(() => typeof(MainWindow).GetMethod(name, Any)!.Invoke(window, null));
            // (every way a page or the window asks, as often as they like)
            void Everything(int times = 5) { for (int i = 0; i < times; i++) { Do(window, "RankedRefresh", false); Do(window, "MatchesRefresh", false); Do(window, "RankedMineRefresh", false); Do(window, "ArenaLook", false, false); Call("RankedAgain"); Do(window, "ProfileHeal"); } Wait(() => false, 0.2); }
            Check(c.SignedIn, "ranked: signed in"); Everything(); Check(All() == 0, $"ranked: nothing is asked for on a page without it ({All()})");
            s.Navigate("profile"); Everything();
            Check(Mines() == 1 && Boards() == 2 && c.RankedRows?.Count == 1 && c.Matches?.Count == 1, $"ranked: Profile opened: the matches once, the board and the player's own row once ({Mines()}, {Boards()})");
            gone += TimeSpan.FromMinutes(4); Everything(); Check(All() == 3, $"ranked: four minutes later nothing again ({All()})");
            gone += TimeSpan.FromMinutes(1.5); Everything(); Check(Mines() == 2 && Boards() == 4, $"ranked: after five minutes once more ({Mines()}, {Boards()})");
            window.WindowState = Avalonia.Controls.WindowState.Minimized; gone += TimeSpan.FromMinutes(6); Everything(); Check(All() == 6, $"ranked: a minimized window asks nothing ({All()})");
            window.WindowState = Avalonia.Controls.WindowState.Normal; Everything(); Check(Mines() == 3 && Boards() == 6, $"ranked: on screen again, once ({Mines()}, {Boards()})");
            typeof(MainWindow).GetField("_arenaHidden", Any)!.SetValue(window, true); Dispatcher.UIThread.InvokeAsync(() => typeof(MainWindow).GetMethod("ArenaHideForGame", Any)!.Invoke(window, [false])); Wait(() => Mines() == 4, 5); Everything();
            Check(Mines() == 4 && Boards() == 7, $"ranked: a ranked match ended: the player's matches and row once more, at once ({Mines()}, {Boards()})");
            foreach (var (name, slow) in new[] { ("a service that answers 500", false), ("a service that answers nothing in time", true) })
            {
                // (in time: the account's own limit of 20 seconds, made short here)
                gone += TimeSpan.FromMinutes(6); net.Odd = (p, _) => p.EndsWith("/my_ranked") || p.EndsWith("/ranked_board") ? slow ? new Reply(200, new byte[400], PauseMs: 50) : Text("{\"code\":\"57014\",\"message\":\"canceling statement due to statement timeout\"}", 500) : null;
                if (slow) ((HttpClient)typeof(Account).GetField("http", Any)!.GetValue(window.AccountForTests!)!).Dispose();
                if (slow) typeof(Account).GetField("http", Any)!.SetValue(window.AccountForTests!, new HttpClient { Timeout = TimeSpan.FromSeconds(0.5) });
                int from = All(); var steps = new List<int>(); Everything(2); steps.Add(All() - from);
                foreach (int wait in new[] { 30, 60, 120, 300, 300 })
                {
                    gone += TimeSpan.FromSeconds(wait - 8); int had = All(); Everything(2); if (All() != had) steps.Add(-wait);
                    gone += TimeSpan.FromSeconds(9); Everything(2); steps.Add(All() - had);
                }
                Check(steps.SequenceEqual([3, 3, 3, 3, 3, 3]), $"ranked: {name}: asked again after 30, 60, 120, 300 and 300 seconds, once each ({string.Join(" ", steps)})");
                Check(c.RankedRows?.Count == 1 && c.Matches?.Count == 1 && c.MyRank != null && Drawn(window) == null, $"ranked: {name}: the board, the matches and the rank stay on the page");
                from = All(); Dispatcher.UIThread.InvokeAsync(() => c.RankedRegion = 1); c.RankedRows = null; c.RankedAsked = false; Everything(1);
                Check(All() == from && c.RankedAsked && c.RankedFailed, $"ranked: {name}: another region waits as well, and says there is no answer"); c.RankedRegion = 0; Everything(1);
                Check(All() == from && c.RankedRows?.Count == 1 && !c.RankedFailed, $"ranked: {name}: the first region's board is there again");
                gone += TimeSpan.FromSeconds(31); for (int i = 0; i < 4; i++) Do(window, "RankedRefresh", true); int pressed = net.Count("/ranked_board");
                gone += TimeSpan.FromMinutes(6); net.Odd = good; if (slow) { typeof(Account).GetField("http", Any)!.SetValue(window.AccountForTests!, new HttpClient()); } from = All(); Everything();
                Check(All() - from == 3 && !c.RankedFailed, $"ranked: {name}: well again, each once ({All() - from}, {pressed})");
            }
            window.Close();
        }
        finally { SteadyClock.Pc = pc; foreach (var (name, value) in old) Environment.SetEnvironmentVariable(name, value); }
        if (Failed.Count > 0) throw new Exception(Failed.Count + " failed:\n" + string.Join("\n", Failed));
    }

    // Players and boards of every size: what is drawn stands in its place and says nothing senseless.
    static void Players(string root, string? pictures)
    {
        Made(root); var window = Opened(root, 1280, 720); var s = window.Surface; var c = s.Community; c.Enabled = c.AccountMode = c.AccountPage = true; s.Navigate("profile");
        void Shot(string name, int w = 1280, int h = 720)
        {
            window.Width = w; window.Height = h; Exception? fell = Drawn(window); s.FrozenTime += 2; s.InvalidateVisual();
            try { using var frame = Frame(window); if (pictures != null) frame.Save(Path.Combine(pictures, name + ".png")); } catch (Exception e) { fell ??= e; }
            lock (Stray) { fell ??= Stray.FirstOrDefault(); Stray.Clear(); }   // (what falls while painting comes to the window thread's own handler)
            Check(fell == null, $"Profile is drawn: {name} {fell?.GetType().Name} {fell?.Message}");
        }
        RankedRow Ranked(string name, object tag, long rank, double rating = 1500, int wins = 0, int losses = 0, string tier = "Gold", string fighter = "Joker", string region = "eu") =>
            new() { Rank = rank, RegionRank = rank, Username = name, Tag = NameCode.Of(tag.ToString()) ?? "", Rating = rating, Wins = wins, Losses = losses, Placed = true, Tier = tier, TierColor = "#FFCC00", Region = region, Fighters = [new() { Fighter = fighter }] };
        MasteryRow Point(int i, string name, long points, string fighter = "fox") => new() { Id = "p" + i, Name = name, Pos = i, Points = points, MainFighter = fighter };
        void Me(string name, string tag = "0001") { c.Me = new OpenSmash.Core.Profile { Id = "x", Username = name, Tag = tag }; }

        string Order(string text) => string.Join("|", Faces.Parts(text).Select(q => (q.Left ? "<" : "") + q.Text));
        Check(Order("محمد علي#0001") == "<محمد علي|#0001" && Order("Vex שלום עולם!") == "Vex |<שלום עולם|!" && Order("Vex") == "Vex", "names from right to left: laid out in their parts");
        Me("Tester"); c.MasteryAsked = c.RankedAsked = c.TopMasteryAsked = true; c.Mastery = new MasteryMe { FromService = true }; c.RankedRows = []; c.TopMastery = [];
        Shot("new-ranked"); s.Activate("comp:tab:mastery"); Shot("new-mastery");
        c.Mastery = new MasteryMe { FromService = true, Fighters = [new() { Fighter = "mario", Points = 1, Games = 1, Wins = 0 }], Rank = new() { Pos = 1, Total = 1, TotalCount = 1, Id = "p1" } }; c.TopMastery = [Point(1, "Tester", 1, "mario")]; Shot("one-match");
        c.Mastery = new MasteryMe { FromService = true, Fighters = [new() { Fighter = "mario", Points = 98_765_432, Games = 100_000, Wins = 54_321 }, new() { Fighter = "new_fighter_of_next_year", Points = 12_345_678, Games = 99_999, Wins = 50_000 }, new() { Fighter = "rosetta", Points = 1_000_000, Games = 99_999, Wins = 50_000 }], Rank = new() { Pos = 1_234_567, Total = 112_111_110, TotalCount = 9_999_999, Id = "me", MainFighter = "new_fighter_of_next_year" } };
        c.TopMastery = [.. Enumerable.Range(1, 10).Select(i => Point(i, i % 2 == 0 ? "x" : "ABCDEFGHIJKLMNOPQRSTUVWXYZ123456", 987_654_321_000 - i, i == 3 ? "new_fighter_of_next_year" : "fox"))];
        foreach (var (name, file) in new[] { ("ABCDEFGHIJKLMNOPQRSTUVWXYZ123456", "32"), ("x", "1"), ("😀😀 Ñandú 🎮", "emoji"), ("محمد علي", "rtl"), ("שלום Vex עולם 7", "hebrew"), ("さくら桜🌸", "ja"), ("😀", "one-emoji"), ("👨‍👩‍👧‍👦👨‍👩‍👧‍👦👨‍👩‍👧‍👦👨‍👩‍👧‍👦👨‍👩‍👧‍👦👨‍👩‍👧‍👦👨‍👩‍👧‍👦", "families") }) { Me(name); Shot("name-" + file); }
        Me("ABCDEFGHIJKLMNOPQRSTUVWXYZ123456"); s.Activate("comp:tab:ranked");
        c.RankedMine = Ranked("ABCDEFGHIJKLMNOPQRSTUVWXYZ123456", 1, 1_234_567, 9_999_999, 60_000, 40_000, "A tier with a very long name", "Somebody New");
        c.RankedRows = [Ranked("محمد علي", 9999, 1, 2500.6, 100_000, 99_999), Ranked("😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀", 7, 1, 2500.6), Ranked("tie", "48K1", 1, 2500.6, tier: ""), Ranked("WWWWWWWWWWWWWWWWWWWW", "WWWWWWWW", 1, 2500.6), .. Enumerable.Range(5, 6).Select(i => Ranked("Player " + i, i, i, 2000 - i, fighter: "Somebody New", region: "mars"))];
        Shot("large-ranked"); Shot("large-ranked-narrow", 800, 450); s.Activate("comp:tab:me"); Shot("large-me-narrow", 800, 450); s.Activate("comp:tab:ranked"); c.RankedRegion = 1; Shot("large-ranked-region"); s.Activate("comp:tab:mastery"); Shot("large-mastery");
        byte[] Picture(int side) { using var b = new SkiaSharp.SKBitmap(side, side); b.Erase(SkiaSharp.SKColors.Orange); using var d = SkiaSharp.SKImage.FromBitmap(b).Encode(SkiaSharp.SKEncodedImageFormat.Png, 90); return d.ToArray(); }
        foreach (var (what, bytes) in new (string, byte[])[] { ("0-bytes", []), ("a-page", "<html>404</html>"u8.ToArray()), ("half", Picture(256)[..200]), ("4000", Picture(4000)), ("gif", Convert.FromBase64String("R0lGODlhAQABAIAAAAUEBAAAACwAAAAAAQABAAACAkQBADs=")) }) { c.Avatar = bytes; Shot("picture-" + what); }
        c.Avatar = null;
        byte[] cut = Picture(64)[..12]; c.IconBytes = _ => cut; ((System.Collections.IDictionary)Field<object>(s, "_fighterIcons")).Clear(); c.Icons++; Shot("icon-cut"); c.IconBytes = _ => null;
        foreach (var (what, bytes) in new (string, byte[]?)[] { ("nothing", null), ("0 bytes", []), ("a page", "<html>404</html>"u8.ToArray()), ("12 bytes of a PNG", cut) })
        {
            Exception? fell = null; try { using var read = ClassicSurface.ReadNewsImage(bytes); if (read != null) fell = new InvalidDataException("a picture"); } catch (Exception e) { fell = e; }
            Check(fell == null, $"a post's picture that is {what}: none {fell?.Message}");
        }
        c.TopMastery = [Point(1, "Only one", 5)]; c.Mastery = null; Shot("one-row");
        window.Close();
    }

    // Settings > Update on a release's copy, asked of a GitHub that answers oddly, and with releases of every kind of name.
    // Linux: the hand-over itself, in a program of its own that ends with it: this one as the old launcher, a copy of it as the new one. (On
    // Windows with the C library that has the same call; so a mistake in how it is made is seen here.)
    public const string GoOnFile = "OPENSMASH_TEST_GO_ON";
    static string GoOnRoot => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    public static void GoOnHere(string way)
    {
        if (way == "no such call") UnixLauncher.Native = ("no-such-library", "execve"); else if (OperatingSystem.IsWindows()) UnixLauncher.Native = ("msvcrt.dll", "_execve");
        UnixLauncher.Start(GoOnRoot, false); UnixLauncher.GoOn(); Console.WriteLine("came back");
    }
    static void HandsOver(string temporary)
    {
        Directory.CreateDirectory(temporary); Directory.CreateDirectory(Path.Combine(GoOnRoot, "build")); string place = UnixLauncher.Place(GoOnRoot, false), old = Path.Combine(GoOnRoot, ".OpenSmash-launcher.old"), log = Path.Combine(GoOnRoot, "build", "launcher_update.log"), me = Environment.ProcessPath!;
        string[] made = [place, place + ".exe", old, log];   // (the second: Windows' call wants the ending)
        bool Cleared() { foreach (string f in made) try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } return true; }   // (not while it is still ending)
        try
        {
            foreach (string way in new[] { "in this process", "no such call", "refused" })
            {
                Wait(Cleared, 10);
                if (way == "refused") { File.WriteAllText(place, "not a program"); File.Copy(me, old); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(place, File.GetUnixFileMode(me)); }
                else { File.Copy(me, place); if (OperatingSystem.IsWindows()) File.Copy(me, place + ".exe"); }
                string said = Path.Combine(temporary, way.Replace(' ', '-') + ".txt"); string Said() { try { return File.Exists(said) ? File.ReadAllText(said) : ""; } catch (IOException) { return ""; } }
                var start = new ProcessStartInfo(me, ["--go-on", way]) { UseShellExecute = false, RedirectStandardOutput = true }; start.Environment[GoOnFile] = said;
                using var first = Process.Start(start)!; var words = first.StandardOutput.ReadToEndAsync(); first.WaitForExit(30000); Wait(() => Said().Length > 0, 30); Wait(() => words.IsCompleted, 10);
                string got = Said(), wrote = File.Exists(log) ? File.ReadAllText(log) : ""; bool back = words.IsCompleted && words.Result.Contains("came back");
                Check(got.EndsWith("|--updated|--project|" + GoOnRoot) && back == (way != "in this process") && (way == "in this process") == (wrote == "") && (OperatingSystem.IsWindows() || way != "in this process" || got.StartsWith(first.Id + "|"))
                    && (way != "refused" || wrote.Contains("old one put back")), $"Linux: the new launcher goes on ({way}): \"{got}\"{(back ? ", started beside it" : "")} {wrote}");
            }
        }
        finally { Wait(Cleared, 10); }
    }

    // Linux and macOS: at the opening the launcher takes the release's launcher by itself, restarts into it and goes on with the game, as on
    // Windows; and what happens when it cannot. (Here on every system, with the project of one of those, an archive like the release's, and
    // the new program's own run and start stood in for.)
    static void LauncherItself(string root, Service net, string? pictures)
    {
        string? forced = Environment.GetEnvironmentVariable("OPENSMASH_FORCED_UPDATE"), reports = Environment.GetEnvironmentVariable("OPENSMASH_SETUP_REPORTS");
        string[] before = global::OpenSmash.Program.Arguments; string? own = MainWindow.OwnProgram;
        string mine = new('4', 40), commit = new('5', 40);
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE", null); Environment.SetEnvironmentVariable("OPENSMASH_SETUP_REPORTS", "0");
            int n = 0, shots = 0;
            foreach (var platform in new[] { DesktopPlatform.Linux, DesktopPlatform.MacOS, DesktopPlatform.Windows })
            {
                bool mac = platform == DesktopPlatform.MacOS; string on = platform + ": ", dir = "", place = "", program = ""; byte[] archive = Archive(mac, "new"); string named = Releases.Sha256(archive);
                int files = 0, starts = 0; Reply? odd = null; string cannot = ""; bool refused = false;
                string In(params string[] p) => Path.Combine([dir, .. p]);
                // a folder at that commit with the old launcher in it; the release is 0.6.4-rc.6 at the other
                MainWindow Folder(string at, string launcher, bool updated = false)
                {
                    dir = Path.Combine(root, platform + "-" + ++n); Made(dir); File.WriteAllText(In("tools", "source_version.txt"), at + " 2026-12-26\n"); BuiltFrom(dir, at); Directory.CreateDirectory(In("config")); File.WriteAllText(In("config", "version.ini"), "1");
                    place = UnixLauncher.Place(dir, mac); program = mac ? Path.Combine(place, "Contents", "MacOS", "OpenSmash.Avalonia") : place; Directory.CreateDirectory(Path.GetDirectoryName(program)!); File.WriteAllText(program, "old"); if (mac) File.WriteAllText(Path.Combine(place, "Contents", "gone.txt"), "of the old one");
                    MainWindow.OwnProgram = program; return Again(launcher, updated);
                }
                MainWindow Again(string launcher, bool updated)
                {
                    files = starts = 0; Updater.TestCurrent = SemVer.Parse(launcher); global::OpenSmash.Program.Arguments = updated ? ["--updated"] : [];
                    var window = Opened(dir); typeof(MainWindow).GetField("_project", Any)!.SetValue(window, new Project(dir, platform)); typeof(MainWindow).GetField("_backgroundActions", Any)!.SetValue(window, true); return window;
                }
                UnixLauncher.TestRun = p => File.ReadAllText(p) != "new" ? "not the new one" : cannot.Length > 0 ? cannot : null;
                UnixLauncher.TestStart = p => { starts++; if (refused) throw new IOException("refused"); };
                string Release() => $"{{\"tag_name\":\"v0.6.4-rc.6\",\"prerelease\":true,\"html_url\":\"https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases/tag/v0.6.4-rc.6\",\"assets\":[{{\"name\":\"{Releases.ManifestName}\",\"browser_download_url\":\"{net.At}/manifest\"}},{{\"name\":\"launcher.tar.gz\",\"browser_download_url\":\"{net.At}/launcher.tar.gz\"}}]}}";
                net.Odd = (p, _) => p.Contains("/commits/") ? Text(commit) : p.Contains("/compare/") ? Text("{\"status\":\"ahead\",\"ahead_by\":3}") : p.Contains("/releases?") ? Text("[" + Release() + "]")
                    : p == "/manifest" ? Text($"{{\"schema\":1,\"version\":\"0.6.4-rc.6\",\"commit\":\"{commit}\",\"launcher\":{{\"{Releases.Platform}\":{{\"file\":\"launcher.tar.gz\",\"sha256\":\"{named}\"}}}}}}")
                    : p == "/launcher.tar.gz" ? Counted() : null;
                Reply Counted() { Interlocked.Increment(ref files); return odd ?? new(200, archive); }
                string State(MainWindow w) => Field<string>(w.Surface, "_updateState"); string Said(MainWindow w) => Field<string>(w.Surface, "_updateMessage"); bool Closed(MainWindow w) => Field<bool>(w, "_closed");
                string Box(MainWindow w) { var f = typeof(ClassicSurface).GetField("_modalShown", Any)!; var shown = f.GetValue(w.Surface); if (shown != null && pictures != null && ++shots <= 2) using (var frame = Frame(w)) frame.Save(Path.Combine(pictures, $"launcher-not-updated-{shots}.png"));
                    f.SetValue(w.Surface, null); return shown == null ? "" : string.Join(" ", shown.GetType().GetFields(Any).Select(x => x.GetValue(shown)).Concat(shown.GetType().GetProperties(Any).Select(x => x.GetValue(shown))).OfType<string>().Distinct()); }
                bool Old() => File.Exists(program) && File.ReadAllText(program) == "old"; string Left() => string.Join(",", Directory.GetFileSystemEntries(dir, ".OpenSmash-*").Select(Path.GetFileName)); bool GameTouched() => Directory.Exists(In("build", "logs")) && File.Exists(In("build", "logs", "source_update.log"));
                string Log() => File.Exists(In("build", "launcher_update.log")) ? File.ReadAllText(In("build", "launcher_update.log")) : "";
                Exception? Boot(MainWindow w) => Do(w, "CheckUpdates", true, false);

                if (platform == DesktopPlatform.Windows)
                {
                    var win = Folder(commit, "0.6.4-rc.5"); var bad = Boot(win);
                    Check(bad == null && State(win) == "uptodate" && Said(win) == "OpenSmash is up to date." && files == 0 && starts == 0, on + $"as before, an older launcher that is not the folder's own is not offered one ({State(win)} \"{Said(win)}\") {bad?.Message}"); win.Close(); continue;
                }
                // the game and the launcher are old: the launcher first, nobody pressing anything
                var w = Folder(mine, "0.6.4-rc.5"); var threw = Boot(w);
                Check(threw == null && files == 1 && starts == 1 && Closed(w) && File.Exists(program) && File.ReadAllText(program) == "new" && !GameTouched(), on + $"opened with a newer release out: it takes the launcher first, starts it and closes ({files} files, {starts} starts, closed {Closed(w)}) {threw?.Message} {Log()}");
                Check(Left() == ".OpenSmash-launcher.old" && (!mac || !File.Exists(Path.Combine(place, "Contents", "gone.txt"))) && (mac || File.Exists(In("opensmash-fighter-icons.zip"))), on + $"the old one is kept beside it, whole ({Left()})");
                // the new one, started so: it goes on with the game and takes no launcher
                w = Again("0.6.4-rc.6", updated: true); threw = Boot(w);
                Check(threw == null && files == 0 && starts == 0 && !Closed(w) && Said(w).StartsWith("Update did not finish: ") && !w.Surface.OperationRunning, on + $"the new launcher goes on with the game's update by itself ({State(w)} \"{Said(w)}\") {threw?.Message}"); w.Close();   // (the step itself cannot run in this folder)
                void Drop(MainWindow of) { typeof(MainWindow).GetMethod("DropOldLauncher", Any)!.Invoke(of, []); }   // (what the first page does)
                w = Again("0.6.4-rc.5", updated: false); typeof(MainWindow).GetField("_updateBusy", Any)!.SetValue(w, true); w.Surface.OperationRunning = true; Drop(w); System.Threading.Thread.Sleep(200); Check(Left() == ".OpenSmash-launcher.old", on + "an update that is running keeps what it put aside " + Left()); w.Surface.OperationRunning = false; w.Close();
                w = Again("0.6.4-rc.6", updated: true); typeof(MainWindow).GetField("_updateBusy", Any)!.SetValue(w, true); w.Surface.OperationRunning = true; Drop(w);
                Check(Wait(() => Left() == "", 10), on + "the new launcher's first page: the old one goes, with the game's update at work already " + Left()); w.Surface.OperationRunning = false; w.Close();
                // the game is new, only the launcher is old
                w = Folder(commit, "0.6.4-rc.5"); threw = Boot(w); Check(threw == null && files == 1 && starts == 1 && Closed(w) && !GameTouched(), on + $"only the launcher is old: taken by itself too, nothing of the game is touched ({files} files, {starts} starts) {threw?.Message} {Log()}");
                w = Again("0.6.4-rc.6", updated: true); threw = Boot(w); Check(threw == null && State(w) == "uptodate" && Said(w) == "OpenSmash is up to date." && files == 0, on + $"and the new one is up to date ({State(w)} \"{Said(w)}\")"); w.Close();
                // it cannot be had: said with the page, the old one stays, the game can be played, Update tries again
                foreach (var (name, reply) in new (string, Reply)[] { ("the file is not there", Text("", 404)), ("another file than the release names", Text("x")) })
                {
                    odd = reply; w = Folder(commit, "0.6.4-rc.5"); threw = Boot(w); string box = Box(w);
                    Check(threw == null && files == 1 && starts == 0 && !Closed(w) && Old() && Left() == "" && State(w) == "available" && !w.Surface.OperationRunning && box.Contains("Open in browser"), on + $"{name}: said with its page a button away, the old launcher stays and Play is open ({files} files, {State(w)}, \"{box}\", {Left()}) {threw?.Message}");
                    odd = null; threw = Do(w, "ApplyUpdate"); Check(threw == null && starts == 1 && Closed(w), on + $"{name}: Update takes it once it is there ({files} files) {threw?.Message}");
                }
                // the new one does not run here, or the system refuses to start it
                cannot = "exit 127"; w = Folder(commit, "0.6.4-rc.5"); threw = Boot(w); string why = Box(w); Check(threw == null && starts == 0 && Old() && Left() == "" && !Closed(w) && why.Contains("exit 127"), on + $"a new launcher that does not run on this computer never takes the place ({why}) {threw?.Message}"); w.Close(); cannot = "";
                refused = true; w = Folder(commit, "0.6.4-rc.5"); threw = Boot(w); Box(w); Check(threw == null && starts == 1 && Old() && Left() == "" && !Closed(w) && Log().Contains("old one put back"), on + $"a new launcher that is refused: the old one is put back {Left()} {threw?.Message}"); w.Close();
                w = Again("0.6.4-rc.5", updated: true); threw = Boot(w); Check(threw == null && files == 0 && starts == 0 && State(w) == "available", on + $"and, started again by itself, it does not try again and again ({State(w)}, {files} files)"); w.Close(); refused = false;
                refused = true; w = Folder(mine, "0.6.4-rc.5"); threw = Boot(w); Check(threw == null && starts == 1 && Old() && Said(w).StartsWith("Update did not finish: "), on + $"without the new launcher the game's update goes on ({Said(w)}) {threw?.Message}"); w.Close(); refused = false;
                // one that lies elsewhere
                w = Folder(commit, "0.6.4-rc.5"); MainWindow.OwnProgram = Path.Combine(root, "elsewhere", "OpenSmash-Launcher"); threw = Boot(w);
                Check(threw == null && files == 0 && Old() && State(w) == "uptodate" && Said(w) == "This launcher (0.6.4-rc.5) is older than the game (0.6.4-rc.6) and can't replace itself where it is. Get the new one from its page.", on + $"a launcher outside the folder says so ({State(w)} \"{Said(w)}\")");
                bool Play() { var task = (Task<bool>)typeof(MainWindow).GetMethod("CheckStaleGame", Any)!.Invoke(w, [new Project(dir, platform)])!; Wait(() => task.IsCompleted, 20); return task.Result; }
                bool stopped = Play(); string told = Box(w); Check(stopped && told.Contains("can't replace itself") && told.Contains("Open in browser") && !Play(), on + $"Play says it once with the page a button away, and pressed again starts the game ({told})"); w.Close();
                w = Folder(mine, "0.6.4-rc.5"); MainWindow.OwnProgram = Path.Combine(root, "elsewhere", "OpenSmash-Launcher"); threw = Boot(w); Check(threw == null && files == 0 && Said(w).StartsWith("Update did not finish: "), on + $"and the game's update still runs ({Said(w)})"); w.Close();
                // no answer; an older release than the folder's files; nowhere to write
                w = Folder(commit, "0.6.4-rc.5"); var answers = net.Odd; net.Odd = (_, _) => Text("busy", 503); threw = Boot(w); Check(threw == null && files == 0 && starts == 0 && !w.Surface.OperationRunning && Box(w) == "" && !Closed(w), on + $"GitHub does not answer: it plays as it is, without a word over it {threw?.Message}"); net.Odd = answers; w.Close();
                w = Folder(commit, "0.0.0-dev"); File.WriteAllText(In("tools", "release_version.txt"), "0.6.5\n"); Check(UnixLauncher.OlderThanFolder(dir, SemVer.Parse("0.6.4")) && !UnixLauncher.OlderThanFolder(dir, SemVer.Parse("0.6.5-rc.1")), on + "an older version's launcher is not put beside newer files"); w.Close();
                var release = new Release { Version = SemVer.Parse("0.6.4-rc.6") }; release.Launcher[Releases.Platform] = new ReleaseFile { File = "launcher.tar.gz", Sha256 = named, Url = net.At + "/launcher.tar.gz" };
                files = 0; Check(Thrown(() => UnixLauncher.TakeAsync(release, In("config", "version.ini"), mac)) is IOException or UnauthorizedAccessException && files == 0, on + "a folder that cannot be written to is known before the download");
                foreach (string evil in new[] { "../evil.txt", "link" })
                {
                    byte[] bytes = Archive(mac, "new", evil); release.Launcher[Releases.Platform] = new ReleaseFile { File = "launcher.tar.gz", Sha256 = Releases.Sha256(bytes), Url = net.At + "/launcher.tar.gz" }; odd = new(200, bytes);
                    Check(Thrown(() => UnixLauncher.TakeAsync(release, dir, mac)) is InvalidDataException && Old() && Left() == "" && !File.Exists(Path.Combine(root, "evil.txt")), on + $"an archive with {evil} is not used"); odd = null;
                }
            }
        }
        finally { MainWindow.OwnProgram = own; global::OpenSmash.Program.Arguments = before; UnixLauncher.TestRun = null; UnixLauncher.TestStart = null; Updater.TestCurrent = null; net.Odd = (_, _) => null; Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE", forced); Environment.SetEnvironmentVariable("OPENSMASH_SETUP_REPORTS", reports); }

        static Exception? Thrown(Func<Task> what) { try { Task.Run(what).Wait(); return null; } catch (Exception e) { return e.GetBaseException(); } }
        // as tools/publish_avalonia.py packs it
        static byte[] Archive(bool mac, string says, string evil = "")
        {
            using var bytes = new MemoryStream();
            using (var zip = new System.IO.Compression.GZipStream(bytes, System.IO.Compression.CompressionLevel.Fastest, true))
            using (var tar = new System.Formats.Tar.TarWriter(zip, System.Formats.Tar.TarEntryFormat.Pax))
            {
                void Folder(string name) => tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.Directory, name));
                void Plain(string name, string text) => tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)), Mode = (UnixFileMode)0b111_101_101 });
                Folder("./"); Plain("./NOTICE.md", "words");
                if (mac) { foreach (string f in new[] { "", "/Contents", "/Contents/MacOS" }) Folder("./OpenSmash.Avalonia.app" + f + "/"); Plain("./OpenSmash.Avalonia.app/Contents/Info.plist", "plist"); Plain("./OpenSmash.Avalonia.app/Contents/MacOS/OpenSmash.Avalonia", says); }
                else { Plain("./OpenSmash.Avalonia", says); Plain("./opensmash-fighter-icons.zip", "icons"); }
                if (evil == "link") tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.SymbolicLink, mac ? "./OpenSmash.Avalonia.app/Contents/x" : "./OpenSmash.Avalonia/x") { LinkName = "/etc" }); else if (evil.Length > 0) Plain(evil, "evil");
            }
            return bytes.ToArray();
        }
    }

    static void Updates(string root, Service net, string? pictures)
    {
        Made(root); const string mine = "1111111111111111111111111111111111111111", other = "2222222222222222222222222222222222222222", at = "/repos/OpenSmash-Ultimate/OpenSmash-Ultimate"; string version = Path.Combine(root, "tools", "source_version.txt");
        File.WriteAllText(version, mine); BuiltFrom(root, mine); string tag = "v99.0.0", status = "ahead", commit = other;
        Reply? Good(string p, string b) => p.EndsWith("/releases/latest") ? Text(JsonSerializer.Serialize(new { tag_name = tag })) : p.Contains("/commits/") ? Text(commit) : p.Contains("/compare/") ? Text($"{{\"status\":\"{status}\",\"ahead_by\":3}}") : null;
        var window = Opened(root, 1280, 720); var s = window.Surface; string State() => Field<string>(s, "_updateState"); string Said() => Field<string>(s, "_updateMessage");
        void Shot(string name) { var fell = Drawn(window); s.FrozenTime += 2; s.InvalidateVisual(); using var frame = Frame(window); if (pictures != null) frame.Save(Path.Combine(pictures, name + ".png")); Check(fell == null, "Update page is drawn: " + name); }
        void Page(string tab) { s.Navigate("settings"); Drawn(window); int i = ((Array)Field<object>(s, "_settingsTabs")).Cast<object>().ToList().FindIndex(o => (string)o.GetType().GetField("Name")!.GetValue(o)! == tab); s.Activate("tab:" + i); Drawn(window); }
        Page("Update");
        string[] plain = ["Check your internet connection, then try again.", "GitHub did not answer. Try again in a few minutes."];
        foreach (var (name, odd) in Odds())
        {
            net.Odd = odd; net.Asked.Clear(); var threw = Do(window, "CheckUpdates", false, false);
            Check(threw == null && State() == "error" && plain.Contains(Said()) && Drawn(window) == null, $"update, and {name}: \"{Said()}\" ({net.Asked.Count} asked) {threw?.Message}");
            // (only the last question answered oddly)
            net.Odd = (p, b) => p.Contains("/compare/") || p == "/again" ? odd(p, b) : Good(p, b); threw = Do(window, "CheckUpdates", false, false);
            Check(threw == null && State() == "error" && (plain.Contains(Said()) || Said() == "This copy comes from a different branch. Update it with git."), $"update, and {name} to the last question: {State()} \"{Said()}\" {threw?.Message}");
        }
        net.Odd = Good;
        foreach (var (name, how, copy, expect) in new[] { ("v99.0.0", "ahead", other, "available"), ("v1.2", "behind", other, "available"), ("1.2.3-beta", "diverged", other, "available"), ("nightly-abc", "behind", other, "available"), ("v0.0.1", "behind", other, ""), ("v99.0.0", "identical", mine, "uptodate"), ("release/with space", "ahead", other, "available"), ("", "ahead", other, "error") })
        {
            (tag, status, commit) = (name, how, copy); var threw = Do(window, "CheckUpdates", false, false);
            bool older = name != "" && MainWindow.NewerThanTag(Uri.EscapeDataString(name));
            Check(threw == null && State() == (older && how != "ahead" && how != "identical" ? "uptodate" : expect), $"update: a release named \"{name}\", {how}: {State()} \"{Said()}\"");
        }
        foreach (string word in new[] { "", "nightly", "TESTING\n", "\0\0", "main now", new string('x', 100000) }) { File.WriteAllText(Path.Combine(root, "config", "update_channel.txt"), word); (tag, status, commit) = ("v99.0.0", "ahead", other); var threw = Do(window, "CheckUpdates", false, false); Check(threw == null && State() == "available", $"update channel \"{(word.Length > 20 ? word.Length + " letters" : word.Trim())}\": {MainWindow.UpdateChannel(new Project(root, Project.CurrentPlatform))}, {State()}"); }
        File.Delete(Path.Combine(root, "config", "update_channel.txt"));
        foreach (var (what, text) in new[] { ("empty", ""), ("half", mine[..17]), ("another thing", "<html>") }) { File.WriteAllText(version, text); var threw = Do(window, "CheckUpdates", false, false); Check(threw == null && State() == "error" && Said().Length > 0, $"update: the file that names this copy is {what}: \"{Said()}\""); }
        Shot("update-no-version"); File.WriteAllText(version, mine);
        if (!OperatingSystem.IsLinux()) { window.Close(); return; }

        // an update that stops: the download at 99 %, with everything a script can say
        string install = Path.Combine(root, "tools", "linux", "install.sh"); Directory.CreateDirectory(Path.GetDirectoryName(install)!);
        Do(window, "CheckUpdates", false, false);
        File.WriteAllText(install, "for i in $(seq 1 99); do echo \"  downloading $i %\"; done\ncat <<'X'\nTraceback (most recent call last):\n  File \"/x/tools/linux/install_linux.py\", line 420, in download\n    raise ConnectionResetError(104, 'Connection reset by peer')\nConnectionResetError: [Errno 104] Connection reset by peer\nX\nexit 1\n");
        var stopped = Do(window, "ApplyUpdate"); Shot("update-stopped-box"); Console.WriteLine("MEASURED " + Said().Replace("\n", " | "));
        Check(stopped == null && State() == "error" && !s.OperationRunning && Said() == "Update did not finish: Check your internet connection, then try again.", "update: stopped at 99 %: said, and the launcher goes on"); typeof(ClassicSurface).GetField("_modalShown", Any)!.SetValue(s, null); Shot("update-stopped-page");
        // pressed twice, or found by a check while one is being installed
        File.WriteAllText(install, "echo run >> \"$(dirname \"$0\")/ran\"\nfor i in $(seq 1 1200); do [ -e \"$(dirname \"$0\")/go\" ] && break; sleep .05; done\nexit 1\n"); Task one = null!, two = null!; Dispatcher.UIThread.InvokeAsync(() => { one = (Task)typeof(MainWindow).GetMethod("ApplyUpdate", Any)!.Invoke(window, null)!; two = (Task)typeof(MainWindow).GetMethod("ApplyUpdate", Any)!.Invoke(window, null)!; });
        // (the install goes on until the check has been made, however long that takes)
        Wait(() => one is { IsCompleted: true } || two is { IsCompleted: true }, 60); Do(window, "CheckUpdates", false, false); Check(State() == "updating", "update: a check while one is being installed changes nothing (" + State() + ")");
        File.WriteAllText(Path.Combine(root, "tools", "linux", "go"), ""); Wait(() => one.IsCompleted && two.IsCompleted, 60);
        Check(File.ReadAllLines(Path.Combine(root, "tools", "linux", "ran")).Length == 1, "update: pressed twice, installed once"); typeof(ClassicSurface).GetField("_modalShown", Any)!.SetValue(s, null);
        // Storage with half of the install gone
        Do2("StorageStatusAsync"); Page("Storage"); Shot("storage-half"); Check(Field<string>(s, "_storageText") == "Can't tell where the game's folders are.", "Storage with half of the install gone: no program's own words (" + Field<string>(s, "_storageText") + ")");
        window.Close();
        void Do2(string method) { Task? t = null; Dispatcher.UIThread.InvokeAsync(() => t = (Task)typeof(ClassicSurface).GetMethod(method, Any)!.Invoke(s, null)!); Wait(() => t is { IsCompleted: true }, 20); }
    }

    // An answer that comes a letter a second, and a server with a certificate nobody vouches for: given up in time, and called no connection.
    static void Slow(string root, Service net)
    {
        Made(root); if (OperatingSystem.IsWindows()) return; File.WriteAllText(Path.Combine(root, "config", "session.dat"), "kept"); File.WriteAllText(Path.Combine(root, "tools", "source_version.txt"), new string('1', 40));
        net.Odd = (_, _) => new Reply(200, new byte[200].Select(_ => (byte)'[').ToArray(), PauseMs: 1000);
        var window = Opened(root); window.AccountInit(root); var c = window.Surface.Community; window.Surface.Navigate("profile"); var all = new List<Task>(); var clock = Stopwatch.StartNew();
        Dispatcher.UIThread.InvokeAsync(() => { foreach (var (name, with) in new (string, object?[])[] { ("AccountTakeUp", [root, false]), ("CommunityRefresh", []), ("NewsRefresh", [false]), ("CheckUpdates", [false, false]), ("RankedRefresh", [true]) }) all.Add((Task)typeof(MainWindow).GetMethod(name, Any)!.Invoke(window, with)!); });
        bool ended = Wait(() => all.Count == 5 && all.All(t => t.IsCompleted), 75); net.Odd = (_, _) => null;
        Check(ended && all.All(t => t.IsCompletedSuccessfully) && c.Unreachable && c.Down && c.RankedFailed && Field<string>(window.Surface, "_updateState") == "error" && Drawn(window) == null, $"a letter a second: every question is given up ({clock.Elapsed.TotalSeconds:0} s), and nothing falls");

        using var key = System.Security.Cryptography.RSA.Create(2048); using var made = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=127.0.0.1", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var door = new TcpListener(IPAddress.Loopback, 0); door.Start(); _ = Task.Run(async () => { try { while (true) { var one = await door.AcceptTcpClientAsync(); _ = Task.Run(async () => { try { using var tls = new System.Net.Security.SslStream(one.GetStream()); await tls.AuthenticateAsServerAsync(made); } catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException) { } }); } } catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { } });
        string bad = "https://127.0.0.1:" + ((IPEndPoint)door.LocalEndpoint).Port; window.AccountForTests!.Service.Url = bad; Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_API", bad); Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB", bad); c.Unreachable = false;
        var threw = Do(window, "AccountTakeUp", root, true) ?? Do(window, "CheckUpdates", false, false); door.Stop(); Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_API", net.At); Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB", net.At);
        Check(threw == null && c.Unreachable && Field<string>(window.Surface, "_updateMessage") == "Check your internet connection, then try again.", $"a certificate nobody vouches for: \"{Field<string>(window.Surface, "_updateMessage")}\" {threw?.Message}"); window.Close();
    }

    // A PC with a wrong date: every certificate is over, or not begun. The PC's date is not touched here: the certificates' dates are
    // wrong instead, which is the same to a program. They are vouched for by a root that only a child of this program trusts.
    static void PcDates(string root)
    {
        const string start = "The remote certificate is invalid ";
        foreach (var (said, wrong) in new[] { ("because of errors in the certificate chain: NotTimeValid", true), ("because of errors in the certificate chain: NotTimeValid, CtlNotTimeValid", true), ("because of errors in the certificate chain: NotTimeValid, UntrustedRoot", false), ("because of errors in the certificate chain: UntrustedRoot", false),
            ("because of errors in the certificate chain: PartialChain", false), ("because of errors in the certificate chain: NotTimeValid, Revoked", false), ("according to the validation procedure: RemoteCertificateNameMismatch, RemoteCertificateChainErrors", false) })
            Check(PcDate.Wrong(new HttpRequestException("The SSL connection could not be established, see inner exception.", new System.Security.Authentication.AuthenticationException(start + said))) == wrong, $"date: \"{said}\" is {(wrong ? "" : "not ")}the PC's date");
        const string python = "[SSL: CERTIFICATE_VERIFY_FAILED] certificate verify failed: certificate has expired (_ssl.c:1081)";
        foreach (var (said, wrong) in new[] { ($"<urlopen error {python}>", true), ($"Python could not check the certificate of github.com ({python}): downloading through curl.exe (Windows' own HTTPS) instead\nclang-cl failed", false),
            ("curl could not download https://x/: curl: (60) schannel: SEC_E_CERT_EXPIRED (0x80090328)", true), ("HDR didn't download (github.com: Check your PC's date and time.): try again", true) })
            Check(PcDate.Wrong(said) == wrong, $"date: \"{said}\" is {(wrong ? "" : "not ")}the PC's date");
        // the clock itself, by the date of the accounts server's answers: what a refused online pass says
        var here = DateTimeOffset.UtcNow; string Refused() => OpenSmash.Core.Arena.ArenaText.Error("no_pass");
        PcDate.Answered(here.AddMinutes(-30), here); Check(PcDate.FarOff && PcDate.Ahead.TotalMinutes == 30 && Refused().Contains("date and time are wrong"), "date: a clock half an hour ahead");
        PcDate.Answered(null, here); Check(PcDate.FarOff, "date: an answer without a date says nothing");
        PcDate.Answered(here.AddMinutes(3), here); Check(!PcDate.FarOff && Refused().Contains("Check this PC's date"), "date: three minutes are near enough");
        PcDate.Answered(here, here);
        if (!OperatingSystem.IsLinux()) { Console.WriteLine("note: real certificates with other dates are checked on Linux, where a program can be told which root to trust"); return; }
        Directory.CreateDirectory(root); string trusted = Path.Combine(root, "root.pem"); File.WriteAllText(trusted, "");
        var info = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(info.FileName) == "dotnet") info.ArgumentList.Add(typeof(OddAnswerChecks).Assembly.Location);
        foreach (string arg in new[] { "--odd-answers", "dates", root }) info.ArgumentList.Add(arg);
        info.Environment["SSL_CERT_FILE"] = trusted;
        using var child = Process.Start(info)!; var wrote = child.StandardError.ReadToEndAsync(); int checks = 0;
        while (child.StandardOutput.ReadLine() is { } line) if (line.StartsWith("PASS ") || line.StartsWith("FAIL ")) { checks++; Check(line.StartsWith("PASS "), line[5..]); } else Console.WriteLine(line);
        child.WaitForExit(); Check(child.ExitCode == 0 && checks > 20, $"date: all of it ran ({checks} checks, exit {child.ExitCode}) {(child.ExitCode == 0 ? "" : wrote.Result)}");
    }

    public static void Dates(string root)
    {
        var now = DateTimeOffset.UtcNow; var sha = System.Security.Cryptography.HashAlgorithmName.SHA256; var pad = System.Security.Cryptography.RSASignaturePadding.Pkcs1;
        using var rootKey = System.Security.Cryptography.RSA.Create(2048); var asked = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=OpenSmash made-up root", rootKey, sha, pad);
        asked.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        asked.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign, true)); asked.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509SubjectKeyIdentifierExtension(asked.PublicKey, false)); using var ca = asked.CreateSelfSigned(now.AddYears(-10), now.AddYears(10));
        File.WriteAllText(Path.Combine(root, "root.pem"), ca.ExportCertificatePem()); Made(root); File.WriteAllText(Path.Combine(root, "config", "session.dat"), "kept"); File.WriteAllText(Path.Combine(root, "tools", "source_version.txt"), new string('1', 40)); Environment.SetEnvironmentVariable("OPENSMASH_SUPABASE_KEY", "test");
        const string date = "Check your PC's date and time.", net = "Check your internet connection, then try again.";
        foreach (var (what, from, to, vouched, host, says) in new[] { ("over", -400, -30, true, "127.0.0.1", date), ("not begun", 30, 400, true, "127.0.0.1", date), ("over, and nobody vouches for it", -400, -30, false, "127.0.0.1", net), ("over, and another server's", -400, -30, true, "10.0.0.1", net), ("another server's", -30, 30, true, "10.0.0.1", net), ("good", -30, 30, true, "127.0.0.1", "") })
        {
            using var key = System.Security.Cryptography.RSA.Create(2048); var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=" + host, key, sha, pad);
            var names = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Parse(host)); request.CertificateExtensions.Add(names.Build()); if (vouched) request.CertificateExtensions.Add(System.Security.Cryptography.X509Certificates.X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
            using var signed = vouched ? request.Create(ca, now.AddDays(from), now.AddDays(to), [1, 2, 3, 4]) : null; using var made = signed == null ? request.CreateSelfSigned(now.AddDays(from), now.AddDays(to)) : System.Security.Cryptography.X509Certificates.RSACertificateExtensions.CopyWithPrivateKey(signed, key);
            using var door = new TcpListener(IPAddress.Loopback, 0); door.Start(); string at = "https://127.0.0.1:" + ((IPEndPoint)door.LocalEndpoint).Port;
            _ = Task.Run(async () => { try { while (true) { var one = await door.AcceptTcpClientAsync(); _ = Task.Run(async () => { try { using var tls = new System.Net.Security.SslStream(one.GetStream()); await tls.AuthenticateAsServerAsync(made); await tls.ReadAsync(new byte[4096]); await tls.WriteAsync("HTTP/1.1 503 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray()); } catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException) { } }); } } catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { } });
            foreach (string v in new[] { "OPENSMASH_SUPABASE_URL", "OPENSMASH_GITHUB_API", "OPENSMASH_GITHUB_WEB" }) Environment.SetEnvironmentVariable(v, at);
            var window = Opened(root); window.AccountInit(root); var c = window.Surface.Community; window.Surface.Navigate("profile"); var threw = Do(window, "AccountTakeUp", root, false) ?? Drawn(window);
            if (Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT")) is { } pictures) using (var frame = Frame(window)) frame.Save(Path.Combine(pictures, "date-" + what.Replace(' ', '-').Replace("'", "") + ".png"));
            Check(threw == null && c.Unreachable && c.NoAnswer(net) == (says == date ? date : net) && File.Exists(Path.Combine(root, "config", "session.dat")), $"date: a certificate that is {what}: the account says \"{c.NoAnswer(net)}\" {threw?.Message}");
            Exception? why = null; try { Task.Run(() => window.AccountForTests!.AnonAsync("/x")).GetAwaiter().GetResult(); } catch (Exception e) { why = e; }
            string signIn = MainWindow.SignInSays(why!); Check(signIn == (says == date ? date : "Can't reach the accounts server. Check your internet connection."), $"date: and signing in \"{signIn}\"");
            threw = Do(window, "CheckUpdates", false, false); string update = Field<string>(window.Surface, "_updateMessage"); Check(threw == null && update == (says == "" ? "GitHub did not answer. Try again in a few minutes." : says), $"date: the look for updates \"{update}\"");
            if (says != "")
            {
                why = null; using (var http = new HttpClient()) try { http.GetStringAsync(at).GetAwaiter().GetResult(); } catch (Exception e) { why = e; }
                string first = MainWindow.DownloadTrouble(why!); Check(first == (says == date ? date : "The connection to GitHub was lost. Check your internet connection and try again."), $"date: the first download \"{first}\"");
                // the mods, plugins and HDR come by Python: its own words
                using var python = Process.Start(new ProcessStartInfo("python3", ["-c", "import sys,urllib.request\ntry: urllib.request.build_opener(urllib.request.ProxyHandler({})).open(sys.argv[1])\nexcept Exception as e: print(e)", at]) { RedirectStandardOutput = true })!; string said = python.StandardOutput.ReadToEnd().Trim(); python.WaitForExit();
                string mods = (string)typeof(MainWindow).GetMethod("PlainCause", Any | BindingFlags.Static)!.Invoke(null, [said])!; Check(mods == says && ClassicSurface.HdrAdvice(said) == says, $"date: the mods' download \"{mods}\", from \"{said}\"");
            }
            door.Stop(); window.Close();
        }
    }

    // The browser comes back, and what else may come to the launcher's door meanwhile.
    static void SignIn(string root, Service net)
    {
        Made(root); if (OperatingSystem.IsWindows()) return; string session = Path.Combine(root, "config", "session.dat");
        MainWindow Open(Func<int, string, Task> browser)
        {
            File.Delete(session); net.Odd = (_, _) => null;
            var w = Opened(root); w.AccountInit(root); w.AccountForTests!.OpenBrowser = url =>
            {
                var back = new Uri(Uri.UnescapeDataString(url.Split("redirect_to=")[1].Split('&')[0])); _ = Task.Run(() => browser(back.Port, back.AbsolutePath));
            };
            return w;
        }
        static async Task<string> Get(int port, string path) { using var http = new HttpClient(); return await http.GetStringAsync("http://127.0.0.1:" + port + path); }
        Task Start(MainWindow w) { Task t = null!; Dispatcher.UIThread.InvokeAsync(() => t = w.AccountAction("community:signin", root)); Dispatcher.UIThread.RunJobs(); return t; }

        // a browser that opens connections ahead and says nothing on them, one that closes one at once, one that asks for its icon
        var silent = new List<TcpClient>(); double longest = 0;
        var window = Open(async (port, path) => { foreach (int _ in new[] { 1, 2 }) { var c = new TcpClient(); await c.ConnectAsync("127.0.0.1", port); silent.Add(c); } using (var gone = new TcpClient()) { await gone.ConnectAsync("127.0.0.1", port); gone.Client.LingerState = new(true, 0); } await Task.Delay(300); await Get(port, "/favicon.ico"); await Get(port, path + "?code=x"); });
        var view = window.Surface.Community; var task = Start(window); var clock = Stopwatch.StartNew();
        while (!task.IsCompleted && clock.Elapsed.TotalSeconds < 20) { double at = clock.Elapsed.TotalSeconds; Dispatcher.UIThread.RunJobs(); longest = Math.Max(longest, clock.Elapsed.TotalSeconds - at); Thread.Sleep(2); }
        Check(task.IsCompleted && view.SignedIn && view.Error == "" && clock.Elapsed.TotalSeconds < 4 && longest < 1, $"sign-in: connections that say nothing do not hold it up, nor the window ({clock.Elapsed.TotalSeconds:0.0} s, the window stood {longest:0.0} s, error \"{view.Error}\")");
        silent.ForEach(c => c.Dispose()); window.Close();

        // turned down on the page: said in plain words
        window = Open((port, path) => Get(port, path + "?error=server_error&error_description=Unable+to+exchange+external+code%3A+abc")); view = window.Surface.Community; task = Start(window); Wait(() => task.IsCompleted, 10);
        Check(!view.SignedIn && !view.Busy && view.Error == "The sign-in didn't work. Try again.", $"sign-in: an error the browser brings back is said in plain words (\"{view.Error}\")"); window.Close();

        // the tab closed without finishing: stopped, and begun again
        window = Open((_, _) => Task.CompletedTask); view = window.Surface.Community; task = Start(window); Thread.Sleep(100); Dispatcher.UIThread.RunJobs();
        Check(view.Busy && !task.IsCompleted, "sign-in: the browser was closed: the page waits, with a way to stop"); Do(window, "CommunityAction", "community:cancel"); Wait(() => task.IsCompleted, 5);
        Check(!view.Busy && view.Error == "", "sign-in: stopped at once, and not called an error");
        window.AccountForTests!.OpenBrowser = url => { var back = new Uri(Uri.UnescapeDataString(url.Split("redirect_to=")[1].Split('&')[0])); _ = Task.Run(() => Get(back.Port, back.AbsolutePath + "?code=x")); };
        task = Start(window); Wait(() => task.IsCompleted, 10); Check(view.SignedIn, "sign-in: begun again, and done"); window.Close();

        // stopped while the server takes its time over the answer: at once, and that answer signs nobody in
        window = Open((port, path) => Get(port, path + "?code=x")); view = window.Surface.Community; net.Odd = (p, _) => p.StartsWith("/auth/v1/token") ? new Reply(200, Encoding.UTF8.GetBytes(Service.Session("late")), PauseMs: 15) : null;
        net.Asked.Clear(); task = Start(window); Wait(() => net.Count("/auth/v1/token") > 0, 5); clock.Restart(); Do(window, "CommunityAction", "community:cancel"); Wait(() => task.IsCompleted, 15); double took = clock.Elapsed.TotalSeconds; Thread.Sleep(4500); Dispatcher.UIThread.RunJobs();
        Check(took < 1 && !view.Busy && !view.SignedIn && !File.Exists(session), $"sign-in: stopped while the server is slow: {took:0.0} s, and nobody is signed in by the late answer (session kept: {File.Exists(session)})"); window.Close();

        foreach (var (name, odd) in Odds())
        {
            window = Open((port, path) => Get(port, path + "?code=x")); view = window.Surface.Community; net.Odd = (p, b) => p.StartsWith("/auth/v1/token") || p == "/again" ? odd(p, b) : null;
            task = Start(window); Wait(() => task.IsCompleted, 25);
            Check(task.IsCompletedSuccessfully && !view.SignedIn && !view.Busy && view.Error is "Can't reach the accounts server. Check your internet connection." or "The sign-in didn't work. Try again.", $"sign-in, and {name}: \"{view.Error}\"{task.Exception?.GetBaseException().Message}"); window.Close();
        }
    }

    // A session that ends elsewhere, and signing out while something is on its way.
    static void Ends(string root, Service net)
    {
        Made(root); if (OperatingSystem.IsWindows()) return; string session = Path.Combine(root, "config", "session.dat"), pass = Path.Combine(root, "build", "cache", "online_pass.txt");
        MainWindow In()
        {
            net.Odd = (_, _) => null; File.WriteAllText(session, "kept"); var w = Opened(root); w.AccountInit(root); typeof(MainWindow).GetField("_communityRoot", Any)!.SetValue(w, root);
            Do(w, "AccountTakeUp", root, false); Wait(() => File.Exists(pass), 5); return w;
        }
        void Old(MainWindow w) { typeof(Account).GetField("accessUntil", Any)!.SetValue(w.AccountForTests!, DateTime.MinValue); typeof(Account).GetField("ticketKept", Any)!.SetValue(w.AccountForTests!, null); }
        const string over = """{"code":400,"error_code":"refresh_token_not_found","msg":"Invalid Refresh Token: Refresh Token Not Found"}""";

        // the account deleted, or signed out everywhere: found when the next ticket is due
        var window = In(); var c = window.Surface.Community; Check(c.SignedIn, "a session, taken up"); Old(window); net.Odd = (p, _) => p.StartsWith("/auth/v1/token") ? Text(over, 400) : null; net.Asked.Clear();
        for (int i = 0; i < 3; i++) Do(window, "AccountLoadGsp", root);
        int asks = net.Count("/auth/v1/token"); window.AccountLook(); Dispatcher.UIThread.RunJobs();
        Check(!c.SignedIn && !c.Unreachable && c.Error == "" && !File.Exists(session) && !File.Exists(pass) && Drawn(window) == null, "a session ended by the server while the launcher is open: signed out, as at the next start");
        Check(asks == 1, $"and the server is not asked again with it ({asks} times)"); window.Close();

        // refused by the network and not by the server: signed in still
        window = In(); c = window.Surface.Community; Old(window); net.Odd = (p, _) => p.StartsWith("/auth/v1/token") ? Text("<html>Sign in</html>", 401, "text/html") : null; Do(window, "AccountLoadGsp", root); window.AccountLook();
        Check(c.SignedIn && File.Exists(session), "a network's own 401 ends nothing"); window.Close();
        // the same in JSON: a proxy's own words, or the gateway in front of the accounts server. Only the server's own words end a session, while it runs and at the next start
        foreach (var (whose, code, said) in new[] { ("a proxy", 401, """{"error":"Unauthorized","message":"Sign in to the proxy"}"""), ("a proxy with a number", 401, """{"code":401,"msg":"Unauthorized"}"""), ("a proxy with a code of its own", 401, """{"error_code":"AUTH_REQUIRED","error":{"id":7}}"""),
            ("a proxy", 400, "{}"), ("the gateway", 401, """{"message":"Invalid API key","hint":"Double check your key."}"""), ("the server, about the request", 400, """{"code":400,"error_code":"validation_failed","msg":"Bad request"}""") })
        {
            window = In(); c = window.Surface.Community; Old(window); net.Odd = (p, _) => p.StartsWith("/auth/v1/token") ? Text(said, code) : null; Do(window, "AccountLoadGsp", root); window.AccountLook(); Dispatcher.UIThread.RunJobs();
            bool stayed = c.SignedIn && File.Exists(session); window.Close(); window = Opened(root); window.AccountInit(root); Do(window, "AccountTakeUp", root, false); c = window.Surface.Community;
            Check(stayed && c.Unreachable && File.Exists(session), $"{code} in JSON from {whose} ends nothing, open ({stayed}) or at the next start ({File.Exists(session)})"); window.Close();
        }
        foreach (string said in new[] { """{"error":"invalid_grant","error_description":"Invalid Refresh Token: Refresh Token Not Found"}""", """{"code":400,"error_code":"session_expired","msg":"Invalid Refresh Token: Session Expired"}""", """{"code":400,"error_code":"validation_failed","msg":"Invalid Refresh Token: Not Issued By This Server"}""" })
        {
            window = In(); c = window.Surface.Community; Old(window); net.Odd = (p, _) => p.StartsWith("/auth/v1/token") ? Text(said, 400) : null; Do(window, "AccountLoadGsp", root); window.AccountLook(); Dispatcher.UIThread.RunJobs();
            Check(!c.SignedIn && !File.Exists(session), "the accounts server's own words end it: " + said); window.Close();
        }

        // a fresh session whose profile the database refuses for a moment (its clock behind the accounts server's)
        net.Odd = (p, _) => p.StartsWith("/rest/v1/profiles") ? Text("{\"code\":\"PGRST303\",\"message\":\"JWT issued at future\"}", 401) : null; File.WriteAllText(session, "kept"); window = Opened(root); window.AccountInit(root); c = window.Surface.Community; Do(window, "AccountTakeUp", root, false);
        Check(!c.SignedIn && c.Unreachable && File.Exists(session), "a good session whose profile is refused for a moment is kept"); window.Close();

        // Sign out is for this PC: the accounts server (Supabase) ends every session of the account unless it is told which
        net.Odd = (_, _) => null; window = In(); net.Asked.Clear(); Do(window, "AccountAction", "community:signout", root); Wait(() => net.Count("/auth/v1/logout") > 0, 5); var outs = net.Asked.Where(a => a.StartsWith("/auth/v1/logout")).ToArray();
        Check(outs is ["/auth/v1/logout?scope=local"] && !window.Surface.Community.SignedIn && !File.Exists(session), "signing out ends this PC's session only (" + string.Join(" ", outs) + ")"); window.Close();

        // signed out while a renewal, and while a ticket, is on its way
        foreach (string slow in new[] { "/auth/v1/token", "/rest/v1/rpc/lobby_ticket" })
        {
            window = In(); c = window.Surface.Community; Old(window); string late = slow.Contains("token") ? Service.Session("late") : $"\"{Service.Id}|Tester|{DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600}|{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.late\"";
            net.Odd = (p, _) => p == slow || p.StartsWith(slow + "?") ? new Reply(200, Encoding.UTF8.GetBytes(late), PauseMs: 6) : null; net.Asked.Clear();
            Task writing = new OnlinePass(window.AccountForTests!, root).WriteAsync(); Wait(() => net.Count(slow) > 0, 5); Do(window, "AccountAction", "community:signout", root); Wait(() => writing.IsCompleted, 10);
            Check(!c.SignedIn && !window.AccountForTests!.SignedIn && !File.Exists(session) && !File.Exists(pass), $"signed out while {slow} is on its way: its answer signs nobody in (session {File.Exists(session)}, ticket {File.Exists(pass)})"); window.Close();
        }

        // the file of the session: empty, half, and from another computer (elsewhere than on Windows: any bytes)
        foreach (var (what, bytes) in new (string, byte[])[] { ("empty", []), ("half", "ke"u8.ToArray()), ("of another computer", [0xFF, 0xFE, 0, 1, 2, 200, 13, 10]) })
        {
            net.Odd = (p, b) => p.StartsWith("/auth/v1/token") ? Text(over, 400) : null; File.WriteAllBytes(session, bytes); window = Opened(root); window.AccountInit(root); c = window.Surface.Community; window.Surface.Navigate("profile"); var threw = Do(window, "AccountTakeUp", root, false);
            Check(threw == null && !c.SignedIn && !c.Resuming && !c.Unreachable && c.Error == "" && Drawn(window) == null && window.Surface.Community.SignedIn == false, "a session file that is " + what + ": signed out, and signing in is offered"); window.Close();
        }
    }
}
