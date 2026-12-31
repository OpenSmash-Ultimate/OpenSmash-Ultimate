// SPDX-License-Identifier: GPL-3.0-or-later
// A pre-release's own data (OpenSmash.Core BetaReport.cs, BetaInstall.cs, BetaClean.cs), without a network: a stable version does nothing
// of it; the settings and the switch; what is taken from the game's files and the setup's lines; the queue (limits, refused, no network,
// this day's limit); and names, tags, room codes, addresses, folders and keys planted in every kind of data, none of which may be left.
// BETA_DUMP=<file>: the requests written there too (for the server's own checker).
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenSmash.Core;

static class BetaChecks
{
    sealed class Server : HttpMessageHandler
    {
        public readonly List<string> Bodies = new List<string>();
        public Func<JsonElement, (int Status, string Said)> Answer = _ => (200, "ok");   // (Said: every item's status, or per item "a,b,c")
        public bool Down;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage rq, CancellationToken ct)
        {
            if (Down) throw new HttpRequestException("no network");
            using var gz = new GZipStream(new MemoryStream(await rq.Content.ReadAsByteArrayAsync(ct)), CompressionMode.Decompress);
            using var r = new StreamReader(gz, Encoding.UTF8);
            string body = r.ReadToEnd();
            Bodies.Add(body);
            using var doc = JsonDocument.Parse(body);
            var (status, said) = Answer(doc.RootElement);
            var ids = doc.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ToList();
            var all = said.Split(',');
            string json = JsonSerializer.Serialize(new { items = ids.Select((id, k) => new { id, status = all[k % all.Length] }) });
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(status == 200 ? json : "{\"error\":\"x\"}") };
        }
        public List<JsonElement> Items => Bodies.SelectMany(b => JsonDocument.Parse(b).RootElement.GetProperty("items").EnumerateArray()).ToList();
    }

    // planted: none of it may be left, in any kind of data
    const string Other = "Zoë: (the) Quick's \"Fox\"", OtherTag = "ZOETAG", Me = "Mario Rossi", Code = "geheim room 7";
    static readonly string[] Planted =
    {
        "Zoë", "Quick's", "ZOETAG", "Mario Rossi", "geheim", "93.184.216", "2606:2800", "1946", "fe80::93b8", "mario.rossi@", "eyJhbGci", "ghp_aaaa", "sb_secret_", "hunter2hunter2",
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "a4:c3:f0", "A4C3F0123456", "HXW10012345678", "FriendsMii", "my private folder", "Luigi Verdi",
    };
    static List<string> Left(string t) => Planted.Where(p => t.Contains(p, StringComparison.OrdinalIgnoreCase)).ToList();
    static string Unescaped(string json) => Regex.Unescape(json.Replace("\\\"", "\"").Replace("\\\\", "/").Replace("\\/", "/"));

    /// <summary>every line of play.log that says a name, a tag, a code or an address, as the runtime writes it</summary>
    internal static string[] PlantedLines(string n, string c)
    {
        const string A = "93.184.216.34:5000", B = "[2606:2800:220:1::1946]:5000";
        return new[]
        {
            "[net] online as " + Me + " (change it in the settings: Esc)", "[net] ldn: network created by " + n + " (8 players at most)", "[net] ldn: " + n + " joined as node 1", "[net] ldn: " + n + " left the network",
            "[net] ldn: joining " + n + "'s network: joined", "[net] joined the lobby on " + A + " as 10.13.0.2 (lobby code " + c + "), protocol 3", "[net] joined room " + c + " on " + A + " as 10.13.0.2 (2 players)",
            "[net] relay: " + n + " joined room " + c + " as 10.13.0.3", "[net] relay: " + n + " left room " + c, "[net] relay: refused " + n + " in room " + c + ": the host has another game version",
            "[net] match: searching for an opponent (lobby code " + c + ")", "[net] match: matched with " + n + ": this game hosts (Local Wireless > Create Room)", "[net] match: " + n + "'s room is open", "[net] match: the other player cancelled or left: " + n,
            "[net] rooms of lobby code " + c + ": 3 (1 this game can join)", "[net] room code for friends: " + c + " (on this network: " + c + ")", "[net] hosting the relay on UDP port 39420, room " + c, "[net] joining from Discord: lobby " + A + ", the room of " + n,
            "[net] lan: room " + c + " not announced on this network (SSBU_NET_LAN=0): players here join with the room code or address", "[net] lan: announcing room " + c + " on this network (UDP port 39421)",
            "[net] lan: heard " + n + "'s room " + c + " (2 players) at " + A, "[net] lan: found " + n + "'s room " + c + " on this network at " + A + "; joining",
            "[net] " + n + "'s hellos come from " + A + ", not the address the lobby saw (its router changes ports): answering there", "[net] " + n + ": introduced, at " + A + " (or on this network); punching through",
            "[net] " + n + ": direct, via its outside address " + A + " (23 ms)", "[net] " + n + ": the direct path opened (mid-match): off the relay", "[net] direct path to " + n + " went quiet; using the relay",
            "[net] no direct path to " + n + ": " + n + "'s router changes ports (symmetric NAT) and yours lets in only what it sent to: UPnP or NAT-PMP on in " + n + "'s router lets it through; through the lobby's relay (you -> the lobby -> " + n + ": a longer ping)",
            "[net] no direct path to " + n + ": a router or firewall blocks it; through the lobby's relay (you -> the lobby -> " + n + ": a longer ping)", "[net] (12 hellos to " + n + "'s guessed ports)",
            "[net] peer " + n + ": direct 23 ms; in 100 direct + 2 relayed, out 90 direct + 1 relayed, 0 dropped", "[net] ping badge: 1 player (" + n + ": 62 ms, relayed, quality 2)", "[net] the relay refused: " + n + " is not allowed",
            "[net] UPnP: port 39420 opened; friends join " + A + " (LAN address 192.168.1.20)", "[net] STUN: the relay is " + A + " outside the router (port 39420 here)", "[net] sendto(3, 120 bytes, 93.184.216.34:5000) from port 1 = 120",
            "[net] a line of a later version about " + n, "[online] NEX login to " + A, "[online] a later line with " + n, "[nex] arena ID of gathering 7: " + c, "[nex] UNHANDLED protocol 1 method 2 from pid 1234: 4d6172696f " + n,
            "[discord] connected as " + n, "[discord] join: the room of " + n + " on " + A + " (lobby code \"" + c + "\")", "[yuzu] joined " + A + " as " + n + ", virtual IP 192.168.4.2 (room protocol 1)", "[results] match played ({\"id\":\"0011\",\"player\":\"" + n + "\"}) with the account's ticket: the lobby answered HTTP 200: hello " + n,
            "[swkbd] \"" + n + "\" (1 to 10 characters): typed on the on-screen keyboard", "[mii] miis/FriendsMii.bin is not a Mii OpenSmash can use: skipped", "[guest] " + n,
            "[rb] name tags: this game's player plays with tag \"" + OtherTag + "\" (slot 3): sent with its choice", "[rb] name tags: player 2's tag \"" + n + "\" put in this PC's free slot 4 for the match",
            "[rb] link: UDP port 39422, player 2 at " + A + " (my private folder.example)", "[rb] link: the other game's address \"my private folder\" is not one (error 11001)", "[rb] link: player 2 found at " + B, "[rb] link: a later line about " + n,
            "[input] player 1: \"Wireless Controller\" (PS4, GUID 030000004c, serial a4:c3:f0:12:34:56, path A4C3F0123456)", "[input] Switch 2 controller A4C3F0123456 (Pro Controller 2) in Sync, connecting", "[input] Pro Controller 2 HXW10012345678 connected over Bluetooth (port 1)",
            "[settings] config/online_server.txt: auto " + c, "[settings] config\\netplay.ini: [net] name = " + n, "[some new part] " + n + " said hello", "a plugin's own line: hello " + n, "[fight] later: " + n + " won",
            "mail mario.rossi@example.com token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.c2lnbmF0dXJlMTIz ghp_" + new string('a', 30) + " sb_secret_abcdefgh123 password = hunter2hunter2",
            "::ffff:93.184.216.34 and fe80::93b8%12 and 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "C:\\Users\\Luigi Verdi\\saves\\x",
        };
    }

    public static async Task Run(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "os_beta_" + Guid.NewGuid().ToString("N")), root = Path.Combine(dir, "game"), mine = Path.Combine(dir, "local");
        foreach (string d in new[] { "config", "build", "reports" }) Directory.CreateDirectory(Path.Combine(root, d));
        // (by hand: BETA_CLEAN=<a play.log>;<...>: cleaned beside this program's temporary files, <file>.clean, to be read)
        foreach (string f in (Environment.GetEnvironmentVariable("BETA_CLEAN") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)) File.WriteAllText(f + ".clean", BetaClean.Log(File.ReadAllText(f), root, null));
        var said = new List<string>();
        void Log(string s) => said.Add(s);
        var service = AccountService.Load(null);
        BetaReport.TestFolder = mine;
        {   // (a fight's missing pipelines: exactly the seven keys, each of its form, no sum twice; any other entry is left out, and the fight stays)
            const string good = "{\"s\":\"0000abcd\",\"v\":\"0123456789abcdef\",\"p\":\"0000000000000000\",\"o\":\"1f\",\"d\":\"3.0.0.2.1,1.1.4,0,82.25\",\"w\":0,\"ms\":12,\"name\":\"Zoë\"}";
            string With(string list) => "{\"n\":1,\"pipelines_made\":3,\"pipelines_wait_ms\":40,\"pipelines_max_ms\":30,\"pipelines_list\":\"00005eed\",\"pipelines_missing\":" + list + "}";
            string bad = string.Join(",", new[] { ("0000abcd", "0000ABCE"), ("0123456789abcdef", "123"), ("3.0.0.2.1,1.1.4,0,82.25", "Zoë"), ("\"w\":0", "\"w\":2"), ("\"ms\":12", "\"ms\":-1"), ("\"o\":\"1f\",", ""), ("0000abcd", "0000abcd\\n") }
                .Select(x => good.Replace(x.Item1, x.Item2)));
            var fight = BetaReport.FightData(With("[" + good + "," + good + "," + bad + ",7," + good.Replace("0000abcd", "0000abcf").Replace("\"w\":0", "\"w\":1") + "]"));
            string sent = JsonSerializer.Serialize(fight["pipelines_missing"]), one = good.Replace(",\"name\":\"Zoë\"", "");
            check(sent == "[" + one + "," + one.Replace("0000abcd", "0000abcf").Replace("\"w\":0", "\"w\":1") + "]" && (string)fight["pipelines_list"] == "00005eed" && (double)fight["pipelines_made"] == 3,
                  "beta data: a fight's missing pipelines are sent in their form alone (" + sent + ")");
            string many = "[" + string.Join(",", Enumerable.Range(0, 64).Select(i => good.Replace("0000abcd", i.ToString("x8")).Replace("3.0.0.2.1,1.1.4,0,82.25", new string('f', 160)))) + "]";
            var full = (List<Dictionary<string, object>>)BetaReport.FightData(With(many))["pipelines_missing"];
            int bytes = JsonSerializer.Serialize(full).Length;
            check(bytes <= 7002 && bytes > 6600 && full.Select((x, i) => (string)x["s"] == i.ToString("x8")).All(x => x), "beta data: 64 missing pipelines with the longest states: the first ones, " + full.Count + " of them, " + bytes + " bytes");
            // (200 of them, the shortest wait first, three of four in the list: the 50 in none come first, then the longest waits)
            string Of(int i) => good.Replace("0000abcd", i.ToString("x8")).Replace("\"ms\":12", "\"ms\":" + (i + 1)).Replace("\"w\":0", "\"w\":" + (i % 4 == 0 ? 0 : 1)).Replace("3.0.0.2.1,1.1.4,0,82.25", "3");
            var most = (List<Dictionary<string, object>>)BetaReport.FightData(With("[" + string.Join(",", Enumerable.Range(0, 200).Select(Of)) + "]").Replace("\"pipelines_made\":3", "\"pipelines_made\":200"))["pipelines_missing"];
            var want = Enumerable.Range(0, 200).Reverse().OrderBy(i => i % 4 == 0 ? 0 : 1).Take(64).Select(i => i.ToString("x8"));
            check(most.Count <= 64 && JsonSerializer.Serialize(most).Length <= 7002 && most.Count > 50 && most.Select(x => (string)x["s"]).SequenceEqual(want.Take(most.Count)),
                  "beta data: 200 missing pipelines: " + most.Count + " sent, " + JsonSerializer.Serialize(most).Length + " bytes, in no list and longest wait first");
            check(new[] { "[]", "null", "7", "[" + bad + "]" }.All(x => BetaReport.FightData(With(x)) is { } f && !f.ContainsKey("pipelines_missing") && f.ContainsKey("pipelines_made")), "beta data: a fight with none missing, or none of the form, is sent without them");
        }
        string P(params string[] p) => Path.Combine(new[] { root }.Concat(p).ToArray());
        void Off(string file, bool off) { if (off) File.WriteAllText(P("config", file), "off\n"); else File.Delete(P("config", file)); }
        const string Summary = "{\"schema\":1,\"clean_exit\":true,\"session_s\":310,\"frames\":18600,\"ft_p50\":16.6,\"ft_p95\":17.1,\"ft_p99\":18.2,\"ft_max\":70.1,\"late_pct\":0.4,\"stutters\":2,\"hist\":{\"<8\":0,\"<17.5\":18000,\">=100\":1,\"Mario Rossi\":4},\"fights\":2,\"screens\":{\"fight\":{\"frames\":9000,\"ft_p50\":16.6},\"menu\":{\"frames\":9000},\"Mario Rossi\":{\"frames\":1}},\"player\":\"Mario Rossi\"}";
        string Fight(int n) => "{\"n\":" + n + ",\"online\":true,\"rollback\":true,\"mode\":\"rollback\",\"stage\":\"battlefield\",\"match\":\"00112233aabbccdd\",\"fighters\":[\"mario\",\"Mario Rossi\",\"ice_climber\"],\"length_s\":120.5,\"ft_max\":41.5,\"ft_max_at\":3120,\"ft_p50\":16.67,\"frames\":7200,\"rb_rollbacks\":531,\"delay\":3,\"rtt_p50\":62,\"desyncs\":1,\"desync_frame\":7,\"blocks_open\":12,\"rb_impossible\":2,\"rb_unguarded\":9,\"rb_own_same\":812,\"rb_own_diff\":2,\"rb_own_what\":2,\"rb_upper\":3,\"end\":\"normal\",\"name\":\"Zoë\",\"hist\":{\"<17.5\":7000}}";
        void Played(DateTime at, string log, bool crash = false)
        {
            File.WriteAllText(P("reports", "perf_session.json"), Summary);
            File.WriteAllText(P("reports", "perf_fights.jsonl"), Fight(1) + "\n" + Fight(2) + "\n{\"n\":3,\"cut");
            File.WriteAllText(P("build", "play.log"), log);
            if (crash) File.WriteAllText(P("reports", "crash_20261223_100000.txt"), "OpenSmash crash report\nWhy: read of 0 by " + Me + "\n" + log);
            foreach (string f in Directory.GetFiles(P("reports"))) File.SetLastWriteTimeUtc(f, at);
        }
        string log0 = "display: the game's first present 4.2 s after the process started, 1.0 s after the window was made\n[online] mods: 5 applied (dump/mods/applied.json): a mod set of 5 entries\n[boot] renderer: vulkan\n" +
                      "[vulkan] drawing with NVIDIA GeForce RTX 3060 Ti (Vulkan 1.4.357, driver 621.47, 0x9b4bc000), float controls: 3 frames in flight, render scale 1.33\n";
        try
        {
            // ---- a stable version: nothing, as before
            var started = DateTime.UtcNow.AddSeconds(-5);
            foreach (string v in new[] { "0.6.4", "0.0.0", "1.0.0" })
            {
                SemVer.TryParse(v, out BetaReport.TestVersion);
                Played(DateTime.UtcNow, log0);
                var s0 = new Server();
                await BetaReport.AfterGameAsync(root, started, 0, null, null, Log);
                BetaReport.Enqueue(new[] { new BetaReport.Item("fight", null, new Dictionary<string, object> { ["n"] = 1 }) }, null);
                check(!BetaReport.Active && !BetaReport.Sessions(root) && !BetaReport.Logs(root) && !BetaReport.Installs(root) && BetaReport.GameEnvironment(root) == null && BetaReport.Notice() == null
                      && BetaInstall.Start(root, "install", null) == null && !await BetaReport.SendQueueAsync(root, Log, service, new HttpClient(s0)) && s0.Bodies.Count == 0
                      && !Directory.Exists(mine) && File.ReadAllText(P("reports", "perf_session.json")) == Summary && File.Exists(P("reports", "perf_fights.jsonl")) && said.Count == 0,
                      "beta data: " + v + " is no pre-release: nothing written, asked for, said or sent, the game's files left for the launcher as before");
            }
            // ---- a pre-release: on, the settings and the switch
            SemVer.TryParse("0.6.4-rc.1", out BetaReport.TestVersion);
            check(BetaReport.Active && BetaReport.Sessions(root) && BetaReport.Logs(root) && BetaReport.Installs(root), "beta data: on by default in 0.6.4-rc.1");
            Off("telemetry.txt", true); check(!BetaReport.Sessions(root) && BetaReport.GameEnvironment(root) == null && BetaReport.Logs(root), "beta data: performance summaries off: no sessions, the game counts no fights"); Off("telemetry.txt", false);
            Off("crash_reports.txt", true); check(!BetaReport.Logs(root) && BetaReport.Sessions(root), "beta data: crash reports off: no logs"); Off("crash_reports.txt", false);
            Off("setup_reports.txt", true); check(!BetaReport.Installs(root) && BetaInstall.Start(root, "install", null) == null, "beta data: setup reports off: no installs"); Off("setup_reports.txt", false);
            Environment.SetEnvironmentVariable(BetaReport.Variable, "0"); check(!BetaReport.Active && BetaReport.Notice() == null, "beta data: OPENSMASH_BETA_DATA=0 turns all of it off"); Environment.SetEnvironmentVariable(BetaReport.Variable, null);
            check(BetaReport.GameEnvironment(root)["SSBU_PERF_FIGHTS"] == "1" && !File.Exists(P("reports", "perf_fights.jsonl")), "beta data: the game is asked to count its fights; an old file of them goes first");

            // ---- told first
            var s = new Server(); var http = new HttpClient(s);
            Played(DateTime.UtcNow, log0);
            BetaReport.CollectGame(root, started, 0, new string('a', 40), null, Log, null);
            check(!await BetaReport.SendQueueAsync(root, Log, service, http) && s.Bodies.Count == 0, "beta data: nothing is sent before the player was told");
            string notice = BetaReport.Notice();
            check(notice != null && notice.Contains("test version") && notice.Contains("Settings >"), "beta data: the message says what is sent and where to turn it off");
            string elsewhere = BetaReport.Notice(windows: false), here = BetaReport.Notice(windows: true), spoken = BetaReport.Notice("Later", s => "<" + s + ">", false);
            check(here.Contains("event log") && here.Contains("RivaTuner") && !elsewhere.Contains("Windows") && !elsewhere.Contains("RivaTuner") && elsewhere.Contains("crash report") && elsewhere.Contains(BetaReport.TesterCode()),
                  "beta data: Windows' event log is named on Windows only");
            check(spoken.StartsWith("<This is a test version.") && spoken.Contains("<Later>") && spoken.EndsWith("<Your tester code: " + BetaReport.TesterCode() + ">"), "beta data: the message is said sentence by sentence in the launcher's language");
            BetaReport.SetTold(); check(BetaReport.Told && BetaReport.Notice() == null, "beta data: told once");
            SemVer.TryParse("0.6.4-rc.2", out BetaReport.TestVersion); check(BetaReport.Notice() != null, "beta data: and once more by the next pre-release"); SemVer.TryParse("0.6.4-rc.1", out BetaReport.TestVersion);

            // ---- a session
            check(await BetaReport.SendQueueAsync(root, Log, service, http) && Directory.GetFiles(Path.Combine(mine, "queue")).Length == 0, "beta data: sent, and the queue is empty");
            var body = JsonDocument.Parse(s.Bodies.Single()).RootElement;
            var items = s.Items;
            check(body.GetProperty("schema").GetInt32() == 1 && body.GetProperty("version").GetString() == "0.6.4-rc.1" && body.GetProperty("commit").GetString().Length == 40 && body.GetProperty("tester").GetString() == BetaReport.TesterId()
                  && Guid.TryParse(BetaReport.TesterId(), out _), "beta data: the request says the version, the commit and the random id");
            check(string.Join(" ", items.Select(i => i.GetProperty("kind").GetString())) == "session fight fight log", "beta data: a session, its two fights (a line cut by a crash is left out), its log");
            check(items.Select(i => i.GetProperty("session").GetString()).Distinct().Count() == 1, "beta data: tied by the session's id");
            check(items.Where(i => i.GetProperty("kind").GetString() != "log").Select(i => i.GetProperty("data")).All(d => d.GetProperty("gpu").GetString() == "NVIDIA GeForce RTX 3060 Ti" && d.GetProperty("gpu_driver").GetString() == "621.47" && d.GetProperty("gpu_from").GetString() == "drawn"),
                  "beta data: session and fights name the card the game drew with, whatever cards this PC has");
            var d0 = items[0].GetProperty("data"); var d2 = items[2].GetProperty("data");
            check(d0.GetProperty("frames").GetDouble() == 18600 && d0.GetProperty("boot_s").GetDouble() == 4.2 && d0.GetProperty("mods").GetInt32() == 5 && !d0.GetProperty("crashed").GetBoolean() && d0.GetProperty("renderer").GetString() == "vulkan"
                  && d0.GetProperty("screens").GetProperty("fight").GetProperty("frames").GetDouble() == 9000 && d0.TryGetProperty("os", out _), "beta data: the session's numbers, start time, mods, screens and PC kind");
            check(d2.GetProperty("n").GetInt32() == 2 && d2.GetProperty("fighters").GetArrayLength() == 2 && d2.GetProperty("match").GetString() == "00112233aabbccdd" && d2.GetProperty("desync_frame").GetInt32() == 7 && d2.GetProperty("blocks_open").GetInt32() == 12 && d2.GetProperty("rb_impossible").GetInt32() == 2 && d2.GetProperty("rb_unguarded").GetInt32() == 9 && d2.GetProperty("rb_own_same").GetInt32() == 812 && d2.GetProperty("rb_own_diff").GetInt32() == 2 && d2.GetProperty("rb_own_what").GetInt32() == 2 && d2.GetProperty("rb_upper").GetInt32() == 3 && d2.GetProperty("ft_max_at").GetInt32() == 3120 && d2.GetProperty("online").GetBoolean() && !d2.TryGetProperty("name", out _),
                  "beta data: the second fight's numbers; a fighter that is no key and an unknown field left out");
            {   // why an online fight was not rollback's: a word of the game's own list, never other text; and its two counts
                Dictionary<string, object> Left(string value) => BetaReport.FightData("{\"n\":1,\"online\":true,\"mode\":\"online\",\"rb_left\":" + value + ",\"rb_players\":3,\"rb_seen\":2}");
                var why = Left("\"other_no_answer\"");
                check(why["rb_left"] is "other_no_answer" && why["rb_players"] is 3d && why["rb_seen"] is 2d, "beta data: why an online fight had no rollback, with its players and addresses");
                foreach (string odd in new[] { "\"\"", "\"Mario Rossi\"", "\"93.184.216.34\"", "\"player2\"", "\"off\\n\"", "\"" + new string('a', 41) + "\"", "7", "true", "null", "[\"off\"]" })
                    check(Left(odd) is { } fight && !fight.ContainsKey("rb_left") && fight["rb_players"] is 3d, "beta data: rb_left is letters and _ alone: " + odd);
            }
            check(!File.Exists(P("reports", "perf_session.json")) && !File.Exists(P("reports", "perf_fights.jsonl")), "beta data: the game's files are used once");
            Played(started.AddSeconds(-60), log0); BetaReport.CollectGame(root, started, 0, null, null, Log, null);
            check(Directory.GetFiles(Path.Combine(mine, "queue")).Length == 1, "beta data: files of before this game are not taken (its log is)");

            // ---- a crash that left no report: the fight it cut off, and Windows' own word on the place (FaultEvent.cs)
            string Event(string exe, string pid, bool named, string module = "C:\\Users\\Mario Rossi\\x\\ssbu.exe", string at = "2026-12-23T14:55:01.1234567Z", string path = null)
            {
                string[] names = { "AppName", "AppVersion", "AppTimeStamp", "ModuleName", "ModuleVersion", "ModuleTimeStamp", "ExceptionCode", "FaultingOffset", "ProcessId", "ProcessCreationTime", "AppPath", "ModulePath" },
                         values = { exe, "0.0.0.0", "6b2bc71f", module, "3.2.1.0", "6b2bcf7e", "c0000409", "00000000002b9a05", pid, "1db55", path ?? "C:\\Users\\Mario Rossi\\x\\" + exe, module };
                return "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventID>1000</EventID><TimeCreated SystemTime='" + at + "'/></System><EventData>" +
                       string.Concat(names.Zip(values, (n, v) => "<Data" + (named ? " Name='" + n + "'" : "") + ">" + v + "</Data>")) + "</EventData></Event>";
            }
            JsonElement[] Crashed(int? pid, bool clean, int exit, bool cut = true)
            {
                foreach (string f in Directory.GetFiles(Path.Combine(mine, "queue"))) File.Delete(f);
                Played(DateTime.UtcNow, log0);
                if (!clean) File.WriteAllText(P("reports", "perf_session.json"), Summary.Replace("\"clean_exit\":true", "\"clean_exit\":false"));
                if (cut) File.WriteAllText(P("reports", "perf_fight_now.json"), Fight(3));
                var sv = new Server();
                BetaReport.CollectGame(root, started, exit, null, null, Log, null, pid);
                check(!File.Exists(P("reports", "perf_fight_now.json")), "beta data: the fight's snapshot is used once");
                BetaReport.SendQueueAsync(root, Log, service, new HttpClient(sv)).Wait();
                return sv.Items.ToArray();
            }
            string Kinds(JsonElement[] x) => string.Join(" ", x.Select(i => i.GetProperty("kind").GetString()));
            const int FastFail = unchecked((int)0xC0000409);
            string asked = null;
            var wait = System.Diagnostics.Stopwatch.StartNew();
            foreach (bool named in new[] { true, false })
            {
                FaultEvent.Source = q => { asked = q; return new[] { Event("other.exe", "0x574", named), Event("ssbu.exe", "0x575", named), Event("ssbu.exe", named ? "0x574" : "574", named) }; };
                var c = Crashed(0x574, false, FastFail);
                check(!OperatingSystem.IsWindows() || Kinds(c) == "session fight fight fight crash log log", "beta data: a crash without a report: the cut fight is sent too: " + Kinds(c));
                if (!OperatingSystem.IsWindows()) break;
                var f3 = c[3].GetProperty("data"); var k = c[4].GetProperty("data");
                check(f3.GetProperty("n").GetInt32() == 3 && f3.GetProperty("end").GetString() == "crash" && f3.GetProperty("rollback").GetBoolean(), "beta data: ... as the fight ended by the crash");
                check(k.GetProperty("fault_event").GetString() == "found" && k.GetProperty("fault_module").GetString() == "ssbu.exe" && k.GetProperty("fault_offset").GetString() == "0x2b9a05"
                      && k.GetProperty("fault_code").GetString() == "0xC0000409" && k.GetProperty("fault_version").GetString() == "v3.2.1.0", "beta data: the place Windows names, the game's own process only" + (named ? "" : " (values without names)"));
                check(!c.Any(i => i.GetRawText().Contains("Mario Rossi")) && c[5].GetProperty("text").GetString().Contains("0xC0000409 in ssbu.exe +0x2b9a05 (version v3.2.1.0)"), "beta data: ... the file's name without its folder, in the report too");
            }
            if (OperatingSystem.IsWindows())
            {
                check(asked.Contains("Data='ssbu.exe'") && asked.Contains("EventID=1000") && wait.ElapsedMilliseconds < 4000, "beta data: only the game's events are asked for, and one there already is not waited for");
                FaultEvent.Source = _ => { asked = "again"; return Array.Empty<string>(); };
                var c = FaultEvent.Find(0x574, started, TimeSpan.FromMilliseconds(300));
                check(c.State == "none" && c.Module == null, "beta data: no event: said so");
                FaultEvent.Source = _ => throw new System.ComponentModel.Win32Exception(5);
                check(FaultEvent.Find(0x574, started, TimeSpan.FromMilliseconds(300)).State == "unreadable" && FaultEvent.Find(null, started, TimeSpan.Zero) == null, "beta data: a log that cannot be read; no process known");
                FaultEvent.Source = null;
                string real = FaultEvent.Find(Environment.ProcessId, started, TimeSpan.FromSeconds(5)).State;
                check(real == "none", "beta data: Windows' own log can be asked, and has nothing of this process: " + real);
            }
            // ---- a game that ended itself and said why (rt_fatal, exit code 3: 0.6.4-rc.2's first graphics device lost had no row of its own)
            {
                string f = P("reports", "stopped_20261223_110808.txt");
                Played(DateTime.UtcNow, log0); foreach (string q in Directory.GetFiles(Path.Combine(mine, "queue"))) File.Delete(q);
                File.WriteAllText(P("reports", "perf_session.json"), Summary.Replace("\"clean_exit\":true", "\"clean_exit\":false"));
                File.WriteAllText(f, "\n*** stopped during nnMain: the graphics device was lost while submitting a frame (Vulkan, VK_ERROR_DEVICE_LOST). By " + Me + "\nguest backtrace (innermost first):\n");
                // (Windows' System log: only the two events of a driver that stopped responding, only around the loss, only number and time)
                string Sys(string by, int id, double s, string says = "Error occurred on GPUID: 100") => "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='" + by + "'/><EventID Qualifiers='0'>" + id + "</EventID><TimeCreated SystemTime='"
                    + File.GetLastWriteTimeUtc(f).AddSeconds(s).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'") + "'/><Computer>" + Me + "</Computer></System><EventData><Data>\\Device\\Video3</Data><Data>" + says + "</Data><Binary>00000000020030</Binary></EventData></Event>";
                string driverAsked = null;
                FaultEvent.Source = q => { driverAsked = q; return new[] { Sys("nvlddmkm", 153, -2, "Resetting TDR occurred on GPUID:100"), Sys("nvlddmkm", 153, -1.5), Sys("Display", 4101, 1), Sys("nvlddmkm", 14, -1), Sys("nvlddmkm", 153, -300) }; };
                var sv = new Server(); BetaReport.CollectGame(root, started, 3, null, new[] { Me }, Log, null, 0x574);
                BetaReport.SendQueueAsync(root, Log, service, new HttpClient(sv)).Wait(); var c = sv.Items.ToArray();
                check(Kinds(c) == "session fight fight crash log log", "beta data: a game that stopped by itself: a crash row and its report: " + Kinds(c));
                var k = c[3].GetProperty("data");
                check(k.GetProperty("what").GetString() == "stopped" && k.GetProperty("why").GetString().StartsWith("the graphics device was lost while submitting a frame (Vulkan, VK_ERROR_DEVICE_LOST)") && k.GetProperty("exit_code").GetInt32() == 3
                      && k.GetProperty("gpu").GetString() == "NVIDIA GeForce RTX 3060 Ti" && k.GetProperty("gpu_driver").GetString() == "621.47" && k.GetProperty("renderer").GetString() == "vulkan" && !k.TryGetProperty("fault_event", out _),
                      "beta data: ... with its reason, card, driver and renderer: " + k.GetRawText());
                check(k.GetProperty("fault_driver").GetString() == "153 reset 4101" && DateTime.Parse(k.GetProperty("fault_driver_time").GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal) is var dt
                      && Math.Abs((dt - File.GetLastWriteTimeUtc(f)).TotalSeconds + 2) < 1.5 && driverAsked.Contains("EventID=4101") && !sv.Items.Any(i => i.GetRawText().Contains("GPUID")), "beta data: ... and Windows' word that the graphics driver stopped responding, number, one word and time only");
                foreach (var (says, word) in new[] { ("UCodeReset TDR occurred on GPUID:a00", "reset"), ("Error occurred on GPUID: 700", "other"), ("Errore su GPUID: 700", "unknown"), ("", "unknown") })
                {
                    FaultEvent.Source = _ => new[] { Sys("nvlddmkm", 153, 0, says) };
                    check(FaultEvent.Driver(File.GetLastWriteTimeUtc(f), TimeSpan.Zero)?.Ids == "153 " + word, "beta data: event 153 \"" + says + "\": " + word);
                }
                FaultEvent.Source = _ => Array.Empty<string>();
                check(FaultEvent.Driver(DateTime.UtcNow, TimeSpan.Zero) is ("none", null), "beta data: no such event: said so");
                FaultEvent.Source = _ => throw new System.ComponentModel.Win32Exception(5);
                check(FaultEvent.Driver(DateTime.UtcNow, TimeSpan.Zero) is ("unreadable", null), "beta data: the System log cannot be read: said so");
                FaultEvent.Source = null;
                string system = FaultEvent.Driver(DateTime.UtcNow.AddYears(-20), TimeSpan.FromSeconds(1))?.Ids;
                if (OperatingSystem.IsWindows()) check(system == "none", "beta data: Windows' own System log can be asked: " + system);
                driverAsked = null; FaultEvent.Source = q => { driverAsked = q; return Array.Empty<string>(); };
                File.WriteAllText(f, "\n*** stopped during nnMain: cannot compile a built-in shader\n");
                Played(DateTime.UtcNow, log0); BetaReport.CollectGame(root, started, 3, null, new[] { Me }, Log, null, 0x574);
                check(driverAsked == null, "beta data: stopped for another reason: the System log is not read");
                foreach (string q in Directory.GetFiles(Path.Combine(mine, "queue"))) File.Delete(q);
                check(c[4].GetProperty("text").GetString().Contains("*** stopped during nnMain") && c[5].GetProperty("data").GetProperty("crashed").GetBoolean() && !c.Any(i => i.GetRawText().Contains(Me)), "beta data: ... the report cleaned like the logs, the log marked as a crash's");
                check(CrashReport.NewReport(root, started) == null && CrashReport.Pending(root, started, 3, true, false, null) == null, "a stable version sends no such report, as before");
                File.Delete(f);
            }
            asked = null; FaultEvent.Source = q => { asked = q; return Array.Empty<string>(); };
            check(Kinds(Crashed(0x574, false, 0)) == "session fight fight fight log" && asked == null, "beta data: not closed cleanly, exit code 0: the cut fight, and Windows is not asked");
            check(Kinds(Crashed(0x574, true, 0)) == "session fight fight log" && asked == null, "beta data: a clean end: no cut fight, Windows is not asked");
            check(BetaReport.GameEnvironment(root) != null && !File.Exists(P("reports", "perf_fight_now.json")), "beta data: an old snapshot goes before the next game");
            // ... and the crashes of the last days that no launcher looked up: this install's, each once
            foreach (string f in Directory.GetFiles(Path.Combine(mine, "queue"))) File.Delete(f);
            string own = P("build", "ssbu.exe").ToUpperInvariant(); string When(double days) => DateTime.UtcNow.AddDays(-days).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'");
            // (the library that crashed: a small one of the same form, its code from 0x400 on)
            byte[] Library(uint linked, byte code, byte rest)
            {
                var b = new byte[0x400 + 5000 + 300];
                void At(int at, uint v) => BitConverter.GetBytes(v).CopyTo(b, at);
                b[0] = (byte)'M'; b[1] = (byte)'Z'; At(0x3C, 0x80); At(0x80, 0x4550); At(0x84, 0x00028664); At(0x88, linked); b[0x94] = 0xF0;
                int s1 = 0x80 + 24 + 0xF0;
                Encoding.ASCII.GetBytes(".rdata").CopyTo(b, s1); At(s1 + 16, 300); At(s1 + 20, 0x400 + 5000);
                Encoding.ASCII.GetBytes(".text").CopyTo(b, s1 + 40); At(s1 + 56, 5000); At(s1 + 60, 0x400);
                for (int i = 0; i < 5000; i++) b[0x400 + i] = (byte)(code + i * 7);
                for (int i = 0; i < 300; i++) b[0x400 + 5000 + i] = rest;
                return b;
            }
            string PutLibrary(byte[] b) { File.WriteAllBytes(P("build", "ssbu_game.dll"), b); return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b.AsSpan(0x400, 5000))).ToLowerInvariant().Substring(0, 16); }
            string sumA = PutLibrary(Library(0x6b2bcf7f, 1, 1)); string gotA = GameCode.Sum(root);
            string sumB = PutLibrary(Library(0x6b2bcf7e, 1, 222)); string gotB = GameCode.Sum(root);
            check(gotA == sumA && gotB == sumB && sumA == sumB && PutLibrary(Library(0x6b2bcf7e, 2, 222)) != sumA, "beta data: the code's checksum: the same for another link time and other data, another for other code: " + gotA);
            PutLibrary(Library(0x6b2bcf7e, 3, 222)); check(GameCode.Sum(root, "6b2bc71f") == null && GameCode.Sum(root, "6b2bcf7e") != null, "beta data: ... only of the library that crashed, by its link time");
            PutLibrary(Library(0x6b2bcf7e, 4, 222)); check(GameCode.Sum(root, null, 0) == null, "beta data: ... given up on a slow disk");
            File.WriteAllText(P("build", "ssbu_game.dll"), "MZ"); check(GameCode.Sum(root) == null, "beta data: ... no library: none");
            File.Delete(P("build", "ssbu_game.dll")); check(GameCode.Sum(root) == null, "beta data: ... no file: none");
            sumB = PutLibrary(Library(0x6b2bcf7e, 1, 222));
            {
                foreach (string f in Directory.GetFiles(Path.Combine(mine, "queue"))) File.Delete(f);
                Played(DateTime.UtcNow, log0, true);
                var sv = new Server(); BetaReport.CollectGame(root, started, 1, null, new[] { Me }, Log, null, 0x574);
                BetaReport.SendQueueAsync(root, Log, service, new HttpClient(sv)).Wait();
                check(sv.Items.Count(i => i.GetProperty("data").TryGetProperty("fault_code_sum", out var v) && v.GetString() == sumB && i.GetProperty("kind").GetString() == "crash") == 1, "beta data: a crash report of the game's own: the checksum in its row, nowhere else");
                foreach (string f in Directory.GetFiles(Path.Combine(mine, "queue")).Concat(Directory.GetFiles(P("reports"), "crash_*.txt"))) File.Delete(f);
            }
            string[] past = { Event("ssbu.exe", "0x10", true, "C:\\Users\\Mario Rossi\\x\\ssbu_game.dll", When(0.1), own), Event("ssbu.exe", "0x11", true, at: When(1), path: own),
                              Event("ssbu.exe", "0x12", true, at: When(1), path: "D:\\another\\build\\ssbu.exe"), Event("other.exe", "0x13", true, at: When(1), path: own), Event("ssbu.exe", "0x14", true, at: When(8), path: own) };
            FaultEvent.Source = q => { asked = q; return past; };
            Off("crash_reports.txt", true); asked = null;
            check(BetaReport.LookBack(root, Log) == 0 && asked == null, "beta data: crash reports off: Windows' log is not read"); Off("crash_reports.txt", false);
            SemVer.TryParse("0.6.4-rc.9", out BetaReport.TestVersion);
            check(BetaReport.LookBack(root, Log) == 0 && asked == null, "beta data: nor before this version told the player"); SemVer.TryParse("0.6.4-rc.1", out BetaReport.TestVersion);
            check(BetaReport.LookBack(root, Log) == 2 && BetaReport.LookBack(root, Log) == 0, "beta data: earlier crashes: this install's two of the last 7 days, once");
            var back = new Server();
            check(await BetaReport.SendQueueAsync(root, Log, service, new HttpClient(back)) && back.Items.Count == 2 && back.Items.All(i => i.GetProperty("kind").GetString() == "crash" && !i.GetRawText().Contains("Rossi") && !i.GetRawText().Contains("build")),
                  "beta data: ... sent without a folder or a name");
            var b0 = back.Items[0].GetProperty("data");
            check(b0.GetProperty("what").GetString() == "event" && b0.GetProperty("fault_module").GetString() == "ssbu_game.dll" && b0.GetProperty("fault_stamp").GetString() == "6b2bcf7e" && b0.GetProperty("fault_exe_stamp").GetString() == "6b2bc71f"
                  && b0.GetProperty("fault_offset").GetString() == "0x2b9a05" && b0.GetProperty("fault_time").GetString().EndsWith("Z") && back.Items.All(i => i.GetProperty("session").ValueKind == JsonValueKind.Null), "beta data: ... with the time, the place and whose build it was");
            check(b0.GetProperty("fault_code_sum").GetString() == sumB && !back.Items[1].GetProperty("data").TryGetProperty("fault_code_sum", out _), "beta data: ... the checksum with the crash in the game's library, not with the one in ssbu.exe");
            File.Delete(P("build", "ssbu_game.dll"));
            FaultEvent.Source = null;
            foreach (string f in Directory.GetFiles(Path.Combine(mine, "queue"))) File.Delete(f);

            // ---- planted names, tags, codes, addresses, folders, keys: every kind of data
            foreach (var (n, c) in new[] { (Other, Code), ("Zoë", "geheim"), ("Zoë left the network", "geheim) (x"), ("Zoë: direct", "geheim: 5") })
            {
                var lines = PlantedLines(n, c);
                string clean = BetaClean.Log(string.Join("\n", lines), root, new[] { Me });
                var outLines = clean.Split('\n');
                check(Left(clean).Count == 0 && outLines.Length == lines.Length, "beta data: play.log with the player \"" + n + "\": nothing left " + string.Join(", ", Left(clean)));
                foreach (var (a, b) in lines.Zip(outLines)) if (Left(b).Count > 0) check(false, "left in: " + b);
                if (n == Other)
                {
                    foreach (string keep in new[] { "[net] <name>: direct, via its outside address <address> (23 ms)", "[net] peer <name>: direct 23 ms; in 100 direct + 2 relayed, out 90 direct + 1 relayed, 0 dropped", "[net] ping badge: 1 player (<name>: 62 ms, relayed, quality 2)",
                                 "[net] joined the lobby on <address> as 10.13.0.2 (lobby code <code>), protocol 3", "[net] <hidden>", "[<hidden>]", "[rb] name tags: this game's player plays with tag \"<name>\" (slot 3): sent with its choice", "a plugin's own line: hello <name>", "[fight] later: <name> won",
                                 "[results] match played (<text>) with the account's ticket: the lobby answered HTTP 200<text>", "[rb] link: player 2 found at [<address>]:5000" })
                        check(outLines.Contains(keep), "beta data: kept: " + keep);
                    int hidden = outLines.Count(l => l.EndsWith("<hidden>", StringComparison.Ordinal));
                    check(hidden <= 10, "beta data: the known lines keep their sense, " + hidden + " of " + lines.Length + " hidden whole");
                }
            }
            string plain = "[rb] net mode (player 1): 5400 hashes compared with the peer's, 0 DIFFERENT (in sync); messages 5500 sent (0 failed), 5400 received\n[vulkan] device: AMD Radeon RX 6800 XT (driver 32.0.21025.1024)\n[status] 30 s into play; GPU: 100 submissions\n[net] server region: Auto (EU, 23 ms)\n[net] online step: state 4, delay 2 (base 1)\n  thread 12 (priority 44): waiting on a condition\n  main+0x35c4580\n[boot] built with clang version 23.1.3.0 on Windows 10.0.26100";
            // (0.6.4-rc.3: this line says whether Control Flow Guard is forced on, and its tag was in no list: hidden)
            plain += "\n[host] Windows build 26100, revision 7462; protections: control flow guard 0x1, shadow stack 0, strict handles 0, dynamic code 0\n*** abort(), thread 73776, during nnMain; called from ssbu.exe +0x25caa0, kernel32.dll +0x2e8d7";
            string longWaits = "[rb] long wait 3: 751 ms at logic frame 2167 for player 2 (gone): 46 messages came meanwhile (the longest gap between two 412 ms), 45 sent; of our pads (to 2171) it had those to 2160 at the start, "
                + "to 2171 at the end; its game was at frame 2157, then 2161; its pads were here to 2160, then 2164\n[rb] long waits of this fight: 73 of 250 ms or more, 54750 ms in all, 60 of them listed\n21:30:01.123 [rb] long wait 1: 250 ms at logic frame 9 for player 4";
            check(BetaClean.Log(longWaits, root, new[] { "Player One", "Rossi" }) == longWaits && longWaits.Split('\n').All(l => CrashReport.FightLines.IsMatch(l)), "beta data: a long wait's line is sent as it is, and kept when the log is cut");
            // (0.6.4-rc.4: where the present step of a slow PC blocks, gpu_vk.c)
            plain += "\n[vulkan] slow presents: 59.2 ms apart over 170 frames, 42.3 ms of it in the present step (average / longest ms: before 0.1 / 1.2, acquire 0.0 / 0.1, recording 0.1 / 0.4, submit 0.1 / 0.3, vkQueuePresentKHR 42.0 / 61.5, after 0.0 / 0.1; "
                + "waiting for the GPU 0.0); swap chain 1920x1080 fifo, 3 images, fullscreen, 180 Hz monitor, clock pacing\n[vulkan]   in the game: Smooth Motion no, Steam overlay yes, RivaTuner no, OBS no, Discord overlay no";
            // (0.6.6: a desync's own record, hle_rb_core.c desync_first: numbers and fixed words, of the other game too)
            plain += "\n[desync] fight 1: the first difference at fight frame 900 (logic frame 901, found at 903) with player 2: ours f59b69d1, theirs d9e65b7c; 862 frames compared, the last alike 899"
                + "\n[desync] match c69e79d89182d409: 2 players, this game player 1; input delay 3; through the server, round trip 63 ms; 8 rollbacks, 55 frames run again, 0 wrong guesses with no state to go back to; stage 0x3e"
                + "\n[desync] the other's: build 4b4a2799, Windows, avx2, AMD processor with FMA, mods off\n[desync] mods: the same; this game's: 0 files that change the game (0000000000000000), 0 that may (0000000000000000)"
                + "\n[desync] the last rollbacks, by logic frame: 222->215 225->215 843->839(older)\n[desync] frames run again with the same pads here: 14, all alike";
            check(BetaClean.Log(plain, root, new[] { "Player One" }) == plain, "beta data: lines without a name stay as they are, versions and drivers too");
            foreach (var x in JsonSerializer.Deserialize<string[][]>(Addresses)) check(BetaClean.Clean(x[0], null) == x[1] && BetaClean.Addresses(x[0]) == x[1], "beta data: " + x[0] + " -> " + BetaClean.Clean(x[0], null));
            // folders and game files, by the examples the server's rules are held to (beta-send tests/paths.json); cleaned twice, the same
            var paths = JsonSerializer.Deserialize<string[][]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "paths.json")), new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip });
            foreach (var x in paths) { string p = BetaPaths.Hide(x[0]); check(p == x[1] && BetaPaths.Hide(p) == p, "beta data: path: " + x[0] + " -> " + p + (p == x[1] ? "" : "   (wanted " + x[1] + ")")); }
            check(paths.Length > 50, "beta data: " + paths.Length + " examples of paths");
            string planted = BetaClean.Install("  game: D:\\Rossi's games\\Super Smash Bros Ultimate [v0].xci\n12:00:00  copying \"E:\\Rossi\\Super Smash Bros Ultimate [v0].xci\" to dump\\x.nca\n  python tools\\nca.py --keys /mnt/Rossi/keys --out dump\\y", root, null);
            check(!planted.Contains("Rossi") && !planted.Contains("Super Smash") && planted.Contains("tools\\nca.py") && planted.EndsWith("--out dump\\y"), "beta data: an install's log names neither the game's folder nor its file: " + planted.Replace("\n", " | "));
            check(BetaClean.Text("could not open D:\\Rossi\\My game.nsp", root, null) == "could not open D:\\<path>.nsp", "beta data: nor does a short text");
            // (a line of paths and a long run of spaces took the server's first version 15 s)
            foreach (string l in new[] { string.Concat(Enumerable.Repeat("C:\\a ", 800)) + new string(' ', 4000), string.Concat(Enumerable.Repeat("C:\\a" + new string(' ', 75), 100)), "C:\\a" + new string(' ', 7990) + "x" })
            {
                var (quick, took) = Slow(() => BetaPaths.Hide(l), 20);
                check(quick, "beta data: a line of paths and spaces, " + l.Length + " characters: " + took);
            }
            bool slow = false; try { BetaPaths.Hide(string.Concat(Enumerable.Repeat("D:\\a b\n", 1000)), -1); } catch (TimeoutException) { slow = true; }
            check(slow, "beta data: a cleaning that takes too long says so (its text is not sent)");
            foreach (string u in new[] { "x", "a@", "1.", "a.a@a.", "C:/Users/", "[net] ", "C:\\a ", "/home/a ", "\\\\", "../", "a.nca" })
            {
                string log = string.Concat(Enumerable.Repeat(u, 560000 / u.Length));
                var (quick, took) = Slow(() => { if (BetaClean.Log(log, root, new[] { Me }) == BetaPaths.Dropped) throw new TimeoutException(); }, 40);
                check(quick, "beta data: a log of 560 KB in one line of \"" + u + "\": " + took);
            }

            File.WriteAllText(P("config", "online_name.txt"), "# your name\n" + Me + "\n");
            foreach (string f in Directory.GetFiles(Path.Combine(mine, "queue"))) File.Delete(f);
            s = new Server(); http = new HttpClient(s);
            Played(DateTime.UtcNow, log0 + string.Join("\n", PlantedLines(Other, Code)), crash: true);
            BetaReport.CollectGame(root, started, 5, null, new[] { "Luigi Verdi" }, Log, null);
            File.WriteAllText(P("install.log"), "an older install, OLDER-RUN\n");
            // the folder's size: the files' lengths, and what Windows stores of them ("Save disk space": compact /EXE)
            if (OperatingSystem.IsWindows())
            {
                string sized = Path.Combine(root, "sized"); Directory.CreateDirectory(sized);
                File.WriteAllBytes(Path.Combine(sized, "a.bin"), new byte[8 << 20]); File.WriteAllBytes(Path.Combine(sized, "b.bin"), new byte[1]);
                var before = BetaInstall.SizeGb(sized);
                using (var c = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("compact.exe", "/C /EXE:XPRESS16K a.bin") { WorkingDirectory = sized, CreateNoWindow = true, RedirectStandardOutput = true })) { c.StandardOutput.ReadToEnd(); c.WaitForExit(); }
                var after = BetaInstall.SizeGb(sized);
                check(before.OnDisk * 1024 is > 7.99 and < 8.02 && after.Lengths == before.Lengths && after.OnDisk * 1024 < 1, $"beta data: the folder's size, {after.Lengths * 1024:0.00} MB of files, {before.OnDisk * 1024:0.00} MB on the disk, {after.OnDisk * 1024:0.00} once compressed");
                Directory.Delete(sized, true);
            }
            // (off Windows the folder itself is asked about: on Bazzite "/" is a full read-only image, and every install said 0 GB free, "overlay")
            string place = Path.GetFullPath(Path.Combine(root, "games"));
            check(BetaInstall.DriveOf(place, windows: false) == place && BetaInstall.DriveOf(place, windows: true) == Path.GetPathRoot(place), "beta data: the free space is the game folder's own: " + BetaInstall.DriveOf(place, false));
            var bi = new BetaInstall(root, "install", "0.6.3");
            string setup = "online name: " + Me + "\n  game: D:\\my private folder\\Smash.nsp\n  keys: C:\\Users\\Luigi Verdi\\keys\ninstall_opensmash.ps1 -NoWizard -Game 'D:\\my private folder' -OnlineName 'Mario Rossi'\nmail mario.rossi@example.com 93.184.216.34\n" + Me + " again\nERROR: no room on D:";
            File.AppendAllText(P("install.log"), setup);
            foreach (var (l, want) in new[] { ("linked 736 objects into build\\ssbu.exe (881 MB) in 21s", "built"), ("v0.6.4-rc.1: the runtime is in place (build\\ssbu.exe; the old one is ssbu_old.exe)", "ready"),
                                              ("v0.6.4-rc.1's prebuilt runtime is in place: none compiled here (40s)", "ready"), ("the game library is the one linked from these objects, and v0.6.4-rc.1's prebuilt runtime is in place: x", "ready") })
            {
                var one = new BetaInstall(root, "update", "0.6.3"); one.Line(l);
                var got = one.Items(true, DateTime.UtcNow.AddSeconds(60), 80, 0, null, null, null, null, null)[0].Data;
                check((string)got["runtime"] == want && Convert.ToDouble(got["playable_s"]) == Convert.ToDouble(got["total_s"]), "beta data: \"" + l.Substring(0, 30) + "\": runtime " + want + "; an update is playable at its end");
            }
            {   // (the shaders' question: what it waits for the player is not the setup's time)
                var waits = new BetaInstall(root, "install", null); waits.Line("[10/10] Shaders"); waits.Line("SHADER_PRIORITY?");
                Thread.Sleep(2100); waits.Line("  shader priority: low");
                var got = waits.Items(true, DateTime.UtcNow.AddSeconds(60), 80, 0, null, null, null, null, null)[0].Data;
                var left = new BetaInstall(root, "install", null); left.Line("[10/10] Shaders"); left.Line("SHADER_PRIORITY?");
                var stopped = left.Items(false, DateTime.UtcNow.AddSeconds(2100), 80, 130, "stopped", null, null, null, null)[0].Data;
                double Wait(Dictionary<string, object> d) => (double)((Dictionary<string, object>[])d["steps"]).Single(x => (string)x["n"] == "Waited for the shader answer")["s"];
                check(Wait(got) is > 2 and < 3 && Wait(stopped) is > 2099 and < 2101, "beta data: the wait has an entry of its own, " + Wait(got) + " and " + Wait(stopped) + " s");
                check(Convert.ToDouble(got["total_s"]) == 60 && (double)((Dictionary<string, object>[])got["steps"])[0]["s"] is > 59.8 and < 60.5 && Convert.ToDouble(stopped["total_s"]) == 0,
                      "beta data: the shaders' question: 2 s and 35 minutes of waiting left out, got " + got["total_s"] + " and " + stopped["total_s"]);
                var t0 = new DateTime(2026, 12, 23, 20, 0, 0, DateTimeKind.Utc); var q = new ShaderQuestion(t0);
                check(q.Left(t0) == 60 && q.Left(t0.AddSeconds(0.4)) == 60 && q.Left(t0.AddSeconds(59.5)) == 1 && !q.Over(t0.AddSeconds(59.5)) && q.Over(t0.AddSeconds(60)) && q.Over(t0.AddHours(1)) && q.Left(t0.AddHours(-1)) == 60,
                      "shader question: a minute to answer, then it is over; a clock set back does not make it longer to read");
            }
            foreach (string l in new[] { "[1/10] Get the newest OpenSmash", "[9/10] Build the game", "[1/9] Check the tools", "  Done in 53 s: 560 MB in deps\\llvm and deps\\msvc (downloads: 576 MB).", "  glslang 16.6.0 from GitHub: 13.1 MB in 1s", "  the prebuilt runtime of v0.6.4 could not be put in place (HTTP 404 at C:\\Users\\Luigi Verdi\\x 93.184.216.34): the runtime is compiled here",
                         "  ssbu_glslang.dll: the prebuilt one of glslang-16", "main: 97 files, 56 MB of C; 1,000 functions, 2,000 instructions by our own compiler in 12 objects, 3", "The game is ready: it can be played from now on (OpenSmash.exe).", "[10/10] Shaders", "  shaders: 27,242 files, 1.30 GB, on disk 0.49 -> 0.49 GB (5 s)" }) bi.Line(l);
            BetaReport.Enqueue(bi.Items(false, DateTime.UtcNow.AddSeconds(100), 80, 1, "no room on D:\\my private folder", "Build the game for " + Me, new[] { P("install.log") }, new[] { "Mario Rossi" }, "output of Mario Rossi at 93.184.216.34"), null);
            check(await BetaReport.SendQueueAsync(root, Log, service, http), "beta data: a crash and a failed install sent");
            foreach (var i in s.Items)
            {
                string t = Unescaped(i.GetRawText());
                check(Left(t).Count == 0, "beta data: nothing planted left in the " + i.GetProperty("kind").GetString() + " " + (i.GetProperty("data").TryGetProperty("name", out var nm) ? nm.GetString() : "") + " " + string.Join(", ", Left(t)));
            }
            items = s.Items;
            check(!s.Bodies[0].Contains("OLDER-RUN") && s.Bodies[0].Contains("no room on D:"), "beta data: of install.log only what this install added");
            check(string.Join(" ", items.Select(i => i.GetProperty("kind").GetString())) == "session fight fight crash log log install log", "beta data: all kinds there");
            var ins = items[6].GetProperty("data");
            check(!ins.GetProperty("ok").GetBoolean() && ins.GetProperty("total_s").GetDouble() >= 99 && ins.GetProperty("steps").GetArrayLength() == 4 && ins.GetProperty("playable_s").GetDouble() < 5 && ins.GetProperty("download_mb").GetDouble() == 589.1 && ins.GetProperty("download_mbps").GetDouble() == 10.9
                  && ins.GetProperty("compiler").GetString() == "own" && ins.GetProperty("runtime").GetString() == "built" && ins.GetProperty("runtime_why").GetString().StartsWith("HTTP 404") && ins.GetProperty("shader_tool").GetString() == "ready" && ins.GetProperty("shader_files").GetDouble() == 27242
                  && ins.GetProperty("free_before_gb").GetDouble() > 0 && ins.GetProperty("free_least_gb").GetDouble() > 0 && ins.GetProperty("free_after_gb").GetDouble() == 80 && ins.GetProperty("from_version").GetString() == "0.6.3" && ins.GetProperty("error_code").GetString().Length == 8, "beta data: the install's numbers");
            string wrong = ins.GetProperty("error_line").GetString();
            check(wrong.StartsWith("no room on ") && !wrong.Contains("private") && !wrong.Contains("folder\\"), "beta data: the error's own line, without the player's folder: " + wrong);
            foreach (var (told, bare) in new[] { ("ERROR: " + Me + " has no prod.keys in C:\\Users\\Luigi Verdi\\my keys", false), ("The packages are still missing after pip install.", true), ("stopped", false) })
            {
                var got = new BetaInstall(root, "install", null).Items(false, DateTime.UtcNow, 80, 1, told, "s3 Python", null, new[] { Me }, null)[0].Data;
                string l = got.TryGetValue("error_line", out var v) ? (string)v : null;
                check(told == "stopped" ? l == null : bare ? l == told : l != null && !l.Contains(Me) && !l.Contains("Luigi") && !l.Contains("my keys"), "beta data: the error's line, cleaned as the logs: " + l);
            }
            foreach (var (told, ok) in new[] { ("stopped", false), ("no room", false), ("", true) })
            {   // (who asked for a stop: only a stopped one says it)
                var got = new BetaInstall(root, "update", null) { StoppedBy = "asked by the launcher itself" }.Items(ok, DateTime.UtcNow, 80, null, told, "rebuild", null, new[] { Me }, null)[0].Data;
                check((got.TryGetValue("error_line", out var v) && (string)v == "asked by the launcher itself") == (told == "stopped"), "beta data: who asked for the stop, for a stopped one only: " + (told == "" ? "ok" : told));
            }
            if (Environment.GetEnvironmentVariable("BETA_DUMP") is { Length: > 0 } dump) File.WriteAllLines(dump, s.Bodies);

            // ---- the queue: no network, limits, refusals
            void Put(int n, string commit = null) => BetaReport.Enqueue(Enumerable.Range(1, n).Select(i => new BetaReport.Item("fight", null, new Dictionary<string, object> { ["n"] = i })), commit);
            int Waiting() => Directory.GetFiles(Path.Combine(mine, "queue")).Length;
            s = new Server { Down = true }; http = new HttpClient(s); Put(3);
            check(!await BetaReport.SendQueueAsync(root, Log, service, http) && Waiting() == 3, "beta data: no network: kept");
            s.Down = false; s.Answer = _ => (500, "");
            check(!await BetaReport.SendQueueAsync(root, Log, service, http) && Waiting() == 3, "beta data: the server in trouble: kept");
            s.Answer = _ => (200, "ok,limit,full");
            check(!await BetaReport.SendQueueAsync(root, Log, service, http) && Waiting() == 1, "beta data: this day's limit: that item waits, one there is no room for goes");
            s.Answer = _ => (200, "have"); check(await BetaReport.SendQueueAsync(root, Log, service, http) && Waiting() == 0, "beta data: the next start sends it");
            s = new Server { Answer = b => (b.GetProperty("items").EnumerateArray().Any(i => i.GetProperty("data").GetProperty("n").GetInt32() == 2) ? 400 : 200, "ok") }; http = new HttpClient(s); Put(4);
            check(await BetaReport.SendQueueAsync(root, Log, service, http) && s.Bodies.Count == 5, "beta data: a request refused goes item by item, the bad one dropped, the others sent (" + s.Bodies.Count + " requests)");
            s = new Server(); http = new HttpClient(s); Put(50, new string('b', 40)); Put(2, new string('c', 40));
            check(await BetaReport.SendQueueAsync(root, Log, service, http) && s.Bodies.Count == 3 && s.Items.Count == 52, "beta data: 40 items a request, one commit each");
            // turned off after it was collected: what waits is dropped, never sent; the other kinds go
            s = new Server(); http = new HttpClient(s); Put(2); BetaReport.Enqueue(new[] { BetaReport.LogItem("play", null, "x", false, false), BetaReport.LogItem("install", null, "x", false, false, true) }, null);
            Off("telemetry.txt", true);
            check(await BetaReport.SendQueueAsync(root, Log, service, http) && s.Items.Count == 2 && s.Items.All(i => i.GetProperty("kind").GetString() == "log"), "beta data: a setting turned off meanwhile: what waits of it is dropped");
            Put(1); BetaReport.TurnOff(root);
            s = new Server(); http = new HttpClient(s); BetaReport.Enqueue(new[] { BetaReport.LogItem("play", null, "x", false, false), BetaReport.LogItem("install", null, "x", false, false, true) }, null);
            check(await BetaReport.SendQueueAsync(root, Log, service, http) && s.Bodies.Count == 0 && !BetaReport.Sessions(root) && !BetaReport.Logs(root) && !BetaReport.Installs(root), "beta data: TURN OFF: nothing more");
            foreach (string f in new[] { "telemetry.txt", "crash_reports.txt", "setup_reports.txt" }) Off(f, false);
            File.WriteAllText(Path.Combine(mine, "queue", "2026_x.gz"), "not gzip"); Put(1);
            check(await BetaReport.SendQueueAsync(root, Log, service, http) && Waiting() == 0, "beta data: a damaged file does not stop the others");
            Put(250); check(Waiting() == BetaReport.MaxFiles, "beta data: 200 files at most"); BetaReport.Trim(DateTime.UtcNow.AddDays(8)); check(Waiting() == 0, "beta data: a week at most");
        }
        finally
        {
            BetaReport.TestVersion = null; BetaReport.TestFolder = null;
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    // Is a cleaning slow in itself, or is the PC (a CI machine) busy? Its processor time against a fixed job's, run right before it in this
    // process: at most limit times as much, in the best of three goes. A go that a time limit of the cleaning ended does not count.
    static readonly string FixedText = string.Concat(Enumerable.Range(0, 6000).Select(i => $"12:{10 + i % 50}:07  [boot] step {i}: reading part-{i * 7919L % 1000}.bin, {i % 97} ms, x = 0x{i * 2654435761L % 4294967296L:x}, done and well\n"));
    static readonly Regex FixedJob = new Regex(@"(?<![A-Za-z])[a-z]+(?=[\s,:]|$)|0x[0-9a-f]{4,}|\b\d+\b(?! ms)", RegexOptions.CultureInvariant);
    static double Cpu(Action job)
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var before = me.TotalProcessorTime; job(); me.Refresh();
        return (me.TotalProcessorTime - before).TotalMilliseconds;
    }
    static (bool Ok, string Said) Slow(Action job, double limit)
    {
        double best = double.MaxValue, ms = 0, one = 0; int goes = 0;
        for (; goes < 3 && best > limit; goes++)
        {
            double fixedMs = Math.Max(1, Cpu(() => { for (int i = 0; i < 3; i++) FixedJob.Replace(FixedText, "-"); })), t;
            try { t = Cpu(job); } catch (TimeoutException) { continue; }   // (a search's own limit too: RegexMatchTimeoutException)
            if (t / fixedMs < best) { best = t / fixedMs; ms = t; one = fixedMs; }
        }
        string said = best == double.MaxValue ? "ended by its time limit, " + goes + " times" : $"{best:0.00} times the fixed job ({ms:0} ms against {one:0}), at most {limit}";
        if (goes > 1 && best <= limit) Console.WriteLine("note: needed " + goes + " goes: " + said);
        return (best <= limit, said);
    }

    // (the server's cleaning is held to the same examples: beta-send tests/addresses.json)
    const string Addresses = @"[[""sendto 93.184.216.34:5000 ok"",""sendto <address> ok""],[""from 93.184.216.34."",""from <address>.""],[""(93.184.216.34)"",""(<address>)""],[""LAN 192.168.1.20, port 5"",""LAN <address>, port 5""],
        [""driver 32.0.21025.1024"",""driver 32.0.21025.1024""],[""NVIDIA 617.42"",""NVIDIA 617.42""],[""version 10.0.26100.1"",""version 10.0.26100.1""],[""clang version 23.1.3.0"",""clang version 23.1.3.0""],[""driver: 31.0.15.111"",""driver: 31.0.15.111""],
        [""driver server 93.184.216.34"",""driver server <address>""],[""version 93.184.216.34:5000"",""version <address>""],[""as 10.13.0.2 and 127.0.0.1:39420"",""as 10.13.0.2 and 127.0.0.1:39420""],
        [""at 2606:2800:220:1:248:1893:25c8:1946"",""at <address>""],[""at [2606:2800:220:1:248:1893:25c8:1946]:5000"",""at [<address>]:5000""],[""at 2606:2800:220::1946: no answer"",""at <address>: no answer""],[""from:fe80::1%12 x"",""from:<address> x""],
        [""::ffff:93.184.216.34"",""<address>""],[""[::ffff:93.184.216.34]:5000"",""[<address>]:5000""],[""::1 and 12:34:56 and std::vector and lib::lua_bind"",""::1 and 12:34:56 and std::vector and lib::lua_bind""],[""23/12 08:50:11.123"",""23/12 08:50:11.123""],
        [""pad a4:c3:f0:12:34:56 on"",""pad <device> on""],[""2026-12-23 08-50-11"",""2026-12-23 08-50-11""]]";
}
