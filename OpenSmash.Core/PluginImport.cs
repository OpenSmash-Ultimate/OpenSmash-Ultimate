using System;
using System.Collections.Generic;
using System.IO;

namespace OpenSmash.Core;

/// <summary>
/// "Add plugins": copies skyline plugins (.nro) into the plugins folder from a picked folder
/// (searched recursively).
/// </summary>
public static class PluginImport
{
    // The plugins the launcher fetches itself. A pack that bundles an older copy of one
    // of these must not replace the fetched one, so they are skipped when already installed.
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

        void Put(string name, Stream data)
        {
            if (!seen.Add(name)) { skipped.Add(name + " (duplicate in this import)"); return; }
            string dest = Path.Combine(pluginsDir, name);
            if (Standard.Contains(name) && File.Exists(dest))
            { skipped.Add(name + " (already installed)"); return; }
            string tmp = dest + ".tmp";
            try
            {
                using (var o = File.Create(tmp)) data.CopyTo(o);
                InstallFiles.Move(tmp, dest, overwrite: true);   // (an antivirus reading it: tried again)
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
                        Put(Path.GetFileName(f), s);
                    }
                }
                else errors.Add(src + " is not a folder");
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
