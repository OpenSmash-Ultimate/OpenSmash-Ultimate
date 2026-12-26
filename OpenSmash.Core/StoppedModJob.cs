// SPDX-License-Identifier: GPL-3.0-or-later
// A mod's install that was stopped half way, because the player closed the launcher anyway: what it left behind is cleared
// away, right then and, where a file was still held, at the launcher's next start. Before such a job a note says which mod
// folders were there; it goes when the job ends by itself.
//
// What tools/mods.py can leave when it is ended: its folders in the system's temporary files (the download, the unpacked
// archive), "mods/.new-mod" (a copy that was not whole yet), "mods/.old-mod" (the copy from before, moved aside while the new
// one took its place) and a mod's folder that is whole but not yet in mods.json, which the list would show as a mod of the
// player's own, turned off and without its name.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
namespace OpenSmash.Core;

public static class StoppedModJob
{
    static string Note(string root) => Path.Combine(root, "build", "work", "mod-job.json");
    static readonly string[] TempStarts = ["opensmash-dl-", "opensmash-mod-"];

    static string[] Folders(string mods) => Directory.Exists(mods) ? [.. Directory.GetDirectories(mods).Select(d => Path.GetFileName(d)!).Where(n => !n.StartsWith('.'))] : [];

    /// <summary>before the job: which mods are there now. False where the note can't be written, and the job can't be stopped then.</summary>
    public static bool Begin(string root, string? temp = null, string name = "")
    {
        try
        {
            temp ??= Path.GetTempPath();
            var there = Directory.Exists(temp) ? Directory.GetDirectories(temp).Select(d => Path.GetFileName(d)!).Where(n => TempStarts.Any(n.StartsWith)).ToArray() : [];
            Directory.CreateDirectory(Path.GetDirectoryName(Note(root))!);
            File.WriteAllText(Note(root), JsonSerializer.Serialize(new { name, before = Folders(Path.Combine(root, "mods")), temp = there }));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>the job ended by itself</summary>
    public static void End(string root) { try { File.Delete(Note(root)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    public static bool Left(string root) => File.Exists(Note(root));

    /// <summary>the mod that the note is about, for telling the player at the next start that it was not installed; "" when it has no name</summary>
    public static string Name(string root)
    {
        try { using var note = JsonDocument.Parse(File.ReadAllText(Note(root))); return note.RootElement.TryGetProperty("name", out var name) ? name.GetString() ?? "" : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return ""; }
    }

    /// <summary>downloads and unpacked archives of the mods tool that an earlier launcher left in the temporary files, a day old or more
    /// (a launcher that was ended while a mod installed, before there was a note: 79 MB of Dry Bowser stayed that way)</summary>
    public static void ClearOld(string? temp = null, DateTime? now = null)
    {
        temp ??= Path.GetTempPath(); var limit = (now ?? DateTime.UtcNow).AddDays(-1);
        try
        {
            foreach (string dir in Directory.GetDirectories(temp).Where(d => TempStarts.Any(Path.GetFileName(d)!.StartsWith)))
                try { if (Newest(dir) < limit) Gone(dir); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    static DateTime Newest(string folder) => Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc).Append(Directory.GetLastWriteTimeUtc(folder)).Max();

    /// <summary>clears away what a stopped job left. True when nothing is left; else the note stays and the next start tries again.</summary>
    public static bool Clean(string root, string? temp = null)
    {
        if (!Left(root)) return true;
        string mods = Path.Combine(root, "mods"); bool all = true;
        string[] before, tempBefore;
        try
        {
            using var note = JsonDocument.Parse(File.ReadAllText(Note(root)));
            before = [.. note.RootElement.GetProperty("before").EnumerateArray().Select(n => n.GetString() ?? "")];
            tempBefore = [.. note.RootElement.GetProperty("temp").EnumerateArray().Select(n => n.GetString() ?? "")];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {   // (a note that can't be read says nothing about which folders are new: only the half copy goes)
            all &= Gone(Path.Combine(mods, ".new-mod")); if (all) End(root); return all && !Left(root);
        }
        void Try(Func<bool> step) { try { all &= step(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { all = false; } }

        Try(() => Gone(Path.Combine(mods, ".new-mod")));
        var listed = Listed(mods);
        // The copy from before goes back where exactly one mod of the list has no folder; else it stays as it is, for nothing says whose it was.
        string old = Path.Combine(mods, ".old-mod");
        if (Directory.Exists(old) && listed != null && listed.Where(n => !Directory.Exists(Path.Combine(mods, n))).ToArray() is [var lost])
            Try(() => { Directory.Move(old, Path.Combine(mods, lost)); return true; });
        else if (Directory.Exists(old) && listed != null && listed.All(n => Directory.Exists(Path.Combine(mods, n)))) Try(() => Gone(old));   // (the new one took its place)
        // A folder that came with the job and is not in the list: whole, but nothing says what it is.
        if (listed != null) foreach (string name in Folders(mods).Except(before, StringComparer.OrdinalIgnoreCase).Where(n => !listed.Contains(n, StringComparer.OrdinalIgnoreCase)))
            Try(() => Gone(Path.Combine(mods, name)));
        else all = false;   // (the list can't be read now)
        temp ??= Path.GetTempPath();
        if (Directory.Exists(temp)) foreach (string dir in Directory.GetDirectories(temp).Where(d => TempStarts.Any(Path.GetFileName(d)!.StartsWith) && !tempBefore.Contains(Path.GetFileName(d))))
            Try(() => Gone(dir));
        if (all) End(root);
        return all && !Left(root);
    }

    static bool Gone(string folder)
    {
        if (!Directory.Exists(folder)) return true;
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);   // (a read-only file of an archive)
        Directory.Delete(folder, true); return !Directory.Exists(folder);
    }

    /// <summary>the mods of mods.json, or of its copy; null when neither can be read</summary>
    static string[]? Listed(string mods)
    {
        if (!File.Exists(Path.Combine(mods, "mods.json")) && !File.Exists(Path.Combine(mods, "mods.json.bak"))) return [];
        foreach (string file in new[] { "mods.json", "mods.json.bak" })
            try
            {
                using var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(mods, file)));
                return state.RootElement.TryGetProperty("mods", out var list) && list.ValueKind == JsonValueKind.Object ? [.. list.EnumerateObject().Select(m => m.Name)] : [];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }
}
