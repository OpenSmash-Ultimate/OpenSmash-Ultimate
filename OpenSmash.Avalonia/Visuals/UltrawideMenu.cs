// Settings > Display & Graphics > Ultrawide main menu: the main menu's tiles out to the sides of a wide picture. tools/ultrawide_menu.py
// makes it from the player's own files as a mod folder and turns it on; mods.json is the truth, nothing is kept here.
#nullable disable
using System.Text.Json;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    const string UltrawideKey = "ultrawide_menu", UltrawideGameFolder = "Ultrawide Main Menu (Vanilla)", UltrawideDarkFolder = "Ultrawide Main Menu";
    /// <summary>another one was chosen here: "off", "game" or "dark" (MainWindow.UltrawideMenu.cs)</summary>
    public event Action<string> UltrawideMenuRequested;
    // (chosen, and its mod not made yet: the row shows it meanwhile, as every other row shows its choice at once)
    string _ultrawideAsked;
    void UltrawideChosen(string value)
    {
        if (value == UltrawideMenuNow()) return;
        _iniValues[UltrawideKey] = _ultrawideAsked = value; UltrawideMenuRequested?.Invoke(value);
    }
    public string UltrawideMenuNow()
    {
        if (_ultrawideAsked != null) return _ultrawideAsked;
        if (Project == null) return "off";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Project.PathIn("mods", "mods.json")));
            var list = doc.RootElement.GetProperty("mods");
            bool On(string name) => list.TryGetProperty(name, out var m) && m.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True
                && Directory.Exists(Project.PathIn("mods", name));
            return On(UltrawideGameFolder) ? "game" : On(UltrawideDarkFolder) ? "dark" : "off";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { return "off"; }   // (no mods yet)
    }
    public void UltrawideMenuShown() { _ultrawideAsked = null; _iniValues[UltrawideKey] = UltrawideMenuNow(); InvalidateVisual(); }
}
