// The scripts the launcher writes into an older install must not look like a change of the game's own code: an older
// tools/skyline.py takes any file under tools/ that is newer than the game for one, and asked for "Update the game".
using OpenSmash.Core;

static class LayoutDateChecks
{
    public static void Run(string root)
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }
        string[] written = { "tools/linux/install.sh", "tools/linux/play.sh", "tools/mac/install.sh", "tools/mac/play.sh", "tools/linux/askpass.sh" };
        DateTime installed = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), built = installed.AddHours(1);

        // an install from before the scripts moved, its game built an hour after it was unpacked
        string old = Directory.CreateDirectory(Path.Combine(root, "old")).FullName;
        foreach (string name in new[] { "install-windowsmash.sh", "play-ssbu.sh" }) { File.WriteAllText(Path.Combine(old, name), "#!/bin/sh\n"); File.SetLastWriteTimeUtc(Path.Combine(old, name), installed); }
        ProjectLayout.Normalize(old);
        Check(written.All(f => File.Exists(Path.Combine(old, f))), "layout: an older install gets the scripts of today's places");
        Check(written.All(f => File.GetLastWriteTimeUtc(Path.Combine(old, f)) <= built), "layout: none of them is newer than the game that was built there (no \"The game's own code changed\")");

        // one that an earlier launcher already wrote them into, dated that day: put right at the next start, but not a file the player changed
        string hit = Directory.CreateDirectory(Path.Combine(root, "hit")).FullName;
        foreach (string name in new[] { "install-windowsmash.sh", "play-ssbu.sh" }) { File.WriteAllText(Path.Combine(hit, name), "#!/bin/sh\n"); File.SetLastWriteTimeUtc(Path.Combine(hit, name), installed); }
        ProjectLayout.Normalize(hit);
        DateTime today = DateTime.UtcNow;
        foreach (string f in written) File.SetLastWriteTimeUtc(Path.Combine(hit, f), today);
        string own = Path.Combine(hit, "tools/linux/play.sh"); File.AppendAllText(own, "# mine\n"); File.SetLastWriteTimeUtc(own, today);
        ProjectLayout.Normalize(hit);
        Check(written.Where(f => f != "tools/linux/play.sh").All(f => File.GetLastWriteTimeUtc(Path.Combine(hit, f)) <= built), "layout: scripts an earlier start wrote with that day's date get the old date too");
        Check(File.GetLastWriteTimeUtc(own) > built && File.ReadAllText(own).EndsWith("# mine\n"), "layout: a script that was changed since keeps its date and its text");

        // a current install has nothing to put right
        string now = Directory.CreateDirectory(Path.Combine(root, "now")).FullName;
        ProjectLayout.Normalize(now);
        Check(!Directory.Exists(Path.Combine(now, "tools")), "layout: a current install is left alone");
    }
}
