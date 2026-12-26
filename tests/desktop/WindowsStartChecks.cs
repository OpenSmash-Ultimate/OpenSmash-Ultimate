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

        // OpenSmash.exe is this launcher: what it says to the installer, and an installer too old to update the copy
        var project = new Project(install, DesktopPlatform.Windows);
        check(Commands.IsInstallsLauncher(project, Path.Combine(install, "OpenSmash.exe")) && !Commands.IsInstallsLauncher(project, Path.Combine(downloads, "OpenSmash.exe"))
            && !Commands.IsInstallsLauncher(new Project(install, DesktopPlatform.Linux), Path.Combine(install, "OpenSmash.exe")), "the install's OpenSmash.exe is known from one that lies elsewhere");
        check(!Commands.GuiEnvironment(project).ContainsKey("OPENSMASH_LAUNCHER_REBUILDS"), "a launcher from elsewhere lets the installer bring OpenSmash.exe up to date");
        string here = AppContext.BaseDirectory; while (!File.Exists(Path.Combine(here, "tools", "install_opensmash.ps1"))) here = Path.GetDirectoryName(here)!;
        byte[] today = File.ReadAllBytes(Path.Combine(here, "tools", "install_opensmash.ps1"));
        check(!OldInstaller.Outdated(System.Text.Encoding.UTF8.GetString(today)), "today's installer is new enough for an update");
        void Refresh(byte[] sent) => Task.Run(() => OldInstaller.Refresh(project, () => Task.FromResult(sent))).GetAwaiter().GetResult();
        string script = project.Installer, unpacks = "param([switch]$UpdateOnly)\nfunction Expand-ZipShort {}\n";
        foreach (var (old, what) in new[] { ("param([switch]$DryRun)", "from before the rename"), ("param([switch]$UpdateOnly)", "of 0.5.7"), (unpacks, "of 0.5.9") })
        {
            File.WriteAllText(script, old); Refresh(today);
            check(File.ReadAllBytes(script).SequenceEqual(today), "an installer " + what + " is replaced before the update");
        }
        File.WriteAllText(script, unpacks); Refresh([1, 2, 3]);
        check(File.ReadAllText(script) == unpacks, "one that can update stays when GitHub sends something else");
        File.WriteAllText(script, "param([switch]$DryRun)"); bool stopped = false;
        try { Refresh([1, 2, 3]); } catch (InvalidOperationException) { stopped = true; }
        check(stopped && File.ReadAllText(script) == "param([switch]$DryRun)", "one that cannot stops the update, and nothing is changed");

        string commit = new('b', 40);
        var source = BootstrapSource.Of(new Release { Commit = commit });
        check(source.Revision == commit && source.ArchiveUrl.EndsWith("/zip/" + commit) && source.Sha256 == "", "the first start downloads the release's own commit");
        bool refused = false;
        try { BootstrapSource.Of(new Release { Commit = "main" }); } catch (InvalidDataException) { refused = true; }
        check(refused, "a release that names no commit is not downloaded");
        check(GameExitReport.Describe(unchecked((int)0xC0E90002), "", false, true)?.Body == SmartAppControl.Advice, "a game Smart App Control blocked says how to turn it off");
    }
}
