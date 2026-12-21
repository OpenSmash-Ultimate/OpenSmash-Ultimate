using OpenSmash.Core;

namespace OpenSmash.Visuals;

// Settings > Theme: one list of the built-in palettes (OpenSmash.Core.ThemePresets). The colors are kept in launcher.ini
// [theme] theme_accent / theme_background / theme_text and the choice in preset, as before; colors that match no palette
// (picked by hand or from a saved preset in an earlier version) stay in use and are listed as "Your earlier colors" until
// another palette is chosen.
public sealed partial class ClassicSurface
{
    void LoadThemePresets()
    {
        string? saved = IniValue(Project!.ConfigFile("launcher.ini"), "theme", "preset");
        if (saved != null && FindThemePreset(Uri.UnescapeDataString(saved)) is { } preset)
        {
            _iniValues["theme_accent"] = preset.Accent.ToUpperInvariant();
            _iniValues["theme_background"] = preset.Background.ToUpperInvariant();
            _iniValues["theme_text"] = preset.Text.ToUpperInvariant();
            ApplyTheme();
        }
        RefreshThemePresets();
    }

    static ThemePreset? FindThemePreset(string id) => ThemePresets.BuiltIns().FirstOrDefault(p => id == "builtin:" + p.Name);

    // The palette whose three colors are the ones in use, or "custom" (listed only then).
    void RefreshThemePresets()
    {
        var setting = _settings.First(s => s.Key == "theme_preset");
        var builtIns = ThemePresets.BuiltIns();
        string current = builtIns.Where(p => p.Accent.Equals(GetSetting("theme_accent"), StringComparison.OrdinalIgnoreCase)
            && p.Background.Equals(GetSetting("theme_background"), StringComparison.OrdinalIgnoreCase)
            && p.Text.Equals(GetSetting("theme_text"), StringComparison.OrdinalIgnoreCase)).Select(p => "builtin:" + p.Name).FirstOrDefault() ?? "custom";
        var values = builtIns.Select(p => "builtin:" + p.Name);
        var labels = builtIns.Select(p => p.Name);
        if (current == "custom") { values = values.Append("custom"); labels = labels.Append("Your earlier colors"); }
        setting.Values = values.ToArray();
        setting.Labels = labels.ToArray();
        _iniValues["theme_preset"] = current;
    }

    void ApplyThemePreset(string id)
    {
        if (FindThemePreset(id) is { } preset) SaveThemeColors(preset, id);
    }

    void SaveThemeColors(ThemePreset preset, string selection)
    {
        string path = Project!.ConfigFile("launcher.ini"), temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) File.Copy(path, temporary);
            foreach (var (key, value) in new[] { ("theme_accent", preset.Accent), ("theme_background", preset.Background), ("theme_text", preset.Text) })
                SetIni(temporary, "theme", key, value.ToUpperInvariant());
            SetIni(temporary, "theme", "preset", Uri.EscapeDataString(selection));
            if (File.Exists(path)) File.Copy(path, path + ".theme-backup", true);
            File.Move(temporary, path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Alert("COULD NOT SAVE", error.Message); return; }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        _iniValues["theme_accent"] = preset.Accent.ToUpperInvariant();
        _iniValues["theme_background"] = preset.Background.ToUpperInvariant();
        _iniValues["theme_text"] = preset.Text.ToUpperInvariant();
        ApplyTheme(); RefreshThemePresets();
    }
}
