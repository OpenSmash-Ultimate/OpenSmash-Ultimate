// display.ini as the game reads it (runtime/gpu_display.c load_once, ipc_audio.c audio_master_volume): a value written by hand or by
// another version shows in Settings as what the game does with it, a list's in the spelling the list has. Only shown: the file keeps
// its own words until the row is changed.
using System.Globalization;
using System.Text.RegularExpressions;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
static class SettingsAsGame
{
    // Of a key that is there twice the game takes the last, but the first of those it looks up one by one (hle_settings.c settings_ini_get).
    public static string Value(string displayIni, string key) => Used(key, IniFile.Value(displayIni, null, key, last: key is not ("volume" or "language" or "ui_language")) ?? SettingDefaults.Of(key));

    public static string Used(string key, string value)
    {
        value = value.Trim();
        string? listed = SettingDefaults.Choices.GetValueOrDefault(key)?.FirstOrDefault(v => v.Equals(value, StringComparison.OrdinalIgnoreCase));
        switch (key)
        {
            case "window" or "pacing": return listed ?? SettingDefaults.Of(key);
            case "overlay" when Whole(value) == 2: return "2";
            case "overlay" or "hide_cursor" or "net_ping": return Whole(value) != 0 ? "1" : "0";
            case "volume": return value != "" && value.All(char.IsAsciiDigit) ? Math.Min(100, Whole(value)).ToString() : "100";
            case "width": return Math.Max(320, Whole(value)).ToString();
            case "height": return Math.Max(180, Whole(value)).ToString();
            case "keyboard_player": return Whole(value) is >= 1 and <= 8 and var player ? player.ToString() : "0";
            case "gpu": return value == "" ? "auto" : value.ToLowerInvariant() is "auto" or "warp" ? value.ToLowerInvariant() : value;
            case "ui_language": return value == "" || value.Equals("auto", StringComparison.OrdinalIgnoreCase) ? "auto" : UiLocale.Resolve(value);
            case "render_scale":
                if (listed != null) return listed;
                double scale = Number(value); return scale is >= .25 and <= 4 ? scale.ToString(CultureInfo.InvariantCulture) : "1";
            case "aspect":
                if (listed != null) return listed;
                var parts = value.Split(':'); double height = parts.Length > 1 ? Number(parts[1]) : 1;   // ("24:10", or 2.4)
                return height > 0 && Number(parts[0]) / height > 16 / 9.0 + .001 ? value : "16:9";
            default: return value;
        }
    }
    // (C's atoi and strtod: the number the text starts with, 0 for none)
    static int Whole(string text) => (int)Math.Clamp(double.Parse("0" + Regex.Match(text, @"^[+-]?(\d+)").Groups[1].Value, CultureInfo.InvariantCulture) * (text.StartsWith('-') ? -1 : 1), int.MinValue, int.MaxValue);
    static double Number(string text) => double.TryParse(Regex.Match(text, @"^\s*[+-]?(\d+\.?\d*|\.\d+)").Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? n : 0;
}
