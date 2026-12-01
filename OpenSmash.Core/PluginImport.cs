using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace OpenSmash.Core;

/// <summary>
/// "Add plugins": copies skyline plugins (.nro) into the plugins folder from single files,
/// folders (searched recursively) or .zip archives (only the .nro entries are read).
/// </summary>
public static class PluginImport
{
    // The plugins the launcher fetches itself. A pack that bundles an older copy of one
    // of these must not replace the fetched one, so archives and folders skip them when
    // already installed. A .nro picked directly always replaces (an explicit choice).
    static readonly HashSet<string> Standard = new(StringComparer.OrdinalIgnoreCase)
    {
        "libsmashline_plugin.nro", "libnro_hook.nro", "libarcropolis.nro",
        "libone_slot_eff.nro", "libthe_csk_collection.nro",
    };

    const long MaxNroBytes = 64L * 1024 * 1024;
    const long MaxTotalBytes = 256L * 1024 * 1024;

    public sealed record Result(List<string> Added, List<string> Skipped, List<string> Errors);

    public static Result Import(IEnumerable<string> sources, string pluginsDir)
    {
        var added = new List<string>();
        var skipped = new List<string>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        Directory.CreateDirectory(pluginsDir);

        void Put(string name, Stream data, bool explicitPick)
        {
            if (!seen.Add(name)) { skipped.Add(name + " (duplicate in this import)"); return; }
            string dest = Path.Combine(pluginsDir, name);
            if (!explicitPick && Standard.Contains(name) && File.Exists(dest))
            { skipped.Add(name + " (already installed)"); return; }
            string tmp = dest + ".tmp";
            try
            {
                using (var o = File.Create(tmp)) data.CopyTo(o);
                File.Move(tmp, dest, true);
                added.Add(name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                try { File.Delete(tmp); } catch (Exception) { }
                seen.Remove(name);
                errors.Add(name + ": " + ex.Message);
            }
        }

        foreach (string src in sources)
        {
            try
            {
                if (Directory.Exists(src))
                {
                    string pluginsFull = Path.GetFullPath(pluginsDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    foreach (string f in Directory.EnumerateFiles(src, "*.nro", SearchOption.AllDirectories))
                    {
                        // A folder that contains the plugins folder: its plugins are already installed.
                        if (Path.GetFullPath(f).StartsWith(pluginsFull, StringComparison.OrdinalIgnoreCase)) continue;
                        long len = new FileInfo(f).Length;
                        if (len > MaxNroBytes || total + len > MaxTotalBytes) { errors.Add(Path.GetFileName(f) + " is too large"); continue; }
                        total += len;
                        using var s = File.OpenRead(f);
                        Put(Path.GetFileName(f), s, false);
                    }
                }
                else if (src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var zip = ZipFile.OpenRead(src);
                    int found = 0;
                    foreach (var e in zip.Entries)
                    {
                        // Only the entry's file name is used, never its path, so a crafted
                        // archive cannot write outside the plugins folder.
                        if (e.Name.Length == 0 || !e.Name.EndsWith(".nro", StringComparison.OrdinalIgnoreCase)) continue;
                        found++;
                        if (e.Length > MaxNroBytes || total + e.Length > MaxTotalBytes) { errors.Add(e.Name + " is too large"); continue; }
                        total += e.Length;
                        using var s = e.Open();
                        Put(e.Name, s, false);
                    }
                    if (found == 0) errors.Add(Path.GetFileName(src) + " has no .nro plugins");
                }
                else if (src.EndsWith(".nro", StringComparison.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(src);
                    if (Path.GetFullPath(src).Equals(Path.GetFullPath(Path.Combine(pluginsDir, name)), StringComparison.OrdinalIgnoreCase))
                    { skipped.Add(name + " (already in the plugins folder)"); continue; }
                    using var s = File.OpenRead(src);
                    Put(name, s, true);
                }
                else errors.Add(Path.GetFileName(src) + " is not a .nro, .zip or folder");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                errors.Add(Path.GetFileName(src) + ": " + ex.Message);
            }
        }
        return new Result(added, skipped, errors);
    }

    public static string Summary(Result r)
    {
        var parts = new List<string>();
        if (r.Added.Count > 0) parts.Add("Added " + string.Join(", ", r.Added) + ".");
        if (r.Skipped.Count > 0) parts.Add("Skipped " + string.Join(", ", r.Skipped) + ".");
        if (r.Errors.Count > 0) parts.Add("Problems: " + string.Join("; ", r.Errors) + ".");
        return parts.Count == 0 ? "Nothing to add." : string.Join("\n", parts);
    }
}
