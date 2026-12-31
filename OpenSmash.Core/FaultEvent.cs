// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.4) Where a game ended that could not say it itself. A fail-fast (0xC0000409: the C runtime's abort and its checks, a driver's
// or a library's) runs no handler in the process, and the exit code alone names no place. Windows writes one down: the event
// "Application Error" (1000) in the Application log, with the module, its version, the offset in it and the exception code. After an
// exit the launcher did not expect (ExitCodeReport.Abnormal, no report file) that one event is read here.
//
// Only our game's: the query asks for ssbu.exe's events since the game's start, and the one taken has the game's own process id. No
// other program's event is read. Of it only short values are kept: the time, the module's file name (no folder), version, offset and code,
// and when the module and ssbu.exe were linked, which says whose build they are (ssbu.exe is the release's; its version is 0.0.0.0).
// Before: the same of the last days, for an end nobody looked up then (a pre-release's look back, BetaReport.LookBack), this install's only.
// After a lost graphics device only, one more question (Driver, below): whether Windows noted at that moment that the graphics driver had
// stopped responding; the event's number and time, nothing else of it.
// OPENSMASH_EXIT_REPORT=0 (ExitCodeReport.Variable): not asked, as the rest of the report from the exit code.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace OpenSmash.Core
{
    public sealed class FaultEvent
    {
        public const string Game = "ssbu.exe";
        /// <summary>"found"; "none": Windows has no such event of this process; "unreadable": the log could not be asked</summary>
        public string State { get; private set; } = "none";
        public string Module { get; private set; }
        public string Version { get; private set; }
        public string Offset { get; private set; }
        public string Code { get; private set; }
        /// <summary>the module's and ssbu.exe's link time (the PE header's), 8 hex digits</summary>
        public string Stamp { get; private set; }
        public string GameStamp { get; private set; }
        public DateTime Time { get; private set; }
        /// <summary>one event, one key: never sent twice</summary>
        public string Key => Time.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture) + " " + _pid.ToString(CultureInfo.InvariantCulture);
        ulong _pid; string _path;
        /// <summary>one line for the report and the log</summary>
        public override string ToString() => State switch
        {
            "found" => "Windows' event log: " + Code + " in " + Module + " +" + Offset + (Version != null ? " (version v" + Version + ")" : ""),
            "none" => "Windows' event log: no \"Application Error\" of this process",
            _ => "Windows' event log: could not be read",
        };

        /// <summary>tests: the events' XML in place of Windows' log (the argument: the query)</summary>
        internal static Func<string, IEnumerable<string>> Source;

        /// <summary>the event of the game's process pid, started at startedUtc; waited for up to wait (Windows can write it a moment after
        /// the process has ended). Null where there is no such log, or without a process id. Never throws.</summary>
        public static FaultEvent Find(int? pid, DateTime startedUtc, TimeSpan wait)
        {
            if (pid is not int id || id <= 0 || !(Source != null || OperatingSystem.IsWindows())) return null;
            string query = Query(startedUtc);
            var until = DateTime.UtcNow + wait;
            while (true)
            {
                string state = "none";
                try
                {
                    foreach (string xml in Source != null ? Source(query) : Read(query))
                        if (Parse(xml, id) is { } found) return found;
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException) { state = "unreadable"; }   // (busy with this very crash: asked again)
                if (DateTime.UtcNow >= until) return new FaultEvent { State = state };
                Thread.Sleep(250);
            }
        }

        /// <summary>the events of the game in exe (its full path) since sinceUtc, the newest first. Another install's are left out. Empty where
        /// there is no such log or it cannot be read. Never throws.</summary>
        public static List<FaultEvent> Before(string exe, DateTime sinceUtc)
        {
            var found = new List<FaultEvent>();
            if (!(Source != null || OperatingSystem.IsWindows())) return found;
            try
            {
                string mine = System.IO.Path.GetFullPath(exe), query = Query(sinceUtc);
                foreach (string xml in Source != null ? Source(query) : Read(query, 100))
                    if (Parse(xml, null) is { } f && f.Time >= sinceUtc && string.Equals(f._path, mine, StringComparison.OrdinalIgnoreCase)) found.Add(f);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException or ArgumentException or NotSupportedException or System.IO.IOException) { }
            return found;
        }

        /// <summary>after a lost graphics device, noticed at lostUtc: Windows' own events of a graphics driver that stopped responding (System log:
        /// "Display" 4101, "nvlddmkm" 153) from a minute before it to 15 s after it. Ids: "153 reset", "153 other" or "153 unknown"
        /// (DriverWord), "4101", both ("153 reset 4101"), "none" or "unreadable"; Time: the first one's. Null where there is no such log. Never throws. (The whole PC's driver: another program can have been the cause.)</summary>
        public static (string Ids, DateTime? Time)? Driver(DateTime lostUtc, TimeSpan wait)
        {
            if (!(Source != null || OperatingSystem.IsWindows())) return null;
            DateTime first = lostUtc.AddSeconds(-60), last = lostUtc.AddSeconds(15);
            string query = "*[System[((Provider[@Name='Display'] and EventID=4101) or (Provider[@Name='nvlddmkm'] and EventID=153)) and TimeCreated[@SystemTime>='" + Stamped(first) +
                           "' and @SystemTime<='" + Stamped(last) + "']]]";
            var until = DateTime.UtcNow + wait;
            while (true)
            {
                string state = "none";
                try
                {
                    var found = (Source != null ? Source(query) : Read(query, 20, "System")).Select(DriverEvent).Where(e => e is { } x && x.Time >= first && x.Time <= last).Select(e => e.Value).ToList();
                    if (found.Count > 0)
                    {
                        string word = new[] { "reset", "unknown", "other" }.FirstOrDefault(w => found.Any(e => e.Word == w));   // (of several 153: one reset is a reset)
                        return (string.Join(" ", new[] { word != null ? "153 " + word : null, found.Any(e => e.Word == null) ? "4101" : null }.Where(x => x != null)), found.Min(e => e.Time));
                    }
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException) { state = "unreadable"; }
                if (DateTime.UtcNow >= until) return (state, null);
                Thread.Sleep(250);
            }
        }
        /// <summary>what nvlddmkm's event 153 says, in one word. The driver's own text, the event's second value (Windows
        /// has no text of its own for it, so it should be English everywhere; no example of another language seen: unknown there). Seen in players' posts, not documented by NVIDIA: "Resetting TDR occurred on GPUID:100", also Reset,
        /// Restarting and UCodeReset (TDR: Windows' timeout detection and recovery), and "Error occurred on GPUID: 100" (learn.microsoft.com/answers
        /// 1855498, 2282086, 5827474 with the event's XML; forums.developer.nvidia.com 314195). Anything else: unknown.</summary>
        static string DriverWord(string text) =>
            Regex.IsMatch(text, @"^(Resetting|Reset|Restarting|UCodeReset) TDR occurred on GPUID: ?[0-9a-fA-F]{1,8}$") ? "reset" :
            Regex.IsMatch(text, @"^Error occurred on GPUID: ?[0-9a-fA-F]{1,8}$") ? "other" : "unknown";

        /// <summary>Word: of a 153 (DriverWord); null: a 4101</summary>
        static (string Word, DateTime Time)? DriverEvent(string xml)
        {
            try
            {
                var root = XDocument.Parse(xml).Root;
                var system = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "System");
                XElement Of(string name) => system?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
                string id = Of("EventID")?.Value.Trim(), by = (string)Of("Provider")?.Attribute("Name");
                if (!((by == "Display" && id == "4101") || (by == "nvlddmkm" && id == "153"))) return null;
                string word = id == "153" ? DriverWord(root.Descendants().Where(e => e.Name.LocalName == "Data").ElementAtOrDefault(1)?.Value.Trim() ?? "") : null;
                return DateTime.TryParse((string)Of("TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
                       ? (word, time) : null;
            }
            catch (XmlException) { return null; }
        }
        static string Stamped(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        internal static string Query(DateTime startedUtc) =>
            "*[System[Provider[@Name='Application Error'] and (EventID=1000) and TimeCreated[@SystemTime>='" +
            Stamped(startedUtc) + "']] and EventData[Data='" + Game + "']]";

        /// <summary>the event's values, or null: not the game's, another process, or not of the form known</summary>
        internal static FaultEvent Parse(string xml, int? pid)
        {
            List<XElement> data; string at;
            try
            {
                var all = XDocument.Parse(xml).Descendants().ToList();
                data = all.Where(e => e.Name.LocalName == "Data").ToList();
                at = (string)all.FirstOrDefault(e => e.Name.LocalName == "TimeCreated")?.Attribute("SystemTime");
            }
            catch (XmlException) { return null; }
            // (Windows 11 names the values; before, they are known by their order)
            string Value(string name, int place) =>
                (data.FirstOrDefault(d => (string)d.Attribute("Name") == name) ?? (data.All(d => d.Attribute("Name") == null) ? data.ElementAtOrDefault(place) : null))?.Value.Trim() ?? "";
            if (!Value("AppName", 0).Equals(Game, StringComparison.OrdinalIgnoreCase) || Hex(Value("ProcessId", 8)) is not ulong id || (pid != null && id != (ulong)pid)) return null;
            if (Hex(Value("ExceptionCode", 6)) is not ulong code || Hex(Value("FaultingOffset", 7)) is not ulong offset) return null;
            string module = Value("ModuleName", 3), version = Value("ModuleVersion", 4);
            module = module.Substring(module.LastIndexOfAny(new[] { '\\', '/' }) + 1);
            return new FaultEvent
            {
                State = "found", _pid = id, _path = Value("AppPath", 10), Stamp = Linked(Value("ModuleTimeStamp", 5)), GameStamp = Linked(Value("AppTimeStamp", 2)),
                Time = DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : default,
                Code = "0x" + code.ToString("X8", CultureInfo.InvariantCulture), Offset = "0x" + offset.ToString("x", CultureInfo.InvariantCulture),
                Module = Regex.IsMatch(module, @"^[A-Za-z0-9_.+-]{1,60}$") ? module : "?", Version = Regex.IsMatch(version, @"^[0-9.]{1,40}$") ? version : null,
            };
        }
        static string Linked(string s) => Hex(s) is ulong v && v <= uint.MaxValue ? v.ToString("x8", CultureInfo.InvariantCulture) : null;
        static ulong? Hex(string s) =>
            ulong.TryParse(s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.Substring(2) : s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong v) ? v : null;

        // ------------------------------------------------------------------ Windows' event log (wevtapi.dll: no package of its own needed)
        static IEnumerable<string> Read(string query, int most = 8, string channel = "Application")
        {
            const uint ChannelPath = 0x1, NewestFirst = 0x200;
            const int Xml = 1, NoMore = 259, TooSmall = 122;
            var found = new List<string>();
            IntPtr set = EvtQuery(IntPtr.Zero, channel, query, ChannelPath | NewestFirst);
            if (set == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var one = new IntPtr[1];
                while (found.Count < most)
                {
                    if (!EvtNext(set, 1, one, 2000, 0, out int n) || n < 1)
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (n < 1 && error != 0 && error != NoMore) throw new System.ComponentModel.Win32Exception(error);
                        break;
                    }
                    try
                    {
                        if (EvtRender(IntPtr.Zero, one[0], Xml, 0, IntPtr.Zero, out int size, out _) || Marshal.GetLastWin32Error() != TooSmall || size > 1 << 20) continue;
                        IntPtr text = Marshal.AllocHGlobal(size);
                        try { if (EvtRender(IntPtr.Zero, one[0], Xml, size, text, out _, out _)) found.Add(Marshal.PtrToStringUni(text)); }
                        finally { Marshal.FreeHGlobal(text); }
                    }
                    finally { EvtClose(one[0]); }
                }
            }
            finally { EvtClose(set); }
            return found;
        }
        [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr EvtQuery(IntPtr session, string path, string query, uint flags);
        [DllImport("wevtapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool EvtNext(IntPtr set, int size, [Out] IntPtr[] events, int timeout, int flags, out int returned);
        [DllImport("wevtapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool EvtRender(IntPtr context, IntPtr fragment, int flags, int size, IntPtr buffer, out int used, out int count);
        [DllImport("wevtapi.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool EvtClose(IntPtr handle);
    }
}
