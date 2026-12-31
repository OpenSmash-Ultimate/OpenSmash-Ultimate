using System.Diagnostics;

namespace OpenSmash.Core;

/// <summary>What is in a folder the player chose for the build, seen by the files' names and sizes alone (tools/gamefiles.py reads
/// them, and has the last word). Said on the page at once, not some steps into the build. A folder that is one too high or too low
/// leads to the right one, where there is only one it can be.</summary>
public static class ChosenFolders
{
    public enum Look { Fine, Missing, None, Empty, Closed }   // (Fine: files were found, or there is too much in it to say no)

    // (names, and the time a slow drive may take: after that the folder is taken as it is)
    const int MostNames = 20_000;
    static readonly TimeSpan Longest = TimeSpan.FromSeconds(.6);
    static readonly string[] Packages = [".nsp", ".xci", ".nsz"];

    sealed class Budget { readonly long _from = Stopwatch.GetTimestamp(); int _names; public bool Over => _names > MostNames || Stopwatch.GetElapsedTime(_from) > Longest; public void Name() => _names++; }
    static bool Trouble(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException;

    static bool Nca(string name) => name.EndsWith(".nca", StringComparison.OrdinalIgnoreCase);
    // The size of a game file, or null for anything else. (Ryujinx keeps an .nca as a folder of that name with the file 00 in it)
    static long? GameFile(FileSystemInfo entry) => entry switch
    {
        FileInfo f when Nca(f.Name) || Packages.Contains(f.Extension, StringComparer.OrdinalIgnoreCase) => Size(f),
        DirectoryInfo d when Nca(d.Name) && File.Exists(Path.Combine(d.FullName, "00")) => Size(new FileInfo(Path.Combine(d.FullName, "00"))),
        _ => null,
    };
    internal static long Size(FileInfo f) { try { return f.ResolveLinkTarget(true) is FileInfo to ? to.Length : f.Length; } catch (Exception e) when (Trouble(e)) { return 1; } }

    /// <summary>the folder with the game files: they are looked for in it and two levels down, as the build does</summary>
    public static Look Game(string folder) => At(folder, 2, GameFile);
    /// <summary>the firmware's .nca files lie in the folder itself</summary>
    public static Look Firmware(string folder) => At(folder, 0, e => Nca(e.Name) ? e is FileInfo f ? Size(f) : 1 : null);
    public static Look Keys(string folder)
    {
        if (!Directory.Exists(folder)) return Look.Missing;
        var file = new FileInfo(Path.Combine(folder, "prod.keys"));
        return file.Exists ? Size(file) > 0 ? Look.Fine : Look.Empty : Look.None;
    }

    static Look At(string folder, int depth, Func<FileSystemInfo, long?> size)
    {
        if (!Directory.Exists(folder)) return Look.Missing;
        var budget = new Budget(); bool empty = false, closed = false;
        bool Holds(DirectoryInfo at, int left)
        {
            try
            {
                var below = new List<DirectoryInfo>();
                foreach (var entry in at.EnumerateFileSystemInfos())
                {
                    budget.Name(); if (budget.Over) return true;
                    if (size(entry) is { } bytes) { if (bytes > 0) return true; empty = true; }
                    else if (entry is DirectoryInfo d) below.Add(d);
                }
                return left > 0 && below.Any(d => Holds(d, left - 1));
            }
            catch (Exception e) when (Trouble(e)) { closed = true; return false; }
        }
        return Holds(new(folder), depth) ? Look.Fine : empty ? Look.Empty : closed ? Look.Closed : Look.None;
    }

    /// <summary>the folder meant by the one that was chosen: that one itself, unless what is looked for is not there and lies in
    /// exactly one place under it, or right above</summary>
    public static string Meant(string kind, string chosen)
    {
        try
        {
            if (File.Exists(chosen)) chosen = Path.GetDirectoryName(Path.GetFullPath(chosen)) ?? chosen;   // (one of the files)
            Func<string, Look> look = kind switch { "game" => Game, "keys" => Keys, _ => Firmware };
            if (look(chosen) != Look.None) return chosen;
            string? up = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen)));
            if (up != null && kind == "keys" && Keys(up) == Look.Fine) return up;
            // (into one of an emulator's .nca folders; its files are the ones above)
            if (up != null && kind != "keys" && Nca(chosen) && look(up) == Look.Fine) return up;
            var places = Under(chosen, kind);
            if (kind == "firmware" && places.Where(OfTheSystem).ToList() is [var own]) return own;
            if (kind == "game") places.RemoveAll(OfTheSystem);   // (an emulator keeps the firmware beside the games)
            if (places.Count == 0) return chosen;
            string all = places.Aggregate(Shared);
            // (all of an emulator's games, not only the one numbered folder that is filled so far)
            for (string? at = all; at != null && at.Length > chosen.Length; at = Path.GetDirectoryName(at)) if (Path.GetFileName(at).Equals("registered", StringComparison.OrdinalIgnoreCase)) { all = at; break; }
            return all.Length > Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen)).Length && look(all) == Look.Fine ? all : chosen;
        }
        catch (Exception e) when (Trouble(e)) { return chosen; }
    }
    static bool OfTheSystem(string at) => at.Replace('\\', '/').EndsWith("/system/Contents/registered", StringComparison.OrdinalIgnoreCase);

    // Every folder down to six levels that holds such files itself; none when there is too much to look through.
    static List<string> Under(string folder, string kind)
    {
        var found = new List<string>(); var budget = new Budget(); var next = new Queue<(DirectoryInfo At, int Depth)>(); next.Enqueue((new(Path.GetFullPath(folder)), 0));
        while (next.TryDequeue(out var now))
            try
            {
                bool holds = false;
                foreach (var entry in now.At.EnumerateFileSystemInfos())
                {
                    budget.Name(); if (budget.Over) return [];
                    if (kind switch { "keys" => entry is FileInfo { Name: "prod.keys" } f && Size(f) > 0, "game" => GameFile(entry) > 0, _ => Nca(entry.Name) }) holds = true;
                    else if (entry is DirectoryInfo d && now.Depth < 6 && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) next.Enqueue((d, now.Depth + 1));
                }
                if (holds) found.Add(now.At.FullName);
            }
            catch (Exception e) when (Trouble(e)) { }
        return found;
    }
    static string Shared(string a, string b)
    {
        var same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (!(b + Path.DirectorySeparatorChar).StartsWith(Path.TrimEndingDirectorySeparator(a) + Path.DirectorySeparatorChar, same) && Path.GetDirectoryName(a) is { } up) a = up;
        return a;
    }

    /// <summary>the OpenSmash meant by a chosen folder: it, one right in it, or the one it lies in; null: none, or several</summary>
    public static string? OpenSmash(string chosen)
    {
        try
        {
            for (string? at = Path.GetFullPath(chosen); at != null; at = Path.GetDirectoryName(at)) if (Project.IsProject(at)) return at;
            return Directory.EnumerateDirectories(chosen).Take(500).Where(Project.IsProject).Take(2).ToArray() is [var one] ? one : null;
        }
        catch (Exception e) when (Trouble(e)) { return null; }
    }

    // What setup was last started with. The build writes its own list (dump/build_folders.txt) only at the step that reads the game
    // files, a long way into a first build: a launcher that was closed or cut off before asked for everything again.
    static string Kept(Project p) => p.PathIn("build", "setup_folders.txt");
    public static void Keep(Project p, string game, string keys, string firmware, string name)
    {
        try
        {
            Directory.CreateDirectory(p.PathIn("build")); string file = Kept(p), part = file + ".tmp";
            File.WriteAllLines(part, [$"game={game}", $"keys={keys}", $"firmware={firmware}", $"name={name}"]); File.Move(part, file, true);
        }
        catch (Exception e) when (Trouble(e)) { Trace.WriteLine(e); }
    }
    /// <summary>the folders to show, by their names: the build's own list, or what setup was last started with while no build has
    /// got that far. "firmware" is there and empty when the player went without.</summary>
    public static Dictionary<string, string> Remembered(Project p)
    {
        string own = p.PathIn("dump", "build_folders.txt"); var built = Read(own); var kept = Read(Kept(p));
        if (kept.Count == 0) return built;
        bool same = built.GetValueOrDefault("game") == kept.GetValueOrDefault("game") && built.GetValueOrDefault("keys") == kept.GetValueOrDefault("keys");
        bool newer = !p.IsBuilt && (built.Count == 0 || File.GetLastWriteTimeUtc(Kept(p)) > File.GetLastWriteTimeUtc(own));
        return same || newer ? kept : built;
    }
    static Dictionary<string, string> Read(string file)
    {
        var said = new Dictionary<string, string>();
        try { if (File.Exists(file)) foreach (string line in File.ReadAllLines(file)) if (line.IndexOf('=') is > 0 and var i) said[line[..i]] = line[(i + 1)..].Trim(); }
        catch (Exception e) when (Trouble(e)) { }
        return said;
    }
}
