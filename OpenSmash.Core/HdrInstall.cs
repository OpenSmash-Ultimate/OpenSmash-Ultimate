// SPDX-License-Identifier: GPL-3.0-or-later
// HDR (HewDraw Remix) as the Play page's HDR card shows it, for both launchers: which version is installed (tools/hdr.py's
// dump/hdr/installed.json), which one OpenSmash pins (tools/hdr_pin.json), whether something of HDR's is still on, and what
// the python tools' lines say. Only reads files: the launchers start the tools.
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    /// <summary>the HDR card's state</summary>
    public enum HdrPhase { NotInstalled, Installing, Ready, UpdateAvailable, Error, Incomplete }

    /// <summary>the phase, the installed and the pinned version, the download the card's button starts (bytes: the whole
    /// package, or the delta package of an update), the progress while installing, the last error</summary>
    public sealed record HdrInfo(HdrPhase Phase, string? InstalledVersion, string? PinnedVersion, long DownloadBytes, int Percent, string? Error);

    public sealed class HdrInstall
    {
        public HdrInstall(string root) => Root = root;
        public string Root { get; }

        string PinPath => Path.Combine(Root, "tools", "hdr_pin.json");
        string InstalledPath => Path.Combine(Root, "dump", "hdr", "installed.json");
        /// <summary>tools/hdr.py's journal while it swaps HDR's folders (hdr.JOURNAL): Cancel waits for it to go; there with no
        /// job running, or installed.json without HDR's folders, HDR is incomplete (the card offers Repair)</summary>
        public string JournalPath => Path.Combine(Root, "dump", "hdr", "replace.json");
        string ModsJsonPath => Path.Combine(Root, "mods", "mods.json");

        /// <summary>HDR's folders in mods (tools/mods.py HDR_FOLDERS, HDR_SHARES)</summary>
        public static readonly string[] Folders = { "hdr", "hdr-assets", "hdr-stages", "hdr-motion", ".hdr-shares" };

        /// <summary>a folder of mods that is HDR's, not a mod of the player's: tools/hdr.py's copy while it swaps HDR
        /// ("*.hdr-old"), and HDR's own folders once it was installed as HDR</summary>
        public bool OwnsFolder(string name) =>
            name.EndsWith(".hdr-old", StringComparison.OrdinalIgnoreCase)
            || Folders.Contains(name, StringComparer.OrdinalIgnoreCase) && (File.Exists(InstalledPath) || File.Exists(JournalPath));

        // ---- status: cheap, called while painting ----

        (string Version, long Size, string? DeltaFrom, long DeltaSize)? _pin;
        string? _pinSha;
        HdrInfo? _cached;
        string? _cachedError;
        DateTime _cachedAt;

        /// <summary>The state while no job runs; error: the last job's. From a cache (files read again at most every 2 s, or
        /// after Forget): no process started, no network.</summary>
        public HdrInfo Look(string? error)
        {
            if (_cached != null && _cachedError == error && (SteadyClock.UtcNow - _cachedAt).TotalSeconds < 2) return _cached;
            var pin = Pinned();
            string? have = InstalledVersion();
            HdrPhase phase;
            long bytes = 0;
            if (error != null) phase = HdrPhase.Error;
            else if (File.Exists(JournalPath) || (have == null && File.Exists(InstalledPath))) phase = HdrPhase.Incomplete;
            else if (have == null) phase = HdrPhase.NotInstalled;
            else if (pin != null && !IsPinned(have)) phase = HdrPhase.UpdateAvailable;
            else phase = HdrPhase.Ready;
            if (pin != null && (have == null || !IsPinned(have)))
                bytes = have != null && pin.Value.DeltaFrom != null && SameVersion(have, pin.Value.DeltaFrom) ? pin.Value.DeltaSize : pin.Value.Size;
            _cached = new HdrInfo(phase, have, pin?.Version, bytes, 0, error);
            _cachedError = error;
            _cachedAt = SteadyClock.UtcNow;
            return _cached;
        }

        /// <summary>the files changed: Look reads them again</summary>
        public void Forget() => _cached = null;

        public string? PinnedVersion => Pinned()?.Version;

        /// <summary>tools/hdr_pin.json, read once (an update of OpenSmash restarts the launcher)</summary>
        (string Version, long Size, string? DeltaFrom, long DeltaSize)? Pinned()
        {
            if (_pin != null) return _pin;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(PinPath));
                var root = doc.RootElement;
                string version = root.GetProperty("version").GetString() ?? "";
                long size = root.GetProperty("package").GetProperty("size").GetInt64();
                _pinSha = root.GetProperty("package").TryGetProperty("sha256", out var sha) ? sha.GetString() : null;
                string? from = null;
                long deltaSize = 0;
                if (root.TryGetProperty("deltas", out var deltas) && deltas.ValueKind == JsonValueKind.Array)
                    foreach (var d in deltas.EnumerateArray())
                    {   // (the first one: the card shows one size; hdr.py picks the delta matching the install)
                        from = d.TryGetProperty("from", out var f) ? f.GetString() : null;
                        deltaSize = d.TryGetProperty("size", out var s) && s.TryGetInt64(out long n) ? n : 0;
                        break;
                    }
                if (version.Length == 0) return null;
                _pin = (version, size, from, deltaSize);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { }
            return _pin;
        }

        /// <summary>dump/hdr/installed.json's version, with HDR's three mods folders there (tools/hdr.py installed), or null</summary>
        public string? InstalledVersion()
        {
            try
            {
                if (!File.Exists(InstalledPath)) return null;
                foreach (var m in new[] { "hdr", "hdr-assets", "hdr-stages" })
                    if (!Directory.Exists(Path.Combine(Root, "mods", m))) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(InstalledPath));
                return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }

        public bool Installed => InstalledVersion() != null;

        string? _labelFor, _label;
        DateTime _labelAt;

        /// <summary>The version the card shows: HDR's own label (mods/hdr/ui/hdr_version.txt, what the game's title shows:
        /// "v0.50.12-beta") when it is the installed release's number, else installed.json's (the release tag, "v0.50.12").
        /// The release on HDR-Releases is tagged without "-beta" while HDR's build calls itself beta: the card showed the tag
        /// and the game the label (E2E 0.6.0, 13/12).</summary>
        public string? ShownVersion(string? installed)
        {
            if (installed == null) return null;
            if (_labelFor == installed && (SteadyClock.UtcNow - _labelAt).TotalSeconds < 10) return _label;
            string shown = installed;
            try
            {
                string file = Path.Combine(Root, "mods", "hdr", "ui", "hdr_version.txt");
                if (File.Exists(file))
                {
                    string label = (File.ReadLines(file).FirstOrDefault() ?? "").Trim().TrimStart('\uFEFF');
                    if (label.Length is > 0 and <= 32 && SameVersion(label, installed)) shown = label;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            (_labelFor, _label, _labelAt) = (installed, shown, SteadyClock.UtcNow);
            return shown;
        }

        /// <summary>The installed HDR is the pinned one (tools/hdr.py check): the same version number and, when the install
        /// kept it (installed.json "pin"), the same package - HDR-PreReleases' v0.50.12 is not HDR-Releases' v0.50.12.</summary>
        bool IsPinned(string have)
        {
            var pin = Pinned();
            if (pin == null || !SameVersion(have, pin.Value.Version)) return false;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(InstalledPath));
                if (doc.RootElement.TryGetProperty("pin", out var p) && p.ValueKind == JsonValueKind.String && _pinSha != null)
                    return string.Equals(p.GetString(), _pinSha, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            return true;
        }

        /// <summary>as tools/hdr.py version_key: the first four numbers ("v0.50.12-beta" = "v0.50.12"); none: never the same</summary>
        public static bool SameVersion(string a, string b)
        {
            static string Key(string v) => string.Join(".", Regex.Matches(v ?? "", @"\d+").Take(4).Select(m => int.Parse(m.Value)));
            string ka = Key(a);
            return ka.Length > 0 && ka == Key(b);
        }

        // ---- the workspace: HDR's, or the one from before ----

        /// <summary>a start that isn't HDR's must run "os_mods.py hdr-only off" first: HDR's workspace is the active one, its
        /// lobby code is still set, or something else of it is left. False, the usual case, costs a few small files read.</summary>
        public bool MustLeave => OnlyNow() || HdrQueue.Set(Root) || Leftovers();

        /// <summary>mods.json's "hdr_only": the HDR workspace is the active one (tools/mods.py hdr_mode)</summary>
        bool OnlyNow()
        {
            try
            {
                if (!File.Exists(ModsJsonPath)) return false;
                using var doc = JsonDocument.Parse(File.ReadAllText(ModsJsonPath));
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("hdr_only", out var only)
                    && only.ValueKind == JsonValueKind.Object;
            }
            catch { return false; }
        }

        /// <summary>(0.6.2) Something of HDR's that a start without HDR must not have, outside HDR mode: the netplay version
        /// HDR set (dump/hdr/protocol.json), HDR switched on among the mods (mods.json "hdr_in_play": an install from
        /// before, or the Mods app's switch), or HDR's folders in the list the game mounts (dump/skyline/mods.txt, an apply
        /// from before 0.6.2). Then "hdr-only off" runs first, which takes them away (tools/hdr.py set_only). Cheap: three
        /// small files.</summary>
        bool Leftovers()
        {
            try
            {
                if (File.Exists(Path.Combine(Root, "dump", "hdr", "protocol.json"))) return true;
                if (!Installed) return false;
                if (File.Exists(ModsJsonPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(ModsJsonPath));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("hdr_in_play", out var p)
                        && p.ValueKind == JsonValueKind.True) return true;
                }
                string listed = Path.Combine(Root, "dump", "skyline", "mods.txt");
                if (File.Exists(listed))
                    foreach (string line in File.ReadLines(listed))
                        if (Folders.Contains(line.Trim().Split('/')[0], StringComparer.OrdinalIgnoreCase)) return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            return false;
        }

        // ---- what the python tools print ----

        /// <summary>a progress line's percent: "LOG percent N" (hdr-download, hdr-update) or a build line's
        /// "LOG ... N%, about M min left" (os_mods.py build); null: another line</summary>
        public static int? Percent(string line)
        {
            var pct = Regex.Match(line, @"^LOG percent (\d+)");
            if (!pct.Success) pct = Regex.Match(line, @"^LOG .*?(\d+)%");
            return pct.Success && int.TryParse(pct.Groups[1].Value, out int n) ? Math.Clamp(n, 0, 100) : null;
        }

        /// <summary>os_mods.py hdr-ready's answer; Known false: the check itself did not run</summary>
        public static (bool Known, bool Ready, string Reason) ReadReady(int exit, string output)
        {
            string line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
            if (exit != 0 || line.Length == 0) return (false, true, "");
            try
            {
                using var doc = JsonDocument.Parse(line.Substring("RESULT ".Length));
                var r = doc.RootElement;
                bool ready = !(r.TryGetProperty("ready", out var rd) && rd.ValueKind == JsonValueKind.False);
                string why = r.TryGetProperty("reason", out var rs) && rs.ValueKind == JsonValueKind.String ? rs.GetString() ?? "" : "";
                return (true, ready, why);
            }
            catch (JsonException) { return (false, true, ""); }
        }

        /// <summary>hdr-ready's plugins that HDR needs and the player turned off (dump\skyline\skip.txt): none are turned on
        /// without asking (os_mods.py hdr-turn-on)</summary>
        public static string[] ReadOff(string output)
        {
            string line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
            if (line.Length == 0) return Array.Empty<string>();
            try
            {
                using var doc = JsonDocument.Parse(line.Substring("RESULT ".Length));
                if (!doc.RootElement.TryGetProperty("off", out var off) || off.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
                return off.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => PluginName(n.GetString() ?? "")).ToArray();
            }
            catch (JsonException) { return Array.Empty<string>(); }
        }

        static string PluginName(string module) => module switch { "smashline" => "Smashline", "arcropolis" => "ARCropolis", _ => module };

        /// <summary>the question before an HDR start with such a plugin; {0}: its name</summary>
        public const string OffTitle = "A plugin is turned off", OffYes = "Turn on for HDR",
            OffText = "HDR needs {0}, which is turned off here. Turn it on for HDR? It stays off in every other game.";
    }
}
