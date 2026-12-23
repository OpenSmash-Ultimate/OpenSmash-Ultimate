namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The Play mode played last, kept in build\launch_mode.txt as the other launchers keep it (vanilla, mods, arena, hdr:
/// OpenSmash.Launcher LauncherForm.PlayMenu.cs SetLastMode, OpenSmash.Avalonia PlayArtwork.cs): the Play page opens on it.
/// </summary>
internal static class LastMode
{
    static string File_(string root) => Path.Combine(root, "build", "launch_mode.txt");

    /// <summary>The Play page's mode id (ranked, vanilla, modded, hdr) of the last start; null when none is known.</summary>
    public static string? Load(string root)
    {
        try
        {
            string path = File_(root);
            string m = File.Exists(path) ? File.ReadAllText(path).Trim().ToLowerInvariant() : "";
            return m switch { "vanilla" => "vanilla", "mods" => "modded", "arena" => "ranked", "hdr" => "hdr", _ => null };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A start of this mode (ranked, vanilla, modded, hdr): written in the other launchers' words.</summary>
    public static void Save(string root, string mode)
    {
        string word = mode switch { "ranked" => "arena", "modded" => "mods", "vanilla" => "vanilla", "hdr" => "hdr", _ => "" };
        if (word.Length == 0) return;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "build"));
            File.WriteAllText(File_(root), word + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A one-word setting file that says "off" (config\crash_reports.txt).</summary>
    public static bool SaysOff(string file)
    {
        try { return File.Exists(file) && File.ReadAllText(file).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
