using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia.Threading;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// SSBU Arena's settings on OpenSmash's Settings page, through SSBU-Arena.exe's hand-off (docs/ARENA.md 3.4-3.9, protocol 2;
/// OpenSmash.Core.Arena does the talking). There is no tab of its own: each of SSBU Arena's rows is put on the tab and
/// under the heading where the same kind of OpenSmash setting is (Place), tagged "Ranked". A row both games have
/// (ArenaShared.Rows: region, ping, crash reports, window, size, aspect, FPS, volume, keyboard player, complete save) is
/// shown once, as OpenSmash's row (untagged: one setting for both); changing it writes OpenSmash's file and then SSBU Arena's.
///
/// Nothing is written to SSBU Arena when the page reads it: only a change made here is sent (half a second after the last
/// one, together). SSBU Arena's input delay (ArenaShared.Fixed) is not shown: SSBU Arena itself offers only Auto now.
/// </summary>
internal sealed class ArenaLink
{
    public const string Prefix = "arena:";

    readonly ArenaHandoff? _handoff;
    readonly ArenaSettings? _recorded;          // (tests: rows read from a saved --settings-get line, changes not sent)
    readonly Dictionary<string, object> _pending = new();
    readonly DispatcherTimer _flush;
    DateTime _loadedAt = DateTime.MinValue;
    bool _loading, _sending;

    /// <summary>SSBU-Arena.exe's hand-off itself (install, update, remove: the SSBU Arena tab). One for the launcher: a setup
    /// it starts is followed by the same one (a second would see setup.pid and follow it as another launcher's).</summary>
    public ArenaHandoff? Handoff => _handoff;

    /// <summary>SSBU Arena's rows as last read (null: not installed, too old, or not read yet).</summary>
    public ArenaSettings? Settings { get; private set; }

    /// <summary>The rows were read again (new rows, or new values from SSBU Arena's own window or its game's menu).</summary>
    public event Action? Changed;

    /// <summary>What a change, an action or a page did, said later (they run in the background).</summary>
    public event Action<ChangeResult>? Notice;

    /// <summary>(tests) what would have been sent: one JSON object per --settings-set, "action:x", "page:x".</summary>
    public List<string> Sent { get; } = new();

    ArenaLink(ArenaHandoff? handoff, ArenaSettings? recorded)
    {
        _handoff = handoff;
        _recorded = recorded;
        _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _flush.Tick += async (_, _) => { _flush.Stop(); await FlushAsync(); };
    }

    /// <summary>The link for an OpenSmash folder (Windows only). installPathFile: SSBU Arena's install_path.txt, by default
    /// %LOCALAPPDATA%\SSBU Arena\install_path.txt; "off" leaves SSBU Arena out.</summary>
    public static ArenaLink? Create(string root, string? installPathFile)
    {
        if (!OperatingSystem.IsWindows() || installPathFile == "off") return null;
        var options = new ArenaOptions { InstallPathFile = string.IsNullOrWhiteSpace(installPathFile) ? null : Path.GetFullPath(installPathFile) };
        return new ArenaLink(new ArenaHandoff(root, options) { Log = s => Trace.WriteLine(s) }, null);
    }

    /// <summary>(tests) rows from a saved --settings-get line; changes are kept in Sent.</summary>
    public static ArenaLink Recorded(string settingsLine) => new(null, ArenaSettings.Parse(settingsLine));

    public async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            var got = _recorded ?? (_handoff != null ? await _handoff.GetSettingsAsync() : null);
            _loadedAt = DateTime.UtcNow;
            Settings = got is { Ok: true } ? got : null;
            if (got != null && !got.Ok) Trace.WriteLine("SSBU Arena: " + (got.Message ?? got.ErrorName));
            Changed?.Invoke();
        }
        catch (Exception error) { Trace.WriteLine("SSBU Arena: " + error); }
        finally { _loading = false; }
    }

    /// <summary>The window came back to the front: SSBU Arena's own window or game may have changed its settings.</summary>
    public void ReloadIfStale()
    {
        if (_pending.Count > 0 || _sending || _handoff?.Busy == true || DateTime.UtcNow - _loadedAt < TimeSpan.FromSeconds(15)) return;
        _ = LoadAsync();
    }

    public ArenaSetting? Row(string id) => Settings?[id];

    /// <summary>A change is waiting to be sent.</summary>
    public bool HasPending => _pending.Count > 0;

    // ---------------------------------------------------------------- rows for the page

    /// <summary>The tab and the heading a row of SSBU Arena goes under: where OpenSmash keeps the same kind of setting.</summary>
    static (string Tab, string Section) Place(string group, string groupTitle, ArenaSetting s) => s.Id switch
    {
        "deadzone" or "outer_zone" or "trigger_threshold" or "invert_lx" or "invert_ly" or "invert_rx" or "invert_ry"
            => ("Controls", "All controllers"),
        "rumble" or "rumble_strength" => ("Controls", "All controllers"),
        // (the tabs are SettingsLayout's: it places the rows it lists by key, these are where the others go)
        "replays_page" => ("General", "Replays"),
        "bench_page" => ("Graphics", "Quality"),
        "help_page" or "telemetry" or "crash_reports" => ("General", "Privacy"),
        _ => group switch
        {
            "online" => ("Online", "Server"),
            "replays" => ("General", "Replays"),
            "video" => ("Graphics", "Quality"),
            "audio" => ("Audio", ""),
            "controllers" => ("Controls", "Ranked"),
            "saves" => ("General", "Saves"),
            "files" => ("General", "Game files"),
            _ => ("General", groupTitle),
        },
    };

    /// <summary>Whether OpenSmash's own row stands for this one (shown once, for both games).</summary>
    public static bool Shared(ArenaSetting s) =>
        PadRows.ArenaIds.Contains(s.Id) ||   // (the controller settings: PadRows' rows stand for both games)
        ArenaShared.Rows.Any(r => r.ArenaId == s.Id || (s.SharedWithOpenSmash != null && r.Shared == s.SharedWithOpenSmash));

    /// <summary>SSBU Arena's rows that get a row of their own, as SettingSpec (key "arena:" + id).</summary>
    public IEnumerable<SettingSpec> Specs()
    {
        if (Settings == null) yield break;
        foreach (var group in Settings.Groups)
            foreach (var s in group.Items)
            {
                if (Shared(s) || ArenaShared.IsFixed(s.Id) || s.Type == ArenaSettingType.Unknown) continue;
                var (tab, section) = Place(group.Id, group.Title, s);
                var spec = new SettingSpec { Key = Prefix + s.Id, Tab = tab, Section = section, Label = s.Label ?? s.Id, Help = FirstSentence(s.Help) };
                switch (s.Type)
                {
                    case ArenaSettingType.Bool:
                        spec.Values = ["true", "false"]; spec.Labels = ["On", "Off"]; break;
                    case ArenaSettingType.Choice:
                        spec.Values = s.Choices.Select(c => c.Value).ToArray(); spec.Labels = s.Choices.Select(c => c.Label).ToArray(); break;
                    case ArenaSettingType.Slider:
                        spec.Kind = SettingKind.Slider; break;
                    case ArenaSettingType.Text:
                        spec.Kind = SettingKind.Text; break;
                    case ArenaSettingType.Path:
                        spec.Kind = SettingKind.Button; spec.Labels = ["Open folder"];
                        spec.Help = s.ValueText ?? spec.Help; break;
                    case ArenaSettingType.Action:
                        spec.Kind = SettingKind.Button; spec.Labels = ["Start"]; break;
                    case ArenaSettingType.Page:
                        spec.Kind = SettingKind.Button; spec.Labels = ["Open"]; break;
                }
                yield return spec;
            }
    }

    // (SSBU Arena's help can run to a paragraph: the page keeps to the first sentence, like its own rows' help lines)
    static string FirstSentence(string? help)
    {
        if (string.IsNullOrWhiteSpace(help)) return "";
        help = help.Trim();
        int end = help.IndexOf(". ", StringComparison.Ordinal);
        return end > 0 ? help[..(end + 1)] : help;
    }

    public string Value(string id) => Row(id)?.ValueText ?? "";

    public (double Min, double Max, double Step, string Unit) Range(string id) => Row(id) is { } s
        ? (s.Min ?? 0, s.Max ?? 100, s.Step is > 0 ? s.Step.Value : 1, s.Unit ?? "")
        : (0, 100, 1, "%");

    public bool Enabled(string id) => Row(id) is { } s && s.Locked == null;

    /// <summary>For OpenSmash's shared row: what SSBU Arena says when it differs, or why it cannot be changed there.</summary>
    public string Note(string openSmashKey, string openSmashValue)
    {
        if (PadRows.Has(openSmashKey))
        {
            string? theirs = Settings == null ? null : PadRows.FromArena(openSmashKey, Settings);
            if (theirs == null || theirs == openSmashValue) return "";
            string theirShown = openSmashKey.StartsWith("pad_invert_") ? (theirs == "1" ? "On" : "Off") : theirs + " %";
            return "Ranked is set to " + theirShown + ": a change here sets both.";
        }
        string? id = ArenaShared.ArenaIdOf(openSmashKey);
        var s = id == null ? null : Settings?.All.FirstOrDefault(i => i.Id == id || i.SharedWithOpenSmash == id);
        if (s == null) return "";
        if (s.Locked != null) return "Ranked's is fixed: " + s.Locked;
        object? want = ArenaShared.ToArena(openSmashKey, openSmashValue);
        if (want == null) return "Ranked keeps its own: " + s.ValueLabel + ".";
        string wantText = want is bool b ? (b ? "true" : "false") : Convert.ToString(want, CultureInfo.InvariantCulture) ?? "";
        if (wantText == s.ValueText) return "";
        string shown = s.Type == ArenaSettingType.Bool ? (s.BoolValue ? "On" : "Off") : s.ValueLabel;
        return "Ranked is set to " + shown + ": a change here sets both.";
    }

    public bool HasShared(string openSmashKey)
    {
        if (PadRows.Has(openSmashKey)) return Settings != null && PadRows.FromArena(openSmashKey, Settings) != null;
        string? id = ArenaShared.ArenaIdOf(openSmashKey);
        return id != null && Settings?.All.Any(i => i.Id == id || i.SharedWithOpenSmash == id) == true;
    }

    // ---------------------------------------------------------------- changing

    public ChangeResult Set(string id, string value)
    {
        if (Row(id) is not { } s) return new ChangeResult(ChangeState.Refused, "SSBU Arena does not have this setting any more.");
        if (s.Locked != null) return new ChangeResult(ChangeState.Refused, s.Locked);
        object typed = s.Type switch
        {
            ArenaSettingType.Bool => value == "true",
            ArenaSettingType.Slider => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (object)Math.Round(d) : value,
            _ => value,
        };
        s.Value = typed is double n ? n : typed;   // (shown at once; SSBU Arena's answer corrects it if it refuses)
        Queue(s.Id, typed is double whole ? (int)whole : typed);
        return ChangeResult.Saved;
    }

    /// <summary>OpenSmash's own row changed: the same value for SSBU Arena's row, when it has one and can take it.</summary>
    public void SetShared(string openSmashKey, string openSmashValue)
    {
        if (PadRows.Has(openSmashKey))
        {
            foreach (var (arenaId, value) in PadRows.ToArena(openSmashKey, openSmashValue))
            {
                if (Row(arenaId) is not { Locked: null } row) continue;
                // (SSBU Arena's sliders are a little narrower: 0-40, 60-100, 5-95; the nearest it takes)
                object sent = value is int n && row.Type == ArenaSettingType.Slider
                    ? (int)Math.Clamp(n, row.Min ?? n, row.Max ?? n) : value;
                row.Value = sent is int whole ? (double)whole : sent;
                Queue(row.Id, sent);
            }
            return;
        }
        string? id = ArenaShared.ArenaIdOf(openSmashKey);
        var s = id == null ? null : Settings?.All.FirstOrDefault(i => i.Id == id || i.SharedWithOpenSmash == id);
        object? want = s == null || s.Locked != null ? null : ArenaShared.ToArena(openSmashKey, openSmashValue);
        if (s == null || want == null) return;
        s.Value = want is int i ? (double)i : want;
        Queue(s.Id, want);
    }

    void Queue(string id, object value)
    {
        _pending[id] = value;
        _flush.Stop();
        _flush.Start();
    }

    /// <summary>Sends what is waiting (also when the window closes).</summary>
    public async Task FlushAsync()
    {
        _flush.Stop();
        if (_pending.Count == 0 || _sending) return;
        var batch = new Dictionary<string, object>(_pending);
        _pending.Clear();
        if (_handoff == null) { Sent.Add(JsonSerializer.Serialize(batch)); return; }
        _sending = true;
        try
        {
            var r = await _handoff.SetSettingsAsync(batch);
            if (!r.Ok)
            {
                Notice?.Invoke(new ChangeResult(ChangeState.Failed, Why(r.ErrorCode, r.Message)));
                await LoadAsync();
                return;
            }
            if (r.Rejected.Count > 0)
            {
                string names = string.Join(", ", r.Rejected.Select(x => (Row(x.Id)?.Label ?? x.Id) + (x.Why == "game_running" ? " (close SSBU Arena's game first)" : "")));
                Notice?.Invoke(new ChangeResult(ChangeState.Refused, "SSBU Arena did not take: " + names + "."));
                await LoadAsync();
            }
            else if (r.FollowUp.Contains("make-stages"))
                Notice?.Invoke(new ChangeResult(ChangeState.Pending, "SSBU Arena needs its stage backgrounds made once: Game > Game files > Make the stage backgrounds."));
        }
        finally { _sending = false; }
        if (_pending.Count > 0) await FlushAsync();
    }

    static string Why(int? code, string? message) => code switch
    {
        ArenaCodes.Busy => "SSBU Arena's window is open: close it, then change this again.",
        ArenaCodes.GameRunning => "Close SSBU Arena's game, then change this again.",
        ArenaCodes.NotInstalled => "SSBU Arena is not installed any more.",
        _ => "SSBU Arena: " + (message ?? "no answer"),
    };

    /// <summary>A button row of SSBU Arena's: run its action, open its page in SSBU Arena's window, or open its folder.</summary>
    public ChangeResult Run(string id)
    {
        if (Row(id) is not { } s) return new ChangeResult(ChangeState.Refused, "SSBU Arena does not have this any more.");
        switch (s.Type)
        {
            case ArenaSettingType.Path:
                string folder = s.ValueText ?? "";
                if (!Directory.Exists(folder)) return new ChangeResult(ChangeState.Failed, "the folder is not there: " + folder);
                try { Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose(); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
                { return new ChangeResult(ChangeState.Failed, error.Message); }
                return ChangeResult.Saved;
            case ArenaSettingType.Action when s.Action != null:
                if (_handoff == null) { Sent.Add("action:" + s.Action); return ChangeResult.Saved; }
                if (_handoff.Busy) return new ChangeResult(ChangeState.Refused, "SSBU Arena is busy with something else. Try again when it is done.");
                _ = RunActionAsync(s);   // (its progress: a card at the bottom right, Services/Jobs.cs)
                return ChangeResult.Saved;
            case ArenaSettingType.Page when s.Page != null:
                if (_handoff == null) { Sent.Add("page:" + s.Page); return ChangeResult.Saved; }
                _ = OpenPageAsync(s);
                return new ChangeResult(ChangeState.Pending, "Opening " + s.Label + " in SSBU Arena's window.");
        }
        return new ChangeResult(ChangeState.Refused, "This row of SSBU Arena's cannot be changed here.");
    }

    async Task RunActionAsync(ArenaSetting s)
    {
        // (an action that throws work away is asked about first: deleted shaders take minutes to make again)
        if (s.Action!.StartsWith("delete", StringComparison.Ordinal)
            && !await Dialogs.Instance.ConfirmAsync(s.Label + "?", FirstSentence(s.Help), "Delete", danger: true))
            return;
        var job = Jobs.Instance.Start(s.Label, cancel: _handoff!.Cancel);
        void OnProgress(object? sender, ArenaProgress p) => job.Report(p.Title ?? p.Phase ?? "", p.Indeterminate ? null : p.Percent);
        _handoff.Progress += OnProgress;
        try
        {
            var state = await _handoff.RunActionAsync(s.Action);
            if (state.Kind == ArenaStateKind.Error) job.Fail(state.Message ?? "SSBU Arena stopped.");
            else job.Finish();
        }
        catch (Exception error) { job.Fail(error.Message); }
        finally { _handoff.Progress -= OnProgress; }
    }

    async Task OpenPageAsync(ArenaSetting s)
    {
        try
        {
            var r = await _handoff!.OpenPageAsync(s.Page!);
            if (r.ErrorCode != null) Notice?.Invoke(new ChangeResult(ChangeState.Failed, Why(r.ErrorCode, r.Message)));
        }
        catch (Exception error) { Notice?.Invoke(new ChangeResult(ChangeState.Failed, error.Message)); }
        await LoadAsync();   // (the page writes its settings when it closes)
    }
}
