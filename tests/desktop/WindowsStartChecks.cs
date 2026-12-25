// The start on Windows (OpenSmash.Avalonia/WindowsStart.cs) and what the first start downloads there. The parts that need a
// real Windows desktop are in tests/test_avalonia_windows.py.
using OpenSmash;
using OpenSmash.Core;

static class WindowsStartChecks
{
    public static void Run(string temporary, Action<bool, string> check)
    {
        string root = Path.Combine(temporary, "windows-start"), install = Path.Combine(root, "install"), downloads = Path.Combine(root, "Downloads");
        Directory.CreateDirectory(Path.Combine(install, "runtime")); Directory.CreateDirectory(Path.Combine(install, "tools")); Directory.CreateDirectory(downloads);
        File.WriteAllText(Path.Combine(install, "tools", "os_mods.py"), "");
        string? before = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR");
        Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", Path.Combine(root, "settings"));
        try
        {
            check(WindowsStart.WithInstall([], downloads).Length == 0, "a start with no install on this PC goes to the first-run screen");
            InstallFolder.Remember(install);
            check(WindowsStart.WithInstall([], downloads).SequenceEqual(["--project", install]), "a launcher in Downloads opens the install OpenSmash.exe set up");
            check(WindowsStart.WithInstall(["--installer"], downloads).SequenceEqual(["--installer", "--project", install]), "the other arguments are kept");
            check(WindowsStart.WithInstall(["--first-run"], downloads).SequenceEqual(["--first-run"]), "--first-run ignores the remembered install");
            check(WindowsStart.WithInstall(["--project", "elsewhere"], downloads).SequenceEqual(["--project", "elsewhere"]), "a folder that is given wins");
            string own = Path.Combine(root, "own");
            Directory.CreateDirectory(Path.Combine(own, "runtime")); Directory.CreateDirectory(Path.Combine(own, "tools")); File.WriteAllText(Path.Combine(own, "tools", "os_mods.py"), "");
            check(WindowsStart.FindInstall(own) == Path.GetFullPath(own), "the folder the launcher is in comes before the remembered one");
            InstallFolder.Remember(Path.Combine(root, "gone"));
            check(WindowsStart.FindInstall(downloads) == null, "a remembered folder that is gone is not opened");
        }
        finally { Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", before); }

        string commit = new('b', 40);
        var source = BootstrapSource.Of(new Release { Commit = commit });
        check(source.Revision == commit && source.ArchiveUrl.EndsWith("/zip/" + commit) && source.Sha256 == "", "the first start downloads the release's own commit");
        bool refused = false;
        try { BootstrapSource.Of(new Release { Commit = "main" }); } catch (InvalidDataException) { refused = true; }
        check(refused, "a release that names no commit is not downloaded");
        check(GameExitReport.Describe(unchecked((int)0xC0E90002), "", false, true)?.Body == SmartAppControl.Advice, "a game Smart App Control blocked says how to turn it off");
    }
}
