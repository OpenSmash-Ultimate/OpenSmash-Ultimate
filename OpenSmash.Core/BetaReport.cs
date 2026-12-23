// SPDX-License-Identifier: GPL-3.0-or-later
// A PRE-RELEASE (0.6.4-rc.1) sends its data by itself, so that nobody has to ask testers for logs: each install and update (times,
// download, disk space, what was ready-made), each session and each fight (frame times, rollback: counted by the game, runtime/
// debug_perf_session.c), and the logs, cleaned (BetaClean.cs). On by default, and only here: Active says whether this launcher is a
// pre-release, and a stable one never gets past it - it writes nothing, sends nothing of this and asks the game for nothing more.
//
// The player's settings decide, a setting already off stays off: telemetry.txt sessions and fights, crash_reports.txt play.log and
// crash reports, setup_reports.txt (SetupReport.Enabled) installs and their log. OPENSMASH_BETA_DATA=0: none of it. Nothing is sent
// before the launcher has told the player (Told: the message at a pre-release's first start).
//
// In a pre-release this takes the place of PerfReport (perf_session_add) and CrashReport's sending (the bucket "crashes"): testers
// use up no room of the players'. No account is needed and none is sent: a random id made on this PC (TesterId) ties its data together.
//
// Sending: every item is first a file in %LOCALAPPDATA%\OpenSmash\beta\queue, then sent (edge function beta-send, gzip) and removed when
// the server has it; what could not be sent goes at the next start. At most 7 days, 200 files, 10 MB: the oldest go first.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public static class BetaReport
    {
        public const string Variable = "OPENSMASH_BETA_DATA", FightsVariable = "SSBU_PERF_FIGHTS", FightsFile = "perf_fights.jsonl";
        public const int MaxFiles = 200, MaxDays = 7, MaxLog = 560 * 1024, MaxItems = 40;
        public const long MaxQueue = 10 << 20;
        const int MaxBody = 3_500_000;   // (bytes of a request before gzip; the server takes 4,000,000)

        // ------------------------------------------------------------------ is this a pre-release
        /// <summary>tests: another version than this program's</summary>
        public static SemVer TestVersion;
        /// <summary>tests: another folder than %LOCALAPPDATA%\OpenSmash\beta</summary>
        public static string TestFolder;
        public static SemVer Version => TestVersion ?? Updater.Current;
        /// <summary>the one place that says it: this launcher's version has a suffix (0.6.4-rc.1), and the switch is not off</summary>
        public static bool Active => Version.IsPreRelease && SetupReport.SwitchOn(Environment.GetEnvironmentVariable(Variable));

        public static bool Sessions(string root) => Active && PerfReport.Enabled(root);
        public static bool Logs(string root) => Active && !Off(root, SetupReport.CrashSettingFile);
        public static bool Installs(string root) => Active && SetupReport.Enabled(root);
        static bool Off(string root, string file)
        {
            try { string f = Path.Combine(root, "config", file); return File.Exists(f) && File.ReadAllText(f).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>what the game is started with in a pre-release: it counts each fight and writes reports\perf_fights.jsonl. Null: as ever.</summary>
        public static Dictionary<string, string> GameEnvironment(string root)
        {
            if (!Sessions(root)) return null;
            try { File.Delete(Path.Combine(root, "reports", FightsFile)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return new Dictionary<string, string> { [FightsVariable] = "1" };
        }

        // ------------------------------------------------------------------ this PC's folder
        static string Folder => TestFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSmash", "beta");
        static string Queue => Path.Combine(Folder, "queue");

        /// <summary>a random id made once on this PC: not an account, not made from anything of the player's or the PC's</summary>
        public static string TesterId()
        {
            string f = Path.Combine(Folder, "tester.txt");
            try { if (File.Exists(f) && Guid.TryParse(File.ReadAllText(f).Trim(), out var g)) return g.ToString("D"); } catch (IOException) { }
            string id = Guid.NewGuid().ToString("D");
            Directory.CreateDirectory(Folder);
            File.WriteAllText(f, id + "\n");
            return id;
        }
        /// <summary>the first part of it, short enough to be said in a message</summary>
        public static string TesterCode() => TesterId().Substring(0, 8);

        /// <summary>the player was told by this version what a pre-release sends</summary>
        public static bool Told
        {
            get { try { string f = Path.Combine(Folder, "told.txt"); return File.Exists(f) && File.ReadAllText(f).Trim() == Version.ToString(); } catch (IOException) { return false; } }
        }
        public static void SetTold() { Directory.CreateDirectory(Folder); File.WriteAllText(Path.Combine(Folder, "told.txt"), Version + "\n"); }
        /// <summary>what the player is told, once, at a pre-release's first start; null: nothing to tell</summary>
        public static string Notice(string turnOff = null) => !Active || Told ? null :
            "This is a test version. To help fix problems, it sends data to the developers by itself: how long installs take, how fast each session and fight ran, and the game's and the installer's logs. " +
            "Player names, e-mail and internet addresses, room codes and folder names are taken out first.\n\n" +
            (turnOff ?? "To turn it off: Settings > Send performance summaries, Send crash reports, Send setup error reports.") + "\n\nYour tester code: " + TesterCode();
        /// <summary>the three settings off, as their rows write them (a launcher without those rows)</summary>
        public static void TurnOff(string root)
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            foreach (string f in new[] { PerfReport.SettingFile, SetupReport.CrashSettingFile, SetupReport.SettingFile }) File.WriteAllText(Path.Combine(root, "config", f), "off\n");
        }

        // ------------------------------------------------------------------ the fields that are sent (the server's lists: beta-send schema.ts)
        static readonly string[] FrameNumbers = { "frames", "ft_p50", "ft_p95", "ft_p99", "ft_max", "late", "late_pct" };
        static readonly string[] SessionNumbers = FrameNumbers.Concat(new[]
        {
            "session_s", "stutters", "shader_compiles", "shader_hitch_ms", "fights", "rb_fights", "rb_rollbacks", "rb_frames_again", "rb_depth_max", "rb_tick_p50", "rb_tick_p99",
            "rb_over_pct", "rb_desyncs", "commit_peak_mb", "ram_avail_min_mb",
        }).ToArray();
        static readonly string[] FightNumbers = FrameNumbers.Concat(new[]
        {
            "n", "ft_max_at", "length_s", "load_s", "load_ft_max", "stutters", "shader_compiles", "shader_hitch_ms", "rb_rollbacks", "rb_frames_again", "rb_depth_max", "rb_tick_p50", "rb_tick_p99", "rb_over",
            "slipped", "waits", "delay", "rtt_p50", "rtt_p95", "desyncs", "desync_frame", "resyncs", "commit_mb", "ram_avail_mb", "stage_id",
        }).ToArray();

        static Dictionary<string, object> Pick(JsonElement j, string[] numbers, string[] flags, string[] words)
        {
            var o = new Dictionary<string, object>();
            foreach (string k in numbers) if (Number(j, k) is double d) o[k] = d;
            foreach (string k in flags) if (j.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) o[k] = v.GetBoolean();
            // (words of the game's own making: a stage's or a mode's key, a match's number - never free text)
            foreach (string k in words) if (j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && Regex.IsMatch(v.GetString(), "^[a-z0-9_]{1,40}$")) o[k] = v.GetString();
            if (j.TryGetProperty("hist", out var h) && h.ValueKind == JsonValueKind.Object) o["hist"] = Numbers(h, "^(<|>=)[0-9.]{1,6}$");
            return o;
        }
        static double? Number(JsonElement j, string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d) ? d : null;
        static Dictionary<string, double> Numbers(JsonElement j, string keys)
        {
            var o = new Dictionary<string, double>();
            foreach (var e in j.EnumerateObject().Take(16)) if (Regex.IsMatch(e.Name, keys) && Number(j, e.Name) is double d) o[e.Name] = d;
            return o;
        }

        /// <summary>the session's data from the game's summary, or null (no summary: the game wrote none)</summary>
        public static Dictionary<string, object> SessionData(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var j = doc.RootElement;
                if (j.ValueKind != JsonValueKind.Object || !(Number(j, "frames") > 0)) return null;
                var o = Pick(j, SessionNumbers, Array.Empty<string>(), Array.Empty<string>());
                o["crashed"] = !(j.TryGetProperty("clean_exit", out var c) && c.ValueKind == JsonValueKind.True);
                if (j.TryGetProperty("screens", out var s) && s.ValueKind == JsonValueKind.Object)
                {
                    var screens = new Dictionary<string, object>();
                    foreach (string n in new[] { "fight", "menu", "load" })
                        if (s.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.Object) screens[n] = Numbers(x, "^(frames|ft_p50|ft_p95|ft_p99|ft_max|late)$");
                    o["screens"] = screens;
                }
                return o;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>a fight's data from one line of reports\perf_fights.jsonl, or null</summary>
        public static Dictionary<string, object> FightData(string line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var j = doc.RootElement;
                if (j.ValueKind != JsonValueKind.Object || !(Number(j, "n") > 0)) return null;
                var o = Pick(j, FightNumbers, new[] { "online", "rollback" }, new[] { "mode", "stage", "end", "match" });
                if (j.TryGetProperty("fighters", out var f) && f.ValueKind == JsonValueKind.Array)
                    o["fighters"] = f.EnumerateArray().Take(8).Where(x => x.ValueKind == JsonValueKind.String && Regex.IsMatch(x.GetString(), "^[a-z0-9_]{1,24}$")).Select(x => x.GetString()).ToArray();
                return o;
            }
            catch (JsonException) { return null; }   // (a line cut by a crash)
        }

        /// <summary>the PC's kind, with what the game's log says of its screen and renderer</summary>
        public static Dictionary<string, object> Pc(string log)
        {
            var p = PerfReport.Pc();
            if (log == null) return p;
            PerfReport.SetDrawn(p, PerfReport.Drawn(new StringReader(log)));
            var r = Regex.Match(log, @"renderer:?\s*(?:is )?(vulkan|d3d11|direct3d 11|metal)", RegexOptions.IgnoreCase);
            if (r.Success) p["renderer"] = r.Groups[1].Value.ToLowerInvariant().Replace("direct3d 11", "d3d11");
            return p;
        }

        // ------------------------------------------------------------------ after a game
        /// <summary>after a game in a pre-release: its session, its fights, a crash and the cleaned log, into the queue; then the queue is
        /// sent, for wait at most (the rest at the next start). names: this player's own. Never throws.</summary>
        public static async Task AfterGameAsync(string root, DateTime startedUtc, int? exitCode, string commit, IEnumerable<string> names, Action<string> log, string logPath = null, TimeSpan? wait = null)
        {
            if (!Active) return;
            try { CollectGame(root, startedUtc, exitCode, commit, names, log, logPath); }
            catch (Exception e) { log("test data: not collected: " + e.Message); }
            var sending = SendQueueAsync(root, log);
            await Task.WhenAny(sending, Task.Delay(wait ?? TimeSpan.FromSeconds(8)));
        }

        internal static void CollectGame(string root, DateTime startedUtc, int? exitCode, string commit, IEnumerable<string> names, Action<string> log, string logPath)
        {
            bool windows = OperatingSystem.IsWindows(), mac = OperatingSystem.IsMacOS();
            string session = Guid.NewGuid().ToString("D"), summary = Path.Combine(root, "reports", PerfReport.FileName), fights = Path.Combine(root, "reports", FightsFile);
            string playLog = logPath ?? Path.Combine(root, "build", "play.log");
            string text = File.Exists(playLog) ? LogText(playLog) : null;
            var own = Names(root, names);
            var pc = Pc(text);
            PerfReport.SetDrawn(pc, PerfReport.DrawnIn(playLog));   // (the whole log: text is its start and its end)
            var items = new List<Item>();
            var pending = CrashReport.Pending(root, startedUtc, exitCode, windows, mac, Environment.GetEnvironmentVariable(ExitCodeReport.Variable));
            if (Sessions(root))
            {
                var data = File.Exists(summary) && File.GetLastWriteTimeUtc(summary) > startedUtc ? SessionData(File.ReadAllText(summary)) : null;
                if (data != null)
                {
                    if (exitCode != null) data["exit_code"] = exitCode.Value;
                    if (text != null && Regex.Match(text, @"the game's first present ([0-9.]+) s after the process started") is { Success: true } b) data["boot_s"] = double.Parse(b.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (text != null && Regex.Match(text, @"\[online\] mods: (\d{1,5}) applied") is { Success: true } m) data["mods"] = int.Parse(m.Groups[1].Value);
                    items.Add(new Item("session", session, With(data, pc)));
                }
                if (File.Exists(fights) && File.GetLastWriteTimeUtc(fights) > startedUtc)
                    items.AddRange(File.ReadLines(fights).Take(100).Select(FightData).Where(d => d != null).Select(d => new Item("fight", session, With(d, pc))));
            }
            foreach (string f in new[] { summary, fights }) try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (Logs(root))
            {
                if (pending is { } c)
                {
                    string report = c.File != null ? CrashReport.HeadAndTail(c.File, CrashReport.MaxReport, CrashReport.ReportHead) : ExitCodeReport.Text(c.ExitCode.Value, windows, mac, playLog);
                    report = BetaClean.Log(report, root, own);
                    var d = new Dictionary<string, object> { ["what"] = c.Kind, ["why"] = CrashReport.Title(report, c.Kind), ["fight"] = items.Count(i => i.Kind == "fight") };
                    if (exitCode != null) d["exit_code"] = exitCode.Value;
                    items.Add(new Item("crash", session, With(d, pc)));
                    items.Add(LogItem("crash", session, report, false, true));
                }
                if (text != null) items.Add(LogItem("play", session, BetaClean.Log(text, root, own), new FileInfo(playLog).Length > MaxLog, pending != null));
            }
            Enqueue(items, commit);
            if (items.Count > 0) log("test data: " + string.Join(", ", items.GroupBy(i => i.Kind).Select(g => g.Count() + " " + g.Key)) + " to send");
        }

        static Dictionary<string, object> With(Dictionary<string, object> a, Dictionary<string, object> pc)
        {
            foreach (var kv in pc) if (kv.Value != null && !a.ContainsKey(kv.Key)) a[kv.Key] = kv.Value;
            return a;
        }

        /// <summary>a log's text: whole up to MaxLog, else its first quarter and its end</summary>
        static string LogText(string path) => CrashReport.HeadAndTail(path, MaxLog, MaxLog / 4);
        internal static Item LogItem(string name, string session, string text, bool cut, bool crashed, bool? ok = null)
        {
            string t = SetupReport.Bound(text, MaxLog);
            var d = new Dictionary<string, object> { ["name"] = name, ["bytes"] = Encoding.UTF8.GetByteCount(t), ["cut"] = cut || t.Length != text.Length };
            if (ok != null) d["ok"] = ok.Value; else d["crashed"] = crashed;
            return new Item("log", session, d) { Text = t };
        }

        /// <summary>this player's own names, hidden wherever a log says them: the online name (its file, its setting) and the account's</summary>
        internal static List<string> Names(string root, IEnumerable<string> more)
        {
            var l = (more ?? Array.Empty<string>()).ToList();
            foreach (string f in new[] { Path.Combine(root, "config", "online_name.txt"), Path.Combine(root, "online_name.txt") })
                try { if (File.Exists(f)) l.AddRange(File.ReadAllLines(f).Select(x => x.Trim()).Where(x => x.Length > 0 && x[0] is not '#' and not ';').Take(1)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            // ("Player" and the like are what the game gives everybody: hidden, they would only blot out the log's own words)
            return l.Where(n => !string.IsNullOrWhiteSpace(n) && !n.Trim().Equals("player", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // ------------------------------------------------------------------ the queue
        public sealed class Item
        {
            public string Id = Guid.NewGuid().ToString("D"), Kind, Session, Text;
            public Dictionary<string, object> Data;
            public Item(string kind, string session, Dictionary<string, object> data) { Kind = kind; Session = session; Data = data; }
        }

        internal static void Enqueue(IEnumerable<Item> items, string commit)
        {
            if (!Active) return;
            Directory.CreateDirectory(Queue);
            int n = 0;
            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            foreach (var i in items)
            {
                string name = stamp + "_" + (n++).ToString("000", CultureInfo.InvariantCulture) + "_" + i.Id, tmp = Path.Combine(Queue, name + ".tmp");
                var o = new Dictionary<string, object>
                {
                    ["version"] = Version.ToString(), ["commit"] = commit,
                    ["item"] = new Dictionary<string, object> { ["id"] = i.Id, ["kind"] = i.Kind, ["session"] = i.Session, ["data"] = i.Data, ["text"] = i.Text },
                };
                using (var gz = new GZipStream(File.Create(tmp), CompressionLevel.Optimal)) JsonSerializer.Serialize(gz, o);
                File.Move(tmp, Path.Combine(Queue, name + ".gz"), true);
            }
            Trim(DateTime.UtcNow);
        }

        /// <summary>the queue within its limits: nothing older than MaxDays, then the newest MaxFiles and MaxQueue bytes</summary>
        internal static void Trim(DateTime utcNow)
        {
            if (!Directory.Exists(Queue)) return;
            long bytes = 0; int n = 0;
            foreach (var f in new DirectoryInfo(Queue).GetFiles().OrderByDescending(f => f.Name, StringComparer.Ordinal))
                if (++n > MaxFiles || (bytes += f.Length) > MaxQueue || utcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(MaxDays) || (f.Extension == ".tmp" && utcNow - f.LastWriteTimeUtc > TimeSpan.FromHours(1)))
                    try { f.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        static readonly SemaphoreSlim s_one = new SemaphoreSlim(1, 1);
        static readonly Lazy<HttpClient> s_http = new Lazy<HttpClient>(() => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });

        /// <summary>what waits in the queue sent: at the launcher's start, after a game, after an install. One at a time, also over two
        /// launchers. Never throws; what fails stays for the next time. True: the queue is empty.</summary>
        public static async Task<bool> SendQueueAsync(string root, Action<string> log, AccountService service = null, HttpClient http = null)
        {
            if (!Active || !Told || !Directory.Exists(Queue)) return false;
            await s_one.WaitAsync();
            FileStream one = null;
            try
            {
                one = new FileStream(Path.Combine(Folder, "sending.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                Trim(DateTime.UtcNow);
                service ??= AccountService.Load(root);
                if (!service.Configured) return false;
                var files = new DirectoryInfo(Queue).GetFiles("*.gz").OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
                int sent = 0, alone = 0;   // (alone: so many items go one by one, after a request the server refused whole)
                while (files.Count > 0)
                {
                    // (one request: items of one version and one commit, MaxItems and MaxBody at most)
                    var batch = new List<(FileInfo File, string Id)>();
                    var body = new StringBuilder();
                    string version = null, commit = null; int size = 0;
                    int most = alone > 0 ? 1 : MaxItems;
                    foreach (var f in files.ToList())
                    {
                        if (batch.Count >= most) break;
                        string v, c, id, item, kind, name;
                        try
                        {
                            using var gz = new GZipStream(f.OpenRead(), CompressionMode.Decompress);
                            using var doc = JsonDocument.Parse(gz);
                            v = doc.RootElement.GetProperty("version").GetString(); c = doc.RootElement.GetProperty("commit").GetString();
                            item = doc.RootElement.GetProperty("item").GetRawText(); id = doc.RootElement.GetProperty("item").GetProperty("id").GetString();
                            kind = doc.RootElement.GetProperty("item").GetProperty("kind").GetString();
                            name = kind == "log" ? doc.RootElement.GetProperty("item").GetProperty("data").GetProperty("name").GetString() : null;
                        }
                        catch (Exception e) when (e is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException) { files.Remove(f); Drop(f); continue; }
                        // (turned off since it was collected: never sent)
                        if (!(kind is "session" or "fight" ? Sessions(root) : kind == "install" || name == "install" ? Installs(root) : Logs(root))) { files.Remove(f); Drop(f); continue; }
                        int k = Encoding.UTF8.GetByteCount(item);
                        if (batch.Count > 0 && (v != version || c != commit || size + k > MaxBody)) break;
                        if (batch.Count > 0) body.Append(',');
                        version = v; commit = c; size += k; body.Append(item); batch.Add((f, id)); files.Remove(f);
                    }
                    if (batch.Count == 0) break;
                    string json = "{\"schema\":1,\"tester\":" + JsonSerializer.Serialize(TesterId()) + ",\"version\":" + JsonSerializer.Serialize(version) + ",\"commit\":" + JsonSerializer.Serialize(commit) + ",\"items\":[" + body + "]}";
                    using var rq = new HttpRequestMessage(HttpMethod.Post, service.Url + "/functions/v1/beta-send") { Content = new ByteArrayContent(Gzip(json)) };
                    rq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                    rq.Headers.Add("apikey", service.Key);
                    using var rs = await (http ?? s_http.Value).SendAsync(rq);
                    int status = (int)rs.StatusCode;
                    if (status is 400 or 413)
                    {   // (the server will never take this request: its items one by one, so that a bad one does not take the others with it)
                        if (batch.Count == 1) { Drop(batch[0].File); log("test data: an item refused (" + status + "), dropped"); }
                        else { files.InsertRange(0, batch.Select(b => b.File)); alone = batch.Count + 1; }
                        if (alone > 0) alone--;
                        continue;
                    }
                    if (alone > 0) alone--;
                    if (status != 200) { log("test data: not sent now (" + status + "), " + Left() + " files wait"); return false; }
                    using var answer = JsonDocument.Parse(await rs.Content.ReadAsStringAsync());
                    var said = answer.RootElement.GetProperty("items").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString(), x => x.GetProperty("status").GetString());
                    bool limit = false;
                    foreach (var b in batch)
                    {
                        string s = said.TryGetValue(b.Id, out string x) ? x : "limit";
                        if (s == "limit") limit = true;   // (this day's room is used up: another day)
                        else { Drop(b.File); if (s is "ok" or "have") sent++; }
                    }
                    if (limit) { log("test data: today's limit reached, " + Left() + " files wait"); return false; }
                }
                if (sent > 0) log("test data: " + sent + " sent");
                return Left() == 0;
            }
            catch (Exception e) { log("test data: not sent now: " + e.Message); return false; }
            finally { one?.Dispose(); s_one.Release(); }
        }

        static int Left() { try { return Directory.GetFiles(Queue, "*.gz").Length; } catch (IOException) { return -1; } }
        static void Drop(FileInfo f) { try { f.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        static byte[] Gzip(string s)
        {
            using var m = new MemoryStream();
            using (var z = new GZipStream(m, CompressionLevel.Optimal, true)) z.Write(Encoding.UTF8.GetBytes(s));
            return m.ToArray();
        }
    }
}
