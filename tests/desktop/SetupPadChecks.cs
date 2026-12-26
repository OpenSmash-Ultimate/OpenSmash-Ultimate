using System.Reflection;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// First-time setup and the pages under Settings > Manage install with nothing but a controller: where back leads, what asks first, and
// what stays chosen while work is going on. A simulated pad and made-up files; alone: --setup-pad. With OPENSMASH_TEST_SCREENSHOT it
// also writes a picture of each page at three window sizes.
static class SetupPadChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static void Check(bool ok, string message) { if (!ok) throw new Exception("FAIL setup by controller: " + message); Console.WriteLine("PASS setup by controller: " + message); }
    static string Title(SetupChecks.Page p) => p.Get<object?>("_modalShown") is { } box ? (string)box.GetType().GetField("Title")!.GetValue(box)! : "";
    static string Hover(SetupChecks.Page p) => p.Get<string>("_hover");
    static string Hints(SetupChecks.Page p) => string.Join(" | ", p.S.Hints().Select(h => string.Join("/", h.Signs.Select(t => t.Text)) + " " + h.What));
    static void Act(SetupChecks.Page p, string id) => typeof(MainWindow).GetMethod("Action", Any)!.Invoke(p.Window, [id]);
    static void Snap(SetupChecks.Page p, string name)
    {
        if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is not { } to) return;
        foreach (var (w, h) in new[] { (1280, 720), (700, 900), (3840, 2160) })
        {
            (p.Window.Width, p.Window.Height) = (w, h); p.S.FrozenTime += 1; p.Step(); p.S.FrozenTime += 1; p.Step();
            using var frame = p.Window.CaptureRenderedFrame(); frame!.Save(Path.Combine(Path.GetDirectoryName(to)!, $"setup-pad-{name}-{w}.png"));
        }
        (p.Window.Width, p.Window.Height) = (1280, 720); p.Step();
    }
    /// <summary>every question that takes something away or stops something: it starts on the way out, and back keeps things as they are</summary>
    static void Asks(SetupChecks.Page p, string title, string what, string on = "modal:no")
    {
        Check(Title(p) == title && Hover(p) == on, $"{what} asks first, and starts on {(on == "modal:no" ? "the way out" : "yes")} ({Title(p)}, {Hover(p)})");
        p.Press("east"); Check(!p.S.HasPrompt, $"{what}: back answers no");
    }

    public static void Run(string temporary)
    {
        string at = Path.Combine(temporary, "setup-by-pad"), root = Path.Combine(at, "OpenSmash"), games = Path.Combine(at, "game"), keys = Path.Combine(at, "keys");
        foreach (string folder in new[] { Path.Combine(root, "runtime"), Path.Combine(root, "tools"), Path.Combine(root, "config"), games, keys, Path.Combine(at, "empty") }) Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(keys, "prod.keys"), "synthetic"); File.WriteAllText(Path.Combine(games, "made up.nsp"), "");
        var first = new SetupChecks.Page(["--first-run"], root);
        try { Download(first, at); } finally { first.Window.Close(); }
        var p = new SetupChecks.Page(["--project", root], root);
        try { Files(p, at, games, keys); Build(p); } finally { p.Window.Close(); }
        Installed(temporary);
    }

    static void Download(SetupChecks.Page p, string at)
    {
        p.S.SetBootstrapParent(at + "-new"); p.Press("dpleft"); p.Press("dpright"); Check(p.Chosen == "bootstrap:download", "the first page goes on with Download"); Snap(p, "first");
        p.Press("east"); Check(Title(p) == "Close OpenSmash?" && Hover(p) == "modal:yes", $"back on the first page asks before it closes, and starts on Close ({Title(p)}, {Hover(p)})"); p.Press("east"); Check(!p.S.HasPrompt, "and back stays");
        p.Press("east"); p.Press("dpleft"); Check(Hover(p) == "modal:no", "Cancel is one step to the left"); p.Asked.Clear(); p.Press("south"); Check(!p.S.HasPrompt && !p.Asked.Contains("close"), "and stays");
        p.Press("east"); p.Press("south"); Check(!p.S.HasPrompt && p.Asked.Contains("close"), "back and confirm close the launcher");
        Check(p.S.StartPainted == "bootstrap:download", "Start's sign is on Download");
        var cancel = new CancellationTokenSource(); typeof(MainWindow).GetField("_bootstrapCancel", Any)!.SetValue(p.Window, cancel);
        p.S.ActionRequested += id => { if (id == "bootstrap:cancel") Act(p, id); };
        p.S.StartBootstrap(); p.S.BootstrapProgress(new BootstrapProgress("download", 25, 100)); p.Step(); Snap(p, "download");
        p.Press("east"); Asks(p, "Cancel the download?", "back during the download"); Check(!cancel.IsCancellationRequested && p.Chosen == "bootstrap:cancel", "and the download goes on");
        p.Press("south"); Snap(p, "download-asks"); Asks(p, "Cancel the download?", "Cancel");
        p.Press("south"); p.S.FinishBootstrap("Synthetic trouble."); p.Step(); Check(!p.S.HasPrompt && p.Chosen == "bootstrap:download", "a download that ends takes its question with it"); Snap(p, "failed");
        p.S.StartBootstrap(); p.Step(); p.Press("south"); p.Press("dpright"); p.Press("south"); Check(cancel.IsCancellationRequested, "Stop stops the download"); p.Step(); p.Press("south"); Check(!p.S.HasPrompt, "and is not asked again");
        typeof(MainWindow).GetField("_bootstrapCancel", Any)!.SetValue(p.Window, null); p.S.FinishBootstrap(MainWindow.DownloadTrouble(new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28))); p.Step();
        Check(p.Chosen == "bootstrap:download", "a full drive: Retry is chosen"); p.Reach("full drive with a pad", w => p.Press("dp" + w));
    }

    static void Files(SetupChecks.Page p, string at, string games, string keys)
    {
        // (the guide could not be reached before, and opened a browser)
        p.Press("dpdown"); p.Set("_setupSel", "act:check"); p.Press("dpright"); Check(p.Chosen == "setup:guide", "the guide is reached: " + p.Chosen); p.Press("south");
        Check(Title(p) == "Guide" && Hover(p) == "modal:yes", "the guide says the main points here"); Snap(p, "guide"); p.Press("east"); Check(!p.S.HasPrompt, "and back closes it");

        // files and folders: what holds game files has a check mark, and is ready to be taken
        p.S.SetFolder("game", at); p.Set("_setupSel", "pick:game"); p.Press("south"); Check(p.S.FolderAt == at && Hover(p).StartsWith("folder:row:"), "the folders open at the one from before"); Snap(p, "folders");
        p.Press("south"); Check(p.S.FolderAt == games && Hover(p) == "folder:use", "the folder with game files is found and ready: " + p.S.FolderAt); p.Press("south"); Check(p.S.FolderOf("game") == games, "and taken");
        Check(!ClassicSurface.Holds(Path.Combine(at, "empty"), "*.nsp|*.xci") && !ClassicSurface.Holds(Path.Combine(at, "nowhere"), "*.nsp") && ClassicSurface.Holds(games, "*.xci|*.NSP") && ClassicSurface.Holds(keys, "prod.keys"), "an empty or missing folder holds none");
        p.S.SetFolder("keys", keys);

        // the firmware: no small button on the way, the upper button asks
        p.S.SetFolder("firmware", games); p.Set("_setupSel", "pick:firmware"); p.Step(); Check(!p.Hits.Any(h => h.Id == "clear:firmware") && Hints(p).Contains("Clear"), "the firmware has no small button, but Y in the help bar: " + Hints(p)); Snap(p, "files");
        p.Reach("files, all chosen, with a pad", w => p.Press("dp" + w)); p.Set("_setupSel", "pick:firmware"); p.Step();
        p.Press("north"); Asks(p, "Clear the firmware?", "Y on the firmware"); Check(p.S.FolderOf("firmware") == games, "it is still there");
        p.Press("north"); p.Press("dpright"); p.Press("south"); Check(p.S.FolderOf("firmware") == "" && p.Chosen == "pick:firmware", "Clear clears it, and its row stays chosen"); p.Press("north"); Check(!p.S.HasPrompt, "with none there is nothing to clear");
        p.S.SetFolder("firmware", games); p.Window.MouseMove(new Avalonia.Point(300, 400)); p.Step(); p.Step(); Check(p.Hits.Any(h => h.Id == "clear:firmware"), "the mouse has its button back"); p.S.SetFolder("firmware", "");

        // the options
        p.Press("rightshoulder"); Check(p.Chosen == "opt:shortcuts" && Hints(p).Contains("Back"), "R opens the options"); Snap(p, "options"); p.Press("east"); Check(p.Chosen == "pick:game", "back leads to the files again"); Check(Hints(p).Contains("Quit"), "before the first build there is no page to go back to");
        p.Press("east"); Asks(p, "Close OpenSmash?", "back there", "modal:yes"); Check(p.S.CurrentView == "installer:setup", "and it stays there");
        p.Press("rightshoulder"); p.Set("_setupSel", "opt:jobs"); p.Set("_jobs", 3); p.Press("south"); p.Press("dpright"); p.Press("leftshoulder"); Check(p.Chosen == "opt:jobs" && p.Get<int>("_jobs") == 4, "the shoulders do nothing while a value is held"); p.S.Activate("setup:tab:0"); p.Step(); Check(p.Get<int>("_jobs") == 3 && p.Get<string?>("_editRow") == null, "a click on the other tab puts back a value that was not kept");
        p.S.CheckingFiles = true; p.Asked.Clear(); p.Set("_setupSel", "act:check"); p.Press("south"); Check(p.Asked.Count == 0, "a check that runs is not started twice"); p.S.CheckingFiles = false;
    }

    static void Build(SetupChecks.Page p)
    {
        p.S.ActionRequested += id => { if (id == "act:stop") Act(p, id); };
        p.S.BeginInstall(); p.S.ReceiveInstallLine("[1/2] Synthetic step"); for (int i = 0; i < 200; i++) p.S.ReceiveInstallLine("line " + i); p.Step(); Snap(p, "build");
        p.Press("east"); Asks(p, "Stop the build?", "back during a build"); p.Press("south"); Asks(p, "Stop the build?", "Stop");
        p.Press("rightshoulder"); Check(p.Chosen == "log" && Hints(p).Contains("Back") && Hints(p).Contains("Scroll"), "R opens the log: " + Hints(p)); Snap(p, "log");
        p.Press("lefttrigger"); int one = p.Get<int>("_logScroll"); Check(one > 5 && p.Chosen == "log", $"a trigger goes up a page of it ({one} lines)"); for (int i = 0; i < 40; i++) p.Press("lefttrigger"); int top = p.Get<int>("_logScroll"); Check(top > 150, "up to its beginning");
        p.Pad.R = (0, 30000); p.Step(); p.Pad.R = (0, 0); p.Step(); Check(p.Get<int>("_logScroll") < top && p.Get<bool>("_logTab"), "the right stick goes down, and stays on the log");
        p.Press("east"); Check(!p.S.HasPrompt && p.Chosen == "act:stop", "back leads from the log to the progress, and stops nothing");
        p.S.ReceiveInstallLine("OSError: [Errno 28] No space left on device"); p.S.ReceiveInstallLine("ERROR: synthetic"); p.S.EndInstall(1); p.Step(); Check(p.Chosen == "act:resume" && !p.Hits.Any(h => h.Id == "act:logs"), "a full drive: Resume is chosen, and no folder's window is offered"); Snap(p, "full-drive");
        p.Reach("full drive during the build, with a pad", w => p.Press("dp" + w)); p.Press("east"); Check(p.S.CurrentView == "installer:setup", "back leads to the files");
    }

    static void Installed(string temporary)
    {
        string root = Path.Combine(temporary, "setup-by-pad-built");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        foreach (string script in new[] { "build_game.py", "rebuild-all.ps1" }) File.WriteAllText(Path.Combine(root, "tools", script), "");
        var p = new SetupChecks.Page([], root); var s = p.S; s.SaveDiskSupported = true;
        try
        {
            object Row(int i) => ((Array)typeof(ClassicSurface).GetMethod("GetVisibleSettings", Any)!.Invoke(s, [])!).GetValue(i)!; string Key() => (string)Row(p.Get<int>("_sel")).GetType().GetField("Key")!.GetValue(Row(p.Get<int>("_sel")))!;
            var tabs = p.Get<Array>("_settingsTabs").Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
            void Open(string tab) { s.Navigate("settings"); p.Step(); s.Activate("tab:" + Array.IndexOf(tabs, tab)); p.Step(); if (s.InColumn) p.Press("dpright"); p.Step(); }
            s.ActionRequested += id => { if (id is "settings:game" or "update:build") Act(p, id); };

            // Settings > Change game files, and back to that row
            Open("Game"); for (int i = 0; i < 20 && Key() != "game_files"; i++) p.Press("dpdown"); Check(Key() == "game_files", "Change game files is reached"); p.Press("south"); Check(s.CurrentView == "installer:setup", "it opens setup's files"); Snap(p, "rebuild");
            p.Press("rightshoulder"); p.Press("east"); p.Press("east"); Check(s.CurrentView == "settings" && !s.InColumn && Key() == "game_files", $"back leads to the row it was opened from ({s.CurrentView}, {Key()})");
            s.Navigate("play"); p.Step(); s.Navigate("setup"); p.Step(); p.Press("east"); Check(s.CurrentView == "play", "opened from Play, it leads back to Play");

            // what was pressed stays chosen while it works, and the next press sets nothing else off
            Open("Update"); s.SetUpdateResult("", ""); p.Step(); for (int i = 0; i < 6 && Hover(p) != "update:check"; i++) p.Press(i % 2 == 0 ? "dpdown" : "dpright"); Check(Hover(p) == "update:check" && Hints(p).Contains("Select"), "Check for updates is chosen: " + Hints(p)); Snap(p, "update");
            s.SetUpdateResult("checking", ""); p.Step(); p.Asked.Clear(); p.Press("south"); Check(Hover(p) == "update:check" && p.Asked.Count == 0 && !Hints(p).Contains("Select"), $"while it checks it stays chosen, and a second press does nothing ({Hover(p)})"); Snap(p, "update-checking");
            s.SetUpdateResult("available", "A newer OpenSmash is ready to install.", "", "", 2); p.Step(); Check(Hover(p) == "update:check", "and after it too"); Snap(p, "update-available"); p.Reach2("Update", ["update:build", "update:check", "update:report", "update:apply"]);
            p.Set("_hover", "update:build"); p.Press("south"); Snap(p, "rebuild-asks"); Asks(p, "Rebuild OpenSmash?", "a rebuild"); Check(!s.OperationRunning, "and nothing was built"); p.Press("east"); Check(s.InColumn, "Update: back leads to the categories");

            Open("DLC"); for (int i = 0; i < 4 && Hover(p) != "dlc:folder"; i++) p.Press(i % 2 == 0 ? "dpup" : "dpleft"); Check(Hover(p) == "dlc:folder", "DLC: Add a folder is reached"); Snap(p, "dlc");
            s.BeginDlc(); p.Step(); p.Asked.Clear(); p.Press("south"); Check(Hover(p) == "dlc:folder" && p.Asked.Count == 0, "while the DLC is read its button stays chosen"); p.Press("dpleft"); Check(s.InColumn, "and Left still leads out"); s.EndDlc("Synthetic", true); p.Step();

            s.SetStorageResult("dump: /made/up/dump\nbuild: /made/up/build"); Open("Storage"); for (int i = 0; i < 6 && Hover(p) != "storage:move"; i++) p.Press(i % 2 == 0 ? "dpdown" : "dpright"); Check(Hover(p) == "storage:move", "Storage: Move to another drive is reached"); Snap(p, "storage");
            s.MovingStorage("/made/up"); p.Step(); p.Asked.Clear(); p.Press("south"); Check(Hover(p) == "storage:move" && p.Asked.Count == 0, "while the files move it is not started twice"); Snap(p, "storage-moving");
            s.SetStorageResult("dump: /made/up/dump"); p.Step(); p.Press("south"); Check(p.Asked.SequenceEqual(["storage:move"]), "and afterwards it can be pressed again");
            Refused(p, root);
            s.SetNews(Enumerable.Range(0, 7).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = "Words." }).ToList()); s.Navigate("news"); p.Step(); Snap(p, "news");
        }
        finally { p.Window.Close(); }
    }

    // Moving the game's files while a game runs, or work is under way.
    static void Refused(SetupChecks.Page p, string root)
    {
        var move = typeof(MainWindow).GetMethod("MoveStorage", Any)!; string target = Path.Combine(root, "elsewhere");
        p.S.GameRunning = true; ((Task)move.Invoke(p.Window, [target])!).Wait(1000); Check(Title(p) == "Close the game" && !p.S.OperationRunning, "nothing is moved while the game runs"); p.S.GameRunning = false; p.Press("east");
        p.S.OperationRunning = true; ((Task)move.Invoke(p.Window, [target])!).Wait(1000); Check(Title(p) == "Not done yet", "nor while other work is under way"); p.S.OperationRunning = false; p.Press("east"); Check(!p.S.HasPrompt, "and back closes that");
        // (closing the launcher meanwhile: only a mod's install can be stopped, and that is asked first. MainWindow.cs: CloseAnyway)
        string Yes() => p.Get<object?>("_modalShown") is { } box ? (string)box.GetType().GetField("Yes")!.GetValue(box)! : "";
        bool closed = false; void Closed(object? sender, EventArgs e) => closed = true; p.Window.Closed += Closed;
        p.S.OperationRunning = true; p.Window.Close(); Check(!closed && Title(p) == "Not done yet" && Yes() != "Close anyway", "the launcher does not close while other work is under way, and there is nothing to stop"); p.Press("east");
        typeof(MainWindow).GetMethod("ModStoppable", Any)!.Invoke(p.Window, ["Dry Bowser"]); Check(OpenSmash.Core.StoppedModJob.Left(root), "a mod's install leaves a note of the mods that were there");
        p.Window.Close(); Check(!closed && Title(p) == "Not done yet" && Yes() == "Close anyway", "while a mod installs, closing offers Close anyway"); p.Press("east"); Check(!p.S.HasPrompt && !closed, "and back waits instead");
        typeof(MainWindow).GetMethod("ModStoppableDone", Any)!.Invoke(p.Window, []); p.S.OperationRunning = false; Check(!OpenSmash.Core.StoppedModJob.Left(root), "the note goes when the install ends by itself");
        p.Window.Closed -= Closed;
        p.S.OperationRunning = true; p.S.SetOperationProgress("Downloading Dry Bowser", .42f); Check(p.Get<float>("_loadProgress") == .42f && p.Get<string>("_loadLabel") == "Downloading Dry Bowser", "an install says how far it is and at what"); p.S.OperationRunning = false;
    }

    static void Reach2(this SetupChecks.Page p, string name, string[] ids)
    {
        foreach (string to in ids)
        {
            var seen = new Dictionary<string, string> { [Hover(p)] = "" }; var next = new Queue<string>(seen.Keys); bool found = Hover(p) == to;
            while (!found && next.TryDequeue(out string? at))
                foreach (string way in new[] { "dpup", "dpdown", "dpleft", "dpright" })
                {
                    p.Set("_hover", at); p.Press(way); if (p.S.InColumn) { p.Press("dpright"); continue; }
                    if (Hover(p) == to) { found = true; break; }
                    if (seen.TryAdd(Hover(p), at)) next.Enqueue(Hover(p));
                }
            Check(found, $"{name}: {to} is reached");
        }
    }
}
