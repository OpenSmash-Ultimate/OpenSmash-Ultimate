// SPDX-License-Identifier: GPL-3.0-or-later
// After a game: the session's performance summary the game wrote (reports\perf_session.json: runtime/debug_perf_session.c)
// is sent to the accounts service (public.perf_session_add, p_product = 'opensmash'), so that the project can see how
// the game runs on players' PCs: which hardware is slow, where frames are late, how heavy the rollback is.
// What is sent: the game's aggregates (frame time percentiles and histogram, stutter and shader wait counts, rollback
// totals, memory use) and the PC's kind (processor and graphics card model, driver, Windows version, RAM in GB, the
// renderer and resolution, the launcher's version). Never: a path, a name, an address, anything per frame.
// Only when signed in, and not when config\telemetry.txt says "off" (the launcher's setting). Sessions under a minute
// are not sent. Tests: OPENSMASH_PERF_TEST=1 writes build\perf_test_payload.json instead of sending.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public static class PerfReport
    {
        public const string FileName = "perf_session.json", SettingFile = "telemetry.txt";
        /// <summary>the fields of the game's summary that are sent, each a number (anything else in the file is dropped)</summary>
        static readonly string[] Numbers =
        {
            "session_s", "frames", "ft_p50", "ft_p95", "ft_p99", "ft_max", "late_pct", "stutters", "shader_compiles", "shader_hitch_ms",
            "rb_fights", "rb_rollbacks", "rb_tick_p50", "rb_tick_p99", "rb_over_pct", "rb_desyncs", "commit_peak_mb", "ram_avail_min_mb",
        };

        /// <summary>the player's setting: on unless config\telemetry.txt starts with "off"</summary>
        public static bool Enabled(string root)
        {
            try { string f = Path.Combine(root, "config", SettingFile); return !(File.Exists(f) && File.ReadAllText(f).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase)); }
            catch { return true; }
        }
        public static void SetEnabled(string root, bool on)
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            File.WriteAllText(Path.Combine(root, "config", SettingFile), on ? "on\n" : "off\n");
        }

        /// <summary>what is sent for the summary text `json`, or null when it is not a summary worth sending (unreadable,
        /// under a minute, no frames). pc: the PC's kind (Pc(), or a test's); log: the end of play.log, for the graphics
        /// card and renderer lines (may be null).</summary>
        public static Dictionary<string, object> Payload(string json, IDictionary<string, object> pc, string log, string version, string commit)
        {
            JsonElement j;
            try { j = JsonDocument.Parse(json).RootElement; } catch { return null; }
            if (j.ValueKind != JsonValueKind.Object) return null;
            double Num(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d) ? d : double.NaN;
            if (!(Num("session_s") >= 60) || !(Num("frames") >= 600)) return null;
            var p = new Dictionary<string, object> { ["version"] = version ?? "?", ["game_commit"] = commit };
            foreach (string k in Numbers) { double d = Num(k); if (!double.IsNaN(d)) p[k] = d; }
            if (j.TryGetProperty("hist", out var h) && h.ValueKind == JsonValueKind.Object)
            {
                var hist = new Dictionary<string, long>();
                foreach (var e in h.EnumerateObject().Take(16))
                    if (e.Name.Length <= 8 && e.Value.ValueKind == JsonValueKind.Number && e.Value.TryGetInt64(out long n)) hist[e.Name] = n;
                p["hist"] = hist;
            }
            if (Mods(j) is { } mods) p["settings"] = mods;
            p["crashed"] = !(j.TryGetProperty("clean_exit", out var c) && c.ValueKind == JsonValueKind.True);
            if (pc != null) foreach (var kv in pc) if (kv.Value != null) p[kv.Key] = kv.Value;
            if (log != null)
            {   // (the game's own lines: its graphics card, driver and renderer; never a path or a name)
                SetDrawn(p, Drawn(new StringReader(log)));
                if (Renderer(new StringReader(log)) is { } r) p["renderer"] = r;
            }
            p.Remove("gpus"); p.Remove("gpu_from");   // (a pre-release's own: this summary has the fields it always had)
            return p;
        }

        static readonly string[] ModWords = { "unknown", "same", "near", "different" };   // (runtime/mod_play.h MOD_PLAY_UNKNOWN ..)
        /// <summary>the session's online matches by whether the two games' mods were the same ("near": where they change the game), and the
        /// word of the first one out of sync; null when it had none. Counts and these words alone, in the column "settings".</summary>
        static Dictionary<string, object> Mods(JsonElement j)
        {
            var r = new Dictionary<string, object>();
            if (j.TryGetProperty("mods_online", out var m) && m.ValueKind == JsonValueKind.Object)
            {
                var n = new Dictionary<string, long>();
                foreach (string w in ModWords)
                    if (m.TryGetProperty(w, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long k) && k > 0) n[w] = k;
                if (n.Count > 0) r["mods_online"] = n;
            }
            if (j.TryGetProperty("desync_mods", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out int at) && at >= 0 && at < ModWords.Length) r["desync_mods"] = ModWords[at];
            return r.Count > 0 ? r : null;
        }

        static string Short(string s, int n) { s = (s ?? "").Trim(); return s.Length > n ? s.Substring(0, n) : s; }

        /// <summary>the graphics cards of this PC (Windows), each kind once: the display adapters' class in the registry, without basic and
        /// remote ones, and without those no longer in the PC (their entries stay)</summary>
        internal static List<(string Name, string Driver)> Cards()
        {
            var cards = new List<(string Name, string Driver)>();
            if (!OperatingSystem.IsWindows()) return cards;
            var here = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var d = new DisplayDevice { Size = System.Runtime.InteropServices.Marshal.SizeOf<DisplayDevice>() };
                for (uint i = 0; i < 64 && EnumDisplayDevicesW(null, i, ref d, 0); i++) here.Add((d.Name ?? "").Trim());
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
            try
            {
                using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                foreach (string n in cls?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    if (n.Length != 4) continue;
                    try
                    {
                        using var a = cls.OpenSubKey(n);
                        if (!(a?.GetValue("DriverDesc") is string desc) || desc.Contains("Basic", StringComparison.OrdinalIgnoreCase) || desc.Contains("Remote", StringComparison.OrdinalIgnoreCase)) continue;
                        desc = Short(desc, 120);
                        if (!cards.Any(c => c.Name == desc)) cards.Add((desc, a.GetValue("DriverVersion") is string dv ? Short(dv, 60) : null));
                    }
                    catch { }
                }
            }
            catch { }
            var present = cards.Where(c => here.Contains(c.Name)).ToList();
            return present.Count > 0 ? present : cards;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        struct DisplayDevice
        {
            public int Size;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
            public int Flags;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
        }
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool EnumDisplayDevicesW(string device, uint index, ref DisplayDevice d, uint flags);

        // the renderer's own line, once it has opened its device (gpu_vk.c, gpu_d3d11.c)
        static readonly Regex DrawingWith = new Regex(@"^\[(?:vulkan|gfx)\] drawing with (.{1,120}?) \((?:Vulkan [0-9.]+|vendor 0x[0-9a-fA-F]+), driver ([0-9A-Za-z.]{1,40})", RegexOptions.CultureInvariant);

        /// <summary>the card the game drew with, by its log: the last such line (one renderer may have given way to another), or null</summary>
        public static (string Name, string Driver)? Drawn(TextReader log)
        {
            (string, string)? found = null;
            long read = 0;
            for (string l; read < 64L << 20 && (l = log.ReadLine()) != null; read += l.Length + 1)
                if (l.Contains("] drawing with ", StringComparison.Ordinal) && DrawingWith.Match(l) is { Success: true } m) found = (m.Groups[1].Value.Trim(), m.Groups[2].Value);
            return found;
        }
        /// <summary>which renderer drew, by the same line: vulkan or d3d11, or null</summary>
        public static string Renderer(TextReader log)
        {
            string found = null;
            long read = 0;
            for (string l; read < 64L << 20 && (l = log.ReadLine()) != null; read += l.Length + 1)
                if (l.Contains("] drawing with ", StringComparison.Ordinal) && DrawingWith.IsMatch(l)) found = l.StartsWith("[vulkan]", StringComparison.Ordinal) ? "vulkan" : "d3d11";
            return found;
        }
        internal static string RendererIn(string file)
        {
            try { using var r = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); return Renderer(r); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        internal static (string Name, string Driver)? DrawnIn(string file)
        {
            try { using var r = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); return Drawn(r); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }

        /// <summary>the PC's kind with the card the game drew with, where that is known</summary>
        internal static void SetDrawn(IDictionary<string, object> p, (string Name, string Driver)? drawn)
        {
            if (drawn is not { } d) return;
            p["gpu"] = Short(d.Name, 120); p["gpu_driver"] = Short(d.Driver, 60); p["gpu_from"] = "drawn";
        }

        /// <summary>this PC's kind: models and sizes only (Windows: the registry's processor name and the graphics cards; elsewhere the
        /// processor count and RAM alone). gpu is the card only where there is one: with more, gpus names them all, and which one the
        /// game draws with only its log says (SetDrawn). gpu_from: "drawn" or "list"</summary>
        public static Dictionary<string, object> Pc()
        {
            var p = new Dictionary<string, object>
            {
                ["os"] = Short(System.Runtime.InteropServices.RuntimeInformation.OSDescription, 60),
                ["cpu_threads"] = Environment.ProcessorCount,
                ["ram_gb"] = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0, 1),
            };
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                    if (k?.GetValue("ProcessorNameString") is string cpu) p["cpu"] = Short(cpu, 120);
                }
                catch { }
                var cards = Cards();
                if (cards.Count > 0)
                {
                    p["gpus"] = Short(string.Join("; ", cards.Select(c => c.Name)), 240);
                    p["gpu_from"] = "list";
                    if (cards.Count == 1) { p["gpu"] = cards[0].Name; if (cards[0].Driver != null) p["gpu_driver"] = cards[0].Driver; }
                }
            }
            return p;
        }

        /// <summary>after a game: true when its summary was sent. Every outcome goes to log. The file is removed once
        /// looked at (sent or not): a summary is sent once at most.</summary>
        public static async Task<bool> SendIfAnyAsync(Account account, string root, DateTime startedUtc, string commit, Action<string> log)
        {
            string file = Path.Combine(root, "reports", FileName);
            try
            {
                if (!File.Exists(file) || File.GetLastWriteTimeUtc(file) <= startedUtc) return false;
                string json = File.ReadAllText(file);
                try { File.Delete(file); } catch { }
                if (!Enabled(root)) { log("performance summary: off in the settings"); return false; }
                bool test = Environment.GetEnvironmentVariable("OPENSMASH_PERF_TEST") == "1";
                if (!test && (account == null || !account.SignedIn)) { log("performance summary: not signed in, not sent"); return false; }
                string playLog = Path.Combine(root, "build", "play.log");
                string logText = File.Exists(playLog) ? CrashReport.Tail(playLog, 256 * 1024) : null;
                var pc = Pc();
                SetDrawn(pc, DrawnIn(playLog));   // (the line is near the log's start, not in its end)
                var p = Payload(json, pc, logText, Updater.Current.ToString(), commit);
                if (p == null) { log("performance summary: too short a session, not sent"); return false; }
                string body = JsonSerializer.Serialize(new Dictionary<string, object> { ["p"] = p, ["p_product"] = "opensmash" });
                if (test)
                {
                    File.WriteAllText(Path.Combine(root, "build", "perf_test_payload.json"), body);
                    log("performance summary (test): written, not sent");
                    return false;
                }
                await account.RestAsync("POST", "/rest/v1/rpc/perf_session_add", body);
                log("performance summary sent (" + string.Format(CultureInfo.InvariantCulture, "{0:0} s", p.TryGetValue("session_s", out var s) ? s : 0) + ")");
                return true;
            }
            catch (Exception ex) { log("performance summary not sent: " + ex.Message); return false; }
        }
    }
}
