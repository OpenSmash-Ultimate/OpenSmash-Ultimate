namespace OpenSmash.Core;

/// <summary>Volume in a new install: 25, set before the game first starts. The game's own 100 is loud for a first evening, and it writes
/// it itself at its first start (runtime/gpu_display.c), the hidden ones of the setup included; a display.ini that is there it
/// takes as it is, with its own defaults for the lines that are not in it. An install the game ever started in keeps what it has.</summary>
public static class FirstVolume
{
    public const string Percent = "25";

    /// <summary>nothing was ever built or played in this folder: no game, no config/ (the game makes it at its first start), no save, and
    /// no settings of an ssbu-recomp in it, which the game would take over (runtime/hle_config.c find_sr)</summary>
    public static bool Starts(Project p) => !p.IsBuilt && !File.Exists(p.PathIn("config", "version.ini")) && !Directory.Exists(p.PathIn("save"))
        && !new[] { p.PathIn("build_location.txt"), p.PathIn("ssbu-recomp", "build_location.txt") }.Any(File.Exists)
        && !new[] { "build", "build-linux", "build-macos" }.Any(b => Directory.Exists(p.PathIn(b, "config")) || Directory.Exists(p.PathIn("ssbu-recomp", b, "config")));

    /// <summary>written once; a volume that is there (set in Settings during the setup) stays</summary>
    public static void Write(Project p)
    {
        try
        {
            string display = p.ConfigFile("display.ini");
            if (Starts(p) && IniFile.Value(display, null, "volume") is not { Length: > 0 }) IniFile.Set(display, null, "volume", Percent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Updater.Log(p.Root, "volume: not set to " + Percent + " (" + e.Message + ")"); }
    }
}
