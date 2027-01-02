// Settings > SSBU Arena, there on Windows while SSBU Arena is installed or being set up: its version, its own settings as rows of
// this launcher (SSBU Arena's window is not opened for them), Update and Remove. The rows come from the list SSBU Arena gives
// (OpenSmash.Core.Arena.ArenaSettings), read once in the background and kept: a change shows at once and is sent a moment later
// (MainWindow.Arena.cs). The rows both games share (ArenaShared: region, ping, crash reports, Always use the relay) are set in OpenSmash's tabs.
using System.Globalization;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    const string ArenaTab = "SSBU Arena";

    /// <summary>a row SSBU Arena has too was changed (its key)</summary>
    public event Action<string>? ArenaSharedChanged;

    void AddArenaSettings()
    {
        static Setting Button(string key, string label, string action) => new() { Key = key, Label = label, Action = action };
        _settings =
        [
            .. _settings, new Setting { Key = "arena_about", Label = "Version" }, new Setting { Key = "arena_progress", Label = "Installing" },
            Button("arena_update", "Update SSBU Arena", "arena:update"),
            Button("arena_logs", "Logs", "arena:logfolder"), Button("arena_remove", "Remove SSBU Arena", "arena:remove"), Button("arena_cancel", "Stop the setup", "arena:cancel"),
        ];
    }

    /// <summary>the tab put in, taken out or given the state's rows (each time SSBU Arena's state changes)</summary>
    internal void ArenaSettingsUpdate()
    {
        var s = Arena.State;
        bool setup = s.Kind == ArenaStateKind.Installing;
        string[] rows = !RankedShown || !s.Installed && !setup ? []
            : setup ? ["arena_progress", "arena_cancel"]
            : ["arena_about", .. s.Kind == ArenaStateKind.UpdateAvailable ? ["arena_update"] : Array.Empty<string>(), .. ArenaRowKeys(), "arena_logs", "arena_remove"];
        int at = Array.FindIndex(_settingsTabs, t => t.Name == ArenaTab);
        if ((at < 0 ? [] : _settingsTabs[at].SettingKeys).SequenceEqual(rows)) return;
        string open = _settingsTabs[_settingsTab].Name;
        var shown = GetVisibleSettings(); string? chosen = _sel >= 0 && _sel < shown.Length ? shown[_sel].Key : null;
        var tabs = _settingsTabs.Where(t => t.Name != ArenaTab).ToList();
        if (rows.Length > 0) tabs.Insert(tabs.FindIndex(t => t.Name == "Controls") + 1, new SettingTab { Name = ArenaTab, SettingKeys = rows });
        _settingsTabs = tabs.ToArray();
        int now = Array.FindIndex(_settingsTabs, t => t.Name == open);
        _settingsTab = Math.Max(0, now);
        if (CurrentView == "settings" && now < 0 && _settingsOpen) CloseSettingsPage();
        if (CurrentView != "settings") return;
        // (this happens by itself, when SSBU Arena was looked at in the background: the row that was chosen stays
        // chosen, and its list, the scrolling and what is held stay as they are)
        int same = !_settingsOpen || now < 0 || chosen == null ? -1 : Array.FindIndex(GetVisibleSettings(), s => s.Key == chosen);
        if (same >= 0) _sel = same; else { _openDropdownKey = null; _editRow = null; _settingsScroll = 0; _sel = SectionStart(_settingsTab); }
    }

    // ---- SSBU Arena's own settings

    static bool IsArenaRow(string key) => key.StartsWith("arena:");
    /// <summary>a row of SSBU Arena's own was changed here (its id and new value)</summary>
    public event Action<string, object>? ArenaRowChanged;

    const string ArenaFiles = "Files";
    // The rows in this launcher's words, in the order of the page. What SSBU Arena adds later comes after them in its own words.
    static readonly (string Id, string Section, string Label, string Help)[] ArenaWords =
    [
        ("record_ranked", "Save replays", "Ranked matches", "Also matches by code."),
        ("record_rooms", "Save replays", "Online rooms", ""),
        ("record_local", "Save replays", "Local matches", ""),
        ("window", "Window", "Window mode", ""),
        ("window_size", "Window", "Window size", ""),
        ("aspect", "Window", "Aspect ratio", ""),
        ("resolution_scale", "Window", "Resolution scale", "Lower to help weaker graphics cards hold 60 FPS."),
        ("fps", "Window", "Show FPS", ""),
        ("volume", "Game", "Volume", ""),
        ("stage_bg", "Game", "Stage background", "On the six competitive stages. Only you see it."),
        ("shader_load", "Game", "Shader loading", "Each match uses about 3 GB less memory."),
        ("shader_wait", "Game", "Shader wait", ""),
        ("complete_save", "Game", "Everything unlocked", "Challenges, music, Mii outfits and movies."),
        ("keyboard", "Controllers", "Keyboard player", ""),
        ("deadzone", "Controllers", "Dead zone", ""),
        ("outer_zone", "Controllers", "Outer zone", ""),
        ("trigger_threshold", "Controllers", "Trigger press at", "Lower it for a lighter shield press."),
        ("rumble", "Controllers", "Vibration", ""),
        ("gc_switch", "Controllers", "GameCube feel", "Switch: sticks and triggers as on the console."),
        ("invert_lx", "Controllers", "Invert left stick sideways", ""), ("invert_ly", "Controllers", "Invert left stick up/down", ""),
        ("invert_rx", "Controllers", "Invert right stick sideways", ""), ("invert_ry", "Controllers", "Invert right stick up/down", ""),
        ("repair_files", ArenaFiles, "Check and repair", "Missing or changed game files are made again."),
        ("delete_shaders", ArenaFiles, "Reset shaders", "For wrong pictures after a driver update. They are then prepared again."),
        ("benchmark", ArenaFiles, "60 FPS benchmark", "Verify 60 FPS for Ranked and automatically test lighter settings if needed."),
    ];
    static readonly Dictionary<string, string[]> ArenaChoiceWords = new()
    {
        ["stage_bg"] = ["Original", "Black", "Custom"], ["shader_load"] = ["Automatic", "At start", "Each match"], ["gc_switch"] = ["Switch", "Arena"],
    };
    // Not shown: what is not there yet (Battle Arena), what runs by itself or is offered when it is needed, and the pages that are not settings.
    static readonly HashSet<string> ArenaUnlisted = ["record_arena", "repair_code", "prepare_shaders", "make_stages", "install_codecs", "saves_folder"];
    // Rarely right to change: listed only where the player once changed them, so that they can be put back.
    static readonly Dictionary<string, string> ArenaRare = new() { ["shader_wait"] = "auto", ["invert_lx"] = "false", ["invert_ly"] = "false", ["invert_rx"] = "false", ["invert_ry"] = "false" };

    ArenaSettings? _arenaRows; string[] _arenaRowKeys = []; readonly Dictionary<string, string> _arenaSections = [];
    string[] ArenaRowKeys() => _arenaRowKeys;

    /// <summary>SSBU Arena's list and its values (null: none read, only its version, Update and Remove)</summary>
    internal void ArenaRowsRead(ArenaSettings? read)
    {
        if (read is { Ok: false } or { NeedsUpdate: true }) read = null;
        _arenaRows = read; _arenaSections.Clear();
        var rows = new List<(int At, Setting Row)>();
        foreach (var group in read?.Groups ?? [])
            foreach (var r in group.Items)
            {
                bool here = ArenaShared.OpenSmashKeyOf(r.Id) is { } shared && _settings.Any(s => s.Key == shared);
                if (here || ArenaShared.IsFixed(r.Id) || ArenaUnlisted.Contains(r.Id) || r.Locked != null) continue;
                if (ArenaRare.TryGetValue(r.Id, out string? usual) && r.ValueText == usual && !_arenaRowKeys.Contains("arena:" + r.Id)) continue;
                if (r.Id == "rumble_strength" && read!["rumble"] != null) continue;   // (in Vibration's list)
                int at = Array.FindIndex(ArenaWords, w => w.Id == r.Id);
                if (((r.Id == "rumble" ? ArenaVibration(read!) : null) ?? ArenaRow(r, at < 0 ? r.Label : ArenaWords[at].Label)) is not { } row) continue;
                _arenaSections[row.Key] = at < 0 ? group.Title ?? "" : ArenaWords[at].Section;
                rows.Add((at < 0 ? ArenaWords.Length : at, row));
            }
        // (a new row stays with its section, and a section's rows together; Files is the last one: Logs and Remove follow it)
        string[] sections = rows.OrderBy(r => r.At).Select(r => _arenaSections[r.Row.Key]).Distinct().OrderBy(s => s == ArenaFiles).ToArray();
        var ordered = rows.OrderBy(r => Array.IndexOf(sections, _arenaSections[r.Row.Key])).ThenBy(r => r.At).Select(r => r.Row).ToArray();
        _settings = [.. _settings.Where(s => !IsArenaRow(s.Key)), .. ordered];
        _arenaRowKeys = ordered.Select(r => r.Key).ToArray();
        ArenaFillValues(); ArenaSettingsUpdate(); InvalidateVisual();
    }

    static Setting? ArenaRow(ArenaSetting r, string label)
    {
        string key = "arena:" + r.Id; string[]? words = ArenaChoiceWords.GetValueOrDefault(r.Id);
        return r.Type switch
        {
            ArenaSettingType.Bool => new() { Key = key, Label = label, Values = ["true", "false"], Labels = words ?? ["On", "Off"] },
            ArenaSettingType.Choice => new()
            {
                Key = key, Label = label, Values = r.Choices.Select(c => c.Value).ToArray(),
                Labels = words?.Length == r.Choices.Count ? words : r.Choices.Select(c => c.Label ?? c.Value).ToArray(),
            },
            ArenaSettingType.Slider when r.Max > r.Min => new() { Key = key, Label = label, Slider = true, Min = (int)r.Min!, Max = (int)r.Max!, Step = Math.Max(1, (int)(r.Step ?? 1)) },
            ArenaSettingType.Action when r.Action != null => new() { Key = key, Label = label, Action = "arena:do:" + r.Action },
            _ => null,   // (a page of its window, a folder, or a kind of row this launcher does not know)
        };
    }

    // Vibration is one row whose list has Off and the strengths: SSBU Arena keeps a switch and a strength (0 to 200, by 5).
    const string ArenaVibrationKey = "arena:rumble";
    static Setting? ArenaVibration(ArenaSettings read)
    {
        if (read["rumble_strength"] is not { Type: ArenaSettingType.Slider } strength) return null;
        var levels = new SortedSet<int> { 50, 100, 150, 200 };
        if (int.TryParse(strength.ValueText, out int own) && own > 0) levels.Add(own);   // (one set in SSBU Arena's window)
        return new() { Key = ArenaVibrationKey, Label = "Vibration", Values = ["off", .. levels.Select(l => l.ToString())], Labels = ["Off", .. levels.Select(l => l + "%")] };
    }
    string? ArenaVibrationValue() => _arenaRows?["rumble_strength"]?.ValueText is not { } strength ? null : _arenaRows["rumble"]?.ValueText != "true" || strength == "0" ? "off" : strength;

    void ArenaFillValues()
    {
        foreach (string key in _arenaRowKeys) if (_arenaRows?[key[6..]]?.ValueText is { } value) _iniValues[key] = value;
        if (_arenaRowKeys.Contains(ArenaVibrationKey) && ArenaVibrationValue() is { } vibration) _iniValues[ArenaVibrationKey] = vibration;
    }

    void ArenaRowSet(string key, string value)
    {
        if (_arenaRows?[key[6..]] is not { } row || row.ReadOnly || !ArenaSettingOn(key)) { ArenaFillValues(); InvalidateVisual(); return; }
        if (key == ArenaVibrationKey && _arenaRows["rumble_strength"] is { } strength)
        {
            if (value != "off") ArenaSend(strength, value);   // (Off keeps the strength for the next time)
            ArenaSend(row, value != "off" ? "true" : "false");
            _iniValues[key] = value; InvalidateVisual(); return;
        }
        _iniValues[key] = value; InvalidateVisual();
        ArenaSend(row, value);
    }

    void ArenaSend(ArenaSetting row, string value)
    {
        object now = row.Type == ArenaSettingType.Bool ? value == "true" : row.Type == ArenaSettingType.Slider ? (double)int.Parse(value) : value;
        if (row.ValueText == value) return;
        row.Value = now; ArenaRowChanged?.Invoke(row.Id, now);
    }

    // The name over each section's first row, as SettingCatalog.Headings gives it for OpenSmash's own rows.
    string[] ArenaHeadings(string[] keys)
    {
        string Section(string key) => key is "arena_logs" or "arena_remove" && _arenaRowKeys.Length > 0 ? ArenaFiles : _arenaSections.GetValueOrDefault(key, "");
        return keys.Select((k, i) => i > 0 && Section(k) == Section(keys[i - 1]) ? "" : Section(k)).ToArray();
    }

    string ArenaSettingHelp(string key)
    {
        var s = Arena.State;
        if (IsArenaRow(key)) return ArenaWords.FirstOrDefault(w => "arena:" + w.Id == key) is { Id: not null } known ? known.Help : _arenaRows?[key[6..]]?.Help ?? "";
        switch (key)
        {
            case "arena_about" or "arena_progress":
                if (s.Kind != ArenaStateKind.Installing) return s.InstallDir ?? "";
                return s.Progress is not { } p ? "" : UiLocale.Text(ArenaText.Phase(p.Phase, false));
            case "arena_update": return "A few minutes.";
            case "arena_logs": return "The folder with SSBU Arena's logs.";
            case "arena_remove": return "Its folder and files, with or without its saves and replays. OpenSmash stays as it is.";
            case "arena_cancel": return "It goes on where it stopped next time.";
            default: return "";
        }
    }

    bool ArenaSettingOn(string key) => key is "arena_about" or "arena_progress" or "arena_cancel" or "arena_logs" || !Arena.PlayBusy && !Arena.State.GameRunning;

    string ArenaAbout() => Arena.State is { Kind: ArenaStateKind.Installing } s
        ? s.Progress is { Indeterminate: false } p ? Math.Floor(p.Percent).ToString("0", CultureInfo.InvariantCulture) + "%" : "\u2026"
        : Arena.State.Version is { } version ? "v" + version : "";

    string ArenaSettingButton(string key) => key switch { "arena_about" or "arena_progress" => ArenaAbout(), "arena:repair_files" => "Check", "arena:delete_shaders" => "Reset", _ when IsArenaRow(key) => "Start", "arena_update" => "Update", "arena_logs" => "Open", "arena_remove" => "Remove\u2026", _ => "Cancel" };

    /// <summary>OpenSmash's values of the rows SSBU Arena has too, by OpenSmash's keys</summary>
    internal Dictionary<string, string> ArenaSharedValues()
    {
        if (!_settingsLoaded) LoadSettings();
        var values = ArenaShared.Rows.Where(r => _iniValues.ContainsKey(r.OpenSmashKey)).ToDictionary(r => r.OpenSmashKey, r => _iniValues[r.OpenSmashKey]);
        if (Project != null && values.GetValueOrDefault("region") == OpenSmash.Core.ServerRegion.Auto) values["region"] = OpenSmash.Core.OnlineSettings.RegionShown(Project.Root);   // (Closest: the region OpenSmash plays on)
        if (!RoomsAsked) values.Remove("rooms_relay");   // (not asked yet: SSBU Arena stays on the relay by itself)
        return values;
    }

    /// <summary>the player answered whether rooms may be direct (OnlineSettings.RoomsAsked); true with no install to ask for</summary>
    internal bool RoomsAsked => Project == null || OpenSmash.Core.OnlineSettings.RoomsAsked(Project.ConfigFile(OpenSmash.Core.OnlineSettings.RoomsRelayFile));

    /// <summary>OpenSmash's game goes online on the official servers with these settings (a room of one's own is not asked about)</summary>
    internal bool OnOfficialServers { get { if (Project != null && !_settingsLoaded) LoadSettings(); return OpenSmash.Core.OnlineSettings.OfficialServer(_iniValues.GetValueOrDefault("lobby", "offline")); } }

    /// <summary>the answer, written for the game. One that cannot be saved is no answer: false, and both games stay on the relay.</summary>
    internal bool AnswerRooms(bool relay)
    {
        string value = relay ? "on" : "off";
        try { if (Project == null) return false; SetFirstLine(Project.ConfigFile(OpenSmash.Core.OnlineSettings.RoomsRelayFile), value); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        if (_settingsLoaded) { _iniValues["rooms_relay"] = value; _settingsStamp = SettingsFilesStamp(); }
        InvalidateVisual();
        return true;
    }

    /// <summary>which folders go, then what to do with the saves (removing those is asked once more)</summary>
    internal void ArenaAskRemove(string folders, Action<bool> remove) => Ask(new Prompt
    {
        Title = "Remove SSBU Arena?", Body = folders + "\n\n" + UiLocale.Text("OpenSmash, its files and its saves stay as they are."),
        Yes = "Keep saves", Mid = "Remove everything", No = "Cancel", OnYes = () => remove(true),
        OnMid = () => Ask(new Prompt
        {
            Title = "Remove SSBU Arena?", Body = "Your SSBU Arena saves and replays are removed too. This cannot be undone. Remove them?",
            Yes = "Remove everything", No = "Cancel", OnYes = () => remove(false),
        }),
    });

    /// <summary>a black or custom stage background needs pictures made from the game files, once</summary>
    internal void ArenaAskStages(Action make) => Ask(new Prompt { Title = "Make the stage backgrounds?", Body = "They are made once from your game files (about 240 MB).", Yes = "Make them", No = "Later", OnYes = make });

    /// <summary>Settings, open on SSBU Arena's page</summary>
    internal void OpenArenaSettings()
    {
        if (CurrentView != "settings") Navigate("settings");
        int at = Array.FindIndex(_settingsTabs, t => t.Name == ArenaTab);
        if (at >= 0) OpenSettingsPage(at);
    }

    void Ask(Prompt prompt) { _modal = prompt; UpdateNativeControls(); InvalidateVisual(); }
}
