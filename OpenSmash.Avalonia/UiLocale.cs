using System.Globalization;
using System.Text.Json;

namespace OpenSmash.Launcher;

// Shared catalogs are the only translation data. UI code and stored settings stay in English.
public static partial class UiLocale
{
    sealed record Catalog(string Code, string Name, Lazy<Dictionary<string, string>> Read)
    {
        public Dictionary<string, string> Messages => Read.Value;
    }
    static readonly Catalog[] catalogs = LoadCatalogs();
    static Catalog current = catalogs[0];
    public static string Preference { get; private set; } = "auto";
    public static string Language => current.Code;
    public static string[] Codes => new[] { "auto" }.Concat(catalogs.Select(c => c.Code)).ToArray();
    public static string[] Names => new[] { "System language" }.Concat(catalogs.Select(c => c.Name)).ToArray();
    public static event Action? Changed;

    // Only the language in use is read in full: all of them together kept every start waiting, for one.
    static Catalog[] LoadCatalogs()
    {
        var assembly = typeof(UiLocale).Assembly;
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith("Locales.") && n.EndsWith(".json"))
            .Select(resource => new Catalog(resource[8..^5], NameIn(assembly.GetManifestResourceStream(resource)!), new(() => MessagesIn(assembly.GetManifestResourceStream(resource)!))))
            .OrderBy(c => c.Code == "en" ? 0 : 1).ThenBy(c => c.Code, StringComparer.Ordinal).ToArray();
    }

    // The language's own name, which stands at the top of its file.
    static string NameIn(Stream file)
    {
        using var stream = file;
        var top = new byte[256];
        var reader = new Utf8JsonReader(top.AsSpan(0, stream.ReadAtLeast(top, top.Length, false)), false, default);
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("name") && reader.Read()) return reader.GetString()!;
        stream.Position = 0;
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.GetProperty("name").GetString()!;
    }

    static Dictionary<string, string> MessagesIn(Stream file)
    {
        using var stream = file;
        using var doc = JsonDocument.Parse(stream);
        var messages = new Dictionary<string, string>();
        foreach (var entry in doc.RootElement.GetProperty("messages").EnumerateObject()) messages[entry.Name] = entry.Value.GetString()!;
        foreach (var entry in messages.ToArray())
            if (!entry.Key.Contains('%') && !entry.Key.Contains('{')) messages.TryAdd(entry.Key.ToUpperInvariant(), entry.Value);
        return messages;
    }

    public static string Resolve(string? code)
    {
        code = (code ?? "").Replace('_', '-').Split('.', '@')[0];
        var exact = catalogs.FirstOrDefault(c => c.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
        return (exact ?? catalogs.FirstOrDefault(c => c.Code.Split('-')[0].Equals(code.Split('-')[0], StringComparison.OrdinalIgnoreCase)) ?? catalogs[0]).Code;
    }

    public static void Initialize(string repo)
    {
        // (as Settings reads it, SettingsAsGame.cs: a file the two read differently showed one language and spoke another)
        Select(OpenSmash.Core.IniFile.Value(OpenSmash.Core.Project.ConfigFile(repo, "display.ini"), null, "ui_language"));
    }

    public static void Select(string? preference)
    {
        Preference = string.IsNullOrWhiteSpace(preference) ? "auto" : preference;
        string? configured = Environment.GetEnvironmentVariable("SSBU_UI_LANGUAGE");
        string code = string.IsNullOrEmpty(configured) ? Preference : configured;
        if (string.IsNullOrEmpty(code) || code.Equals("auto", StringComparison.OrdinalIgnoreCase)) code = CultureInfo.CurrentUICulture.Name;
        var selected = catalogs.Single(c => c.Code == Resolve(code));
        if (ReferenceEquals(selected, current)) return;
        current = selected;
        Changed?.Invoke();
    }

    // Exact source IDs only: paths, player names and arbitrary remote content are never pattern matched.
    public static string Text(string source) => string.IsNullOrEmpty(source) ? source : current.Messages.GetValueOrDefault(source, source);
    public static string Format(string source, params object?[] args) => string.Format(Numbers, Text(source), args);
    /// <summary>how numbers are shown: as the PC's region writes them (1.234 in Germany). A sign that the launcher's letters lack is drawn
    /// as a box or in another font: France's narrow space is a plain one here, and Arabic signs are the ones of the Latin digits beside them.</summary>
    public static CultureInfo Numbers => ReferenceEquals(OpenSmash.Core.Region.Own, numbersOf) ? numbers! : numbers = Shown(numbersOf = OpenSmash.Core.Region.Own);
    static CultureInfo? numbers, numbersOf;
    internal static CultureInfo Shown(CultureInfo region)
    {
        var shown = (CultureInfo)region.Clone(); var n = shown.NumberFormat;
        if (n.NumberGroupSeparator == "\u202f") n.NumberGroupSeparator = "\u00a0";
        if ((n.NumberGroupSeparator + n.NumberDecimalSeparator).Any(c => c >= 0x250 && c != '\u2019')) shown.NumberFormat = (NumberFormatInfo)CultureInfo.InvariantCulture.NumberFormat.Clone();
        return shown;
    }
    /// <summary>a count, or an amount with decimals after it</summary>
    public static string Number(double value, int decimals = 0) => value.ToString(decimals == 0 ? "N0" : "N1", Numbers);
    public static string Interpolate(FormattableString source) => Format(source.Format, source.GetArguments());

    // The embedded HTML receives the same catalog; no second translation dictionary in JavaScript.
    internal static string WebScript => "window.__opensmashLocale=" + JsonSerializer.Serialize(new { language = Language, messages = current.Messages }) + ";";
}
