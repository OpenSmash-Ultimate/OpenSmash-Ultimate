using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The launcher without a connection, with one that is slow or drops, and with services that answer with errors or nonsense (alone:
// --offline). One stand-in on this computer takes the place of the lobby, the accounts service, GitHub and the news: nothing here
// asks a real one.
static class OfflineChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    internal enum Way { Good, Gone, Silent, Broken, Page, Nonsense, Half }

    internal sealed class StandIn : IDisposable
    {
        public volatile Way Way = Way.Good;
        public volatile Task? Hold;   // (every answer waits for it)
        public readonly ConcurrentQueue<string> Asked = new();
        public readonly ConcurrentDictionary<string, (string Body, string Mark)> Text = new();
        public readonly ConcurrentDictionary<string, byte[]> Files = new();
        public readonly ConcurrentDictionary<string, int> Codes = new();   // (an answer in Text that is a refusal)
        public readonly ConcurrentDictionary<string, int> Once = new();   // (a refusal for the first who asks)
        readonly TcpListener _door = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        public int Port => ((IPEndPoint)_door.LocalEndpoint).Port;
        public string At => "http://127.0.0.1:" + Port;
        public StandIn() { _door.Start(); _ = Task.Run(async () => { try { while (true) { var c = await _door.AcceptTcpClientAsync(_stop.Token); _ = Task.Run(() => Answer(c)); } } catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { } }); }
        public int Count(string part) => Asked.Count(a => a.Contains(part));
        public void Dispose() { _stop.Cancel(); _door.Stop(); }

        async Task Answer(TcpClient c)
        {
            using var client = c;
            try
            {
                var s = c.GetStream(); var head = new StringBuilder(); var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n")) { if (await s.ReadAsync(one, _stop.Token) == 0) return; head.Append((char)one[0]); }
                string[] lines = head.ToString().Split("\r\n"); string path = lines[0].Split(' ')[1];
                string mark = lines.FirstOrDefault(l => l.StartsWith("If-None-Match:", StringComparison.OrdinalIgnoreCase))?[14..].Trim() ?? "";
                Asked.Enqueue(path + (mark == "" ? "" : " if-new"));
                int length = lines.FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } sent ? int.Parse(sent[15..]) : 0;
                while (length-- > 0) await s.ReadAsync(one, _stop.Token);
                var way = Way;
                if (Hold is { } hold) await hold.WaitAsync(_stop.Token);
                if (way == Way.Gone) { c.Client.LingerState = new(true, 0); return; }
                if (way == Way.Silent) { await Task.Delay(Timeout.Infinite, _stop.Token); return; }
                string kind = "application/json", tag = ""; int code = 200; byte[] body = [];
                string plain = path.Split('?')[0];
                if (way == Way.Broken) (code, body) = (503, "busy"u8.ToArray());
                else if (way == Way.Page) (kind, body) = ("text/html", "<html>Sign in to this network</html>"u8.ToArray());
                else if (way == Way.Nonsense) body = """{"online":{"a":1},"players":[7,{"rank":"x","gsp":"y","fighter":[]}],"schema":"one","sha":5,"status":{},"0":null}"""u8.ToArray();
                else if (Files.TryGetValue(plain, out var file)) (kind, body, tag) = ("image/png", file, "\"" + file.Length + "\"");
                else if (Text.TryGetValue(plain, out var text)) (body, tag, code) = (Encoding.UTF8.GetBytes(text.Body), text.Mark, Once.TryRemove(plain, out int refusal) ? refusal : Codes.GetValueOrDefault(plain, 200));
                else code = 404;
                if (tag != "" && tag == mark) (code, body) = (304, []);
                await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code} X\r\nContent-Type: {kind}\r\nContent-Length: {body.Length + (way == Way.Half ? 500 : 0)}\r\n{(tag == "" ? "" : "ETag: " + tag + "\r\n")}{(code == 302 ? "Location: " + Encoding.UTF8.GetString(body) + "\r\n" : "")}Connection: close\r\n\r\n"), _stop.Token);
                await s.WriteAsync(body, _stop.Token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
    }

    static byte[] Picture(int side)
    {
        using var b = new SkiaSharp.SKBitmap(side, side); b.Erase(SkiaSharp.SKColors.Orange);
        using var data = SkiaSharp.SKImage.FromBitmap(b).Encode(SkiaSharp.SKEncodedImageFormat.Png, 90); return data.ToArray();
    }

    static readonly string[] Variables = [Notices.Variable, "SSBU_OFFICIAL_LOBBY", "OPENSMASH_SUPABASE_URL", "OPENSMASH_SUPABASE_KEY", "OPENSMASH_GITHUB_API", "OPENSMASH_GITHUB_WEB", "OPENSMASH_UPDATE_CHANNEL"];

    public static void Run(string temporary)
    {
        var before = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        using var net = new StandIn();
        try
        {
            foreach (var (name, value) in new[] { (Notices.Variable, net.At + "/notices/launcher.json"), ("SSBU_OFFICIAL_LOBBY", "127.0.0.1:" + net.Port), ("OPENSMASH_SUPABASE_URL", net.At), ("OPENSMASH_SUPABASE_KEY", "test"),
                ("OPENSMASH_GITHUB_API", net.At), ("OPENSMASH_GITHUB_WEB", net.At), ("OPENSMASH_UPDATE_CHANNEL", "main") }) Environment.SetEnvironmentVariable(name, value);
            Answers();
            string root = Path.Combine(temporary, "offline checks"); Directory.CreateDirectory(root);
            News(Path.Combine(root, "news"), net);
            Lobby(Path.Combine(root, "lobby"), net);
            Updates(Path.Combine(root, "updates"), net);
            if (OperatingSystem.IsLinux()) Start(Path.Combine(root, "start"), net); else Console.WriteLine("note: the start of a game is checked on Linux");
        }
        finally { foreach (var (name, value) in before) Environment.SetEnvironmentVariable(name, value); }
    }

    static void Made(string root)
    {
        foreach (string d in new[] { "tools", "runtime", "config", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string exe = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(exe)!); File.WriteAllText(exe, "stand-in");
    }
    static MainWindow Opened(string root)
    {
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 960, Height = 540 }; window.Show(); window.Surface.FrozenTime = 10; return window;
    }
    static void Wait(Func<bool> done, string what, double seconds = 30)
    {
        var clock = Stopwatch.StartNew();
        while (!done()) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); if (clock.Elapsed.TotalSeconds > seconds) throw new TimeoutException("FAIL " + what); }
    }
    static void Do(MainWindow window, string method, params object?[] with)
    {
        var task = (Task)typeof(MainWindow).GetMethod(method, Any)!.Invoke(window, with)!; Wait(() => task.IsCompleted, method); task.GetAwaiter().GetResult();
    }
    static T Field<T>(object of, string name) => (T)of.GetType().GetField(name, Any)!.GetValue(of)!;

    // whatever comes in place of an answer is no answer, and stops nothing
    static void Answers()
    {
        string[] odd = ["", "null", "7", "[]", "{}", "[null]", "[7]", "<html>", "{\"players\":[1,{\"rank\":\"a\"}]}", "{\"players\":{}}", "{\"fighters\":[7,{\"fighter\":3,\"points\":\"x\",\"gsp\":\"y\"}],\"rank\":\"z\"}", "[{\"rank\":\"x\",\"rating\":[],\"fighters\":7,\"pos\":\"q\",\"fighter\":8,\"points\":{}}]", "{\"online\":[],\"notices\":7}"];
        var readers = new (string, Action<string>)[]
        {
            ("the lobby's status", t => CommunityFeed.ParseStatus(t)), ("its leaderboard", t => CommunityFeed.ParseBoard(t)), ("the player's row", t => LobbyBoard.ParseMe(t)), ("the lobby's mastery", t => Mastery.ParseMe(t)),
            ("its mastery board", t => Mastery.ParseBoard(t)), ("the service's mastery", t => Mastery.ParseServiceMe(t)), ("its place", t => Mastery.ParseServiceRank(t)), ("its board", t => Mastery.ParseServiceBoard(t)),
            ("the ranked board", t => RankedBoard.Parse(t)), ("the news", t => Notices.Parse(t)),
        };
        var fell = new List<string>();
        foreach (var (what, read) in readers) foreach (string text in odd) try { read(text); } catch (Exception e) { fell.Add($"{what} on {text}: {e.GetType().Name}"); }
        Check(fell.Count == 0, "nonsense in place of an answer is read as none" + (fell.Count == 0 ? "" : ": " + string.Join("; ", fell)));
        Check(!Notices.IsFile("<html>") && !Notices.IsFile("{}") && Notices.IsFile("{\"schema\":1,\"notices\":[]}"), "news: a page in place of the file is not \"no news\"");
        Check(Internet.NoWay(new HttpRequestException("x", new SocketException((int)SocketError.HostNotFound))) && !Internet.NoWay(new HttpRequestException("x", new SocketException((int)SocketError.ConnectionRefused))), "a name that is not found may be the connection; a server that refuses is not");
        Check(MainWindow.AskAgainAfter(0).TotalSeconds == 30 && MainWindow.AskAgainAfter(1).TotalSeconds == 60 && MainWindow.AskAgainAfter(50).TotalMinutes == 10, "what is missing is asked for after half a minute, then ever less often");
    }

    static void News(string root, StandIn net)
    {
        Made(root);
        string Posts(params string[] ids) => "{\"schema\":1,\"notices\":[" + string.Join(",", ids.Select(i => $$"""{"id":"{{i}}","title":"Post {{i}}","text":"Made up.","image":"images/{{i}}.png"}""")) + "]}";
        net.Text["/notices/launcher.json"] = (Posts("one", "two"), "\"a\"");
        net.Files["/notices/images/one.png"] = Picture(64); net.Files["/notices/images/two.png"] = Picture(80); net.Files["/notices/images/three.png"] = Picture(96);
        ClassicSurface.NewsAnswer Answer(MainWindow w) => Field<ClassicSurface.NewsAnswer>(w.Surface, "_newsAnswer");
        List<Notice> Shown(MainWindow w) => Field<List<Notice>>(w.Surface, "_news");
        bool Pictured(MainWindow w, string id) => w.Surface.HasNewsImage(id);

        // the first start ever, with every kind of no answer; then there is one
        var window = Opened(root);
        foreach (var way in new[] { Way.Gone, Way.Broken, Way.Page, Way.Nonsense, Way.Half })
        {
            net.Way = way; Do(window, "NewsRefresh", false);
            Check(Answer(window) == ClassicSurface.NewsAnswer.Failed && Shown(window).Count == 0 && Field<bool>(window, "_newsLacks"), "news: never seen, and " + way + ": the page says that they did not come");
        }
        net.Way = Way.Good; Do(window, "AskAgain");
        Check(Shown(window).Count == 2 && Answer(window) == ClassicSurface.NewsAnswer.Here && Pictured(window, "one") && Pictured(window, "two") && !Field<bool>(window, "_newsLacks"), "news: there by themselves once there is an answer");
        window.Close();

        // a start without a connection
        foreach (var way in new[] { Way.Gone, Way.Nonsense })
        {
            net.Way = way; window = Opened(root); Do(window, "NewsRefresh", false);
            Check(Shown(window).Count == 2 && Pictured(window, "two") && Answer(window) == ClassicSurface.NewsAnswer.Here, "news: " + way + " at a later start: the last ones, with their pictures"); window.Close();
        }
        net.Way = Way.Silent; window = Opened(root); var asking = (Task)typeof(MainWindow).GetMethod("NewsRefresh", Any)!.Invoke(window, [false])!;
        Wait(() => Shown(window).Count == 2 && Pictured(window, "two"), "news: shown before anyone answers", 5); Check(!asking.IsCompleted, "news: a network that says nothing does not keep them back"); window.Close();

        // a start with nothing new, then one with something new
        net.Way = Way.Good; net.Asked.Clear(); window = Opened(root); Do(window, "NewsRefresh", false);
        Check(net.Asked.Count == 1 && net.Count("if-new") == 1, "news: with nothing new a start asks once, and nothing is sent (" + string.Join(", ", net.Asked) + ")"); window.Close();
        net.Text["/notices/launcher.json"] = (Posts("three", "one", "two"), "\"b\""); net.Asked.Clear(); window = Opened(root); var s = window.Surface;
        net.Way = Way.Gone; Do(window, "NewsRefresh", false); s.Navigate("news"); s.Activate("news:1"); string read = s.NewsForGame()[Field<int>(s, "_newsSel")].Id;
        net.Way = Way.Good; Do(window, "AskAgain");
        Check(Shown(window).Count == 3 && Pictured(window, "three") && Field<bool>(s, "_newsOpen") && Shown(window)[Field<int>(s, "_newsSel")].Id == read, "news: a newer post joins the wall, and the one that is being read stays open");
        window.Close();
    }

    static void Lobby(string root, StandIn net)
    {
        Made(root); net.Way = Way.Good; net.Asked.Clear();
        net.Text["/status.json"] = ("{\"online\":7,\"open_rooms\":2}", ""); net.Text["/leaderboard.json"] = ("{\"ranked\":1,\"players\":[{\"rank\":1,\"id\":\"a\",\"gsp\":5,\"fighter\":2}]}", "");
        var window = Opened(root); var c = window.Surface.Community; c.Enabled = true;
        Do(window, "CommunityRefresh");
        Check(c.Up && c.Lobby!.Online == 7 && net.Count("/status.json") == 1 && net.Count("/leaderboard.json") == 0, "lobby: Play asks for the players online, not for the leaderboard");
        window.Surface.Navigate("profile"); Do(window, "CommunityRefresh"); Check(c.Top.Count == 1 && net.Count("/leaderboard.json") == 1, "lobby: Profile asks for the leaderboard too");
        foreach (var way in new[] { Way.Gone, Way.Broken, Way.Page, Way.Nonsense, Way.Half })
        {
            net.Way = way; Do(window, "CommunityRefresh");
            Check(c.Down && c.Lobby!.Online == 7 && !c.NoInternet, "lobby: " + way + " is a lobby that is offline, with its last numbers kept");
        }
        net.Way = Way.Good; Do(window, "CommunityRefresh"); Check(c.Up, "lobby: up again with the next answer");
        window.Close();
    }

    static void Updates(string root, StandIn net)
    {
        Made(root); const string mine = "1111111111111111111111111111111111111111", newer = "2222222222222222222222222222222222222222", at = "/repos/OpenSmash-Ultimate/OpenSmash-Ultimate";
        File.WriteAllText(Path.Combine(root, "tools", "source_version.txt"), mine);
        File.WriteAllText(new Project(root, Project.CurrentPlatform).GameExecutable, "stand-in SSBU-BUILD-COMMIT:" + mine);   // (a game that is these sources': one left to build is offered without GitHub too)
        net.Text[at + "/commits/main"] = (newer, ""); net.Text[at + "/compare/" + mine + "..." + newer] = ("{\"status\":\"ahead\",\"ahead_by\":3}", "");
        var window = Opened(root); string State() => Field<string>(window.Surface, "_updateState"); string Said() => Field<string>(window.Surface, "_updateMessage");
        foreach (var (way, says) in new[] { (Way.Gone, "Check your internet connection, then try again."), (Way.Half, "Check your internet connection, then try again."), (Way.Broken, "GitHub did not answer. Try again in a few minutes."), (Way.Page, "GitHub did not answer. Try again in a few minutes."), (Way.Nonsense, "GitHub did not answer. Try again in a few minutes.") })
        {
            net.Way = way; Do(window, "CheckUpdates", false, false);
            Check(State() == "error" && Said() == says && Field<bool>(window, "_updateUnknown"), "update: " + way + ": \"" + Said() + "\"");
        }
        Do(window, "AskAgain"); Check(State() == "error", "update: asked again by itself without an answer, the page stays as it is");
        net.Way = Way.Good; Do(window, "AskAgain"); Check(State() == "available" && !Field<bool>(window, "_updateUnknown") && !window.Surface.OperationRunning, "update: found by itself once there is an answer, and not begun");
        // pressed while a quiet check still waits for its answer
        net.Way = Way.Silent; Task quiet = null!, pressed = null!; Task Ask(bool byItself) => (Task)typeof(MainWindow).GetMethod("CheckUpdates", Any)!.Invoke(window, [false, byItself])!;
        Dispatcher.UIThread.InvokeAsync(() => quiet = Ask(true)); Wait(() => quiet != null, "a quiet check begins"); Check(State() == "available", "update: a quiet check changes nothing while it waits");
        Dispatcher.UIThread.InvokeAsync(() => pressed = Ask(false)); Wait(() => pressed != null, "the press is taken"); Check(State() == "checking", "update: a press on Check for updates shows while a quiet check is still waiting (" + State() + ")");
        Wait(() => quiet.IsCompleted, "the check is over"); Check(State() == "error" && Said() != "", "update: and its answer is told: \"" + Said() + "\"");
        net.Way = Way.Good; Do(window, "CheckUpdates", false, false); Check(State() == "available", "update: and the next one is as always");
        window.Close();
        Refused(root, net, at);
    }

    // A tester's copy asks for the releases first, by the API and then by github.com's page. GitHub that refuses (403, its hourly limit) is no
    // missing connection: each is said in its own words.
    static void Refused(string root, StandIn net, string at)
    {
        string own = Path.Combine(root, "config", "update_channel.txt"), page = at["/repos".Length..]; File.WriteAllText(own, "testing"); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", null);
        const string refused = "GitHub did not answer. Try again in a few minutes.", gone = "Check your internet connection, then try again."; int retry = Releases.PageRetryMs; Releases.PageRetryMs = 10;
        net.Text[at + "/releases"] = net.Text[at + "/commits/v99.0.0"] = ("{\"message\":\"API rate limit exceeded\"}", ""); net.Codes[at + "/releases"] = net.Codes[at + "/commits/v99.0.0"] = 403; bool had = net.Text.TryGetValue(at + "/releases/latest", out var latest); net.Text[at + "/releases/latest"] = net.Text[at + "/releases"]; net.Codes[at + "/releases/latest"] = 403;
        net.Text[page + "/releases/latest"] = (page + "/releases/tag/v99.0.0", ""); net.Text[page + "/releases/download/v99.0.0/" + Releases.ManifestName] = ("{\"version\":\"99.0.0\",\"commit\":\"" + new string('2', 40) + "\"}", "");
        using var free = new TcpListener(IPAddress.Loopback, 0); free.Start(); string nobody = "http://127.0.0.1:" + ((IPEndPoint)free.LocalEndpoint).Port; free.Stop();
        try
        {
            foreach (var (what, code, to, says, passes) in new[] { ("the API and the page refuse", 403, net.At, refused, false), ("only the API refuses", 302, net.At, "A newer OpenSmash is ready to install.", false),
                ("only the API refuses, the release's file is missing", 302, net.At, refused, false), ("only the API refuses, the file names another version", 302, net.At, refused, false), ("no connection", 302, nobody, gone, true) })
            {
                string file = page + "/releases/download/v99.0.0/" + Releases.ManifestName; net.Codes[file] = what.EndsWith("missing") ? 404 : 200;
                net.Text[file] = ("{\"version\":\"" + (what.EndsWith("version") ? "98.0.0" : "99.0.0") + "\",\"commit\":\"" + new string('2', 40) + "\"}", "");
                net.Codes[page + "/releases/latest"] = code; net.Asked.Clear(); foreach (string v in new[] { "OPENSMASH_GITHUB_API", "OPENSMASH_GITHUB_WEB" }) Environment.SetEnvironmentVariable(v, to);
                var window = Opened(root); Do(window, "CheckUpdates", false, false); string state = Field<string>(window.Surface, "_updateState"), said = Field<string>(window.Surface, "_updateMessage");
                bool found = what == "only the API refuses";
                Check(state == (found ? "available" : "error") && said == says && Field<bool>(window, "_updateUnknown") == passes && (what.StartsWith("only") ? net.Count("/commits/") <= 1 : net.Count("/commits/") == 0), "update: " + what + ": \"" + said + "\" (" + state + ")");
                Check(Field<string?>(window, "_releaseCommit") == (found ? new string('2', 40) : null) && net.Count("/compare/") == 0, "update: " + what + ": the commit of the release's own file, or none"); window.Close();
            }
        }
        finally
        {
            Releases.PageRetryMs = retry; File.Delete(own); Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL", "main"); foreach (string v in new[] { "OPENSMASH_GITHUB_API", "OPENSMASH_GITHUB_WEB" }) Environment.SetEnvironmentVariable(v, net.At);
            foreach (string path in new[] { at + "/releases", at + "/commits/v99.0.0", page + "/releases/latest", page + "/releases/download/v99.0.0/" + Releases.ManifestName, at + "/releases/latest" }) { net.Text.TryRemove(path, out _); net.Codes.TryRemove(path, out _); }
            if (had) net.Text[at + "/releases/latest"] = latest;
        }
    }

    const string Mods = """
import json,sys
print('{"mods":[],"needs_build":"","needs_refresh":"","needs_build_vanilla":""}' if sys.argv[1]=='status' else 'RESULT '+json.dumps({'ok':True}))
""";
    // From Play to the game's own process, with an account whose service and a download that say nothing.
    static void Start(string root, StandIn net)
    {
        Made(root); foreach (string d in new[] { "tools/linux", "mods", "dump/modules" }) Directory.CreateDirectory(Path.Combine(root, d));
        string In(string file) => Path.Combine(root, file);
        File.WriteAllText(In("tools/os_mods.py"), Mods); File.WriteAllText(In("tools/online_files.py"), "import time\ntime.sleep(6)\n");
        File.WriteAllText(In("tools/linux/play.sh"), "cd \"$(dirname \"$0\")/../..\"\necho \"$SSBU_ONLINE_TICKET_FILE\" > started\necho \"[gfx] window ready (stand-in)\"; sleep .5\n");
        File.WriteAllText(In("mods/mods.json"), "{\"mods\":{}}"); File.WriteAllText(In("data.arc"), ""); File.WriteAllText(In("dump/modules/romfs.cfg"), In("data.arc") + "\n0\n");
        File.WriteAllText(In("config/session.dat"), "a-made-up-session");
        string pass = In("build/cache/online_pass.txt"); Directory.CreateDirectory(Path.GetDirectoryName(pass)!);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (what, ticket, most) in new[] { ("no ticket yet", "", 6.0), ("a ticket that is still good", $"id|Tester|{now + 3000}|{now}.x", 6.0) })
        {
            File.Delete(In("started")); File.Delete(pass); if (ticket != "") File.WriteAllText(pass, ticket);
            net.Way = Way.Silent; var window = Opened(root); window.AccountInit(root); _ = window.AccountTakeUp(root);
            window.Surface.SetLaunchMode("mods"); var clock = Stopwatch.StartNew(); var play = (Task)typeof(MainWindow).GetMethod("Play", Any)!.Invoke(window, null)!;
            Wait(() => File.Exists(In("started")), "the game starts", 60); double took = clock.Elapsed.TotalSeconds; Wait(() => play.IsCompleted, "the game is over");
            Console.WriteLine($"MEASURED start with services that say nothing, {what}: {took:0.0} s");
            Check(took < most, "start: services that say nothing do not hold the game back (" + what + ")");
            Check(File.ReadAllText(In("started")).Trim() == pass, "start: the game is told where its ticket comes to");
            if (ticket != "") Check(File.ReadAllText(pass) == ticket, "start: and the last ticket stays while it is good");
            window.Close();
        }
    }
}
