using System.Globalization;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The controller settings every pad starts from: controllers.ini's [device default] (runtime/hle_pad.c: dead zone, outer
/// zone, trigger threshold, rumble, invert, style, layout). Until now only the game's menu and a text editor set them.
///
/// SSBU Arena keeps the same settings in a file of its own, so each of these rows stands for both: it is OpenSmash's
/// value, written to controllers.ini, and a change is sent to SSBU Arena's row too (ArenaIds; the page shows one row,
/// untagged, not SSBU Arena's beside it). One pad's own values (Calibrate sticks, Button layout) still go in
/// that pad's [device ...] section and win over these, as in the runtime.
/// </summary>
internal static class PadRows
{
    public const string Section = "device default";
    static readonly string[] OnOffValues = ["1", "0"];
    static readonly string[] OnOffLabels = ["On", "Off"];
    static readonly string[] Axes = ["lx", "ly", "rx", "ry"];

    // (Key, the ini key, default, slider range) in the order shown
    public static readonly (SettingSpec Spec, string Ini, string Default, double Min, double Max)[] All =
    [
        (new SettingSpec { Key = "pad_deadzone", Tab = "Controls", Section = "All controllers", Label = "Dead zone", Kind = SettingKind.Slider,
            Help = "How far a stick moves before the game sees it. Raise it if your character moves by itself. A controller's own calibration, above, wins." }, "deadzone", "0", 0, 50),
        (new SettingSpec { Key = "pad_outer_zone", Tab = "Controls", Section = "All controllers", Label = "Outer zone", Kind = SettingKind.Slider,
            Help = "How far a stick must go for a full tilt. Lower it if a worn stick never reaches one." }, "outer_zone", "100", 50, 100),
        (new SettingSpec { Key = "pad_trigger", Tab = "Controls", Section = "All controllers", Label = "Triggers count from", Kind = SettingKind.Slider,
            Help = "How far an analog trigger must be pressed to count." }, "trigger_threshold", "25", 1, 99),
        (new SettingSpec { Key = "pad_invert_lx", Tab = "Controls", Section = "All controllers", Label = "Invert left stick (horizontal)", Values = OnOffValues, Labels = OnOffLabels }, "invert", "0", 0, 1),
        (new SettingSpec { Key = "pad_invert_ly", Tab = "Controls", Section = "All controllers", Label = "Invert left stick (vertical)", Values = OnOffValues, Labels = OnOffLabels }, "invert", "0", 0, 1),
        (new SettingSpec { Key = "pad_invert_rx", Tab = "Controls", Section = "All controllers", Label = "Invert right stick (horizontal)", Values = OnOffValues, Labels = OnOffLabels }, "invert", "0", 0, 1),
        (new SettingSpec { Key = "pad_invert_ry", Tab = "Controls", Section = "All controllers", Label = "Invert right stick (vertical)", Values = OnOffValues, Labels = OnOffLabels }, "invert", "0", 0, 1),
        (new SettingSpec { Key = "pad_rumble", Tab = "Controls", Section = "All controllers", Label = "Vibration", Kind = SettingKind.Slider,
            Help = "How strong. 0 % turns it off." }, "rumble", "100", 0, 100),
        (new SettingSpec { Key = "pad_layout", Tab = "Controls", Section = "Controllers", Label = "Face buttons",
            Help = "By position: as on a Switch pad (the bottom button is B). By letter: an Xbox pad's A is A.",
            Values = ["positional", "labels"], Labels = ["By position", "By the letter on the pad"] }, "layout", "positional", 0, 0),
        (new SettingSpec { Key = "pad_style", Tab = "Controls", Section = "Controllers", Label = "Controllers play as",
            Help = "Automatic: a GameCube controller as a GameCube controller, every other pad as a Pro Controller.",
            Values = ["auto", "pro", "gamecube"], Labels = ["Automatic", "Pro Controller", "GameCube controller"] }, "style", "auto", 0, 0),
    ];

    public static readonly string[] Keys = All.Select(r => r.Spec.Key).ToArray();

    /// <summary>SSBU Arena's rows these stand for: not shown beside them.</summary>
    public static readonly string[] ArenaIds =
        ["deadzone", "outer_zone", "trigger_threshold", "rumble", "rumble_strength", "invert_lx", "invert_ly", "invert_rx", "invert_ry"];

    public static bool Has(string key) => Array.IndexOf(Keys, key) >= 0;
    public static string Default(string key) => All.First(r => r.Spec.Key == key).Default;

    public static (double Min, double Max, double Step, string Unit) Range(string key)
    {
        var row = All.First(r => r.Spec.Key == key);
        return (row.Min, row.Max, 1, "%");
    }

    /// <summary>Each row at the end of its heading on the Controls tab (the two choices after Calibrate sticks).</summary>
    public static void InsertInto(List<SettingSpec> rows)
    {
        foreach (var (spec, _, _, _, _) in All)
        {
            int at = spec.Section == "Controllers" ? rows.FindLastIndex(r => r.Key is "sticks" or "pad_layout") : -1;
            if (at < 0) at = rows.FindLastIndex(r => r.Tab == spec.Tab && r.Section == spec.Section);
            if (at < 0) at = rows.FindLastIndex(r => r.Tab == spec.Tab);
            rows.Insert(at + 1, spec);
        }
    }

    public static void Read(string padsIni, IDictionary<string, string> values)
    {
        string[] inverted = (IniFile.Value(padsIni, Section, "invert") ?? "")
            .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(Axis).ToArray();
        foreach (var (spec, ini, def, min, max) in All)
        {
            string key = spec.Key;
            if (ini == "invert") { values[key] = inverted.Contains(key[^2..]) ? "1" : "0"; continue; }
            string v = (IniFile.Value(padsIni, Section, ini) ?? def).Trim().ToLowerInvariant();
            if (spec.Kind == SettingKind.Slider)
                v = int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? Math.Clamp(n, (int)min, (int)max).ToString(CultureInfo.InvariantCulture) : def;
            else if (!spec.Values.Contains(v)) v = def;
            values[key] = v;
        }
    }

    // (the runtime also takes leftx, lefty, rightx, righty)
    static string Axis(string name) => name.ToLowerInvariant() switch { "leftx" => "lx", "lefty" => "ly", "rightx" => "rx", "righty" => "ry", var a => a };

    /// <summary>Writes the changed rows (invert: its four switches make one line).</summary>
    public static void Write(string padsIni, ISet<string> changed, IReadOnlyDictionary<string, string> values)
    {
        bool invert = false;
        foreach (var (spec, ini, def, _, _) in All)
        {
            if (!changed.Contains(spec.Key)) continue;
            if (ini == "invert") { invert = true; continue; }
            IniFile.Set(padsIni, Section, ini, values.GetValueOrDefault(spec.Key, def));
        }
        if (!invert) return;
        var on = Axes.Where(a => values.GetValueOrDefault("pad_invert_" + a, "0") == "1").ToArray();
        IniFile.Set(padsIni, Section, "invert", on.Length == 0 ? "none" : string.Join(", ", on));
    }

    /// <summary>What SSBU Arena's rows take for this row's value (none: a row SSBU Arena does not have).</summary>
    public static IEnumerable<(string ArenaId, object Value)> ToArena(string key, string value)
    {
        int n = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        switch (key)
        {
            case "pad_deadzone": yield return ("deadzone", n); break;
            case "pad_outer_zone": yield return ("outer_zone", n); break;
            case "pad_trigger": yield return ("trigger_threshold", n); break;
            case "pad_rumble":
                yield return ("rumble", n > 0);
                if (n > 0) yield return ("rumble_strength", n);
                break;
            case "pad_invert_lx": case "pad_invert_ly": case "pad_invert_rx": case "pad_invert_ry":
                yield return ("invert_" + key[^2..], value == "1"); break;
        }
    }

    /// <summary>SSBU Arena's value for this row, in this row's terms (null: it has no such row).</summary>
    public static string? FromArena(string key, ArenaSettings arena)
    {
        string? Number(string id) => arena[id] is { Value: double d } ? ((int)Math.Round(d)).ToString(CultureInfo.InvariantCulture) : null;
        return key switch
        {
            "pad_deadzone" => Number("deadzone"),
            "pad_outer_zone" => Number("outer_zone"),
            "pad_trigger" => Number("trigger_threshold"),
            "pad_rumble" => arena["rumble"] is { } r ? (r.BoolValue ? Number("rumble_strength") ?? "100" : "0") : null,
            _ when key.StartsWith("pad_invert_") => arena["invert_" + key[^2..]] is { } i ? (i.BoolValue ? "1" : "0") : null,
            _ => null,
        };
    }
}
