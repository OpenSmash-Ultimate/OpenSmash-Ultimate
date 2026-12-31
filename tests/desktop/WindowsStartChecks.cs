// The start on Windows (OpenSmash.Avalonia/WindowsStart.cs) and what the first start downloads there. The parts that need a
// real Windows desktop are in tests/test_avalonia_windows.py.
using OpenSmash;
using OpenSmash.Core;

static class WindowsStartChecks
{
    /// <summary>an OpenSmash.exe that is not the game folder's (OpenSmash.Core/LauncherCopy.cs)</summary>
    static void Outside(string root, Action<bool, string> check)
    {
        // (a program that says it is a launcher of this version: this one's own, with the number in its version resource changed)
        byte[] real = File.ReadAllBytes(typeof(MainWindow).Assembly.Location), number = System.Text.Encoding.Unicode.GetBytes("0.0.0-dev");
        byte[] Launcher(string version)
        {
            var made = (byte[])real.Clone(); var to = System.Text.Encoding.Unicode.GetBytes(version);
            for (int i = 0; (i = made.AsSpan(i).IndexOf(number) is var at and >= 0 ? i + at : -1) >= 0; i += to.Length) to.CopyTo(made, i);
            return made;
        }
        string install = Path.Combine(root, "outside"), downloads = Path.Combine(root, "outside's Downloads"), mine = Path.Combine(install, "OpenSmash.exe"), copy = Path.Combine(downloads, "OpenSmash (1).exe");
        Directory.CreateDirectory(Path.Combine(install, "runtime")); Directory.CreateDirectory(Path.Combine(install, "tools")); Directory.CreateDirectory(downloads); File.WriteAllText(Path.Combine(install, "tools", "os_mods.py"), "");
        byte[] now = Launcher("0.6.8-dev"), old = Launcher("0.6.6-dev"), later = Launcher("0.7.0-dev");
        void Put(string file, byte[] what) => File.WriteAllBytes(file, what);
        string Left() => string.Join(", ", Directory.GetFiles(downloads).Select(Path.GetFileName).Order());
        Put(mine, now); Put(copy, old);
        check(LauncherCopy.VersionOf(mine)?.ToString() == "0.6.8-dev" && LauncherCopy.VersionOf(copy)?.ToString() == "0.6.6-dev", $"outside: a launcher's version is read from its file ({LauncherCopy.VersionOf(mine)}, {LauncherCopy.VersionOf(copy)})");
        check(LauncherCopy.Replace(copy, mine, 1) && File.ReadAllBytes(copy).SequenceEqual(now) && Left() == "OpenSmash (1).exe", "outside: the older one becomes the folder's, and nothing is left beside it: " + Left());
        void Stays(string what) { byte[] before = File.ReadAllBytes(copy); check(!LauncherCopy.Replace(copy, mine, 1) && File.ReadAllBytes(copy).SequenceEqual(before) && Left() == "OpenSmash (1).exe", "outside: " + what + " stays as it is: " + Left()); }
        Stays("one that is as new"); Put(copy, later); Stays("a newer one"); Put(copy, real); Stays("a developer's"); Put(copy, [.. "MZ someone else's program"u8]); Stays("someone else's program");
        Put(copy, old); using (File.Open(copy, FileMode.Open, FileAccess.Read, FileShare.Read)) check(!LauncherCopy.Replace(copy, mine, 1) && Left() == "OpenSmash (1).exe", "outside: one that is in use is left alone, without an error: " + Left());
        File.SetAttributes(copy, FileAttributes.ReadOnly); Stays("one that cannot be written to"); File.SetAttributes(copy, FileAttributes.Normal);
        Directory.CreateDirectory(Path.Combine(downloads, "tools")); File.WriteAllText(Path.Combine(downloads, "tools", "os_mods.py"), ""); Stays("another game folder's own"); Directory.Delete(Path.Combine(downloads, "tools"), true);
        check(!LauncherCopy.Replace(mine, mine, 1) && !LauncherCopy.Replace(Path.Combine(downloads, "gone.exe"), mine, 1), "outside: never itself, nor one that is gone");
        check(LauncherCopy.IsOwn(install, Path.Combine(install, ".", "opensmash.EXE")) && !LauncherCopy.IsOwn(install, copy) && !LauncherCopy.IsOwn(install, null), "outside: a report says whether the launcher is the folder's own");

        string? before = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR"); Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", Path.Combine(root, "outside's settings"));
        try
        {
            InstallFolder.Remember(install); var six = SemVer.Parse("0.6.6");
            check(WindowsStart.GoesOn([], downloads, six) == mine && WindowsStart.GoesOn(["--play"], downloads, six) == mine, "outside: an older one leaves the start to the folder's");
            check(new[] { "--handoff", "--updated", "--first-run", "--project" }.All(word => WindowsStart.GoesOn([word], downloads, six) == null), "outside: never one that was started by another, nor with a folder given");
            check(WindowsStart.GoesOn([], install, six) == null, "outside: the folder's own never leaves it to anyone");
            check(new[] { "0.6.8-dev", "0.6.8", "0.7.0", "0.0.0-dev" }.All(v => WindowsStart.GoesOn([], downloads, SemVer.Parse(v)) == null), "outside: never to one that is as old or older, nor from a developer's");
            Put(mine, [.. "MZ not a launcher"u8]); check(WindowsStart.GoesOn([], downloads, six) == null, "outside: nor to a file that is no launcher");
            File.Delete(mine); check(WindowsStart.GoesOn([], downloads, six) == null, "outside: nor to one that is gone");
        }
        finally { Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", before); }
    }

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
            string gone = Path.Combine(root, "gone");
            check(WindowsStart.GoneInstall() == gone, "and it is known which one it was");
            string Asked(params string[] args)
            {
                var page = new SetupChecks.Page(args, downloads);
                try
                {
                    var asked = typeof(OpenSmash.Visuals.ClassicSurface).GetField("_modal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(page.S);
                    string Of(string field) => asked == null ? "" : (string)asked.GetType().GetField(field)!.GetValue(asked)!;
                    string said = Of("Title") + "|" + Of("Yes") + "|" + Of("No") + "|" + Of("Body").Contains(gone);
                    if (asked != null) page.S.Activate("modal:no");
                    check(page.S.IsFirstRun && !page.S.HasPrompt, "the first page is there behind it, to install again");
                    return said;
                }
                finally { page.Window.Close(); }
            }
            check(Asked() is "OpenSmash can't be found|Choose folder|Install again|True", "an install that is gone is said before a new one is made: " + Asked());
            check(Asked("--first-run") == "|||False", "a first start that was asked for asks nothing");
            InstallFolder.Remember(install);
            check(WindowsStart.GoneInstall() == null, "one that is there is not gone");
        }
        finally { Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", before); }

        // OpenSmash.exe is this launcher: what it says to the installer, and an installer too old to update the copy
        var project = new Project(install, DesktopPlatform.Windows);
        check(Commands.IsInstallsLauncher(project, Path.Combine(install, "OpenSmash.exe")) && !Commands.IsInstallsLauncher(project, Path.Combine(downloads, "OpenSmash.exe"))
            && !Commands.IsInstallsLauncher(new Project(install, DesktopPlatform.Linux), Path.Combine(install, "OpenSmash.exe")), "the install's OpenSmash.exe is known from one that lies elsewhere");
        check(!Commands.GuiEnvironment(project).ContainsKey("OPENSMASH_LAUNCHER_REBUILDS"), "a launcher from elsewhere lets the installer bring OpenSmash.exe up to date");
        if (OperatingSystem.IsWindows()) Outside(root, check);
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

        File.Delete(script); Refresh(today);
        check(File.ReadAllBytes(script).SequenceEqual(today), "one that is missing is downloaded again");
        File.Delete(script); stopped = false;
        try { Refresh([1, 2, 3]); } catch (InvalidOperationException) { stopped = true; }
        check(stopped && !File.Exists(script), "and nothing else is put in its place"); File.WriteAllText(script, "param([switch]$DryRun)");

        // --play (the desktop shortcut) after HDR: not from here; the window opens, presses Play and leaves HDR first
        string plays = Path.Combine(root, "plays");
        void Put(string name, string text) { string to = Path.Combine(plays, name.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(to)!); File.WriteAllText(to, text); }
        Directory.CreateDirectory(Path.Combine(plays, "runtime")); Put("tools/os_mods.py", "");
        var built = new Project(plays, DesktopPlatform.Windows); Put(Path.GetRelativePath(plays, built.GameExecutable), "not a program");
        string[] play = ["--play", "--project", plays];
        Put("mods/mods.json", """{"mods": {}, "hdr_only": {"workspace": ""}}""");
        check(!WindowsStart.Play(play), "--play opens the window while HDR's workspace is the active one");
        Put("mods/mods.json", """{"mods": {}}"""); Put("dump/hdr/protocol.json", "{}");
        check(!WindowsStart.Play(play), "--play opens the window when HDR's leaving was stopped half way");
        File.Delete(Path.Combine(plays, "dump", "hdr", "protocol.json"));
        check(!WindowsStart.Play(play), "--play opens the window while the player was not asked about direct rooms");
        File.WriteAllText(built.ConfigFile("online_rooms_relay.txt"), "on\n");
        check(WindowsStart.Play(play), "--play starts by itself when HDR wasn't played last and the rooms' question has its answer");

        string commit = new('b', 40);
        string at = "https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases/download/v9.0.0/", sum = new('c', 64);
        Release Listed(string of, string? sha) => Releases.ParseManifest("{\"schema\":1,\"version\":\"9.0.0\",\"commit\":\"" + of + "\"" + (sha == null ? "" : ",\"source\":{\"file\":\"opensmash-source.zip\",\"sha256\":\"" + sha + "\"}") + "}", name => at + name);
        var source = BootstrapSource.Of(Listed(commit, sum));
        check(source.Revision == commit && source.ArchiveUrl == at + "opensmash-source.zip" && source.Sha256 == sum, "the first start downloads the files the release lists, with their checksum");
        bool Refused(Release release) { try { BootstrapSource.Of(release); return false; } catch (InvalidDataException) { return true; } }
        check(Refused(new Release { Commit = "main", Source = new ReleaseFile { File = "x.zip", Sha256 = sum, Url = at + "x.zip" } }), "a release that names no commit is not downloaded");
        check(Refused(Listed(commit, null)) && Refused(Listed(commit, "")) && Refused(Listed(commit, "12ab")), "nor one that gives no checksum for its files, or a broken one");
        check(GameExitReport.Describe(unchecked((int)0xC0E90002), "", false, true)?.Body == SmartAppControl.Advice, "a game Smart App Control blocked says how to turn it off");
    }
}
