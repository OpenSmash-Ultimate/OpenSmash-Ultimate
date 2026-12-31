// SPDX-License-Identifier: GPL-3.0-or-later
// A pre-release's install or update, measured (BetaReport.cs): the launcher gives it every line the setup says, and at the end how it went.
// The steps' times come from the setup's own step lines ("[7/10] Your game files"), the rest from lines it writes anyway, so the setup's
// scripts are the same as in a stable version. The free space is looked at every 2 seconds (its lowest is what a tester's disk needs).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public sealed class BetaInstall : IDisposable
    {
        readonly string _root, _flow, _from;
        readonly DateTime _t0 = DateTime.UtcNow;
        readonly Dictionary<string, object> _d = new Dictionary<string, object>();
        readonly List<(string Name, double At)> _steps = new List<(string, double)>();
        readonly object _lock = new object();
        readonly Timer _timer;
        double _least = double.MaxValue, _downloaded, _downloadS, _waited, _askedAt = -1;   // (seconds the shaders' question waited for the player: not the setup's time)
        bool _done;
        readonly TaskCompletionSource _kept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>done once FinishAsync has written its numbers into the queue: from then on they are sent, at the next start if not now</summary>
        public Task Kept => _kept.Task;

        /// <summary>null unless this is a pre-release and the player's setting is on. flow: install, update, build</summary>
        public static BetaInstall Start(string root, string flow, string from) => root != null && BetaReport.Installs(root) ? new BetaInstall(root, flow, from) : null;

        internal BetaInstall(string root, string flow, string from)
        {
            _root = root; _flow = flow; _from = from;
            double free = Free();
            if (free >= 0) _d["free_before_gb"] = Math.Round(free, 2);
            try
            {
                var drive = new DriveInfo(DriveOf(root, OperatingSystem.IsWindows()));
                _d["file_system"] = drive.DriveFormat; _d["drive"] = drive.DriveType.ToString().ToLowerInvariant();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            foreach (string d in new[] { root, Path.Combine(root, "build", "logs") })   // (logs that grow over the installs: only what this one adds is sent)
                try { if (Directory.Exists(d)) foreach (var f in new DirectoryInfo(d).GetFiles("*.log")) _was[f.FullName] = f.Length; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            _timer = new Timer(_ => Free(), null, 2000, 2000);
        }

        /// <summary>of one that was stopped: who asked for it, in our own words (sent as error_line, which the server knows)</summary>
        public string StoppedBy { get; set; }

        readonly Dictionary<string, long> _was = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        const int LogMost = 256 * 1024, LogHead = 64 * 1024;

        /// <summary>what this install added to a log: whole up to LogMost, else its first LogHead and its end</summary>
        string Added(string path)
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long from = _was.TryGetValue(Path.GetFullPath(path), out long w) && w <= f.Length ? w : 0, n = f.Length - from;
            string Read(long at, int count)
            {
                var b = new byte[count]; int got = 0, k;
                f.Position = at;
                while (got < count && (k = f.Read(b, got, count - got)) > 0) got += k;
                return Encoding.UTF8.GetString(b, 0, got);
            }
            return n <= LogMost ? Read(from, (int)n) : Read(from, LogHead) + "\n... (" + (n - LogMost) + " bytes left out)\n" + Read(f.Length - (LogMost - LogHead), LogMost - LogHead);
        }

        /// <summary>what DriveInfo is asked about: the drive on Windows, elsewhere the folder itself ("/" can be another file system than the
        /// game's, on Bazzite a full read-only image)</summary>
        internal static string DriveOf(string root, bool windows) => windows ? Path.GetPathRoot(Path.GetFullPath(root)) : Path.GetFullPath(root);

        double Free()
        {
            try
            {
                double gb = new DriveInfo(DriveOf(_root, OperatingSystem.IsWindows())).AvailableFreeSpace / 1073741824.0;
                lock (_lock) if (gb < _least) _least = gb;
                return gb;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return -1; }
        }

        static readonly Regex Step = new Regex(@"^\[(\d{1,2}/\d{1,2})\] (.{1,70})"), Ready = new Regex(@"^\s*(\S+)'s prebuilt runtime is in place|, and (\S+)'s prebuilt runtime is in place|^\s*\S+: the runtime is in place \("), Linked = new Regex(@"^linked [\d,]+ objects into \S*ssbu\.exe\b"),
            NotReady = new Regex(@"the prebuilt runtime of \S+ could not be put in place(?: \((.*)\))?"), Tool = new Regex(@"ssbu_glslang\S*: the prebuilt one of"), NoTool = new Regex(@"\(no prebuilt ssbu_glslang\S*: (.*); building it here\)"),
            Own = new Regex(@"by our own compiler in ([\d,]+) objects"), Clang = new Regex(@"this folder's program was compiled by clang alone"), OwnWhy = new Regex(@"^\s*\(the reason: (.*)\)\s*$"),
            Done = new Regex(@"Done in ([\d.]+) s: .*\(downloads: ([\d,.]+) MB\)"), Got = new Regex(@"([\d.,]+) MB in ([\d.]+) ?s\b"), Shaders = new Regex(@"^\s*shaders: ([\d,]+) files");

        static double Num(string s) => double.TryParse(s.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;

        /// <summary>the setup's own seconds until then, without what it waited for the player</summary>
        double At(DateTime t) => (t - _t0).TotalSeconds - _waited;

        /// <summary>a line the setup said (any thread)</summary>
        public void Line(string line)
        {
            if (string.IsNullOrEmpty(line) || line.Length > 2000) return;
            lock (_lock)
            {
                if (_done) return;
                double at = At(DateTime.UtcNow);
                if (line.Trim() == ShaderQuestion.Asked) { if (_askedAt < 0) _askedAt = at; return; }
                if (_askedAt >= 0) { _waited += at - _askedAt; at = _askedAt; _askedAt = -1; }   // (the setup's next line: it has its answer)
                Match m;
                if (line[0] == '[') { if ((m = Step.Match(line)).Success && _steps.Count < 39) _steps.Add((m.Groups[2].Value.Trim(), at)); return; }
                if (line.StartsWith("The game is ready: it can be played", StringComparison.Ordinal)) _d.TryAdd("playable_s", Math.Round(at));
                else if ((m = NotReady.Match(line)).Success) { _d["runtime"] = "built"; if (m.Groups[1].Success) _d["runtime_why"] = m.Groups[1].Value; }
                else if (Ready.IsMatch(line)) _d["runtime"] = "ready";
                else if (Linked.IsMatch(line)) _d["runtime"] = "built";
                else if (Tool.IsMatch(line)) _d["shader_tool"] = "ready";
                else if ((m = NoTool.Match(line)).Success) { _d["shader_tool"] = "built"; _d["shader_tool_why"] = m.Groups[1].Value; }
                else if (Own.IsMatch(line)) _d["compiler"] = "own";
                else if (Clang.IsMatch(line)) { _d["compiler"] = "clang"; _d["compiler_why"] = "compiled by clang before"; }
                else if ((m = OwnWhy.Match(line)).Success) { _d.TryAdd("compiler", "clang"); _d["compiler_why"] = m.Groups[1].Value; }
                else if ((m = Done.Match(line)).Success) { _downloaded += Num(m.Groups[2].Value); _downloadS += Num(m.Groups[1].Value); }
                else if ((m = Got.Match(line)).Success) { _downloaded += Num(m.Groups[1].Value); _downloadS += Num(m.Groups[2].Value); }
                else if ((m = Shaders.Match(line)).Success) _d["shader_files"] = Num(m.Groups[1].Value);
                else if (line.Contains("storing files compressed by Windows", StringComparison.Ordinal)) _d["save_disk"] = true;
                else if (line.Contains(".nsz (a patch", StringComparison.OrdinalIgnoreCase)) _d["nsz"] = true;
            }
        }

        /// <summary>the setup ended: its numbers and its cleaned logs into the queue, then sent. The folder's size is counted first, in the
        /// background. Never throws.</summary>
        public Task FinishAsync(bool ok, int? exitCode, string error, string failedStep, IEnumerable<string> logs, string commit, IEnumerable<string> names, Action<string> log, string output = null)
        {
            lock (_lock) { if (_done) return Task.CompletedTask; _done = true; }
            _timer.Dispose();
            var ended = DateTime.UtcNow;
            return Task.Run(async () =>
            {
                try
                {
                    double after = Free();
                    BetaReport.Enqueue(Items(ok, ended, after, exitCode, error, failedStep, logs, names, output), commit);
                    log("test data: 1 " + _flow + " to send");
                }
                catch (Exception e) { log("test data: the " + _flow + " not collected: " + e.Message); }
                finally { _kept.TrySetResult(); }
                await BetaReport.SendQueueAsync(_root, log);
            });
        }

        internal List<BetaReport.Item> Items(bool ok, DateTime ended, double after, int? exitCode, string error, string failedStep, IEnumerable<string> logs, IEnumerable<string> names, string output)
        {
            var own = BetaReport.Names(_root, names);
            double total = _askedAt >= 0 ? _askedAt : At(ended), waited = _askedAt >= 0 ? _waited + At(ended) - _askedAt : _waited;
            var steps = _steps.Select((s, i) => new Dictionary<string, object> { ["n"] = BetaClean.Text(s.Name, _root, own), ["s"] = Math.Round((i + 1 < _steps.Count ? _steps[i + 1].At : total) - s.At, 1) }).ToList();
            if (waited >= 0.05) steps.Add(new Dictionary<string, object> { ["n"] = "Waited for the shader answer", ["s"] = Math.Round(waited, 1) });   // (beside the total, not in it)
            if (ok) _d.TryAdd("playable_s", Math.Round(total));   // (an update says no "ready to play" of its own)
            _d["flow"] = _flow; _d["ok"] = ok; _d["total_s"] = Math.Round(total); _d["steps"] = steps.ToArray();
            if (!string.IsNullOrEmpty(_from)) _d["from_version"] = _from;
            if (exitCode != null) _d["exit_code"] = exitCode.Value;
            if (!string.IsNullOrEmpty(failedStep)) _d["failed_step"] = BetaClean.Text(failedStep, _root, own);
            if (!ok && !string.IsNullOrEmpty(error)) _d["error_code"] = error == "stopped" ? "stopped" : SetupReport.Code(SetupReport.KindFor(_flow == "update" ? "update" : "install", failedStep, error), error, _root);
            if (!ok && !string.IsNullOrEmpty(error) && error != "stopped")
            {   // (the line itself, cleaned as the logs are: a log that does not arrive left only a code nobody could read)
                string line = BetaClean.Install(SetupReport.FirstLine(error), _root, own);
                _d["error_line"] = line.Length > 200 ? line.Substring(0, 200) : line;
            }
            if (!ok && error == "stopped" && !string.IsNullOrEmpty(StoppedBy)) _d["error_line"] = StoppedBy;
            if (_downloaded > 0) { _d["download_mb"] = Math.Round(_downloaded, 1); if (_downloadS > 0) _d["download_mbps"] = Math.Round(_downloaded / _downloadS, 1); }   // (MB a second)
            if (_least < double.MaxValue) _d["free_least_gb"] = Math.Round(_least, 2);
            if (after >= 0) _d["free_after_gb"] = Math.Round(after, 2);
            var (size, disk) = !ok && error == "stopped" ? (0, 0) : SizeGb(_root);   // (tens of thousands of files, and the launcher may be closing)
            if (size > 0) _d["size_gb"] = Math.Round(size, 2);
            if (disk > 0) _d["disk_gb"] = Math.Round(disk, 2);
            foreach (string k in new[] { "runtime_why", "shader_tool_why", "compiler_why" }) if (_d.TryGetValue(k, out var why)) _d[k] = BetaClean.Text((string)why, _root, own);
            foreach (var kv in PerfReport.Pc()) if (kv.Value != null) _d.TryAdd(kv.Key, kv.Value);
            string session = Guid.NewGuid().ToString("D");
            var items = new List<BetaReport.Item> { new BetaReport.Item("install", session, _d) };
            var text = new StringBuilder();
            foreach (string f in (logs ?? Array.Empty<string>()).Where(f => File.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase))
                try { text.Append("===== ").Append(Path.GetFileName(f)).Append('\n').Append(Added(f)).Append('\n'); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (!string.IsNullOrEmpty(output)) text.Append("===== output\n").Append(SetupReport.Bound(output, 128 * 1024)).Append('\n');
            if (text.Length > 0) items.Add(BetaReport.LogItem("install", session, BetaClean.Install(text.ToString(), _root, own), false, false, ok));
            return items;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetCompressedFileSizeW(string name, out uint high);

        /// <summary>the folder's files, without what links to elsewhere: their lengths, and what they take on the disk (Windows; 0 elsewhere).
        /// "Save disk space" has Windows store many of them compressed (tools/compact.py), which their attributes do not say.</summary>
        internal static (double Lengths, double OnDisk) SizeGb(string root)
        {
            const long Cluster = 4096;
            long n = 0, d = 0;
            try
            {
                var o = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", o))
                {
                    long length = f.Length, stored = length;
                    n += length;
                    if (!OperatingSystem.IsWindows()) continue;
                    if (length > Cluster) { uint lo = GetCompressedFileSizeW(f.FullName, out uint hi); if (lo != 0xFFFFFFFF) stored = ((long)hi << 32) + lo; }
                    d += (stored + Cluster - 1) / Cluster * Cluster;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return (n / 1073741824.0, d / 1073741824.0);
        }

        public void Dispose() { lock (_lock) _done = true; _timer.Dispose(); }
    }
}
