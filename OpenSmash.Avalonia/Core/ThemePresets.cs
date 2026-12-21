using System.Text.RegularExpressions;

namespace OpenSmash.Core;

public sealed record ThemePreset(string Name, string Accent, string Background, string Text)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 40 && !Name.Any(char.IsControl)
        && new[] { Accent, Background, Text }.All(color => color != null && color.Length == 7 && Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$"));
}

// The palettes Settings > Theme lists, in both launchers (linked into OpenSmash.Launcher). The first is the default.
public static class ThemePresets
{
    public static ThemePreset[] BuiltIns() =>
    [
        new("OpenSmash", "#FF3B30", "#050505", "#F4F4F2"),
        new("Catppuccin Mocha", "#CBA6F7", "#1E1E2E", "#CDD6F4"),
        new("Dracula", "#BD93F9", "#282A36", "#F8F8F2"),
        new("Gruvbox", "#FABD2F", "#282828", "#EBDBB2"),
        new("Nord", "#88C0D0", "#2E3440", "#ECEFF4"),
        new("Solarized Light", "#268BD2", "#FDF6E3", "#073642"),
        new("Tokyo Night", "#7AA2F7", "#1A1B26", "#C0CAF5")
    ];
}
