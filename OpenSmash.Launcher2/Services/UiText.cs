using System.Globalization;
using System.Text.Json;

namespace OpenSmash.Launcher2.Services;

/// <summary>The interface language: the same catalogs as the other launchers (locales\*.json, English text as the
/// message id, docs/LOCALIZATION.md), chosen by display.ini ui_language or SSBU_UI_LANGUAGE.</summary>
public static class UiText
{
    sealed record Catalog(string Code, string Name, Dictionary<string, string> Messages);

    static readonly Catalog[] Catalogs = Load();
    static Catalog _current = Catalogs[0];

    /// <summary>Raised after the language changed: views read their text again.</summary>
    public static event Action? Changed;

    /// <summary>The choices of the Interface language row: "auto" first, then every catalog.</summary>
    public static IReadOnlyList<(string Code, string Name)> Languages =>
        new[] { ("auto", "System language") }.Concat(Catalogs.Select(c => (c.Code, c.Name))).ToArray();

    static Catalog[] Load()
    {
        var assembly = typeof(UiText).Assembly;
        var result = new List<Catalog>();
        foreach (string resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Locales.") && n.EndsWith(".json")))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var doc = JsonDocument.Parse(stream);
            var messages = doc.RootElement.TryGetProperty("messages", out var m)
                ? m.Deserialize<Dictionary<string, string>>() ?? new() : new();
            string name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            result.Add(new(resource[8..^5], name, messages));
        }
        if (!result.Any(c => c.Code == "en")) result.Add(new("en", "English", new()));
        return result.OrderBy(c => c.Code == "en" ? 0 : 1).ThenBy(c => c.Code, StringComparer.Ordinal).ToArray();
    }

    public static void Select(string? preference)
    {
        string? forced = Environment.GetEnvironmentVariable("SSBU_UI_LANGUAGE");
        string code = !string.IsNullOrEmpty(forced) ? forced : preference ?? "auto";
        if (code.Equals("auto", StringComparison.OrdinalIgnoreCase) || code == "") code = CultureInfo.CurrentUICulture.Name;
        code = code.Replace('_', '-');
        var next = Catalogs.FirstOrDefault(c => c.Code.Equals(code, StringComparison.OrdinalIgnoreCase))
                   ?? Catalogs.FirstOrDefault(c => c.Code.Split('-')[0].Equals(code.Split('-')[0], StringComparison.OrdinalIgnoreCase))
                   ?? Catalogs[0];
        if (ReferenceEquals(next, _current)) return;
        _current = next;
        Changed?.Invoke();
    }

    /// <summary>The text in the interface language, or the English text when the catalog has none.</summary>
    public static string T(string english) =>
        string.IsNullOrEmpty(english) ? english : _current.Messages.GetValueOrDefault(english, english);
}
