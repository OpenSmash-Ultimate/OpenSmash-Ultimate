// SPDX-License-Identifier: GPL-3.0-or-later
// SSBU Arena's settings, actions, pages and uninstall from OpenSmash (protocol 2, SSBU Arena 0.2.81+; docs/ARENA.md 3.4-3.9).
// No window here: the Settings > SSBU Arena tab draws ArenaSettings (the schema SSBU Arena gives: groups, rows, types, choices,
// ranges, English labels and help), so a setting SSBU Arena adds later shows up without an OpenSmash release.
//   var s = await arena.GetSettingsAsync();                    // --settings-get: s.Groups[i].Items[j] (Type, Value, Choices...)
//   var r = await arena.SetSettingsAsync(new Dictionary<string, object> { ["ping"] = false });   // --settings-set
//   r.Applied, r.Changed, r.Rejected (id + why), r.Applies (next_start / live), r.FollowUp (make-stages), r.Rev
// The rows the two games share (ArenaShared: at first only region, ping and crash reports, the decision of 03/12/2026; widened below) are one
// row in OpenSmash's Online tab: OpenSmash writes its own setting with its own code, then SetSharedAsync writes SSBU Arena's.
// (2026-12-20) Also the window, its size, the aspect, FPS, volume, keyboard player and complete save (ArenaShared.Rows). The rest is SSBU Arena's own.
// But its input delay (ArenaShared.Fixed, 0.6.0): Auto only, not shown; a fixed value saved before is written back to auto.
//   await arena.RunActionAsync("repair-files");                // --action: Installing with Operation "action:repair-files"
//   await arena.OpenPageAsync("settings:controls");            // --page ... --opensmash: SSBU Arena's window on that page only
//   await arena.UninstallAsync(keepSaves: true);               // --uninstall [--keep-saves]
// With protocol 1 (0.2.80): GetSettingsAsync says NeedsUpdate; OpenPageAsync("settings") opens SSBU Arena's settings window.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core.Arena
{
    public enum ArenaSettingType { Unknown, Bool, Choice, Slider, Text, Path, Action, Page }

    public sealed class ArenaChoice
    {
        public string Value, Label;
        public override string ToString() => Value + " (" + Label + ")";
    }

    /// <summary>one row of SSBU Arena's settings, as --settings-get gives it</summary>
    public sealed class ArenaSetting
    {
        public string Id, Label, Help, TypeName, Group;
        /// <summary>Unknown: a type of a later SSBU Arena: do not draw it</summary>
        public ArenaSettingType Type;
        /// <summary>bool (Bool), string (Choice, Text, Path), double (Slider); null for Action / Page</summary>
        public object Value;
        public List<ArenaChoice> Choices = new List<ArenaChoice>();
        public double? Min, Max, Step;
        public string Unit;
        /// <summary>next_start (read when the game starts), live (the running game reads it within a second), null</summary>
        public string Applies;
        /// <summary>region, ping or crash_reports: the same setting in OpenSmash (ArenaShared), else null</summary>
        public string SharedWithOpenSmash;
        /// <summary>(region) why it is fixed: show the value, do not offer to change it</summary>
        public string Locked;
        /// <summary>Action: the --action name; Page: the --page name</summary>
        public string Action, Page;

        public bool ReadOnly => Locked != null || Type == ArenaSettingType.Path || Type == ArenaSettingType.Action || Type == ArenaSettingType.Page || Type == ArenaSettingType.Unknown;
        public bool BoolValue => Value is bool b && b;
        public string ValueText => Value switch { null => null, bool b => b ? "true" : "false", double d => d.ToString(CultureInfo.InvariantCulture), _ => Value.ToString() };
        /// <summary>the shown text of the current value (a choice's label)</summary>
        public string ValueLabel => Type == ArenaSettingType.Choice ? Choices.FirstOrDefault(c => c.Value == ValueText)?.Label ?? ValueText
                                  : Type == ArenaSettingType.Slider && Unit != null ? ValueText + Unit : ValueText;

        public override string ToString() => Id + " = " + ValueText + " (" + TypeName + (SharedWithOpenSmash != null ? ", shared " + SharedWithOpenSmash : "") + (Locked != null ? ", locked" : "") + ")";
    }

    public sealed class ArenaSettingGroup
    {
        public string Id, Title;
        public List<ArenaSetting> Items = new List<ArenaSetting>();
    }

    /// <summary>--settings-get: every setting OpenSmash can show, grouped, with its value</summary>
    public sealed class ArenaSettings
    {
        public bool Ok;
        /// <summary>the install speaks protocol 1 (0.2.80): only OpenPageAsync("settings") ("Update SSBU Arena to change its settings here")</summary>
        public bool NeedsUpdate;
        public string Version, InstallDir, Rev;
        public bool GameRunning, LauncherOpen;
        public List<ArenaSettingGroup> Groups = new List<ArenaSettingGroup>();
        /// <summary>not Ok: the code (3 busy, 40 not installed...), its name, SSBU Arena's sentence</summary>
        public int? ErrorCode;
        public string ErrorName, Message;

        public IEnumerable<ArenaSetting> All => Groups.SelectMany(g => g.Items);
        public ArenaSetting this[string id] => All.FirstOrDefault(i => i.Id == id);

        /// <summary>the settings line of --settings-get (null: not one)</summary>
        public static ArenaSettings Parse(string line)
        {
            line = line?.Trim();
            if (string.IsNullOrEmpty(line) || line[0] != '{') return null;
            try
            {
                using var d = JsonDocument.Parse(line);
                var r = d.RootElement;
                if (r.ValueKind != JsonValueKind.Object || Str(r, "ev") != "settings" || !r.TryGetProperty("groups", out var gs) || gs.ValueKind != JsonValueKind.Array) return null;
                var s = new ArenaSettings
                {
                    Ok = !(r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False),
                    Version = Str(r, "version"), InstallDir = Str(r, "install_dir"), Rev = Str(r, "rev"),
                    GameRunning = Bool(r, "game_running"), LauncherOpen = Bool(r, "launcher_open"),
                };
                foreach (var g in gs.EnumerateArray())
                {
                    if (g.ValueKind != JsonValueKind.Object) continue;
                    var group = new ArenaSettingGroup { Id = Str(g, "id"), Title = Str(g, "title") ?? Str(g, "id") };
                    if (g.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                        foreach (var it in items.EnumerateArray())
                            if (it.ValueKind == JsonValueKind.Object && Str(it, "id") is string id) group.Items.Add(Row(it, id, group.Id));
                    s.Groups.Add(group);
                }
                return s;
            }
            catch (JsonException) { return null; }
        }

        static ArenaSetting Row(JsonElement it, string id, string group)
        {
            string type = Str(it, "type");
            var s = new ArenaSetting
            {
                Id = id, Group = group, Label = Str(it, "label") ?? id, Help = Str(it, "help"), TypeName = type, Unit = Str(it, "unit"),
                Applies = Str(it, "applies"), SharedWithOpenSmash = Str(it, "shared_with_opensmash"), Locked = Str(it, "locked"),
                Action = Str(it, "action"), Page = Str(it, "page"), Min = Num(it, "min"), Max = Num(it, "max"), Step = Num(it, "step"),
                Type = type switch
                {
                    "bool" => ArenaSettingType.Bool, "choice" => ArenaSettingType.Choice, "slider" => ArenaSettingType.Slider, "text" => ArenaSettingType.Text,
                    "path" => ArenaSettingType.Path, "action" => ArenaSettingType.Action, "page" => ArenaSettingType.Page, _ => ArenaSettingType.Unknown,
                },
            };
            if (it.TryGetProperty("choices", out var ch) && ch.ValueKind == JsonValueKind.Array)
                foreach (var c in ch.EnumerateArray())
                {
                    if (c.ValueKind == JsonValueKind.Array && c.GetArrayLength() >= 1)
                        s.Choices.Add(new ArenaChoice { Value = Text(c[0]), Label = c.GetArrayLength() > 1 ? Text(c[1]) : Text(c[0]) });
                    else if (c.ValueKind == JsonValueKind.String) s.Choices.Add(new ArenaChoice { Value = c.GetString(), Label = c.GetString() });
                }
            if (it.TryGetProperty("value", out var v))
                s.Value = v.ValueKind switch
                {
                    JsonValueKind.True => true, JsonValueKind.False => false,
                    JsonValueKind.Number => s.Type == ArenaSettingType.Choice ? (object)v.GetRawText() : v.GetDouble(),
                    JsonValueKind.String => s.Type == ArenaSettingType.Slider && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ? x : v.GetString(),
                    _ => null,
                };
            return s;
        }

        internal static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        internal static bool Bool(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        static double? Num(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        static string Text(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText();
    }

    public sealed class ArenaRejected
    {
        public string Id, Why;
        public override string ToString() => Id + ": " + Why;
    }

    /// <summary>--settings-set's answer (or why it did not run)</summary>
    public sealed class ArenaSettingsResult
    {
        public bool Ok;
        /// <summary>the ids taken (also when already that value) and the ones whose value changed (written)</summary>
        public List<string> Applied = new List<string>(), Changed = new List<string>();
        /// <summary>not taken: unknown, not_a_bool, not_a_choice, not_a_number, out_of_range, read_only, locked, game_running</summary>
        public List<ArenaRejected> Rejected = new List<ArenaRejected>();
        /// <summary>next_start, live, or null (nothing changed)</summary>
        public string Applies;
        /// <summary>actions to offer after it (make-stages)</summary>
        public List<string> FollowUp = new List<string>();
        public string Rev;
        /// <summary>not Ok: 2 bad_arguments, 3 busy (SSBU Arena's window is open: close it first), 40 not_installed... and the offer</summary>
        public int? ErrorCode;
        public string ErrorName, Message;
        public ArenaOffer Offer = ArenaOffer.None;
        /// <summary>nothing to send (SyncSharedAsync: SSBU Arena already had OpenSmash's values)</summary>
        public bool Nothing;

        public static ArenaSettingsResult Parse(string line)
        {
            var l = ArenaLine.Parse(line);
            if (l == null) return null;
            if (l.Ev == "error") return Error(l.Code ?? ArenaCodes.Internal, l.Msg, l.Action);
            if (l.Ev != "settings") return null;
            using var d = JsonDocument.Parse(line);
            var r = d.RootElement;
            var s = new ArenaSettingsResult { Ok = l.Ok != false, Applies = ArenaSettings.Str(r, "applies"), Rev = l.Rev };
            List<string> Strs(string n) => r.TryGetProperty(n, out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToList() : new List<string>();
            s.Applied = Strs("applied"); s.Changed = Strs("changed"); s.FollowUp = Strs("follow_up");
            if (r.TryGetProperty("rejected", out var rj) && rj.ValueKind == JsonValueKind.Array)
                foreach (var x in rj.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.Object) s.Rejected.Add(new ArenaRejected { Id = ArenaSettings.Str(x, "id"), Why = ArenaSettings.Str(x, "why") });
            return s;
        }

        internal static ArenaSettingsResult Error(int code, string msg, string action = null) =>
            new ArenaSettingsResult { Ok = false, ErrorCode = code, ErrorName = ArenaCodes.Name(code), Message = msg, Offer = ArenaCodes.OfferFor(code, action) };

        public override string ToString() => Ok
            ? "applied [" + string.Join(",", Applied) + "] changed [" + string.Join(",", Changed) + "]" + (Rejected.Count > 0 ? " rejected [" + string.Join(", ", Rejected) + "]" : "") + (Applies != null ? " " + Applies : "")
            : "error " + ErrorCode + " " + ErrorName + ": " + Message;
    }

    /// <summary>the rows OpenSmash and SSBU Arena share: ONLY these three (region, ping, crash reports). OpenSmash's keys are its
    /// settings page's (OpenSmash.Launcher's _iniValues): "region" (server_region.txt: auto, eu, na-east, sa), "net_ping"
    /// (display.ini: 1 / 0), "reports" (config\crash_reports.txt: on / off).</summary>
    public static class ArenaShared
    {
        /// <summary>(SSBU Arena's id, its shared_with_opensmash name, OpenSmash's key)</summary>
        public static readonly (string ArenaId, string Shared, string OpenSmashKey)[] Rows =
        {
            ("region", "region", "region"), ("ping", "ping", "net_ping"), ("crash_reports", "crash_reports", "reports"),
            // (2026-12-20) also what OpenSmash's own settings already have: set once there, not asked again in SSBU Arena's tab
            ("window", "window", "window"), ("window_size", "window_size", "window_size"), ("aspect", "aspect", "aspect"),
            ("fps", "fps", "overlay"), ("volume", "volume", "volume"), ("keyboard", "keyboard", "keyboard_player"),
            ("complete_save", "complete_save", "complete_save"),
        };

        static readonly string[] ArenaWindowSizes = { "1280x720", "1600x900", "1920x1080", "2560x1440" };

        public static string ArenaIdOf(string openSmashKey) => Rows.FirstOrDefault(r => r.OpenSmashKey == openSmashKey).ArenaId;
        public static string OpenSmashKeyOf(string arenaId) => Rows.FirstOrDefault(r => r.ArenaId == arenaId || r.Shared == arenaId).OpenSmashKey;

        /// <summary>OpenSmash's value as SSBU Arena's (null: not a shared key or not a value of it)</summary>
        public static object ToArena(string openSmashKey, string value)
        {
            string v = (value ?? "").Trim().ToLowerInvariant();
            switch (openSmashKey)
            {
                case "region": return v == "" ? "auto" : v is "auto" or "eu" or "na-east" or "sa" ? v : null;
                case "net_ping": return v is "1" or "on" or "true" ? true : v is "0" or "off" or "false" ? false : null;
                case "reports": return v is "off" or "0" or "false" ? false : v is "" or "on" or "1" or "true" ? true : null;
                case "window": return v is "windowed" or "borderless" or "fullscreen" ? v : null;
                case "window_size": return ArenaWindowSizes.Contains(v) ? v : null;   // (4K: SSBU Arena has no such size, its own is kept)
                case "aspect": return v == "16:9" ? "keep" : v is "auto" or "21:9" or "32:9" ? "stretch" : null;
                case "overlay": return v is "1" or "2" or "on" or "true" ? true : v is "0" or "off" or "false" ? false : null;
                case "volume": return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vol) ? Math.Clamp(vol, 0, 100) : null;
                case "keyboard_player": return v is "1" or "2" ? v : v is "0" or "-1" or "none" ? "none" : v != "" ? "auto" : null;   // (players 3-8: SSBU Arena picks)
                case "complete_save": return v is "off" or "0" or "false" ? false : v is "on" or "1" or "true" ? true : null;
                default: return null;
            }
        }

        /// <summary>SSBU Arena's value as OpenSmash's (null: not a shared row)</summary>
        public static string ToOpenSmash(string arenaId, object value)
        {
            bool on = value is bool b ? b : value?.ToString() is string s && (s == "true" || s == "on" || s == "1");
            switch (OpenSmashKeyOf(arenaId))
            {
                case "region": return value?.ToString() is string r && r != "" ? r : "auto";
                case "net_ping": return on ? "1" : "0";
                case "reports": return on ? "on" : "off";
                case "window": case "window_size": return value?.ToString();
                case "aspect": return value?.ToString() == "stretch" ? "auto" : "16:9";
                case "overlay": return on ? "1" : "0";
                case "volume": return value?.ToString();
                case "keyboard_player": return value?.ToString() is "1" or "2" ? value.ToString() : "0";
                case "complete_save": return on ? "on" : "off";
                default: return null;
            }
        }

        /// <summary>what SSBU Arena needs so that its shared rows have OpenSmash's values (openSmash: OpenSmash's values by its keys;
        /// a locked region and a row SSBU Arena does not have are left alone)</summary>
        public static Dictionary<string, object> Pending(ArenaSettings arena, IDictionary<string, string> openSmash)
        {
            var want = new Dictionary<string, object>();
            if (arena == null || openSmash == null) return want;
            foreach (var (arenaId, _, osKey) in Rows)
            {
                var row = arena.All.FirstOrDefault(i => i.Id == arenaId || i.SharedWithOpenSmash == arenaId);
                if (row == null || row.Locked != null || !openSmash.TryGetValue(osKey, out string osValue)) continue;
                object v = ToArena(osKey, osValue);
                if (v == null) continue;
                if (!string.Equals(row.ValueText, v is bool b ? (b ? "true" : "false") : v.ToString(), StringComparison.Ordinal)) want[row.Id] = v;
            }
            foreach (var (arenaId, value) in Fixed)
            {
                var row = arena.All.FirstOrDefault(i => i.Id == arenaId);
                if (row == null || row.Locked != null || row.Type != ArenaSettingType.Choice || !row.Choices.Any(c => c.Value == value)) continue;
                if (!string.Equals(row.ValueText, value, StringComparison.Ordinal)) want[row.Id] = value;
            }
            return want;
        }

        /// <summary>rows of SSBU Arena that OpenSmash keeps at one value and does not show (0.6.0: Auto is the only input delay,
        /// a fixed one saved before is put back to auto when the settings are read, and before a ranked start from OpenSmash)</summary>
        public static readonly (string ArenaId, string Value)[] Fixed = { ("input_delay", "auto") };

        public static bool IsFixed(string arenaId) => Fixed.Any(f => f.ArenaId == arenaId);
    }

    /// <summary>the end of OpenPageAsync: the page was shown (its "page open" line), and how its process ended</summary>
    public sealed class ArenaPageResult
    {
        public bool Opened;
        public int ExitCode;
        public string Page;
        /// <summary>the page could not open: the code (3 busy, 2 bad_arguments...) and SSBU Arena's sentence</summary>
        public int? ErrorCode;
        public string Message;
        public override string ToString() => Page + (Opened ? " opened" : " not opened") + ", exit " + ExitCode + (ErrorCode != null ? " (" + ErrorCode + ": " + Message + ")" : "");
    }

    public sealed partial class ArenaHandoff
    {
        static readonly TimeSpan SettingsTimeout = TimeSpan.FromSeconds(60);
        Process pageProc;

        /// <summary>an SSBU Arena page opened by OpenPageAsync is open (its settings are written when it closes: read them again then)</summary>
        public bool PageOpen { get { lock (gate) return pageProc != null; } }

        async Task<ArenaState> Installed()
        {
            var s = State;
            if (s.Exe != null && s.Kind != ArenaStateKind.Checking) return s;
            var look = await LookAsync(false, false, default);
            if (!Busy) Set(look);
            return look;
        }

        /// <summary>SSBU-Arena.exe with args, standard input (or none), to its end: its JSON lines and exit code</summary>
        async Task<(List<ArenaLine> Lines, int Exit, string Why)> RunOnceAsync(string exe, List<string> args, string stdin, CancellationToken cancel)
        {
            var psi = ArenaInstall.StartInfo(exe, args, opt.Environment);
            psi.RedirectStandardInput = true;
            psi.StandardInputEncoding = new UTF8Encoding(false);
            Process p;
            try { p = Process.Start(psi); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is IOException) { return (new List<ArenaLine>(), -1, "SSBU-Arena.exe did not start: " + e.Message); }
            using (p)
            {
                var outp = p.StandardOutput.ReadToEndAsync();
                var err = p.StandardError.ReadToEndAsync();
                try { if (stdin != null) await p.StandardInput.WriteAsync(stdin); p.StandardInput.Close(); } catch (IOException) { }
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                cts.CancelAfter(SettingsTimeout);
                try { await p.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch { }
                    return (new List<ArenaLine>(), -1, "SSBU-Arena.exe " + args[0] + " did not answer within " + SettingsTimeout.TotalSeconds + " s");
                }
                var lines = (await outp).Split('\n').Select(ArenaLine.Parse).Where(l => l != null).ToList();
                foreach (var l in lines) Raise(Line, l);
                string e2 = (await err).Trim();
                if (e2 != "") Say("SSBU Arena (stderr): " + e2);
                return (lines, p.ExitCode, null);
            }
        }

        /// <summary>--settings-get (about a second): the rows to draw. Protocol 1: NeedsUpdate (only OpenPageAsync("settings")).</summary>
        public async Task<ArenaSettings> GetSettingsAsync(CancellationToken cancel = default)
        {
            var s = await Installed();
            if (!s.Installed || s.Exe == null) return new ArenaSettings { ErrorCode = ArenaCodes.NotInstalled, ErrorName = "not_installed", Message = "SSBU Arena is not installed" };
            if (!s.Has("settings-get")) return new ArenaSettings { NeedsUpdate = true, Version = s.Version?.ToString(), InstallDir = s.InstallDir, Message = "Update SSBU Arena to change its settings here" };
            var (lines, exit, why) = await RunOnceAsync(s.Exe, new List<string> { "--settings-get" }, null, cancel);
            var line = lines.LastOrDefault(l => l.Ev == "settings" || l.Ev == "error");
            if (line?.Ev == "settings" && ArenaSettings.Parse(line.Raw) is ArenaSettings got)
            {
                Say("SSBU Arena: settings read: " + got.All.Count() + " rows, rev " + got.Rev);
                return got;
            }
            int code = line?.Code ?? (exit > 0 ? exit : ArenaCodes.Internal);
            string msg = line?.Msg ?? why ?? "SSBU-Arena.exe --settings-get printed no settings (exit code " + exit + ")";
            Say("SSBU Arena: settings not read: " + msg);
            return new ArenaSettings { ErrorCode = code, ErrorName = ArenaCodes.Name(code), Message = msg };
        }

        /// <summary>--settings-set with these values (only the ones to change; bool / number / string). A rejected value is not an
        /// error: Ok with Rejected. Errors: 3 busy (SSBU Arena's window or a page is open), 40, protocol 1 (NeedsUpdate's message).</summary>
        public async Task<ArenaSettingsResult> SetSettingsAsync(IDictionary<string, object> values, CancellationToken cancel = default)
        {
            if (values == null || values.Count == 0) return new ArenaSettingsResult { Ok = true, Nothing = true };
            var s = await Installed();
            if (!s.Installed || s.Exe == null) return ArenaSettingsResult.Error(ArenaCodes.NotInstalled, "SSBU Arena is not installed");
            if (!s.Has("settings-set")) return ArenaSettingsResult.Error(ArenaCodes.BadArguments, "Update SSBU Arena to change its settings here");
            string json = JsonSerializer.Serialize(values);
            var (lines, exit, why) = await RunOnceAsync(s.Exe, new List<string> { "--settings-set" }, json + "\n", cancel);
            var line = lines.LastOrDefault(l => l.Ev == "settings" || l.Ev == "error");
            var r = line != null ? ArenaSettingsResult.Parse(line.Raw) : null;
            r ??= ArenaSettingsResult.Error(exit > 0 ? exit : ArenaCodes.Internal, why ?? "SSBU-Arena.exe --settings-set printed no answer (exit code " + exit + ")");
            Say("SSBU Arena: settings " + string.Join(", ", values.Keys) + ": " + r);
            if (r.Ok && r.Rev != null) { var n = State.Copy(); n.SettingsRev = r.Rev; Set(n); }
            return r;
        }

        /// <summary>one of the shared rows changed in OpenSmash (its key and value as OpenSmash keeps them: region / net_ping / reports):
        /// the same value written to SSBU Arena. OpenSmash's own setting is the launcher's to write.</summary>
        public Task<ArenaSettingsResult> SetSharedAsync(string openSmashKey, string value, CancellationToken cancel = default)
        {
            string id = ArenaShared.ArenaIdOf(openSmashKey);
            object v = id != null ? ArenaShared.ToArena(openSmashKey, value) : null;
            if (v == null) return Task.FromResult(ArenaSettingsResult.Error(ArenaCodes.BadArguments, "not a shared setting: " + openSmashKey + " = " + value));
            return SetSettingsAsync(new Dictionary<string, object> { [id] = v }, cancel);
        }

        /// <summary>SSBU Arena's shared rows set to OpenSmash's values where they differ (when the tab opens; openSmash: OpenSmash's
        /// values by its keys). Nothing when they already agree (Nothing = true).</summary>
        public async Task<ArenaSettingsResult> SyncSharedAsync(IDictionary<string, string> openSmash, ArenaSettings current = null, CancellationToken cancel = default)
        {
            current ??= await GetSettingsAsync(cancel);
            if (current.NeedsUpdate || current.ErrorCode != null) return ArenaSettingsResult.Error(current.ErrorCode ?? ArenaCodes.BadArguments, current.Message);
            var want = ArenaShared.Pending(current, openSmash);
            if (want.Count == 0) return new ArenaSettingsResult { Ok = true, Nothing = true, Rev = current.Rev };
            return await SetSettingsAsync(want, cancel);
        }

        /// <summary>--action &lt;name&gt; [--full]: repair-files, repair-code, prepare-shaders, delete-shaders, make-stages,
        /// install-codecs. Runs as a setup does (Installing, Operation "action:&lt;name&gt;", Progress, Cancel); ends with the
        /// install looked at again (Result: ok, repaired, list_made, up_to_date, prepared, deleted, made, installed...).</summary>
        public Task<ArenaState> RunActionAsync(string action, bool full = false)
        {
            if (string.IsNullOrWhiteSpace(action) || action.Any(c => !(char.IsLetterOrDigit(c) || c == '-')))
                return Task.FromResult(Fail(ArenaCodes.BadArguments, "not an action: " + action));
            return StartRun(async () =>
            {
                var s = await Installed();
                if (!s.Installed || s.Exe == null) return Fail(ArenaCodes.NotInstalled, "SSBU Arena is not installed");
                if (!s.Has("action")) return Fail(ArenaCodes.BadArguments, "Update SSBU Arena to run its actions from OpenSmash");
                var args = new List<string> { "--action", action };
                if (full) args.Add("--full");
                args.Add("--status-file"); args.Add(statusFile);
                Set(ArenaCard.Begin(State, "action:" + action, new ArenaProgress { Phase = "prepare", Title = "SSBU Arena: " + action, Indeterminate = true }));
                return await RunToolAsync(s.Exe, args);
            });
        }

        /// <summary>--uninstall [--keep-saves] [--dry-run]: SSBU Arena's install removed (never anything of OpenSmash; the saves and
        /// replays kept with keepSaves). Ends NotInstalled (Result "removed"), or with what would go (dry run: Result "dry_run").</summary>
        public Task<ArenaState> UninstallAsync(bool keepSaves, bool dryRun = false)
        {
            return StartRun(async () =>
            {
                var s = await Installed();
                if (!s.Installed || s.Exe == null) return Fail(ArenaCodes.NotInstalled, "SSBU Arena is not installed");
                if (!s.Has("uninstall")) return Fail(ArenaCodes.BadArguments, "Update SSBU Arena to remove it from OpenSmash (or remove its folder)");
                var args = new List<string> { "--uninstall" };
                if (keepSaves) args.Add("--keep-saves");
                if (dryRun) args.Add("--dry-run");
                args.Add("--status-file"); args.Add(statusFile);
                Set(ArenaCard.Begin(State, "uninstall", new ArenaProgress { Phase = "uninstall", Title = "Removing SSBU Arena", Indeterminate = true }));
                return await RunToolAsync(s.Exe, args);
            });
        }

        /// <summary>SSBU Arena's window on one page only (protocol 2: --page &lt;page&gt; --opensmash: settings:controls, replays,
        /// settings:benchmark, settings:help, any settings:&lt;section&gt;). Protocol 1: only "settings" (SSBU Arena's settings window).
        /// The task ends when the page is closed: read the settings again then. account: a ticket handed over (rarely needed).</summary>
        public async Task<ArenaPageResult> OpenPageAsync(string page, IArenaAccount account = null)
        {
            var res = new ArenaPageResult { Page = page };
            if (string.IsNullOrWhiteSpace(page) || page.Any(c => !(char.IsLetterOrDigit(c) || c == '-' || c == ':' || c == '_')))
            { res.ErrorCode = ArenaCodes.BadArguments; res.Message = "not a page: " + page; return res; }
            var s = await Installed();
            if (!s.Installed || s.Exe == null) { res.ErrorCode = ArenaCodes.NotInstalled; res.Message = "SSBU Arena is not installed"; return res; }
            bool v2 = s.Has("page");
            if (!v2 && !page.StartsWith("settings", StringComparison.Ordinal)) { res.ErrorCode = ArenaCodes.BadArguments; res.Message = "Update SSBU Arena to open its " + page + " page from OpenSmash"; return res; }
            string ticket = null;
            if (v2 && account != null && account.SignedIn)
                try { ticket = await account.NewTicketAsync(default); } catch (Exception e) { Say("SSBU Arena: page: no online pass (" + e.Message + "): opened without one"); }
            var args = v2 ? new List<string> { "--page", page, "--opensmash" } : new List<string> { "--page", "settings" };
            if (ticket != null) args.Add("--ticket-stdin");
            var psi = ArenaInstall.StartInfo(s.Exe, args, opt.Environment);
            psi.RedirectStandardInput = ticket != null;
            if (ticket != null) psi.StandardInputEncoding = new UTF8Encoding(false);
            Process p;
            lock (gate) { if (pageProc != null) { res.ErrorCode = ArenaCodes.Busy; res.Message = "an SSBU Arena page is already open"; return res; } }
            try { p = Process.Start(psi); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is IOException) { res.ErrorCode = ArenaCodes.Internal; res.Message = "SSBU-Arena.exe did not start: " + e.Message; return res; }
            lock (gate) pageProc = p;
            Say("SSBU Arena: " + s.Exe + " " + string.Join(" ", args) + " (pid " + p.Id + ")");
            try
            {
                using (p)
                {
                    if (ticket != null) try { p.StandardInput.WriteLine(ArenaTickets.TicketLine(ticket, 2)); p.StandardInput.Flush(); } catch (IOException) { }
                    p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Say("SSBU Arena (stderr): " + e.Data); };
                    p.BeginErrorReadLine();
                    string raw;
                    while ((raw = await p.StandardOutput.ReadLineAsync()) != null)
                    {
                        var l = ArenaLine.Parse(raw);
                        if (l == null) continue;
                        Raise(Line, l);
                        Say("SSBU Arena: " + l.Raw);
                        if (l.Ev == "page" && l.State == "open") res.Opened = true;
                        if (l.Ev == "error") { res.ErrorCode = l.Code; res.Message = l.Msg; }
                    }
                    await p.WaitForExitAsync();
                    try { res.ExitCode = p.ExitCode; } catch { }
                    if (!v2 && res.ErrorCode == null && res.ExitCode == 0) res.Opened = true;      // (0.2.80's window prints no page line)
                    try { if (ticket != null) p.StandardInput.Close(); } catch { }
                }
            }
            finally { lock (gate) pageProc = null; }
            Say("SSBU Arena: page " + res);
            return res;
        }
    }
}
