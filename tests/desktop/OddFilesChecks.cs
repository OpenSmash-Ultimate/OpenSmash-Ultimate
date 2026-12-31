using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// Unusual folders handed to setup: one too high or too low, empty, cut off, gone, not readable, an OpenSmash that is there already, and
// a setup that is ended at any moment and opened again. Made-up files with made-up names only; alone: --odd-files. With
// OPENSMASH_TEST_SCREENSHOT it also writes pictures of what the page says.
static class OddFilesChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static void Check(bool ok, string message) { if (!ok) throw new Exception("FAIL odd files: " + message); Console.WriteLine("PASS odd files: " + message); }
    static string Put(params string[] parts) { string at = Path.Combine(parts); Directory.CreateDirectory(Path.GetDirectoryName(at)!); File.WriteAllText(at, "made up"); return at; }
    static string Dir(params string[] parts) => Directory.CreateDirectory(Path.Combine(parts)).FullName;
    static object? Do(MainWindow w, string name, params object?[] with) => typeof(MainWindow).GetMethod(name, Any)!.Invoke(w, with);
    static string Title(SetupChecks.Page p) => p.Get<object?>("_modalShown") is { } box ? (string)box.GetType().GetField("Title")!.GetValue(box)! : "";
    static string NewProject(params string[] parts) { string root = Dir(parts); Dir(root, "runtime"); Dir(root, "config"); File.WriteAllText(Put(root, "tools", "os_mods.py"), ""); return root; }
    static void Until(Func<bool> done, string what)
    {
        var clock = Stopwatch.StartNew(); while (!done()) { if (clock.Elapsed.TotalSeconds > 20) throw new Exception("FAIL odd files: waited for " + what); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
    }
    static void Snap(SetupChecks.Page p, string name)
    {
        if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is not { } to) return;
        p.S.FrozenTime += 1; p.Step(); p.S.FrozenTime += 1; p.Step(); using var frame = p.Window.CaptureRenderedFrame(); frame!.Save(Path.Combine(Path.GetDirectoryName(to)!, $"odd-files-{name}.png"));
    }

    public static void Run(string temporary)
    {
        string at = Dir(temporary, "odd files");
        Folders(at); Installs(at); Reopened(at); Changed(at); Emptied(at);
        if (!OperatingSystem.IsWindows()) Building(at);
    }

    static void Folders(string at)
    {
        string root = NewProject(at, "OpenSmash"), dump = Dir(at, "My dump"), game = Dir(dump, "Game"), keys = Dir(at, "console", "keys");
        Put(game, "base", "made up.nsp"); Put(game, "update", "made up.nsp"); Put(keys, "prod.keys"); Put(at, "firmware", "one", "0123.nca");
        var p = new SetupChecks.Page(["--project", root], root);
        try
        {
            string Status(string field) => p.Get<string>(field); bool Ok(string field) => p.Get<bool?>(field) == true;
            void Game(string folder, string means, string says, bool ok, string what) { p.S.SetFolder("game", folder); Check(p.S.FolderOf("game") == means && Status("_gameStatus") == says && Ok("_gameOk") == ok, $"{what}: {p.S.FolderOf("game")}, {Status("_gameStatus")}"); }
            Game(game, game, "Folder found", true, "the right folder is taken as it is");
            Game(dump, dump, "Folder found", true, "one too high is what the build reads too, and stays");
            string deep = Dir(at, "far"); foreach (string part in new[] { "base", "update" }) Put(deep, "a", "b", "Game", part, "made up.nsp");
            Game(deep, Path.Combine(deep, "a", "b", "Game"), "Folder found", true, "far too high: the folder with the files is found");
            string two = Dir(at, "two"); Put(two, "a", "b", "c", "made up.nsp"); Put(two, "d", "e", "f", "made up.nsp");
            Game(two, two, "No game files in this folder", false, "two places it could be: none is guessed");
            Game(Put(game, "made up.xci"), game, "Folder found", true, "a file stands for its folder");
            string emulator = Dir(at, "emulator"); Put(emulator, "nand", "user", "Contents", "registered", "000000A5", "0123.nca"); Put(emulator, "nand", "system", "Contents", "registered", "4567.nca");
            Game(emulator, Path.Combine(emulator, "nand", "user", "Contents", "registered"), "Folder found", true, "an emulator's folder: the games, not the firmware");
            p.S.SetFolder("firmware", emulator); Check(p.S.FolderOf("firmware") == Path.Combine(emulator, "nand", "system", "Contents", "registered") && Ok("_fwOk"), "and the firmware, not the games");
            string inside = Path.GetDirectoryName(Put(at, "store", "registered", "89ab.nca", "00"))!; Game(inside, Path.GetDirectoryName(inside)!, "Folder found", true, "one too low, in an emulator's .nca folder: the one above");

            Game(Dir(at, "nothing"), Path.Combine(at, "nothing"), "No game files in this folder", false, "an empty folder"); p.Step(); Snap(p, "empty-folder");
            p.S.Activate("act:install"); p.Step(); Check(p.Chosen == "pick:game" && !p.Asked.Contains("act:install"), "is not built from: its row is chosen"); Snap(p, "empty-folder-build");
            Put(at, "nothing", "photo.jpg"); Game(Path.Combine(at, "nothing"), Path.Combine(at, "nothing"), "No game files in this folder", false, "a folder of other things");
            File.WriteAllText(Path.Combine(Dir(at, "cut"), "made up.nsp"), ""); Game(Path.Combine(at, "cut"), Path.Combine(at, "cut"), "The files in this folder are empty", false, "files of 0 bytes");
            string drive = Dir(at, "drive"); Put(drive, "made up.nsp"); Game(drive, drive, "Folder found", true, "a drive"); Directory.Delete(drive, true);
            p.Asked.Clear(); p.S.Activate("act:install"); p.Step(); Check(!p.Asked.Contains("act:install") && Status("_gameStatus") == "Folder not found", "that is gone when the build is asked for");
            Put(drive, "made up.nsp"); p.S.Activate("act:check"); Check(Ok("_gameOk"), "and is taken again once it is back");
            if (!OperatingSystem.IsWindows())
            {   // (root may read everything: run as another user, or without that right, to see this one)
                string shut = Dir(at, "shut"); File.SetUnixFileMode(shut, UnixFileMode.None);
                try { bool may = true; try { Directory.GetFiles(shut); } catch (UnauthorizedAccessException) { may = false; } if (may) Console.WriteLine("SKIP odd files: a folder that may not be read (this user may read all)"); else Game(shut, shut, "This folder can't be opened.", false, "a folder that may not be read"); }
                finally { File.SetUnixFileMode(shut, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
                Directory.CreateSymbolicLink(Path.Combine(Dir(at, "loop"), "self"), Path.Combine(at, "loop")); Game(Path.Combine(at, "loop"), Path.Combine(at, "loop"), "No game files in this folder", false, "a folder that leads into itself");
            }

            void Keys(string folder, string means, string says, bool ok, string what) { p.S.SetFolder("keys", folder); Check(p.S.FolderOf("keys") == means && Status("_keysStatus") == says && Ok("_keysOk") == ok, $"keys, {what}: {p.S.FolderOf("keys")}, {Status("_keysStatus")}"); }
            Keys(keys, keys, "prod.keys found", true, "the right folder"); Keys(Path.GetDirectoryName(keys)!, keys, "prod.keys found", true, "one too high"); Keys(Dir(keys, "old"), keys, "prod.keys found", true, "one too low");
            Keys(game, game, "prod.keys was not found in this folder", false, "the folder of the game"); File.WriteAllText(Path.Combine(Dir(at, "no keys"), "prod.keys"), ""); Keys(Path.Combine(at, "no keys"), Path.Combine(at, "no keys"), "prod.keys is empty", false, "a file of 0 bytes");
            p.S.SetFolder("game", game); p.S.SetFolder("keys", keys);
            p.S.SetFolder("firmware", Dir(at, "nothing")); Check(!Ok("_fwOk") && Status("_fwStatus") == "No firmware files in this folder", "a firmware folder without any"); p.Asked.Clear(); p.S.Activate("act:install"); p.Step(); Check(p.Chosen == "pick:firmware" && p.Asked.Count == 0, "is said before the build"); Snap(p, "no-firmware");
            p.S.SetFolder("firmware", ""); Check(p.S.CheckFolders(), "and can be left out");

            string said = ClassicSurface.ForThePage("ERROR: The game folder is not usable (No game files (.nca, .nsp or .xci) found here. Problem: there are no game files here (.nsp, .xci, .nsz or .nca). Choose the folder with the game's .nsp or .xci and its 13.0.5 update.). Name it with --game (see bash install-opensmash.sh --help).");
            Check(said == "There are no game files here (.nsp, .xci, .nsz or .nca). Choose the folder with the game's .nsp or .xci and its 13.0.5 update.", "what the setup says about a folder has no command line in it: " + said);
        }
        finally { p.Window.Close(); }
    }

    static void Installs(string at)
    {
        string own = NewProject(at, "home", "OpenSmash"), named = Dir(at, "new", "OpenSmash"), taken = Dir(at, "taken", "OpenSmash"); string keep = Put(taken, "holiday.txt");
        Check(ProjectBootstrap.Destination(own) == own && ProjectBootstrap.Destination(Path.GetDirectoryName(own)!) == own, "an OpenSmash that is there is meant itself, chosen or the folder it is in");
        Check(ProjectBootstrap.Destination(named) == named && ProjectBootstrap.Destination(taken) == Path.Combine(taken, "OpenSmash"), "an empty folder called OpenSmash gets no second one in it; one with other things does");
        Check(ChosenFolders.OpenSmash(Path.Combine(own, "tools")) == own && ChosenFolders.OpenSmash(Path.GetDirectoryName(own)!) == own && ChosenFolders.OpenSmash(named) == null, "an existing copy is found from a folder in it or the one it is in");
        var p = new SetupChecks.Page(["--first-run"], own);
        try
        {
            p.S.SetBootstrapParent(own); p.Step(); Check(p.S.BootstrapHere && p.S.BootstrapTarget == own, "the first page offers to open it"); Snap(p, "own-folder");
            p.S.SetBootstrapParent(Path.GetDirectoryName(taken)!); p.Step(); p.Asked.Clear(); p.S.Activate("bootstrap:download"); Check(p.Asked.Count == 0 && File.Exists(keep), "a folder with other things in it is left alone");
            // a folder Windows refuses: said before the download, with one that works a press away
            string shut = Dir(at, "shut"), room = Dir(at, "room"); p.S.RefusedForTest = f => f.StartsWith(shut) ? "no" : null; p.S.OtherPlacesForTest = [room];
            p.S.SetBootstrapParent(shut); p.Step(); p.Step(); p.Asked.Clear(); Check(p.S.BootstrapOther == room && p.Chosen == "bootstrap:other", $"a refused folder: another is offered ({p.S.BootstrapOther}, {p.Chosen})"); Snap(p, "refused-folder");
            p.S.Activate("bootstrap:download"); Check(p.Asked.Count == 0, "nothing is downloaded for a refused folder");
            p.S.Activate("bootstrap:other"); p.Step(); Check(p.S.BootstrapParent == room && p.Chosen == "bootstrap:download" && p.Asked.Count == 0, "the offered folder is taken"); p.S.Activate("bootstrap:download"); Check(p.Asked.Contains("bootstrap:download"), "and the download can start");
            p.S.OtherPlacesForTest = []; p.S.SetBootstrapParent(shut); p.Step(); p.Asked.Clear(); p.S.Activate("bootstrap:download"); Check(p.S.BootstrapOther == "" && p.Asked.Count == 0, "no other place: the player chooses one");
            Check(MainWindow.DownloadTrouble(new DirectoryNotFoundException("Could not find a part of the path")) == "This folder is gone. Choose another one.", "a drive that is gone is said in words");
        }
        finally { p.Window.Close(); }
    }

    // What setup was started with is there again after the launcher was ended at any moment of it.
    static void Reopened(string at)
    {
        string root = NewProject(at, "again", "OpenSmash"), one = Path.GetDirectoryName(Put(at, "again", "one", "made up.nsp"))!, two = Path.GetDirectoryName(Put(at, "again", "two", "made up.nsp"))!, keys = Path.GetDirectoryName(Put(at, "again", "keys", "prod.keys"))!;
        var project = new Project(root, Project.CurrentPlatform); string own = Path.Combine(Dir(root, "dump"), "build_folders.txt"), kept = Path.Combine(root, "build", "setup_folders.txt");
        void Opened(string game, string firmware, string what)
        {
            var p = new SetupChecks.Page(["--project", root], root);
            try { Check(p.S.FolderOf("game") == game && p.S.FolderOf("keys") == keys && p.S.FolderOf("firmware") == firmware && p.S.Username == "Synthetic" && p.S.CurrentView == "installer:setup", $"{what}: {p.S.FolderOf("game")}, {p.S.FolderOf("firmware")}, {p.S.Username}, {p.S.CurrentView}"); }
            finally { p.Window.Close(); }
        }
        ChosenFolders.Keep(project, one, keys, "", "Synthetic"); Opened(one, "", "ended before the build read the files");
        File.WriteAllText(own, $"game={one}\nkeys={keys}\n"); File.SetLastWriteTimeUtc(own, DateTime.UtcNow.AddMinutes(-5));
        ChosenFolders.Keep(project, two, keys, "", "Synthetic"); Opened(two, "", "started again with another folder: nothing of the first is left");
        File.WriteAllText(own, $"game={two}\nkeys={keys}\nfirmware={one}\n"); File.SetLastWriteTimeUtc(own, DateTime.UtcNow.AddMinutes(5)); Opened(two, "", "a firmware that was left out stays out");
        File.WriteAllText(own, $"game={one}\nkeys={keys}\n"); File.SetLastWriteTimeUtc(own, DateTime.UtcNow.AddMinutes(5)); Check(ChosenFolders.Remembered(project)["game"] == one, "what the setup without the launcher was given later counts");
        File.WriteAllBytes(kept, new byte[40]); Check(ChosenFolders.Remembered(project)["game"] == one, "a list full of nothing, as a power cut leaves one, is passed over");
        File.WriteAllText(own, "game=" + one[..^2]); var half = new SetupChecks.Page(["--project", root], root);
        try { Check(half.Get<string>("_gameStatus") == "Folder not found" && !half.S.CheckFolders(), "and one cut in half says so instead of building"); } finally { half.Window.Close(); }
    }

    // "Change game files" on a finished install: what was chosen and not built changes nothing.
    static void Changed(string at)
    {
        string root = NewProject(at, "built", "OpenSmash"), old = Path.GetDirectoryName(Put(at, "built", "old", "made up.nsp"))!, other = Path.GetDirectoryName(Put(at, "built", "other", "made up.nsp"))!, keys = Path.GetDirectoryName(Put(at, "built", "keys", "prod.keys"))!;
        Put(new Project(root, Project.CurrentPlatform).GameExecutable); string list = Put(root, "dump", "build_folders.txt"), said = $"game={old}\nkeys={keys}\n"; File.WriteAllText(list, said);
        var p = new SetupChecks.Page(["--project", root], root);
        try
        {
            void Setup() { p.S.Navigate("settings"); p.S.Navigate("setup"); p.Step(); }
            Setup(); Check(p.S.FolderOf("game") == old && p.Get<bool?>("_gameOk") == true, "change game files: the ones in use are shown");
            p.S.SetFolder("game", Dir(at, "built", "empty")); Check(p.Get<bool?>("_gameOk") == false, "an empty folder is refused there too"); p.S.Activate("act:home"); p.Step(); Check(p.S.CurrentView == "settings" && File.ReadAllText(list) == said, "back leaves the files in use as they were");
            Setup(); Check(p.S.FolderOf("game") == old, "and shows them again the next time: " + p.S.FolderOf("game"));
            p.S.SetFolder("game", other); p.S.Activate("act:home"); Setup(); Check(p.S.FolderOf("game") == old, "a good folder that was not built from is not taken for the one in use");
            Directory.Delete(old, true); Setup(); Check(p.Get<string>("_gameStatus") == "Folder not found", "files that were moved away since the launcher opened are missed");
        }
        finally { p.Window.Close(); }
    }

    // A game program of 0 bytes, as a full disk or a power cut leaves it: setup again, not a Play that fails.
    static void Emptied(string at)
    {
        string root = NewProject(at, "emptied", "OpenSmash");
        foreach (var platform in Enum.GetValues<DesktopPlatform>())
        {
            var of = new Project(root, platform); File.WriteAllText(Put(of.GameExecutable), ""); Check(!of.IsBuilt && GameFiles.Look(of) == new GameFiles.Missing(false, of.GameExecutable), $"{platform}: a game program of 0 bytes is not a built game");
            File.WriteAllText(of.GameExecutable, "x"); Check(of.IsBuilt, $"{platform}: one with something in it is");
        }
        var project = new Project(root, Project.CurrentPlatform); File.WriteAllText(project.GameExecutable, "");
        var p = new SetupChecks.Page(["--project", root], root); try { Check(p.S.CurrentView == "installer:setup" && !p.S.HasPrompt, "a launcher opened on it offers setup: " + p.S.CurrentView); } finally { p.Window.Close(); }
        if (OperatingSystem.IsWindows()) return;
        string elsewhere = Put(at, "emptied", "ssbu"); File.Delete(project.GameExecutable); File.CreateSymbolicLink(project.GameExecutable, elsewhere); Check(project.IsBuilt, "a game that is a link to one elsewhere is built");
        File.WriteAllText(elsewhere, ""); Check(!project.IsBuilt, "and not when that one is empty");
    }

    // The real way through Install with a stand-in for the setup script: two launchers at once, and one that is ended hard.
    static void Building(string at)
    {
        string root = NewProject(at, "build", "OpenSmash"), game = Path.GetDirectoryName(Put(at, "build", "game", "made up.nsp"))!, keys = Path.GetDirectoryName(Put(at, "build", "keys", "prod.keys"))!;
        string script = Put(root, "tools", OperatingSystem.IsMacOS() ? "mac" : "linux", "install.sh"); File.WriteAllText(script, "echo '[1/2] Check this PC'\necho \"$@\" >> given.txt\nsleep 60\n");
        SetupChecks.Page Open() { var p = new SetupChecks.Page(["--project", root], root); p.S.SpaceForTest = _ => 500; p.S.SetFolder("game", game); p.S.SetFolder("keys", keys); return p; }
        var a = Open(); var b = Open();
        try
        {
            var first = (Task)Do(a.Window, "Install")!; Until(() => File.Exists(Path.Combine(root, "given.txt")), "the first build");
            var second = (Task)Do(b.Window, "Install")!; Until(() => second.IsCompleted, "the second launcher"); b.Step();
            Check(!b.S.IsInstalling && Title(b) == "OpenSmash is being built already" && File.ReadAllLines(Path.Combine(root, "given.txt")).Length == 1, "a second launcher does not build into the same folder: " + Title(b)); Snap(b, "two-launchers");
            Check(File.ReadAllText(Path.Combine(root, "build", "setup_folders.txt")).Contains("game=" + game), "what the build was started with is kept from its first moment");
            b.S.Activate("modal:yes"); Do(a.Window, "StopInstall"); Until(() => first.IsCompleted, "the stop");
            File.WriteAllText(script, "echo done\n"); second = (Task)Do(b.Window, "Install")!; Until(() => second.IsCompleted, "the next build"); Check(Title(b) != "OpenSmash is being built already", "and may once the first has stopped");
        }
        finally { a.Window.Close(); b.Window.Close(); }

        if (OperatingSystem.IsLinux()) OlderFolder(root, script, Open);

        // ended hard (the system's own kill), at the first step and in the middle of a quiet one; opened again it goes on
        File.WriteAllText(Path.Combine(root, "keep.txt"), "mine");
        foreach (string step in new[] { "[1/2] Check this PC", "[2/2] Build the game" })
        {
            File.WriteAllText(script, $"echo $$ > setup.pid\necho '{step}'\nsleep 100\n"); File.Delete(Path.Combine(root, "setup.pid"));
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true }; if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(OddFilesChecks).Assembly.Location);   // (started as "dotnet OpenSmash.Tests.dll")
            foreach (string word in new[] { "--odd-files", "one", root, game, keys }) start.ArgumentList.Add(word);
            using var other = Process.Start(start)!; string pid = Path.Combine(root, "setup.pid"); Until(() => File.Exists(pid) && File.ReadAllText(pid).EndsWith('\n'), "the launcher that will be killed"); Thread.Sleep(500);
            other.Kill(); other.WaitForExit(); int left = int.Parse(File.ReadAllText(pid)); Check(Alive(left), $"killed at {step}: its setup works on, unseen");
            var again = new SetupChecks.Page(["--project", root], root); again.S.SpaceForTest = _ => 500;
            try
            {
                Check(again.S.CurrentView == "installer:setup" && again.S.FolderOf("game") == game && again.S.FolderOf("keys") == keys && again.S.Username == "Synthetic" && ((ValueTuple<string, string, string, bool>?)again.Get<object?>("_corner"))?.Item2 == "Resume", "opened again: not installed, the same files, and Resume"); Snap(again, "after-a-kill");
                File.WriteAllText(script, "echo done\n"); var next = (Task)Do(again.Window, "Install")!; Until(() => next.IsCompleted, "the resumed build"); Check(!Alive(left) && File.Exists(Path.Combine(root, "keep.txt")), "Resume ends the one that was left, and nothing of the player's is touched");
            }
            finally { again.Window.Close(); }
        }
    }
    // (0.6.4-rc.5 on a folder of November: the set-up took v0.6.3's files and installer) a test version's launcher brings an older
    // folder to its own release's files before that folder's installer runs, and tells the installer which they are; Resume too.
    static void OlderFolder(string root, string script, Func<SetupChecks.Page> open)
    {
        string older = new('d', 40), mine = new('5', 40), said = Path.Combine(root, "said.txt"), version = Path.Combine(root, "tools", "source_version.txt"), python = Path.Combine(root, "tools", "linux", "install_linux.py");
        // (as those installers were: the main branch, and an update step of their own)
        string installer = "import os\nROOT = os.getcwd()\nREPO_API = 'http://127.0.0.1:9/repos/a/b'\nclass Stop(Exception): pass\n"
            + "def api(url): return None, (False, '')\ndef local_commit(): return open('tools/source_version.txt').read().split()[0]\n"
            + "def write_atomic(path, data): open(path, 'wb').write(data)\n"
            + "def update_from_zip(old, new, date):\n    if os.path.exists('offline'): raise Stop('no download')\n    write_atomic(os.path.join(ROOT, 'tools', 'linux', 'install_linux.py'), b'# OPENSMASH_UPDATE_' b'COMMIT')\n"
            + "    write_atomic(os.path.join(ROOT, 'tools', 'source_version.txt'), (new + ' ' + date).encode())\n";
        using var listener = new System.Net.HttpListener(); var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); free.Start(); int port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port; free.Stop();
        string at = $"http://127.0.0.1:{port}"; listener.Prefixes.Add(at + "/"); listener.Start();
        string release = "0.6.4-rc.2";   // (a final one is also what releases/latest names, on github.com's page; the API is at its limit)
        _ = Task.Run(async () => { while (true) { try { var c = await listener.GetContextAsync(); string asked = c.Request.Url!.AbsolutePath; bool own = asked.EndsWith("/v" + release + "/" + OpenSmash.Core.Releases.ManifestName), final = !release.Contains('-');
            byte[] body = System.Text.Encoding.UTF8.GetBytes(own ? "{\"schema\":1,\"version\":\"" + release + "\",\"commit\":\"" + mine + "\"}" : "{}"); c.Response.StatusCode = own ? 200 : final && asked.StartsWith("/repos/") ? 403 : final && asked.EndsWith("/releases/latest") ? 302 : 404;
            if (c.Response.StatusCode == 302) c.Response.RedirectLocation = at + asked.Replace("/latest", "/tag/v" + release); c.Response.OutputStream.Write(body); c.Response.Close(); } catch (Exception) { return; } } });
        var before = new[] { "OPENSMASH_GITHUB_API", "OPENSMASH_GITHUB_WEB", "OPENSMASH_UPDATE", "OPENSMASH_UPDATE_CHANNEL" }.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        var page = open();
        try
        {
            foreach (string v in before.Keys) Environment.SetEnvironmentVariable(v, v.Contains("GITHUB") ? at : null);
            OpenSmash.Core.Updater.TestCurrent = OpenSmash.Core.SemVer.Parse("0.6.4-rc.2");
            typeof(MainWindow).GetField("_backgroundActions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(page.Window, true);
            File.WriteAllText(script, "echo \"$OPENSMASH_UPDATE_COMMIT $(cut -c1-40 tools/source_version.txt)\" >> said.txt\n");
            void Build() { var run = (Task)Do(page.Window, "Install")!; Until(() => run.IsCompleted, "the set-up of an older folder"); page.Step(); }
            File.WriteAllText(version, older + " 2026-11-12\n"); File.WriteAllText(python, installer); File.WriteAllText(Path.Combine(root, "offline"), "");
            Build(); Check(!File.Exists(said) && File.ReadAllText(version).StartsWith(older), "an older folder whose files cannot be had is not built as it is");
            File.Delete(Path.Combine(root, "offline"));
            Build(); Check(File.ReadAllLines(said).SequenceEqual([mine + " " + mine]), "Resume: this launcher's own files are there before the set-up runs");
            Build(); Check(File.ReadAllLines(said).Length == 2 && File.ReadAllLines(said)[1] == mine + " " + mine, "and stay with the next one");

            // a folder of 0.6.3 whose game was never built, on SteamOS or Bazzite: that set-up can be told the commit, but its container.sh
            // stops before anything is brought up to date. A final version's launcher too.
            File.WriteAllText(script, "if ! grep -q check-kit tools/linux/install_linux.py; then echo \"ERROR: the container is not made without asking you. Open a terminal and run:\"; exit 1; fi\necho \"$OPENSMASH_UPDATE_COMMIT $(cut -c1-40 tools/source_version.txt)\" >> said.txt\n");
            foreach (string launcher in new[] { "0.6.4-rc.2", "0.6.4" })
            {
                release = launcher; OpenSmash.Core.Updater.TestCurrent = OpenSmash.Core.SemVer.Parse(launcher); File.Delete(said); File.WriteAllText(version, older + " 2026-12-18\n");
                File.WriteAllText(python, "# --update-only: OPENSMASH_UPDATE_COMMIT\n" + installer.Replace("b'COMMIT')", "b'COMMIT --check-' b'kit')")); File.WriteAllText(Path.Combine(root, "offline"), "");
                Build(); Check(!File.Exists(said) && File.ReadAllText(version).StartsWith(older), launcher + " in a folder of 0.6.3 never built: not set up as it is without its files"); File.Delete(Path.Combine(root, "offline"));
                Build(); Check(File.Exists(said) && File.ReadAllLines(said).SequenceEqual([mine + " " + mine]), launcher + " in a folder of 0.6.3 never built: the release's files are there before the set-up that would stop"); Build(); Check(File.ReadAllLines(said).Length == 2, "and the next one goes on");
            }
        }
        finally
        {
            typeof(MainWindow).GetField("_backgroundActions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(page.Window, false);
            page.Window.Close(); OpenSmash.Core.Updater.TestCurrent = null; foreach (var (v, was) in before) Environment.SetEnvironmentVariable(v, was);
            File.Delete(version); File.Delete(python); File.Delete(said); listener.Stop();
        }
    }
    static bool Alive(int id) { try { using var p = Process.GetProcessById(id); return !p.HasExited; } catch (ArgumentException) { return false; } }

    /// <summary>a launcher that builds until it is killed</summary>
    public static void One(string root, string game, string keys)
    {
        var p = new SetupChecks.Page(["--project", root], root); p.S.SpaceForTest = _ => 500; p.S.SetFolder("game", game); p.S.SetFolder("keys", keys); p.Set("_ownName", "Synthetic");   // (a name chosen before: the setup has no box for it)
        Do(p.Window, "Install"); while (true) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
    }
}
