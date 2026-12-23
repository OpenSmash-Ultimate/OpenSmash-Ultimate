namespace OpenSmash.Launcher2.Services;

/// <summary>Where the OpenSmash folder is, and where its settings files are. Nothing here depends on a window, so both
/// can move to OpenSmash.Core once the other launchers use them too (each has its own copy today: OpenSmash.Launcher
/// Program.cs GameFolder.ConfigFile, OpenSmash.Avalonia Core/Project.cs, tools/weblauncher/launcher.py).</summary>
public static class ProjectFolder
{
    /// <summary>The OpenSmash folder to show: --project, then OPENSMASH_PROJECT, then the folder this exe is in (or the
    /// repo above a build output folder), then the one the installer remembered (%LOCALAPPDATA%\OpenSmash\project_folder.txt).
    /// Null when none of them is an OpenSmash folder.</summary>
    public static string? Find(string? explicitPath)
    {
        foreach (string? candidate in Candidates(explicitPath))
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string full;
            try { full = Path.GetFullPath(candidate.Trim().Trim('"')); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (IsProject(full)) return full;
        }
        return null;
    }

    static IEnumerable<string?> Candidates(string? explicitPath)
    {
        yield return explicitPath;
        yield return Environment.GetEnvironmentVariable("OPENSMASH_PROJECT");
        yield return ExeRoot(AppContext.BaseDirectory);
        yield return Remembered();
    }

    /// <summary>An OpenSmash folder: one the installer made (tools\install_opensmash.ps1, as ProjectSetup.IsProject checks), or
    /// one whose settings are already in config\ (config\version.ini).</summary>
    public static bool IsProject(string dir)
    {
        try
        {
            return Directory.Exists(dir) && (File.Exists(Path.Combine(dir, "tools", "install_opensmash.ps1"))
                                             || File.Exists(Path.Combine(dir, "config", "version.ini")));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    // The folder the exe counts as its own: where it lives, or the repo root above a build output folder
    // (OpenSmash.Launcher2\bin\Debug\net8.0 -> the repo). A developer's repo checkout is not an install, so a checkout
    // without config\version.ini is passed over and the remembered install is used.
    static string ExeRoot(string baseDir)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(baseDir));
        for (int up = 0; dir != null && up < 5; up++, dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "config", "version.ini"))) return dir.FullName;
        return "";
    }

    static string? Remembered()
    {
        try
        {
            string? settings = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR");
            if (string.IsNullOrEmpty(settings))
                settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSmash");
            string file = Path.Combine(settings, "project_folder.txt");
            return File.Exists(file) ? File.ReadLines(file).FirstOrDefault(l => l.Trim().Length > 0) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    static readonly string[] ConfigNames =
        ["display.ini", "controllers.ini", "online_name.txt", "online_server.txt", "online_direct.txt", "online_delay.txt",
         "launcher.ini", "join_code.txt", "upnp_warn_off.txt", "online_rollback.txt", "online_protocol.txt"];

    /// <summary>A settings file's path, as runtime/config_folder.h finds it: in config\ once config\version.ini exists,
    /// else in the folder itself; online_server.txt stays in the folder until config\ has its own copy.</summary>
    public static string ConfigFile(string root, string name)
    {
        if (!ConfigNames.Contains(name)) throw new ArgumentException("Unknown settings file: " + name);
        string migrated = Path.Combine(root, "config", name);
        return File.Exists(Path.Combine(root, "config", "version.ini"))
               && (name != "online_server.txt" || File.Exists(migrated)) ? migrated : Path.Combine(root, name);
    }
}
