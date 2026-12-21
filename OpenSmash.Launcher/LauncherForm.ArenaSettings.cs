// SPDX-License-Identifier: GPL-3.0-or-later
// Settings > SSBU Arena: SSBU Arena's own settings, drawn from the schema SSBU-Arena.exe gives (--settings-get, protocol 2:
// OpenSmash.Core.Arena.ArenaSettings) with this page's Setting rows, so a new SSBU Arena setting shows here without an OpenSmash
// release. A change is sent with --settings-set half a second later (several changes together). The tab is shown on Windows
// only, while SSBU Arena is installed or installing.
// Rows the same in both games are shown once, in OpenSmash's own tabs: the server region, the ping and the crash reports
// (marked "also SSBU Arena"; written to both). Since 2026-12-20 also the window, its size, the aspect, Show FPS, the volume,
// the keyboard player and the complete save: OpenSmash's own rows set SSBU Arena's (ArenaShared.Rows); fine-tuning rows
// (ArenaTucked) open in SSBU Arena's own window from "More settings". SSBU Arena's input delay is not shown: Auto is the only one (0.6.0), a fixed
// value saved before is written back to auto (ArenaShared.Fixed: when the settings are read, and before a ranked start). The rows that are pages (Controls and name tags, Replays, Benchmark, Help and logs) open SSBU Arena's window on
// that page only; the actions (check and repair, shaders...) run SSBU-Arena.exe --action with the card's progress.
// With SSBU Arena 0.2.80 (protocol 1) the tab offers only SSBU Arena's own settings window.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core.Arena;

namespace OpenSmash.Launcher
{
    public partial class LauncherForm
    {
        const string ArenaTabName = "SSBU Arena";
        ArenaSettings? _arenaSettings;          // (null: not read yet, or to read again)
        bool _arenaSettingsBusy, _arenaSettingsFailed, _arenaWriting;
        string _arenaSettingsNote = "";         // what the last change did, beside the tab's heading
        readonly Dictionary<string, object> _arenaPending = new();
        System.Windows.Forms.Timer? _arenaSetTimer;
        readonly Dictionary<string, (string Group, string Help)> _arenaRowInfo = new();

        /// <summary>the tab is offered: Windows, and SSBU Arena installed or installing</summary>
        bool ArenaTabOn => _arena != null && OperatingSystem.IsWindows() && _arenaState.Kind != ArenaStateKind.NotSupported
            && (_arenaState.Installed || _arenaState.Kind == ArenaStateKind.Installing);

        /// <summary>(2026-12-20) SSBU Arena's rows that the tab leaves to SSBU Arena's own window ("More settings"): the tab had
        /// about 35 rows, most of them fine-tuning</summary>
        static readonly HashSet<string> ArenaTucked = new(StringComparer.Ordinal)
        {
            "outer_zone", "trigger_threshold", "rumble_strength", "invert_lx", "invert_ly", "invert_rx", "invert_ry",
            "shader_wait", "repair_code", "delete_shaders", "make_stages", "install_codecs", "bench_page",
            "record_arena", "record_local",
        };

        bool IsArenaTab(int tab) => tab >= 0 && tab < _settingsTabs.Length && _settingsTabs[tab].Name == ArenaTabName;

        static bool IsArenaKey(string key) => key.StartsWith("arena:", StringComparison.Ordinal);

        void ArenaTabUpdate(ArenaState before, ArenaState s)
        {
            bool reread = before.Installed != s.Installed || before.Protocol != s.Protocol
                || (before.Kind == ArenaStateKind.Installing && s.Kind != ArenaStateKind.Installing)
                || (!_arenaWriting && s.SettingsRev != null && _arenaSettings != null && _arenaSettings.Rev != null && s.SettingsRev != _arenaSettings.Rev);
            if (reread) _arenaSettings = null;
            ArenaRowsBuild();
        }

        void ArenaSettingsStale()
        {
            _arenaSettings = null;
            _arenaSettingsFailed = false;
            ArenaRowsBuild();
        }

        void ArenaOpenSettingsTab()
        {
            if (!ArenaTabOn) return;
            ArenaRowsBuild();
            GoView("settings");
            ShowSettingsSection(Array.FindIndex(_settingsTabs, t => t.Name == ArenaTabName));
        }

        /// <summary>the schema and the values (about a second); the shared rows set to OpenSmash's values where they differ</summary>
        async Task ArenaLoadSettings()
        {
            if (_arena == null || _arenaSettingsBusy || _arenaState.Kind == ArenaStateKind.Installing) return;
            _arenaSettingsBusy = true;
            Invalidate();
            try
            {
                var got = await _arena.GetSettingsAsync();
                if (got.Ok && !got.NeedsUpdate)
                {
                    if (!_settingsLoaded) ReadSettings();
                    var mine = ArenaShared.Rows.ToDictionary(r => r.OpenSmashKey, r => _iniValues.GetValueOrDefault(r.OpenSmashKey, ""));
                    var want = ArenaShared.Pending(got, mine);
                    if (want.Count > 0)
                    {
                        _arenaWriting = true;
                        try
                        {
                            var r = await _arena.SetSettingsAsync(want);
                            foreach (var (id, value) in ArenaShared.Fixed)
                                if (want.ContainsKey(id))
                                    OpenSmash.Core.Updater.Log(_repo, "SSBU Arena: " + id + " " + got[id]?.ValueText + " -> " + value + (r.Ok && r.Applied.Contains(id) ? "" : " (not applied)") + " (Auto is the only input delay)");
                            if (r.Ok) foreach (var id in r.Applied) if (got[id] is { } row && want.TryGetValue(id, out var v)) row.Value = v;
                            if (r.Rev != null) got.Rev = r.Rev;
                        }
                        finally { _arenaWriting = false; }
                    }
                }
                _arenaSettings = got;
                _arenaSettingsFailed = !got.Ok && !got.NeedsUpdate;
                if (_arenaSettingsFailed) _arenaSettingsNote = UiLocale.Text(ArenaErrorText(got.ErrorName));
            }
            catch (Exception e)
            {
                OpenSmash.Core.Updater.Log(_repo, "SSBU Arena: settings not read: " + e.Message);
                _arenaSettingsFailed = true;
            }
            finally { _arenaSettingsBusy = false; }
            ArenaRowsBuild();
            Invalidate();
        }

        // ---- the rows

        /// <summary>the tab's rows from the state and the schema, put in _settings (key "arena:&lt;id&gt;") with their values</summary>
        void ArenaRowsBuild()
        {
            if (_settings == null || _settingsTabs == null) return;
            var s = _arenaState;
            var rows = new List<Setting>();
            _arenaRowInfo.Clear();
            void Row(Setting set, string group, string help) { rows.Add(set); _arenaRowInfo[set.Key] = (group, help); }

            string about = s.Kind switch
            {
                ArenaStateKind.Installing when s.Progress is { } p => UiLocale.Text(ArenaPhaseText(p.Phase, false)) + (p.Indeterminate ? "" : " " + Math.Floor(p.Percent).ToString("0", CultureInfo.InvariantCulture) + " %"),
                _ => s.Version != null ? "v" + s.Version : "SSBU Arena",
            };
            Row(new Setting { Key = "arena:_about", Label = "SSBU Arena", Values = new[] { "about" }, Labels = new[] { about } }, "", s.InstallDir ?? "");
            var set = _arenaSettings;
            if (s.Kind == ArenaStateKind.Installing)
                Row(new Setting { Key = "arena:_cancel", Label = "Stop the setup", Values = new[] { "cancel" }, Labels = new[] { "Cancel" } }, "",
                    "It goes on where it stopped next time. Its settings show here when it is finished.");
            else if (set == null)
            {
                if (_arenaSettingsFailed) Row(new Setting { Key = "arena:_reread", Label = "Read the settings again", Values = new[] { "read" }, Labels = new[] { "Retry" } }, "", "");
                // (else: reading; the tab asks when it is shown)
            }
            else if (set.NeedsUpdate)
            {
                Row(new Setting { Key = "arena:_open", Label = "SSBU Arena's settings", Values = new[] { "open" }, Labels = new[] { "Open" } }, "",
                    "Update SSBU Arena to change its settings here. Until then they open in its own window.");
                if (s.Kind == ArenaStateKind.UpdateAvailable)
                    Row(new Setting { Key = "arena:_update", Label = "Update SSBU Arena", Values = new[] { "update" }, Labels = new[] { "Update" } }, "", "A few minutes.");
            }
            else if (!set.Ok)
                Row(new Setting { Key = "arena:_reread", Label = "Read the settings again", Values = new[] { "read" }, Labels = new[] { "Retry" } }, "", set.Message ?? "");
            else
            {
                foreach (var g in set.Groups)
                    foreach (var r in g.Items)
                    {
                        if (r.SharedWithOpenSmash != null || r.Type == ArenaSettingType.Unknown) continue;   // (shown once, in Online)
                        if (ArenaShared.OpenSmashKeyOf(r.Id) != null) continue;   // (OpenSmash's own row sets it: window, volume...)
                        if (ArenaShared.IsFixed(r.Id)) continue;   // (the input delay: Auto only since 0.6.0, ArenaShared.Fixed)
                        if (ArenaTucked.Contains(r.Id)) continue;   // (fine-tuning: in SSBU Arena's own window, "More settings")
                        var row = ArenaRowOf(r);
                        if (row != null) Row(row, g.Title ?? g.Id ?? "", r.Type == ArenaSettingType.Path ? r.ValueText ?? "" : r.Help ?? "");
                    }
            }
            if (set != null && set.Ok && !set.NeedsUpdate && set.All.Any(r => ArenaTucked.Contains(r.Id)))
                Row(new Setting { Key = "arena:_open", Label = "More settings", Values = new[] { "open" }, Labels = new[] { "Open" } }, "",
                    "Stick and trigger tuning, shaders and repairs, in SSBU Arena's window.");
            if (s.Installed && s.Kind != ArenaStateKind.Installing)
                Row(new Setting { Key = "arena:_remove", Label = "Remove SSBU Arena", Values = new[] { "remove" }, Labels = new[] { "Remove…" } }, "",
                    "Its folder and files, with or without its saves and replays. OpenSmash stays as it is.");

            _settings = _settings.Where(x => !IsArenaKey(x.Key)).Concat(rows).ToArray();
            ArenaFillValues();

            // the tab: shown or not, its rows
            int at = Array.FindIndex(_settingsTabs, t => t.Name == ArenaTabName);
            bool want = ArenaTabOn;
            if (want != (at >= 0))
            {
                string current = _settingsTabs.Length > 0 ? _settingsTabs[Math.Clamp(_settingsTab, 0, _settingsTabs.Length - 1)].Name : "";
                var tabs = _settingsTabs.ToList();
                if (want)
                {
                    int ctl = tabs.FindIndex(t => t.Name == "Controls");
                    tabs.Insert(ctl >= 0 ? ctl + 1 : tabs.Count, new SettingTab { Name = ArenaTabName, SettingKeys = Array.Empty<string>() });
                }
                else tabs.RemoveAt(at);
                _settingsTabs = tabs.ToArray();
                int now = Array.FindIndex(_settingsTabs, t => t.Name == current);
                _settingsTab = now >= 0 ? now : 0;
                if (_view == "settings") { _openDropdownKey = null; _sel = SectionStart(_settingsTab); }
            }
            at = Array.FindIndex(_settingsTabs, t => t.Name == ArenaTabName);
            if (at >= 0) _settingsTabs[at].SettingKeys = rows.Select(r => r.Key).ToArray();
        }

        /// <summary>one schema row as a Setting: a bool On / Off, a choice its list, a slider a list of steps (about 20), a text a
        /// field, a folder / an action / a page a button</summary>
        static Setting? ArenaRowOf(ArenaSetting r)
        {
            string key = "arena:" + r.Id, label = string.IsNullOrEmpty(r.Label) ? r.Id : r.Label;
            switch (r.Type)
            {
                case ArenaSettingType.Bool:
                    return new Setting { Key = key, Label = label, Values = new[] { "on", "off" }, Labels = new[] { "On", "Off" } };
                case ArenaSettingType.Choice:
                {
                    var v = r.Choices.Select(c => c.Value).ToList();
                    var l = r.Choices.Select(c => string.IsNullOrEmpty(c.Label) ? c.Value : c.Label).ToList();
                    if (r.ValueText is string cur && !v.Contains(cur)) { v.Insert(0, cur); l.Insert(0, cur); }
                    return new Setting { Key = key, Label = label, Values = v.ToArray(), Labels = l.ToArray() };
                }
                case ArenaSettingType.Slider:
                {
                    double min = r.Min ?? 0, max = r.Max ?? 100, step = r.Step is double st && st > 0 ? st : 1;
                    double grid = step * Math.Max(1, Math.Ceiling((max - min) / step / 20));
                    var vals = new List<double>();
                    for (double x = min; x <= max + 1e-9 && vals.Count < 200; x += grid) vals.Add(Math.Round(x, 6));
                    if (vals.Count == 0 || vals[^1] < max) vals.Add(max);
                    if (r.Value is double d && !vals.Contains(d)) { vals.Add(d); vals.Sort(); }
                    string unit = string.IsNullOrEmpty(r.Unit) ? "" : (r.Unit == "%" ? " %" : " " + r.Unit);
                    return new Setting
                    {
                        Key = key, Label = label,
                        Values = vals.Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray(),
                        Labels = vals.Select(x => x.ToString(CultureInfo.InvariantCulture) + unit).ToArray(),
                    };
                }
                case ArenaSettingType.Text:
                    return new Setting { Key = key, Label = label, Text = true };
                case ArenaSettingType.Path:   // (the folder itself is the row's help line)
                    return new Setting { Key = key, Label = label, Values = new[] { "open" }, Labels = new[] { "Open folder" } };
                case ArenaSettingType.Action:
                    return new Setting { Key = key, Label = label, Values = new[] { "run" }, Labels = new[] { "Run" } };
                case ArenaSettingType.Page:
                    return new Setting { Key = key, Label = label, Values = new[] { "open" }, Labels = new[] { "Open" } };
            }
            return null;
        }

        /// <summary>the rows' values (the schema's, or the button's own) in _iniValues, where the page reads them</summary>
        void ArenaFillValues()
        {
            foreach (var set in _settings.Where(x => IsArenaKey(x.Key)))
            {
                if (_arenaPending.ContainsKey(set.Key.Substring(6))) continue;   // (a change not sent yet stays as it was picked)
                var r = _arenaSettings?[set.Key.Substring(6)];
                _iniValues[set.Key] = r == null || set.Values.Length == 1 ? (set.Values.Length > 0 ? set.Values[0] : "")
                    : r.Type == ArenaSettingType.Bool ? (r.BoolValue ? "on" : "off")
                    : r.ValueText ?? "";
            }
        }

        /// <summary>the line under an SSBU Arena row's name: its group, its help (and a locked row's reason)</summary>
        string ArenaHelp(Setting set)
        {
            if (!_arenaRowInfo.TryGetValue(set.Key, out var info)) return "";
            string help = UiLocale.Text(info.Help);
            var r = _arenaSettings?[set.Key.Substring(6)];
            if (r?.Locked is string why) help = UiLocale.Text("Locked") + " (" + why + "). " + help;
            if (info.Group == "") return help;
            string group = UiLocale.Text(info.Group).ToUpperInvariant();
            return help == "" ? group : group + "  ·  " + help;
        }

        /// <summary>the line under a row's name: SettingCatalog's, with the three shared rows marked</summary>
        string SettingHelp(Setting set)
        {
            if (IsArenaKey(set.Key)) return ArenaHelp(set);
            string help = SettingCatalog.Help(set.Key);
            if (ArenaTabOn && ArenaShared.ArenaIdOf(set.Key) != null)
                return UiLocale.Text("ALSO SSBU ARENA") + (help == "" ? "" : "  ·  " + UiLocale.Text(help));
            return help;
        }

        /// <summary>an SSBU Arena row can be changed now (not locked, no setup running, its schema read)</summary>
        bool ArenaRowOn(Setting set)
        {
            if (set.Key is "arena:_about") return true;
            if (set.Key is "arena:_cancel") return _arenaState.Kind == ArenaStateKind.Installing;
            if (_arenaState.Kind == ArenaStateKind.Installing || _arenaSettingsBusy) return false;
            if (set.Key is "arena:_remove" or "arena:_update") return !ArenaPlayBusy && !_arenaState.GameRunning;
            var r = _arenaSettings?[set.Key.Substring(6)];
            return r == null || r.Locked == null;
        }

        /// <summary>a row that is a button, not a list (no arrow drawn)</summary>
        bool ArenaButtonRow(Setting set) => IsArenaKey(set.Key) && set.Values.Length == 1 && !set.Text;

        /// <summary>a click (or Enter) on an SSBU Arena row that acts instead of opening a list: true when handled</summary>
        bool ArenaSettingAction(Setting set)
        {
            if (!IsArenaKey(set.Key) || !ArenaButtonRow(set)) return false;
            if (!ArenaRowOn(set) || _arena == null) return true;
            string id = set.Key.Substring(6);
            switch (id)
            {
                case "_about": GoView("play"); return true;
                case "_cancel": _arena.Cancel(); return true;
                case "_reread": ArenaSettingsStale(); return true;
                case "_open": _ = ArenaOpenPage("settings"); return true;
                case "_update": ArenaUpdate(); return true;
                case "_remove": ArenaRemoveAsk(); return true;
            }
            var r = _arenaSettings?[id];
            if (r == null) return true;
            switch (r.Type)
            {
                case ArenaSettingType.Path:
                    if (r.ValueText is string dir && System.IO.Directory.Exists(dir))
                        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true }); } catch { }
                    return true;
                case ArenaSettingType.Action:
                    if (r.Action != null) { _arenaSettingsNote = ""; _ = ArenaFix(r.Action, thenPlay: false); }
                    return true;
                case ArenaSettingType.Page:
                    if (r.Page != null) _ = ArenaOpenPage(r.Page);
                    return true;
            }
            return true;
        }

        // ---- writing

        /// <summary>a row changed here (WriteSetting / the text field): sent with the others half a second later</summary>
        void ArenaWrite(string key, string value)
        {
            var r = _arenaSettings?[key.Substring(6)];
            if (r == null || _arena == null) return;
            _iniValues[key] = value;
            object v = r.Type == ArenaSettingType.Bool ? value == "on" : value;
            _arenaPending[r.Id] = v;
            _arenaSetTimer ??= new System.Windows.Forms.Timer { Interval = 500 };
            _arenaSetTimer.Tick -= ArenaSetTick;
            _arenaSetTimer.Tick += ArenaSetTick;
            _arenaSetTimer.Stop();
            _arenaSetTimer.Start();
            Invalidate();
        }

        void ArenaSetTick(object? sender, EventArgs e)
        {
            _arenaSetTimer?.Stop();
            _ = ArenaSendPending();
        }

        async Task ArenaSendPending()
        {
            if (_arena == null || _arenaPending.Count == 0) return;
            if (_arenaWriting) { _arenaSetTimer?.Start(); return; }
            var values = new Dictionary<string, object>(_arenaPending);
            _arenaPending.Clear();
            _arenaWriting = true;
            ArenaSettingsResult res;
            try { res = await _arena.SetSettingsAsync(values); }
            catch (Exception e) { res = new ArenaSettingsResult { ErrorCode = ArenaCodes.Internal, ErrorName = "internal_error", Message = e.Message }; }
            finally { _arenaWriting = false; }
            var set = _arenaSettings;
            if (res.Ok && set != null)
            {
                foreach (var id in res.Applied)
                    if (set[id] is { } row && values.TryGetValue(id, out var v))
                        row.Value = row.Type == ArenaSettingType.Slider && double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? n : v;
                if (res.Rev != null) set.Rev = res.Rev;
                if (res.Rejected.Count > 0)
                {
                    var names = res.Rejected.Select(x => UiLocale.Text(set[x.Id]?.Label ?? x.Id) + " (" + x.Why + ")");
                    _arenaSettingsNote = UiLocale.Format("Not changed: {0}", string.Join(", ", names));
                }
                else _arenaSettingsNote = UiLocale.Text(res.Applies == "live" ? "Saved." : "Saved. It applies the next time SSBU Arena starts.");
                if (res.FollowUp.Contains("make-stages") && ArenaAskStages()) _ = ArenaFix("make-stages", thenPlay: false);
            }
            else
            {
                _arenaSettingsNote = res.ErrorCode == ArenaCodes.Busy ? UiLocale.Text("Close SSBU Arena's window to change its settings here.")
                    : UiLocale.Text(ArenaErrorText(ArenaCodes.Name(res.ErrorCode ?? ArenaCodes.Internal)));
                OpenSmash.Core.Updater.Log(_repo, "SSBU Arena: settings not written: " + res);
            }
            ArenaFillValues();   // (a rejected value back to what SSBU Arena keeps)
            Invalidate();
        }

        bool ArenaAskStages() =>
            UiLocale.Message(this, "The black and custom stage backgrounds are made once from your game files (about 240 MB). Make them now?",
                "SSBU Arena", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

        /// <summary>a shared row (region, ping, crash reports) changed in OpenSmash's Online tab: SSBU Arena gets the same value</summary>
        void ArenaSharedChanged(string openSmashKey)
        {
            if (_arena == null || !ArenaTabOn || _arenaState.Protocol < 2 || _arenaState.Kind == ArenaStateKind.Installing) return;
            string value = _iniValues.GetValueOrDefault(openSmashKey, "");
            _ = Task.Run(async () =>
            {
                try
                {
                    var r = await _arena.SetSharedAsync(openSmashKey, value);
                    if (!r.Ok) OpenSmash.Core.Updater.Log(_repo, "SSBU Arena: shared " + openSmashKey + " not written: " + r);
                }
                catch (Exception e) { OpenSmash.Core.Updater.Log(_repo, "SSBU Arena: shared " + openSmashKey + ": " + e.Message); }
            }).ContinueWith(_ => { try { BeginInvoke(new Action(ArenaSettingsStale)); } catch (InvalidOperationException) { } });
        }

        // ---- removing

        async void ArenaRemoveAsk()
        {
            if (_arena == null || !_arenaState.Installed) return;
            if (_arenaState.Protocol < 2 || !_arenaState.Has("uninstall"))
            {
                UiLocale.Message(this, "Update SSBU Arena to remove it from here, or remove its folder.", "SSBU Arena", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // first SSBU Arena's own dry run: the question names exactly the folders it would remove, and the ones it leaves
            // (OPENSMASH_ARENA_REMOVE_DRY_RUN=0: the question with the install folder only, as before)
            ArenaState? dry = null;
            if (Environment.GetEnvironmentVariable("OPENSMASH_ARENA_REMOVE_DRY_RUN") != "0")
            {
                _arenaSettingsNote = "";
                try { dry = await _arena.UninstallAsync(keepSaves: true, dryRun: true); }
                catch (Exception e) { OpenSmash.Core.Updater.Log(_repo, "SSBU Arena: " + e); _arenaNote = e.Message; Invalidate(); return; }
                Invalidate();
                if (dry.Result != "dry_run") return;      // (its error is on the card)
                if (dry.Removed == null || dry.Removed.Length == 0)
                {
                    UiLocale.Message(this, "SSBU Arena found nothing of its own to remove here.", "SSBU Arena", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
            }
            var remove = new TaskDialogButton(UiLocale.Text("Remove"));
            var back = new TaskDialogButton(UiLocale.Text("Cancel"));
            var keep = new TaskDialogVerificationCheckBox(UiLocale.Text("Keep my SSBU Arena saves and replays"), true);
            string text = dry == null
                ? UiLocale.Format("Its folder goes: {0}. OpenSmash, its files and its saves stay as they are.", _arenaState.InstallDir ?? "")
                : ArenaRemovalText(UiLocale.Text("These folders go:"), dry.Removed, null, dry.Left) + "\n\n" + UiLocale.Text("OpenSmash, its files and its saves stay as they are.");
            var page = new TaskDialogPage
            {
                Caption = "SSBU Arena",
                Heading = UiLocale.Text("Remove SSBU Arena?"),
                Text = text,
                Icon = TaskDialogIcon.Warning,
                Buttons = { remove, back },
                DefaultButton = back,
                Verification = keep,
                AllowCancel = true,
            };
            if (TaskDialog.ShowDialog(this, page) != remove) return;
            bool keepSaves = keep.Checked;
            if (!keepSaves && UiLocale.Message(this, "Your SSBU Arena saves and replays are removed too. This cannot be undone. Remove them?",
                    "SSBU Arena", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            _arenaSettingsNote = "";
            ArenaState end;
            try { end = await _arena.UninstallAsync(keepSaves); }
            catch (Exception e) { OpenSmash.Core.Updater.Log(_repo, "SSBU Arena: " + e); _arenaNote = e.Message; Invalidate(); return; }
            // never "everything is gone" when SSBU Arena kept or left folders: say which
            if (end.Result == "removed" && ((end.Kept?.Length ?? 0) > 0 || (end.Left?.Length ?? 0) > 0))
            {
                _arenaNote = UiLocale.Text("SSBU Arena was removed. Some folders stay where they were: see the list.");
                Invalidate();
                UiLocale.Message(this, UiLocale.Text("SSBU Arena was removed, except these folders:") + "\n\n" + ArenaRemovalText(null, null, end.Kept, end.Left),
                    "SSBU Arena", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            Invalidate();
        }

        /// <summary>the folders of an uninstall, at most 10 a list: what goes, what is kept (the saves), what is left as not SSBU Arena's</summary>
        internal static string ArenaRemovalText(string? goesTitle, string[]? goes, string[]? kept, string[]? left)
        {
            var sb = new System.Text.StringBuilder();
            void List(string title, string[]? paths)
            {
                if (paths == null || paths.Length == 0) return;
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(title);
                foreach (string p in paths.Take(10)) sb.Append("\n  ").Append(p);
                if (paths.Length > 10) sb.Append("\n  ").Append(UiLocale.Format("... and {0} more", paths.Length - 10));
            }
            if (goesTitle != null) List(goesTitle, goes);
            List(UiLocale.Text("Kept:"), kept);
            List(UiLocale.Text("Left as they are (not SSBU Arena's files):"), left);
            return sb.ToString();
        }

        // ---- the tab's heading: what the last change did

        void PaintArenaTabNote(Graphics g, float x, float y, float cw, float h)
        {
            string note = _arenaSettingsBusy ? UiLocale.Text("Reading SSBU Arena's settings…")
                : _arenaPending.Count > 0 || _arenaWriting ? UiLocale.Text("Saving…")
                : _arenaSettingsNote;
            if (string.IsNullOrEmpty(note)) return;
            var f = FB(13 * _s);
            float w = Math.Min(cw * 0.6f, Theme.TextWidth(g, note, f, 0, localize: false) + 24 * _s);
            using (var b = new SolidBrush(A(Theme.Bg))) g.FillRectangle(b, x + cw - w, y, w, h);
            Theme.DrawText(g, note, f, A(Theme.Muted), x + cw - w, y, w, h, StringAlignment.Far, localize: false);
        }
    }
}
