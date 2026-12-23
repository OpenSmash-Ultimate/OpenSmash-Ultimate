using System.Diagnostics;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;

namespace OpenSmash.Launcher2.Services;

public enum RowKind { Choice, Switch, Slider, Text, Button }

public enum ChangeState { Saved, Pending, Refused, Failed }

/// <summary>What a change did: written; kept here until something else is filled in (a private lobby's code); refused
/// (the game is running); or failed (the file could not be written).</summary>
public sealed record ChangeResult(ChangeState State, string? Message = null)
{
    public static readonly ChangeResult Saved = new(ChangeState.Saved);
}

/// <summary>
/// The Settings page's values and how they are read and written, with no window code. The rows themselves (tab, name,
/// choices, help) are OpenSmash.Launcher/SettingCatalog.cs, shared with the other launchers.
///
/// This is OpenSmash.Avalonia's ReadSettings / WriteSettingsFiles / ChangeSetting (Visuals/SettingsDefinitions.cs,
/// ClassicDetails.cs, ThemePresetControls.cs) moved out of the drawing code, plus the Windows launcher's Privacy and
/// save rows (LauncherForm.cs). It writes the same files the same way (OpenSmash.Core.IniFile: comments, unknown keys
/// and line ends kept), and only the keys changed here, because the game's own settings menu writes the same files.
///
/// Three kinds of row, on one page: the catalog's; display.ini's settings only the game's menu had (ExtraRows); and SSBU
/// Arena's, read from SSBU-Arena.exe (ArenaLink, keys "arena:" + its id), each placed among OpenSmash's rows of the same
/// kind. A row both games have is OpenSmash's row, and a change to it is sent to SSBU Arena too.
/// The Yuzu room's password is not a row: it is asked for when a room is joined, and never written. Nor is the input
/// delay (online_delay): it is automatic now.
/// </summary>
internal sealed class SettingsService
{
    public string Root { get; }

    readonly Dictionary<string, string> _values = new();
    readonly HashSet<string> _changed = new();
    readonly Dictionary<string, (string[] Values, string[]? Labels)> _choices = new();
    readonly List<SettingSpec> _rows = new();
    readonly Dictionary<string, SettingSpec> _specs = new();
    DateTime _stamp;

    public SettingsService(string root, ArenaLink? arena = null)
    {
        Root = root;
        // (Yuzu room is a Windows launcher's choice: tools/yuzu_client.ps1; its password is asked for when joining.
        // Input delay is not a row: it is automatic, not set by hand any more)
        _rows.AddRange(SettingCatalog.All.Where(s => s.Key is not ("room_password" or "online_delay")
                                                     && (OperatingSystem.IsWindows() || !s.Key.StartsWith("room_"))));
        ExtraRows.InsertInto(_rows);
        PadRows.InsertInto(_rows);
        _rows.RemoveAll(r => r.Key == "remap");   // (the buttons are on the Controls tab itself: ViewModels/RemapViewModel.cs)
        // (Calibrate sticks heads the sticks' own rows; a copy, as SettingCatalog is the other launchers' too)
        if (_rows.FindIndex(r => r.Key == "sticks") is var at and >= 0 && _rows.Any(r => r.Key == "pad_deadzone"))
        {
            var sticks = AdvancedRows.Copy(_rows[at]);
            sticks.Section = "Sticks and triggers";
            _rows.RemoveAt(at);
            _rows.Insert(_rows.FindIndex(r => r.Key == "pad_deadzone"), sticks);
        }
        AdvancedRows.MoveInto(_rows);
        foreach (var row in _rows) { _specs[row.Key] = row; _choices[row.Key] = (row.Values, row.Labels); }
        var languages = UiText.Languages;
        _choices["ui_language"] = (languages.Select(l => l.Code).ToArray(), languages.Select(l => l.Name).ToArray());
        _choices["lobby"] = LobbyChoices(hosting: false);
        Read();
        if (arena != null)
        {
            Arena = arena;
            arena.Changed += ArenaRowsChanged;
            arena.Notice += result => Notice?.Invoke(result);
        }
    }

    /// <summary>Every row this launcher can show, by tab and heading (Listed says which are shown now).</summary>
    public IReadOnlyList<SettingSpec> Rows => _rows;

    /// <summary>The rows changed: SSBU Arena's were read (again).</summary>
    public event Action? RowsChanged;

    /// <summary>Something done in the background (an SSBU Arena change, action or page) has something to say.</summary>
    public event Action<ChangeResult>? Notice;

    public ArenaLink? Arena { get; }

    void ArenaRowsChanged()
    {
        foreach (var old in _rows.Where(r => r.Key.StartsWith(ArenaLink.Prefix)).ToList()) { _rows.Remove(old); _specs.Remove(old.Key); }
        foreach (var spec in Arena!.Specs())
        {
            AdvancedRows.Place(spec);
            // (after the last row under the same heading of the same tab; else at the end of the tab)
            int at = _rows.FindLastIndex(r => r.Tab == spec.Tab && r.Section == spec.Section);
            if (at < 0) at = _rows.FindLastIndex(r => r.Tab == spec.Tab);
            _rows.Insert(at + 1, spec);
            _specs[spec.Key] = spec;
            _choices[spec.Key] = (spec.Values, spec.Labels);
        }
        RowsChanged?.Invoke();
    }

    static string ArenaId(string key) => key[ArenaLink.Prefix.Length..];
    static bool IsArena(string key) => key.StartsWith(ArenaLink.Prefix, StringComparison.Ordinal);

    /// <summary>The little tag by a row's name: "Ranked" for a row only ranked (SSBU Arena) has. A row both have is not
    /// tagged: one setting for both is the rule, and its help says so when ranked's side differs (ArenaLink.Note).</summary>
    public string Badge(string key) => IsArena(key) ? "Ranked" : "";

    /// <summary>What a shared row's SSBU Arena side says when it differs ("" otherwise).</summary>
    public string Note(string key) =>
        Arena != null && !IsArena(key) && Arena.HasShared(key) ? Arena.Note(key, Value(key)) : "";

    /// <summary>A slider's range, step and unit.</summary>
    public (double Min, double Max, double Step, string Unit) Range(string key) =>
        IsArena(key) && Arena != null ? Arena.Range(ArenaId(key)) : PadRows.Has(key) ? PadRows.Range(key) : (0, 100, 1, "%");

    public IReadOnlyList<ThemePreset> Themes { get; } = ThemePresets.BuiltIns();

    // ---------------------------------------------------------------- reading

    public string Value(string key)
    {
        if (IsArena(key)) return Arena?.Value(ArenaId(key)) ?? "";
        if (_values.TryGetValue(key, out var v)) return v;
        var (values, _) = Choices(key);
        return values.Length > 0 && Kind(key) is RowKind.Choice or RowKind.Switch ? values[0] : "";
    }

    public (string[] Values, string[]? Labels) Choices(string key) =>
        _choices.TryGetValue(key, out var c) ? c : (Array.Empty<string>(), null);

    public static RowKind Kind(SettingSpec spec) => spec.Kind switch
    {
        SettingKind.Text => RowKind.Text,
        SettingKind.Slider => RowKind.Slider,
        SettingKind.Button => RowKind.Button,
        _ => spec.Values.Length == 2 && spec.Labels is { Length: 2 } l && l[0] == "On" && l[1] == "Off" ? RowKind.Switch : RowKind.Choice,
    };

    RowKind Kind(string key) => _specs.TryGetValue(key, out var spec) ? Kind(spec) : RowKind.Choice;

    string Lobby => _values.GetValueOrDefault("lobby", OnlineSettings.Official);
    bool RegionOverride => OfficialLobby.Override(Root) != null;

    static readonly string[] OnlineKeys = ["code", "server", "direct", "region", "name", "net_ping", "online_delay", "room_server", "room_nickname", "room_format"];

    /// <summary>Whether the row is on the page at all (a lobby choice leaves out the rows it does not use).</summary>
    public bool Listed(string key) => key switch
    {
        _ when OnlineKeys.Contains(key) => OnlineSettings.Listed(key, Lobby, RegionOverride),
        "aspect" or "view" => !OperatingSystem.IsMacOS(),   // (the wider shapes are not on macOS yet: gpu_display.c)
        "preload_shaders" => !OperatingSystem.IsMacOS(),    // (Metal makes its own cache as the game plays: nothing to compile)
        _ => true,
    };

    /// <summary>Whether a listed row can be changed (Offline dims Your name, Show ping and Input delay; a row that only
    /// matters with another setting is dimmed without it).</summary>
    public bool Enabled(string key) => key switch
    {
        _ when IsArena(key) => Arena?.Enabled(ArenaId(key)) == true,
        _ when OnlineKeys.Contains(key) => OnlineSettings.Shown(key, Lobby, RegionOverride),
        "view" => Value("aspect") != "16:9",
        "motion" => Value("frame_rate") != "60",
        _ => true,
    };

    /// <summary>Re-reads the files when the game's menu or an editor changed them since this page read or wrote them.
    /// A change made here and not written yet (a private lobby still without its code) is kept.</summary>
    public bool ReloadIfChanged()
    {
        if (Stamp() == _stamp) return false;
        var pending = _changed.ToDictionary(k => k, k => _values.GetValueOrDefault(k, ""));
        Read();
        foreach (var (key, value) in pending) { _values[key] = value; _changed.Add(key); }
        return true;
    }

    string Config(string name) => ProjectFolder.ConfigFile(Root, name);
    string ConfigDir(string name) => Path.Combine(Root, "config", name);

    static readonly string[] DisplayKeys = ["window", "width", "height", "pacing", "render_scale", "gpu", "hide_cursor", "overlay", "net_ping", "volume"];

    void Read()
    {
        _values.Clear();
        _changed.Clear();
        foreach (var row in _rows) _choices[row.Key] = row.Key is "ui_language" or "lobby" ? _choices[row.Key] : (row.Values, row.Labels);

        string display = Config("display.ini"), pads = Config("controllers.ini"), launcherIni = Config("launcher.ini");
        // (a value the files do not have is the game's own default: SettingDefaults.cs, checked against the runtime)
        string D(string key) => IniFile.Value(display, "", key) ?? SettingDefaults.Of(key);

        _values["ui_language"] = D("ui_language");
        UiText.Select(_values["ui_language"]);
        foreach (string key in DisplayKeys) _values[key] = D(key);
        foreach (string key in ExtraRows.Keys) _values[key] = (IniFile.Value(display, "", key) ?? ExtraRows.Default(key)).Trim();
        _values["window_size"] = _values["width"] + "x" + _values["height"];
        _values["renderer"] = SettingDefaults.Renderer(D("renderer"));
        _values["language"] = SettingDefaults.Language(D("language"));
        _values["aspect"] = D("aspect").Trim();
        string delayFile = Config("online_delay.txt");
        _values["online_delay"] = SettingDefaults.OnlineDelay(File.Exists(delayFile) ? IniFile.FirstLine(delayFile) : SettingDefaults.OfFile("online_delay.txt"));
        foreach (string key in new[] { "keyboard_player", "background" })
            _values[key] = IniFile.Value(pads, "general", key) ?? SettingDefaults.Of(key);
        PadRows.Read(pads, _values);

        // online_server.txt is the truth (the game's menu writes it too); launcher.ini only remembers the code and the
        // server typed here, for when that choice is picked again.
        string serverFile = Config("online_server.txt");
        string line = File.Exists(serverFile) ? IniFile.FirstLine(serverFile) : "";
        bool unset = string.IsNullOrWhiteSpace(line);
        if (unset) line = OnlineSettings.Official;
        var (lobby, code, server) = SettingDefaults.LobbyFromLine(line);
        _values["lobby"] = lobby;
        _values["code"] = code != "" || lobby == "host" ? code : IniFile.Value(launcherIni, "opensmash", "code") ?? "";
        string savedServer = IniFile.Value(launcherIni, "opensmash", "server") ?? "";
        if (SettingDefaults.MeansPublicLobby(savedServer)) savedServer = "";   // (issue #389: an old public lobby)
        _values["server"] = server != "" ? server : savedServer;
        if (File.Exists(serverFile) && SettingDefaults.IsOldLobbyLine(line))
            TryWrite(() => IniFile.SetFirstLine(serverFile, SettingDefaults.LineFromLobby(lobby, code, server)));
        string directFile = Config("online_direct.txt");
        string direct = File.Exists(directFile) ? IniFile.FirstLine(directFile) : SettingDefaults.OfFile("online_direct.txt");
        _values["direct"] = direct.StartsWith("off", StringComparison.OrdinalIgnoreCase) ? "off" : "on";
        _values["name"] = IniFile.FirstLine(Config("online_name.txt"));
        _values["region"] = OnlineSettings.RegionShown(Root);

        _values["reports"] = FileSaysOff(SetupReport.CrashSettingFile) ? "off" : "on";
        _values["setup_reports"] = SetupReport.SettingOn(Root) ? "on" : "off";
        _values["telemetry"] = PerfReport.Enabled(Root) ? "on" : "off";
        _values["complete_save"] = CompleteSave.SettingOn(Root) ? "on" : "off";
        _values["unlock_fighters"] = CompleteSave.UnlockSettingOn(Root) ? "on" : "off";

        // (what the lobby choice does not use, reset; an unset line is written below as the official lobby)
        OnlineSettings.Normalize(_values);
        if (unset) _changed.Add("lobby");
        _choices["lobby"] = LobbyChoices(hosting: lobby == "host");

        // Yuzu room (Windows): launcher.ini's online_mode says it is the choice, online_server.txt keeps the game's line;
        // the room is config/yuzu_client.json (shared with tools/yuzu_client.ps1).
        if (OperatingSystem.IsWindows())
        {
            if (OnlineSettings.RoomModeSaved(launcherIni)) _values["lobby"] = OnlineSettings.YuzuRoom;
            YuzuRoomSettings room;
            try { room = YuzuRoomSettings.Load(Root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            { room = new YuzuRoomSettings(); }
            _values["room_server"] = room.Server;
            _values["room_nickname"] = room.Nickname;
            _values["room_format"] = room.Profile;
        }

        // (a value typed by hand that a list lacks is shown as it is)
        foreach (string key in new[] { "gpu", "language", "aspect", "render_scale", "overlay_scale", "frame_rate", "latency" }) KeepTyped(key, append: true);
        KeepTyped("window_size", append: false);

        ReadTheme(launcherIni);
        _stamp = Stamp();
        if (_changed.Count > 0) TryWrite(Write);
    }

    void KeepTyped(string key, bool append)
    {
        var (values, labels) = _choices[key];
        string v = _values.GetValueOrDefault(key, "");
        if (v == "" || values.Contains(v)) return;
        string label = key == "window_size" ? v.Replace("x", " × ") : v;
        _choices[key] = append
            ? (values.Append(v).ToArray(), labels?.Append(label).ToArray())
            : (values.Prepend(v).ToArray(), labels?.Prepend(label).ToArray());
    }

    (string[], string[]?) LobbyChoices(bool hosting)
    {
        var spec = SettingCatalog.Get("lobby");
        var keep = spec.Values.Select((v, i) => (v, i)).Where(p => hosting || p.v != "host").ToArray();
        var values = keep.Select(p => p.v).ToList();
        var labels = keep.Select(p => spec.Labels![p.i]).ToList();
        if (OperatingSystem.IsWindows())
        {
            int at = Math.Max(0, values.IndexOf("offline"));   // (before Offline, as in the Windows launcher)
            values.Insert(at, OnlineSettings.YuzuRoom);
            labels.Insert(at, "Yuzu room");
        }
        return (values.ToArray(), labels.ToArray());
    }

    bool FileSaysOff(string name)
    {
        try { string f = ConfigDir(name); return File.Exists(f) && File.ReadAllText(f).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    static readonly string[] StampFiles = ["display.ini", "controllers.ini", "online_server.txt", "online_direct.txt", "online_name.txt", "online_delay.txt", "launcher.ini"];

    DateTime Stamp()
    {
        var newest = DateTime.MinValue;
        var paths = StampFiles.Select(Config).Concat(new[]
        {
            ServerRegion.SettingFile, ServerRegion.AutoFile, SetupReport.CrashSettingFile, SetupReport.SettingFile, "yuzu_client.json",
        }.Select(ConfigDir));
        foreach (string path in paths)
        {
            try { if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > newest) newest = File.GetLastWriteTimeUtc(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return newest;
    }

    // ---------------------------------------------------------------- theme (launcher.ini [theme])

    static readonly (string Key, string Value)[] ThemeDefaults =
        [("theme_accent", "#FF3B30"), ("theme_background", "#050505"), ("theme_text", "#F4F4F2")];

    static bool ValidColor(string v) => v.Length == 7 && v[0] == '#' && int.TryParse(v.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, null, out _);

    void ReadTheme(string launcherIni)
    {
        foreach (var (key, fallback) in ThemeDefaults)
        {
            string value = IniFile.Value(launcherIni, "theme", key) ?? fallback;
            _values[key] = ValidColor(value) ? value.ToUpperInvariant() : fallback;
        }
        string? saved = IniFile.Value(launcherIni, "theme", "preset");
        if (saved != null && FindTheme(Uri.UnescapeDataString(saved)) is { } preset) SetThemeValues(preset);
        RefreshThemeChoices();
    }

    static string ThemeId(ThemePreset p) => "builtin:" + p.Name;
    ThemePreset? FindTheme(string id) => Themes.FirstOrDefault(p => id == ThemeId(p));

    void SetThemeValues(ThemePreset p)
    {
        _values["theme_accent"] = p.Accent.ToUpperInvariant();
        _values["theme_background"] = p.Background.ToUpperInvariant();
        _values["theme_text"] = p.Text.ToUpperInvariant();
    }

    // (the palette whose three colors are in use, or "custom": colors from an earlier version, listed only then)
    void RefreshThemeChoices()
    {
        var match = Themes.FirstOrDefault(p => p.Accent.Equals(_values["theme_accent"], StringComparison.OrdinalIgnoreCase)
            && p.Background.Equals(_values["theme_background"], StringComparison.OrdinalIgnoreCase)
            && p.Text.Equals(_values["theme_text"], StringComparison.OrdinalIgnoreCase));
        var values = Themes.Select(ThemeId).ToList();
        var labels = Themes.Select(p => p.Name).ToList();
        string current = match != null ? ThemeId(match) : "custom";
        if (match == null) { values.Add("custom"); labels.Add("Your earlier colors"); }
        _choices["theme_preset"] = (values.ToArray(), labels.ToArray());
        _values["theme_preset"] = current;
    }

    /// <summary>The colors in use (a built-in palette, or the earlier custom ones).</summary>
    public ThemePreset CurrentTheme =>
        FindTheme(_values.GetValueOrDefault("theme_preset", "")) ??
        new ThemePreset("Your earlier colors", _values["theme_accent"], _values["theme_background"], _values["theme_text"]);

    /// <summary>The palette a theme row's value stands for (for the list's color swatches).</summary>
    public ThemePreset? ThemeFor(string value) => value == "custom" ? CurrentTheme : FindTheme(value);

    ChangeResult SaveTheme(string id)
    {
        if (FindTheme(id) is not { } preset) return ChangeResult.Saved;
        string path = Config("launcher.ini"), temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) File.Copy(path, temporary);
            foreach (var (key, value) in new[] { ("theme_accent", preset.Accent), ("theme_background", preset.Background), ("theme_text", preset.Text) })
                IniFile.Set(temporary, "theme", key, value.ToUpperInvariant());
            IniFile.Set(temporary, "theme", "preset", Uri.EscapeDataString(id));
            if (File.Exists(path)) File.Copy(path, path + ".theme-backup", true);
            File.Move(temporary, path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new ChangeResult(ChangeState.Failed, error.Message); }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } }
        SetThemeValues(preset);
        RefreshThemeChoices();
        _stamp = Stamp();
        return ChangeResult.Saved;
    }

    // ---------------------------------------------------------------- changing

    // (the launcher's own settings, which change while a game runs too)
    static readonly string[] LauncherOnly = ["theme_preset", "ui_language", "reports", "setup_reports", "telemetry"];

    /// <summary>The game is running: its menu writes these files too, so the launcher waits for it to close.</summary>
    public static bool GameRunning()
    {
        try
        {
            var running = Process.GetProcessesByName("ssbu");
            foreach (var p in running) p.Dispose();
            return running.Length > 0;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    public ChangeResult Change(string key, string value)
    {
        if (IsArena(key)) return Arena?.Set(ArenaId(key), value) ?? ChangeResult.Saved;
        var result = ChangeOwn(key, value);
        // (a row both games have: SSBU Arena gets the same value once OpenSmash's file has it)
        if (result.State is ChangeState.Saved or ChangeState.Pending && Arena != null && (ArenaShared.ArenaIdOf(key) != null || PadRows.Has(key)) && !_changed.Contains(key))
            Arena.SetShared(key, Value(key));
        return result;
    }

    ChangeResult ChangeOwn(string key, string value)
    {
        if (key == "theme_preset") return SaveTheme(value);
        if (key.StartsWith("theme_")) return ChangeResult.Saved;   // (the three colors follow the chosen palette only)
        if (!LauncherOnly.Contains(key) && GameRunning())
            return new ChangeResult(ChangeState.Refused, "Close the game before changing its settings.");
        if (key == "ui_language")
        {
            // (written at once and only on a choice here: closing after a game keeps the game's own language choice)
            var failed = TryWrite(() => IniFile.Set(Config("display.ini"), "", key, value));
            if (failed != null) return failed;
            _values[key] = value;
            UiText.Select(value);
            _stamp = Stamp();
            return ChangeResult.Saved;
        }
        if (key == "lobby")
        {
            string before = Lobby;
            _changed.UnionWith(OnlineSettings.Choose(_values, value, before));
            // (hosting keeps launcher.ini's remembered code: back to the private lobby with it)
            if (before == "host" && value == "private" && _values.GetValueOrDefault("code", "") == "")
            {
                _values["code"] = IniFile.Value(Config("launcher.ini"), "opensmash", "code") ?? "";
                _changed.Add("code");
            }
        }
        else
        {
            _values[key] = value;
            _changed.Add(key);
            if (key == "window_size" && value.Split('x') is { Length: 2 } parts)
            {
                _values["width"] = parts[0];
                _values["height"] = parts[1];
                _changed.UnionWith(["width", "height"]);
            }
        }
        var error = TryWrite(Write);
        if (error != null) return error;
        if (Lobby == OnlineSettings.YuzuRoom && RoomProblem() is { } problem) return new ChangeResult(ChangeState.Pending, problem);
        return OnlineSettings.Missing(Lobby, _values.GetValueOrDefault("code", "").Replace(" ", ""), _values.GetValueOrDefault("server", "").Trim()) switch
        {
            "code" => new ChangeResult(ChangeState.Pending, "Type a lobby code: a word your friends type too."),
            "server" => new ChangeResult(ChangeState.Pending, "Type your friend's room code, or a server as host:port."),
            _ => ChangeResult.Saved,
        };
    }

    /// <summary>The value each row of a tab is reset to by Reset defaults. Who you are online (Online mode, lobby code,
    /// server, name, region) and the save switches are left alone: they are choices, not tuning.</summary>
    public IReadOnlyList<(string Key, string Value)> Defaults(string tab)
    {
        var result = new List<(string, string)>();
        foreach (var row in Rows.Where(r => r.Tab == tab && Listed(r.Key) && Kind(r) != RowKind.Button))
        {
            string? d = row.Key switch
            {
                "window_size" => SettingDefaults.Of("width") + "x" + SettingDefaults.Of("height"),
                "online_delay" => SettingDefaults.OfFile("online_delay.txt"),
                "reports" or "setup_reports" or "telemetry" => "on",
                "theme_preset" => ThemeId(Themes[0]),
                _ when ExtraRows.Has(row.Key) => ExtraRows.Default(row.Key),
                _ when PadRows.Has(row.Key) => PadRows.Default(row.Key),
                _ when IsArena(row.Key) => null,   // (SSBU Arena does not say its defaults)
                "lobby" or "code" or "server" or "name" or "region" or "direct" or "complete_save" or "unlock_fighters"
                    or "room_server" or "room_nickname" or "room_format" => null,
                _ => SettingDefaults.Table.Concat(SettingDefaults.MenuTable).Any(t => t.Key == row.Key) ? SettingDefaults.Of(row.Key) : null,
            };
            if (d != null && d != Value(row.Key)) result.Add((row.Key, d));
        }
        return result;
    }

    public ChangeResult Reset(string tab)
    {
        ChangeResult last = ChangeResult.Saved;
        foreach (var (key, value) in Defaults(tab))
        {
            last = Change(key, value);
            if (last.State is ChangeState.Refused or ChangeState.Failed) return last;
        }
        return last;
    }

    /// <summary>A button row: opens what it names (the controller file, or SSBU Arena's action, page or folder).</summary>
    public ChangeResult Run(string key)
    {
        if (IsArena(key)) return Arena?.Run(ArenaId(key)) ?? ChangeResult.Saved;
        if (key != "pads") return new ChangeResult(ChangeState.Refused, "This page is not in the new launcher yet.");
        string file = Config("controllers.ini");
        if (!File.Exists(file)) return new ChangeResult(ChangeState.Failed, "controllers.ini is made the first time the game starts.");
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose();
            else Process.Start(OperatingSystem.IsMacOS() ? "open" : "xdg-open", file)?.Dispose();
            return ChangeResult.Saved;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { return new ChangeResult(ChangeState.Failed, error.Message); }
    }

    YuzuRoomSettings RoomSettings() => new()
    {
        Server = _values.GetValueOrDefault("room_server", "").Trim(),
        Nickname = _values.GetValueOrDefault("room_nickname", "").Trim(),
        Profile = _values.GetValueOrDefault("room_format", "eden"),
    };

    // (what the Yuzu room still needs; its rows are written to yuzu_client.json only once they make a room)
    string? RoomProblem() => RoomSettings().Validate();

    static ChangeResult? TryWrite(Action write)
    {
        try { write(); return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new ChangeResult(ChangeState.Failed, error.Message); }
    }

    void Write()
    {
        string lobby = Lobby;
        string code = _values.GetValueOrDefault("code", "").Replace(" ", "");
        string host = _values.GetValueOrDefault("server", "").Trim();
        // (a private lobby needs its code, a server of one's own its host:port: until then the game's file keeps the
        // last complete choice, never a made-up address)
        bool room = lobby == OnlineSettings.YuzuRoom;   // (the game's own line stays as it was: the room is joined another way)
        bool serverReady = !room && OnlineSettings.Missing(lobby, code, host) == null;
        string display = Config("display.ini"), pads = Config("controllers.ini"), launcherIni = Config("launcher.ini");

        foreach (string key in DisplayKeys.Concat(["renderer", "language", "aspect"]))
            if (_changed.Contains(key)) IniFile.Set(display, "", key, _values.GetValueOrDefault(key, SettingDefaults.Of(key)));
        foreach (string key in ExtraRows.Keys)
            if (_changed.Contains(key)) IniFile.Set(display, "", key, _values.GetValueOrDefault(key, ExtraRows.Default(key)));
        if (_changed.Contains("lobby") && OperatingSystem.IsWindows()) OnlineSettings.SaveRoomMode(launcherIni, room);
        bool roomChanged = _changed.Overlaps(["room_server", "room_nickname", "room_format"]);
        if (roomChanged && RoomProblem() == null) RoomSettings().Save(Root);
        if (_changed.Contains("online_delay"))
            IniFile.SetFirstLine(Config("online_delay.txt"), _values.GetValueOrDefault("online_delay", SettingDefaults.OfFile("online_delay.txt")));
        foreach (string key in new[] { "keyboard_player", "background" })
            if (_changed.Contains(key)) IniFile.Set(pads, "general", key, _values.GetValueOrDefault(key, SettingDefaults.Of(key)));
        PadRows.Write(pads, _changed, _values);
        bool serverChanged = _changed.Overlaps(["lobby", "code", "server"]);
        if (serverReady && serverChanged) IniFile.SetFirstLine(Config("online_server.txt"), SettingDefaults.LineFromLobby(lobby, code, host));
        if (_changed.Contains("name")) IniFile.SetFirstLine(Config("online_name.txt"), _values.GetValueOrDefault("name", "").Trim());
        if (_changed.Contains("direct")) IniFile.SetFirstLine(Config("online_direct.txt"), _values.GetValueOrDefault("direct", SettingDefaults.OfFile("online_direct.txt")));
        if (_changed.Contains("reports"))
        {
            Directory.CreateDirectory(Path.Combine(Root, "config"));
            File.WriteAllText(ConfigDir(SetupReport.CrashSettingFile), _values.GetValueOrDefault("reports", "on") == "off" ? "off\n" : "on\n");
        }
        if (_changed.Contains("setup_reports")) SetupReport.SetSetting(Root, _values.GetValueOrDefault("setup_reports", "on") != "off");
        if (_changed.Contains("telemetry")) PerfReport.SetEnabled(Root, _values.GetValueOrDefault("telemetry", "on") != "off");
        if (_changed.Contains("complete_save")) CompleteSave.SetSetting(Root, _values.GetValueOrDefault("complete_save", "on") != "off");
        if (_changed.Contains("unlock_fighters")) CompleteSave.SetUnlockSetting(Root, _values.GetValueOrDefault("unlock_fighters", "on") != "off");
        if (_changed.Contains("region")) ServerRegion.SetSetting(Root, _values.GetValueOrDefault("region", ServerRegion.Auto));

        _changed.Clear();   // (written: the game's later changes stay)
        if (serverChanged && !serverReady && !room) _changed.UnionWith(["lobby", "code", "server"]);
        if (roomChanged && RoomProblem() != null) _changed.UnionWith(["room_server", "room_nickname", "room_format"]);   // (kept until the room is complete)
        // (only when changed here: a code or a server reset by the lobby choice is reset in the remembered copy too)
        if (serverChanged && !room)
        {
            if (lobby != "host" && (code != "" || !string.IsNullOrEmpty(IniFile.Value(launcherIni, "opensmash", "code")))) IniFile.Set(launcherIni, "opensmash", "code", code);
            if (host != "" || !string.IsNullOrEmpty(IniFile.Value(launcherIni, "opensmash", "server"))) IniFile.Set(launcherIni, "opensmash", "server", host);
        }
        _stamp = Stamp();
    }
}
