// SPDX-License-Identifier: GPL-3.0-or-later
// A mod's install stopped by "Close anyway": what OpenSmash.Core/StoppedModJob.cs clears away, and what it must leave.
using System;
using System.IO;
using OpenSmash.Core;

static class StoppedModJobChecks
{
    public static void Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "opensmash stopped job " + Guid.NewGuid().ToString("N")), mods = Path.Combine(root, "mods"), temp = Path.Combine(root, "temp");
        try
        {
            void Mod(string name, string file = "a.txt") { Directory.CreateDirectory(Path.Combine(mods, name)); File.WriteAllText(Path.Combine(mods, name, file), "x"); }
            bool There(string name) => Directory.Exists(Path.Combine(mods, name));
            Directory.CreateDirectory(temp); Directory.CreateDirectory(Path.Combine(temp, "opensmash-dl-older")); Directory.CreateDirectory(Path.Combine(temp, "other"));
            Mod("Kept"); Mod("Off");
            File.WriteAllText(Path.Combine(mods, "mods.json"), "{\"order\":[\"Kept\",\"Off\"],\"mods\":{\"Kept\":{\"enabled\":true},\"Off\":{\"enabled\":false}}}");
            check(!StoppedModJob.Left(root) && StoppedModJob.Clean(root, temp) && There("Kept"), "stopped job: without a note nothing is touched");

            // (stopped while the new mod's folder was whole but not in the list yet, with the download and the unpacked archive still there)
            check(StoppedModJob.Begin(root, temp) && StoppedModJob.Left(root), "stopped job: the note is written before the job");
            Mod("Dry Bowser"); Mod("Copied in by hand"); Mod(".new-mod"); Directory.CreateDirectory(Path.Combine(temp, "opensmash-dl-abc")); File.WriteAllText(Path.Combine(temp, "opensmash-dl-abc", "dry.zip"), "x");
            File.SetAttributes(Path.Combine(temp, "opensmash-dl-abc", "dry.zip"), FileAttributes.ReadOnly); Directory.CreateDirectory(Path.Combine(temp, "opensmash-mod-def", "x"));
            check(StoppedModJob.Clean(root, temp), "stopped job: everything could be cleared away");
            check(!There(".new-mod"), "stopped job: the half copy is gone");
            check(File.Exists(Path.Combine(mods, "Copied in by hand", "a.txt")) && There("Dry Bowser"), "stopped job: a whole folder that came meanwhile stays, for it may be the player's own");
            check(There("Kept") && There("Off") && File.Exists(Path.Combine(mods, "mods.json")), "stopped job: the mods from before and the list stay");
            check(!Directory.Exists(Path.Combine(temp, "opensmash-dl-abc")) && !Directory.Exists(Path.Combine(temp, "opensmash-mod-def")), "stopped job: its download and unpacked files are gone, a read-only one too");
            check(Directory.Exists(Path.Combine(temp, "opensmash-dl-older")) && Directory.Exists(Path.Combine(temp, "other")), "stopped job: temporary folders from before it, and other programs', stay");
            check(!StoppedModJob.Left(root), "stopped job: the note is gone once all is clear");

            // (stopped after the mod was in the list: it is whole and stays)
            StoppedModJob.Begin(root, temp); Mod("Whole");
            File.WriteAllText(Path.Combine(mods, "mods.json"), "{\"order\":[\"Kept\",\"Off\",\"Whole\"],\"mods\":{\"Kept\":{\"enabled\":true},\"Off\":{\"enabled\":false},\"Whole\":{\"enabled\":true}}}");
            check(StoppedModJob.Clean(root, temp) && There("Whole"), "stopped job: a mod that reached the list stays");

            // (stopped while the same download replaced the copy that was there: the old one was moved aside and the new one not in place yet)
            StoppedModJob.Begin(root, temp); Directory.Move(Path.Combine(mods, "Whole"), Path.Combine(mods, ".old-mod")); Mod(".new-mod");
            check(StoppedModJob.Clean(root, temp) && There("Whole") && File.Exists(Path.Combine(mods, "Whole", "a.txt")) && !There(".old-mod") && !There(".new-mod"), "stopped job: the copy from before is put back where the new one had not taken its place");
            // (… and when the new one was in place already, the old copy is what is left over)
            StoppedModJob.Begin(root, temp); Mod(".old-mod");
            check(StoppedModJob.Clean(root, temp) && There("Whole") && !There(".old-mod"), "stopped job: the copy from before goes once the new one is in its place");

            // (a job that ended by itself leaves no note, and a later start clears nothing)
            StoppedModJob.Begin(root, temp); StoppedModJob.End(root); Mod("Dropped in by hand");
            check(StoppedModJob.Clean(root, temp) && There("Dropped in by hand"), "stopped job: after a job that ended by itself nothing is cleared");

            // (what an earlier launcher left in the temporary files goes after a day, and nothing younger or of another program)
            Directory.CreateDirectory(Path.Combine(temp, "opensmash-dl-fresh")); File.WriteAllText(Path.Combine(temp, "opensmash-dl-older", "dry.7z"), "x");
            StoppedModJob.ClearOld(temp, DateTime.UtcNow.AddDays(2)); check(!Directory.Exists(Path.Combine(temp, "opensmash-dl-older")) && !Directory.Exists(Path.Combine(temp, "opensmash-dl-fresh")) && Directory.Exists(Path.Combine(temp, "other")), "stopped job: downloads left by an earlier launcher go after a day, other programs' folders stay");
            Directory.CreateDirectory(Path.Combine(temp, "opensmash-dl-fresh")); StoppedModJob.ClearOld(temp); check(Directory.Exists(Path.Combine(temp, "opensmash-dl-fresh")), "stopped job: a download of today stays, for it may be running");
            StoppedModJob.Begin(root, temp, "Dry Bowser"); check(StoppedModJob.Name(root) == "Dry Bowser", "stopped job: the note names the mod, for the next start to say"); StoppedModJob.End(root);

            // (the list can't be read: no folder is taken for new, and the note stays for the next start)
            StoppedModJob.Begin(root, temp); Mod("Unknown"); File.WriteAllText(Path.Combine(mods, "mods.json"), "{"); File.WriteAllText(Path.Combine(mods, "mods.json.bak"), "{");
            check(!StoppedModJob.Clean(root, temp) && There("Unknown") && StoppedModJob.Left(root), "stopped job: with a list that does not read no mod folder is removed, and it is tried again later");
        }
        finally { try { foreach (string f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(root, true); } catch (IOException) { } }
    }
}
