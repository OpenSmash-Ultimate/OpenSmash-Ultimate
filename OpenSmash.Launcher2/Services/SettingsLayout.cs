using OpenSmash.Launcher;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// Where each row of Settings is in this launcher: the tabs a PC game's settings have (General, Graphics, Audio,
/// Controls, Online, then Advanced), so a player finds a setting by guessing its tab. SettingCatalog, which the other
/// launchers share, keeps its own tabs: the rows placed here are copies. A tab lists its rows in the order below, under
/// a heading each time the section changes; rows not listed keep their order, after these, on the tab their old tab
/// became (Game → General, Display &amp; Graphics → Graphics, Privacy → General).
/// </summary>
internal static class SettingsLayout
{
    /// <summary>The everyday tabs, in order (Advanced follows them: AdvancedRows).</summary>
    public static readonly string[] Tabs = ["General", "Graphics", "Audio", "Controls", "Online"];

    /// <summary>The rows shown nowhere in Settings (the theme is the top bar's palette button).</summary>
    public const string Hidden = "";

    // key -> tab and heading, in the order shown. "arena:" rows are SSBU Arena's, when it has them.
    static readonly (string Key, string Tab, string Section)[] Places =
    [
        // ---- General: the launcher and the game's languages, saves, what is sent, replays
        ("ui_language", "General", "Language"),
        ("language", "General", "Language"),
        ("complete_save", "General", "Saves"),
        ("unlock_fighters", "General", "Saves"),
        ("arena:complete_save", "General", "Saves"),
        ("arena:saves_folder", "General", "Saves"),
        ("reports", "General", "Privacy"),
        ("setup_reports", "General", "Privacy"),
        ("telemetry", "General", "Privacy"),
        ("arena:crash_reports", "General", "Privacy"),
        ("arena:telemetry", "General", "Privacy"),
        ("arena:help_page", "General", "Privacy"),
        ("arena:record_ranked", "General", "Replays"),
        ("arena:record_rooms", "General", "Replays"),
        ("arena:record_arena", "General", "Replays"),
        ("arena:record_local", "General", "Replays"),
        ("arena:replays_page", "General", "Replays"),
        // ---- Graphics: the window, how good it looks and how smooth, what is drawn over the game
        ("window", "Graphics", "Window"),
        ("window_size", "Graphics", "Window"),
        ("aspect", "Graphics", "Window"),
        ("view", "Graphics", "Window"),
        ("render_scale", "Graphics", "Quality"),
        ("frame_rate", "Graphics", "Quality"),
        ("motion", "Graphics", "Quality"),
        ("preload_shaders", "Graphics", "Quality"),
        ("arena:stage_bg", "Graphics", "Quality"),
        ("arena:make_stages", "Graphics", "Quality"),
        ("arena:bench_page", "Graphics", "Quality"),
        ("overlay", "Graphics", "On screen"),
        ("overlay_scale", "Graphics", "On screen"),
        ("timer", "Graphics", "On screen"),
        ("hide_cursor", "Graphics", "On screen"),
        // ---- Audio
        ("volume", "Audio", ""),
        // ---- Online: where you play (the card over the rows), then what shows in a match
        ("lobby", "Online", "Server"),
        ("region", "Online", "Server"),
        ("code", "Online", "Server"),
        ("server", "Online", "Server"),
        ("direct", "Online", "Server"),
        ("room_server", "Online", "Server"),
        ("room_nickname", "Online", "Server"),
        ("room_format", "Online", "Server"),
        ("arena:region", "Online", "Server"),
        ("name", "Online", "In a match"),
        ("net_ping", "Online", "In a match"),
        ("arena:ping", "Online", "In a match"),
        // ---- not in Settings
        ("theme_preset", Hidden, ""),
        ("game_files", Hidden, ""),   // (Manage install > Game files is the same, with more)
    ];

    static string TabFor(string old) => old switch
    {
        "Game" or "Privacy" => "General",
        "Display & Graphics" => "Graphics",
        _ => old,
    };

    /// <summary>Every row put on its tab and heading, then in order (the moved rows copies: the catalog's are shared).</summary>
    public static void Arrange(List<SettingSpec> rows)
    {
        for (int i = 0; i < rows.Count; i++) rows[i] = Placed(rows[i]);
        var order = rows.Select((r, i) => (Row: r, Rank: Rank(r.Key, i))).OrderBy(x => x.Rank).Select(x => x.Row).ToList();
        rows.Clear();
        rows.AddRange(order);
    }

    /// <summary>An SSBU Arena row (a fresh spec each time its rows are read), on its tab here.</summary>
    public static void Place(SettingSpec spec)
    {
        var placed = Placed(spec);
        (spec.Tab, spec.Section) = (placed.Tab, placed.Section);
    }

    static SettingSpec Placed(SettingSpec spec)
    {
        if (spec.Tab == AdvancedRows.Tab) return spec;
        int at = Array.FindIndex(Places, p => p.Key == spec.Key);
        string tab = at >= 0 ? Places[at].Tab : TabFor(spec.Tab);
        string section = at >= 0 ? Places[at].Section : spec.Tab == "Privacy" ? "Privacy" : spec.Section;
        if (tab == spec.Tab && section == spec.Section) return spec;
        var copy = AdvancedRows.Copy(spec);
        (copy.Tab, copy.Section) = (tab, section);
        return copy;
    }

    // (a listed row by its place in Places; the others after them, as they were)
    static int Rank(string key, int index)
    {
        int at = Array.FindIndex(Places, p => p.Key == key);
        return at >= 0 ? at : Places.Length + index;
    }
}
