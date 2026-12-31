// SPDX-License-Identifier: GPL-3.0-or-later
// After a game: a crash, freeze or rollback report it wrote (reports\crash_*.txt, freeze_*.txt, rollback_*.txt in the
// install's folder: runtime/host.c rt_report_path) is sent to the accounts service with the end of build\play.log
// (SSBU Arena's CrashReport: the private bucket "crashes" and public.crash_report_add, with p_product = 'opensmash').
// Only when signed in and with the setting on. Before sending, what identifies the player or the PC is removed (Clean).
// Minidumps (memory contents) are never sent.
// play.log: since 2026-11-27 at most 256 KB of it, its first 32 KB (the GPU, the settings) and its end, where the game
// stopped (it was its last 1 MB: ~750 KB a report on average, 80% of the bucket, which filled ~110 MB a day of the free
// plan's 1 GB). OPENSMASH_CRASH_LOG_KB=<KB> (64..1024, default 256); 0 or off = its last 1 MB, as before.
// v0.5.5: a game that crashed without writing a report (its exit code says so: ExitCodeReport.cs) gets one made from
// its exit code and the end of its log, sent the same way. OPENSMASH_EXIT_REPORT=0: not, as before.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public static class CrashReport
    {
        public const int MaxLog = 1024 * 1024, MaxReport = 256 * 1024;   // bytes sent at most of each file
        public const int ReportHead = 64 * 1024;   // of a longer report: its start sent (what happened, "Why:"), then its end
        public const string LogVariable = "OPENSMASH_CRASH_LOG_KB";
        public const int LogDefault = 256 * 1024, LogHead = 32 * 1024;   // play.log: bytes sent at most, and of a longer one its start

        /// <summary>the bytes of play.log sent (OPENSMASH_CRASH_LOG_KB): none or not a number 256 KB; 0 / off: 0, the old way
        /// (its last MaxLog bytes); else 64..1024 KB</summary>
        public static int ParseLogLimit(string value)
        {
            string v = (value ?? "").Trim();
            if (v == "0" || v.Equals("off", StringComparison.OrdinalIgnoreCase)) return 0;
            if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int kb) || kb <= 0) return LogDefault;
            return Math.Clamp(kb, 64, MaxLog / 1024) * 1024;
        }

        /// <summary>what of play.log is sent: with a limit, its start and end within it (HeadAndTail); with 0, its last MaxLog bytes.
        /// Before either: the record of its first online fights out of sync (DesyncPart), wherever in the log it is</summary>
        public static string LogPart(string path, int limit)
        {
            string desync = DesyncPart(path);
            int room = Encoding.UTF8.GetByteCount(desync);
            return desync + (limit > 0 ? HeadAndTail(path, limit - room, Math.Min(LogHead, limit / 4)) : Tail(path, MaxLog - room));
        }
        static readonly string[] Kinds = { "crash", "freeze", "rollback" }, KindsStopped = { "crash", "freeze", "rollback", Stopped };
        /// <summary>stopped_*.txt: the game ended itself and said why (runtime/host.c rt_fatal, exit code 3): the graphics device lost,
        /// a file it needs missing. Sent by a pre-release only (BetaReport.cs).</summary>
        public const string Stopped = "stopped";
        /// <summary>a stable version sends those too, under the players' crash report setting: off, the owner decides</summary>
        public const bool StoppedFromStable = false;

        /// <summary>the newest report written since the game started, or null; stopped: also one of a game that ended itself</summary>
        public static string NewReport(string root, DateTime startedUtc, bool stopped = false)
        {
            try
            {
                var dir = new DirectoryInfo(Path.Combine(root, "reports"));
                if (!dir.Exists) return null;
                return dir.GetFiles("*.txt").Where(f => (stopped ? KindsStopped : Kinds).Any(k => f.Name.StartsWith(k + "_", StringComparison.OrdinalIgnoreCase)) && f.LastWriteTimeUtc > startedUtc)
                          .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).FirstOrDefault();
            }
            catch { return null; }
        }

        // What the game calls its reports: rt_report_path (runtime/host.c, debug_watchdog.c) and rb_keep_dump (hle_rb_core.c). A crash
        // or a freeze on Windows has its minidump beside it, under the same name.
        static readonly Regex Written = new(@"^((?:crash|freeze|rollback|stopped)_[0-9]{8}_[0-9]{6})\.(?:txt|dmp)$", RegexOptions.CultureInvariant);
        public const int KeepNewest = 20, KeepDays = 30;
        static int sending;   // (reports on their way right now: Tidy waits for another start)

        /// <summary>the reports folder grew without end (a freeze's minidump alone can have hundreds of MB): a report goes, with its
        /// minidump, once it is older than KeepDays days AND not among the KeepNewest newest. Only files named as the game names them;
        /// nothing that is a link, or lies behind one. Not while a game runs or a report is sent. Never throws; what it did goes to log.
        /// How many reports went.</summary>
        public static int Tidy(string root, DateTime nowUtc, Action<string> log)
        {
            int gone = 0;
            try
            {
                var dir = new DirectoryInfo(Path.Combine(root, "reports"));
                if (!dir.Exists || dir.LinkTarget != null) return 0;
                var old = dir.GetFiles().Where(f => f.LinkTarget == null).Select(f => (File: f, Name: Written.Match(f.Name))).Where(f => f.Name.Success)
                             .GroupBy(f => f.Name.Groups[1].Value, f => f.File).Select(g => (Files: g.ToList(), At: g.Max(f => f.LastWriteTimeUtc)))
                             .OrderByDescending(r => r.At).Skip(KeepNewest).Where(r => r.At < nowUtc.AddDays(-KeepDays)).ToList();
                if (old.Count == 0 || CompleteSave.GameRunning(root)) return 0;
                foreach (var report in old)
                {
                    if (Volatile.Read(ref sending) > 0) break;
                    try { foreach (var f in report.Files) f.Delete(); gone++; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { log?.Invoke("old reports: " + report.Files[0].Name + " not deleted: " + e.Message); }
                }
                if (gone > 0) log?.Invoke("old reports: " + gone + " deleted (older than " + KeepDays + " days, and not among the newest " + KeepNewest + ")");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { log?.Invoke("old reports: not looked through: " + e.Message); }
            return gone;
        }

        /// <summary>what identifies the player or the PC removed from a text (paths, user and PC names, tickets, long
        /// signatures, internet addresses but the rooms' own 10.x, e-mail addresses)</summary>
        public static string Clean(string t, params string[] paths) => CleanOn(Environment.MachineName, t, paths);

        /// <summary>(for the tests: the PC's name given)</summary>
        public static string CleanOn(string pc, string t, params string[] paths)
        {
            var words = new List<KeyValuePair<string, string>>();
            void Add(string w, string to) { if (!string.IsNullOrEmpty(w) && w.Length >= 3) words.Add(new KeyValuePair<string, string>(w, to)); }
            foreach (var p in paths) Add(p?.TrimEnd('\\', '/'), "<install>");
            Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<home>");
            Add(Environment.UserName, "<user>"); if (pc != null && !pc.All(char.IsAsciiDigit)) Add(pc, "<pc>");   // (a Mac named by its address, "192": it made "<pc>0x1080" of 1920x1080, and digits alone name nobody)
            foreach (var w in words.OrderByDescending(w => w.Key.Length))
            {
                t = Regex.Replace(t, Regex.Escape(w.Key), w.Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (w.Key.Contains('\\')) t = Regex.Replace(t, Regex.Escape(w.Key.Replace('\\', '/')), w.Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            t = Regex.Replace(t, @"[0-9a-fA-F-]{36}\|[^|\s]{1,64}\|\d+(\|\d+)?\.[0-9a-fA-F]{64}", "<pass>");
            t = Regex.Replace(t, @"\b[0-9a-fA-F]{64}\b", "<signature>");
            t = Regex.Replace(t, @"\b(?!10\.)(?!0\.0\.0\.0\b)(?!127\.0\.0\.1\b)\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", "<address>");
            t = Regex.Replace(t, @"\b[0-9a-fA-F:]*:[0-9a-fA-F:]*:[0-9a-fA-F:]+\b(?=[^0-9a-fA-F]|$)", m => m.Value.Count(c => c == ':') >= 3 ? "<address>" : m.Value);
            return Regex.Replace(t, @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", "<email>");
        }

        public const int MaxDesync = 8 * 1024;   // bytes of a log's desync record sent at most (a fight's is about 1.5 KB; the game writes four)
        const string DesyncMark = "[desync] ";

        /// <summary>the record the game keeps of its first online fights out of sync: the lines "[desync] ..." of a log (runtime/hle_rb_core.c
        /// desync_first), the first ones, whole lines, MaxDesync bytes at most, between two lines that say what they are; "" when it has
        /// none. The whole log is looked through: on a player's PC a desync is mostly in the part that is not sent.</summary>
        public static string DesyncPart(string path)
        {
            var part = new StringBuilder();
            int size = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            using (var rd = new StreamReader(fs, Encoding.UTF8))
                for (string l; (l = rd.ReadLine()) != null;)
                {
                    int at = l.IndexOf(DesyncMark, 0, Math.Min(l.Length, 32), StringComparison.Ordinal);
                    if (at != 0 && at != 13) continue;   // (the line's start, or after its time "hh:mm:ss.mmm ")
                    size += Encoding.UTF8.GetByteCount(l) + 1;
                    if (size > MaxDesync) break;
                    part.Append(l).Append('\n');
                }
            return part.Length == 0 ? "" : "=== the first fights out of sync (from the whole log) ===\n" + part + "=== the log ===\n";
        }

        public static string Tail(string path, int max)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > max) fs.Seek(-max, SeekOrigin.End);
            var b = new byte[Math.Min(fs.Length, max)];
            int n = fs.Read(b, 0, b.Length);
            return Encoding.UTF8.GetString(b, 0, n);
        }

        /// <summary>the file whole when it has max bytes at most; else its first lines (about head bytes: where a report says
        /// what happened, a rollback report's "Why:"), a line "... N bytes omitted ...", and its last lines, max bytes in all.
        /// (Before, a long report's last max bytes only were sent: a rollback report's kept [rb] lines pushed out its "Why:".)
        /// keep: lines of the part left out that are sent all the same, the newest first to stay, a quarter of max at most.</summary>
        public static string HeadAndTail(string path, int max, int head, Regex keep = null)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = fs.Length;
            if (length <= max) return Encoding.UTF8.GetString(Read(fs, 0, (int)length));
            const int markRoom = 64;   // (the line between them, whatever N's digits)
            head = Math.Max(0, Math.Min(head, max - markRoom));
            byte[] a = Read(fs, 0, head);
            int nl = Array.LastIndexOf(a, (byte)'\n');
            int aLen = nl >= 0 ? nl + 1 : a.Length;   // (whole lines, unless the first is longer than head)
            int room = max - aLen - markRoom;
            byte[] kept = keep == null ? Array.Empty<byte>() : Kept(fs, aLen, length, ref room, max / 4, markRoom, keep);
            byte[] b = Read(fs, length - room, room);
            nl = Array.IndexOf(b, (byte)'\n');
            int bStart = nl >= 0 && nl + 1 < b.Length ? nl + 1 : 0;   // (whole lines too)
            long omitted = length - aLen - kept.Length - (b.Length - bStart);
            return Encoding.UTF8.GetString(a, 0, aLen) + "\n... " + omitted.ToString(CultureInfo.InvariantCulture) + " bytes omitted ...\n\n" +
                   (kept.Length > 0 ? Encoding.UTF8.GetString(kept) + "\n... of the part left out, the lines above were kept ...\n\n" : "") +
                   Encoding.UTF8.GetString(b, bStart, b.Length - bStart);
        }

        /// <summary>what a cut play log keeps of its middle: each rollback fight's start, its pace every ten seconds, its long waits, the generators compared, its
        /// slow catch-ups and its end (runtime/hle_rb_core.c). A test log of 23/12 had two of its three fights in the part left out.</summary>
        public static readonly Regex FightLines = new Regex(@"^(\d\d:\d\d:\d\d\.\d{3} )?\[rb\] (fight start: fight|net pace,|long waits?\b|slow catch-up|loop mode done|time sync:|net info\b|  (global|script) generator|report: |net mode \(player|net mode: (\d+ players,|the link then|player \d+ is gone|DESYNC|logic frame \d+))",
            RegexOptions.CultureInvariant);

        // the lines from `from` to the end part that keep names, most bytes with their mark, the newest ones when there are more. The end part
        // (the file's last room bytes) gives them their place, so a line it no longer holds is looked at too: by its place in the file.
        static byte[] Kept(FileStream fs, long from, long length, ref int room, int most, int mark, Regex keep)
        {
            const long look = 64L * 1024 * 1024;   // (looked through at most: the newest part)
            long to = length - room + most;
            var found = new List<(long At, byte[] Line)>();
            var line = new MemoryStream();
            var buf = new byte[1 << 16];
            long at = Math.Max(from, to - look), start = at;
            fs.Seek(at, SeekOrigin.Begin);
            for (int n; at < to && (n = fs.Read(buf, 0, (int)Math.Min(buf.Length, to - at))) > 0; at += n)
                for (int i = 0, from1 = 0; i < n; i++)
                {
                    if (buf[i] != '\n') { if (i == n - 1) line.Write(buf, from1, n - from1); continue; }
                    line.Write(buf, from1, i + 1 - from1);
                    if (line.Length <= 2000 && keep.IsMatch(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length))) found.Add((start, line.ToArray()));
                    line.SetLength(0);
                    from1 = i + 1;
                    start = at + from1;
                }
            for (int before, size = 0; ;)
            {
                int left = room - (size > 0 ? size + mark : 0);
                var part = found.Where(f => f.At <= length - left).ToList();
                int first = part.Count, now = 0;
                while (first > 0 && now + part[first - 1].Line.Length <= most - mark) now += part[--first].Line.Length;
                before = size;
                size = Math.Max(size, now);   // (only ever more: it ends)
                if (size != before) continue;
                room = left;
                return part.Skip(first).SelectMany(f => f.Line).ToArray();
            }
        }

        static byte[] Read(FileStream fs, long at, int count)
        {
            var b = new byte[count];
            fs.Seek(at, SeekOrigin.Begin);
            int n = 0, r;
            while (n < count && (r = fs.Read(b, n, count - n)) > 0) n += r;
            if (n < count) Array.Resize(ref b, n);
            return b;
        }

        /// <summary>the report's title: its "Why:" when one is among its first lines (rollback reports), else its first line</summary>
        public static string Title(string report, string kind)
        {
            var lines = report.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(10).ToList();
            string why = lines.FirstOrDefault(l => l.StartsWith("Why:", StringComparison.Ordinal));
            string first = why != null && why.Length > 4 ? why.Substring(4).Trim() : lines.FirstOrDefault() ?? kind;
            if (kind == Stopped) first = Regex.Replace(first, @"^\*\*\* stopped during [^:]{1,60}: ", "");   // (the reason alone)
            return first.Length > 300 ? first.Substring(0, 300) : first;
        }

        /// <summary>what is sent after a game: the newest report it wrote (kind from its name, its file); else, with
        /// exitCode an abnormal one (ExitCodeReport.Abnormal) and OPENSMASH_EXIT_REPORT on, a crash report made from
        /// the exit code (file null); else null. windows/mac: what kind of exit code it is.</summary>
        public static (string Kind, string File, int? ExitCode)? Pending(string root, DateTime startedUtc, int? exitCode, bool windows, bool mac, string exitVariable, bool stopped = false)
        {
            string file = NewReport(root, startedUtc, stopped);
            if (file != null) return (Path.GetFileName(file).Split('_')[0].ToLowerInvariant(), file, null);
            if (exitCode is int code && ExitCodeReport.On(exitVariable) && ExitCodeReport.Abnormal(code, windows, mac)) return ("crash", null, code);
            return null;
        }

        /// <summary>after a game: true when a report was found and sent. Every outcome goes to log. exitCode: the game's,
        /// when known (a report is made from it when the game crashed without writing one: ExitCodeReport); logPath: its
        /// log (default build\play.log).</summary>
        public static async Task<bool> SendIfAnyAsync(Account account, string root, DateTime startedUtc, bool enabled, string commit, Action<string> log,
                                                      int? exitCode = null, string logPath = null, int? pid = null)
        {
            bool windows = OperatingSystem.IsWindows(), mac = OperatingSystem.IsMacOS();
            var pending = Pending(root, startedUtc, exitCode, windows, mac, Environment.GetEnvironmentVariable(ExitCodeReport.Variable), StoppedFromStable);
            if (pending == null) return false;
            Interlocked.Increment(ref sending);
            try { return await SendAsync(pending.Value, account, root, startedUtc, pid, enabled, commit, log, logPath, windows, mac); }
            finally { Interlocked.Decrement(ref sending); }
        }

        static async Task<bool> SendAsync((string Kind, string File, int? ExitCode) pending, Account account, string root, DateTime startedUtc, int? pid, bool enabled, string commit, Action<string> log,
                                          string logPath, bool windows, bool mac)
        {
            string file = pending.File;
            string playLog = logPath ?? Path.Combine(root, "build", "play.log");
            if (file == null) log("crash report: the game ended with " + ExitCodeReport.Describe(pending.ExitCode.Value, windows, mac) + " and wrote none");
            if (!enabled) { log("crash report: off in the settings"); return false; }
            if (account == null || !account.SignedIn) { log("crash report: not signed in, not sent"); return false; }
            try
            {
                string kind = pending.Kind;
                var fault = file == null ? await Task.Run(() => FaultEvent.Find(pid, startedUtc, ExitCodeReport.EventWait)) : null;
                if (fault != null) log("crash report: " + fault);
                string report = Clean(file != null ? HeadAndTail(file, MaxReport, ReportHead)
                                                   : ExitCodeReport.Text(pending.ExitCode.Value, windows, mac, playLog, fault), root);
                report = report.TrimEnd() + "\nstorage: " + await Task.Run(() => DiskSpace.Facts(root)) + "\n";   // (on or off, a file type, yes or no: no paths)
                string logText = File.Exists(playLog) ? Clean(LogPart(playLog, ParseLogLimit(Environment.GetEnvironmentVariable(LogVariable))), root) : null;
                string first = Title(report, kind);
                var gpu = logText == null ? null : Regex.Match(logText, @"(?:Vulkan|D3D11|device)[^\r\n]{0,20}:\s*([^\r\n(]{4,80})");
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string folder = "r/" + account.Me.Id + "/" + stamp + "-os";   // (the bucket's policy: r/<own id>/...; the product is a column)
                string reportPath = folder + "-" + kind + ".txt", logName = logText == null ? null : folder + "-play.log";
                if (Environment.GetEnvironmentVariable("OPENSMASH_CRASH_TEST") == "1")
                {   // (test: what would be sent, beside the log; nothing goes out)
                    File.WriteAllText(Path.Combine(root, "build", "crash_test_report.txt"), report);
                    if (logText != null) File.WriteAllText(Path.Combine(root, "build", "crash_test_log.txt"), logText);
                    log("crash report (test): written, not sent");
                    return false;
                }
                await PutAsync(account, reportPath, report);
                if (logName != null) await PutAsync(account, logName, logText);
                var args = new Dictionary<string, object>
                {
                    ["p_product"] = "opensmash", ["p_version"] = Updater.Current.ToString(), ["p_commit"] = commit,
                    ["p_exception"] = kind + ": " + first, ["p_stack"] = null,
                    ["p_gpu"] = gpu != null && gpu.Success ? gpu.Groups[1].Value.Trim() : null,
                    ["p_windows"] = Environment.OSVersion.VersionString, ["p_log_path"] = logName, ["p_crash_path"] = reportPath,
                };
                await account.RestAsync("POST", "/rest/v1/rpc/crash_report_add", JsonSerializer.Serialize(args));
                log("crash report sent: " + first);
                return true;
            }
            catch (Exception ex) { log("crash report not sent: " + ex.Message); return false; }
        }

        static async Task PutAsync(Account account, string name, string text)
        {
            using var rq = new HttpRequestMessage(HttpMethod.Post, account.Service.Url + "/storage/v1/object/crashes/" + name)
            { Content = new StringContent(text, Encoding.UTF8, "text/plain") };
            rq.Headers.Add("apikey", account.Service.Key);
            rq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await account.AccessTokenAsync());
            using var rs = await Releases.Http.SendAsync(rq);
            if (!rs.IsSuccessStatusCode) throw new AccountException("the report upload was refused (" + (int)rs.StatusCode + ")", (int)rs.StatusCode);
        }
    }
}
