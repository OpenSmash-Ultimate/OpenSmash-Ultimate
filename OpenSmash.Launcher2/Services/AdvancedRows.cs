using System.Reflection;
using OpenSmash.Launcher;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The Advanced tab: rows most players never need (they work well left as they are), moved off the everyday tabs so those
/// stay short. Only this launcher's placement: SettingCatalog, which the other launchers share, is left as it is (each
/// moved row is a copy). SSBU Arena's rows are placed here too, as they arrive (SettingsService.ArenaRowsChanged).
/// </summary>
internal static class AdvancedRows
{
    public const string Tab = "Advanced";

    // row key -> its heading on Advanced; the order here is the order on the tab
    static readonly (string Key, string Section)[] Moved =
    [
        ("renderer", "Graphics"),
        ("gpu", "Graphics"),
        ("pacing", "Graphics"),
        ("arena:shader_load", "Graphics"),
        ("arena:shader_wait", "Graphics"),
        ("latency", "Latency"),
        ("low_latency", "Latency"),
        ("background", "Controllers"),
        ("pad_layout", "Controllers"),
        ("pad_style", "Controllers"),
        ("pad_invert_lx", "Controllers"),
        ("pad_invert_ly", "Controllers"),
        ("pad_invert_rx", "Controllers"),
        ("pad_invert_ry", "Controllers"),
        ("pads", "Controllers"),
        ("show_advanced", "In-game menu"),
        // (SSBU Arena with follow_opensmash and the graphics rows: its feat/follow-opensmash-settings; older ones do not send them)
        ("arena:follow_opensmash", "SSBU Arena"),
        ("arena:vsync", "SSBU Arena"),
        ("arena:resolution_scale", "SSBU Arena"),
        ("arena:anisotropic_filtering", "SSBU Arena"),
        ("arena:frame_time_overlay", "SSBU Arena"),
        ("arena:repair_files", "SSBU Arena's files"),
        ("arena:repair_code", "SSBU Arena's files"),
        ("arena:prepare_shaders", "SSBU Arena's files"),
        ("arena:delete_shaders", "SSBU Arena's files"),
        ("arena:install_codecs", "SSBU Arena's files"),
    ];

    public static bool Has(string key) => Moved.Any(m => m.Key == key);

    /// <summary>The OpenSmash rows (catalog and ExtraRows): the moved ones taken from their tabs and put, as copies, at the
    /// end in Advanced's order.</summary>
    public static void MoveInto(List<SettingSpec> rows)
    {
        foreach (var (key, section) in Moved)
        {
            int at = rows.FindIndex(r => r.Key == key);
            if (at < 0) continue;
            var copy = Copy(rows[at]);
            copy.Tab = Tab;
            copy.Section = section;
            rows.RemoveAt(at);
            rows.Add(copy);
        }
    }

    /// <summary>An SSBU Arena row (a spec of its own, made fresh each time its rows are read): moved when it belongs here.</summary>
    public static void Place(SettingSpec spec)
    {
        foreach (var (key, section) in Moved)
            if (key == spec.Key) { spec.Tab = Tab; spec.Section = section; return; }
    }

    // (SettingSpec is a plain class of fields: a member-wise copy is a full one)
    static readonly MethodInfo Clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
    internal static SettingSpec Copy(SettingSpec spec) => (SettingSpec)Clone.Invoke(spec, null)!;
}
