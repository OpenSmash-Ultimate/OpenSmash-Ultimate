namespace OpenSmash.Core;

/// <summary>What a start of the game needs on this PC, looked at before it: a game whose folders were moved to a drive that is
/// not connected, or deleted, ends in its first second with a message only its log has.</summary>
public static class GameFiles
{
    /// <summary>Away: a folder that is elsewhere (another drive) and not there now; Gone: a file missing from this folder.</summary>
    public sealed record Missing(bool Away, string Path);

    public static Missing? Look(Project p)
    {
        try
        {
            // (tools/data_location.py moves dump and build and leaves links in their place)
            foreach (string folder in Folders(p))
                if (AwayLink(folder) is { } target) return new(true, target);
            if (!p.IsBuilt) return new(false, p.GameExecutable);
            string cfg = p.PathIn("dump", "modules", "romfs.cfg");
            if (!File.Exists(cfg)) return new(false, cfg);
            // (it names the game's own files, which may lie anywhere: runtime/hle_fs.c rom_open. The ones in dump/modules are
            // found again after a move of the folder, so they are left to the game)
            var lines = File.ReadLines(cfg).Take(20).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            var named = lines.Length == 0 ? [] : lines[0] == "layered" ? lines.Skip(1) : lines.Take(1);
            foreach (string file in named)
                if (Path.IsPathRooted(file) && !file.Replace('\\', '/').Contains("dump/modules/", StringComparison.OrdinalIgnoreCase) && !File.Exists(file))
                    return new(true, file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }   // (not known: the game says it itself)
        return null;
    }

    /// <summary>a folder of the game that is on a drive or in a folder not there now; null: none. For an install that looks
    /// as if the game was never built.</summary>
    public static string? AwayFolder(Project p) => Folders(p).Select(AwayLink).FirstOrDefault(f => f != null);

    static string[] Folders(Project p) => [p.PathIn(p.Platform switch { DesktopPlatform.Windows => "build", DesktopPlatform.MacOS => "build-mac", _ => "build-linux" }), p.PathIn("dump")];

    static string? AwayLink(string folder)
    {
        // (the target is looked for, not the link: on Windows a link is there even when what it leads to is gone)
        try { return new DirectoryInfo(folder).LinkTarget is { Length: > 0 } to && Path.GetFullPath(to, Path.GetDirectoryName(folder)!) is var target && !Directory.Exists(target) ? target : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
