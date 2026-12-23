using OpenSmash.Launcher;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// Settings in display.ini that only the game's own menu (F1) changed until now: the frame rate and what goes with it, the
/// latency, the overlay's size, the view and the timer of a wide picture, and whether the menu shows its advanced rows.
/// They are not in OpenSmash.Launcher/SettingCatalog.cs (the other two launchers do not show them); each is placed after a
/// catalog row (After) so it lands in the right tab and section. The values and defaults are the runtime's
/// (runtime/gpu_display.c's display.ini template, runtime/gpu_menu.c).
/// </summary>
internal static class ExtraRows
{
    static readonly string[] OnOffValues = ["1", "0"];
    static readonly string[] OnOffLabels = ["On", "Off"];

    public static readonly (string After, SettingSpec Spec, string Default)[] All =
    [
        ("aspect", new SettingSpec
        {
            Key = "view", Tab = "Display & Graphics", Section = "Window", Label = "Wide view",
            Help = "With a picture wider than 16:9.",
            Values = ["hybrid", "wide", "zoomed"], Labels = ["Hybrid", "Wide", "Zoomed in"],
        }, "hybrid"),

        ("preload_shaders", new SettingSpec
        {
            Key = "frame_rate", Tab = "Display & Graphics", Section = "Smoothness and latency", Label = "Frame rate",
            Help = "Offline fights. The game still plays at its normal speed; online matches run at 60.",
            Values = ["60", "120", "240"], Labels = ["60 FPS", "120 FPS", "240 FPS"],
        }, "60"),
        ("frame_rate", new SettingSpec
        {
            Key = "motion", Tab = "Display & Graphics", Section = "Smoothness and latency", Label = "Motion between frames",
            Help = "With 120 or 240 FPS.",
            Values = ["off", "interpolate", "extrapolate"], Labels = ["Off", "Smooth", "Ahead"],
        }, "off"),
        ("motion", new SettingSpec
        {
            Key = "latency", Tab = "Display & Graphics", Section = "Smoothness and latency", Label = "Frames queued",
            Help = "How far the graphics card may work ahead. Fewer is more responsive.",
            Values = ["1", "2", "3"], Labels = ["1 frame", "2 frames", "3 frames"],
        }, "3"),
        ("latency", new SettingSpec
        {
            Key = "low_latency", Tab = "Display & Graphics", Section = "Smoothness and latency", Label = "Low latency",
            Help = "Reads the controller as late as it can each frame.",
            Values = OnOffValues, Labels = OnOffLabels,
        }, "1"),

        ("overlay", new SettingSpec
        {
            Key = "overlay_scale", Tab = "Display & Graphics", Section = "Interface", Label = "FPS counter size",
            Values = ["0.5", "0.75", "1", "1.25", "1.5", "2"], Labels = ["50%", "75%", "100%", "125%", "150%", "200%"],
        }, "1"),
        ("overlay_scale", new SettingSpec
        {
            Key = "timer", Tab = "Display & Graphics", Section = "Interface", Label = "Fight timer",
            Values = ["right", "center", "left", "hidden"], Labels = ["Top right", "Top center", "Top left", "Hidden"],
        }, "right"),
        ("theme_preset", new SettingSpec
        {
            Key = "show_advanced", Tab = "Display & Graphics", Section = "Interface", Label = "Advanced rows in the game's menu",
            Values = OnOffValues, Labels = OnOffLabels,
        }, "0"),
    ];

    public static readonly string[] Keys = All.Select(r => r.Spec.Key).ToArray();

    public static bool Has(string key) => Keys.Contains(key);

    public static string Default(string key) => All.First(r => r.Spec.Key == key).Default;

    /// <summary>Puts each row after its anchor (or at the end of its tab when the anchor is not there).</summary>
    public static void InsertInto(List<SettingSpec> rows)
    {
        foreach (var (after, spec, _) in All)
        {
            int at = rows.FindIndex(r => r.Key == after);
            if (at < 0) at = rows.FindLastIndex(r => r.Tab == spec.Tab);
            rows.Insert(at + 1, spec);
        }
    }
}
