using System.Drawing;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Setup's pages (SetupMenu.cs, InstallerArtwork.cs, SetupProgressArtwork.cs, BootstrapArtwork.cs) with the keys, a simulated controller
// and the pointer: everything can be reached, and nothing lies over anything else, in narrow windows too.
static class SetupChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }
    const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    internal sealed class OnePad : IPadSource
    {
        public HashSet<string> Held = [];
        public string Problem => "";
        public IReadOnlyList<PadDevice> Pads() => [new(5, "XInput Controller #1", "xbox360", "")];
        public ISet<string> Pressed(uint id) => new HashSet<string>(Held);
        public (int X, int Y) Stick(uint id, bool right) => right ? R : (0, 0); public (int X, int Y) R;
        public void Dispose() { }
    }

    internal sealed class Page
    {
        public readonly MainWindow Window; public readonly ClassicSurface S; public readonly OnePad Pad = new(); public readonly List<string> Asked = [];
        public Page(string[] args, string root)
        {
            Window = new MainWindow(args, root, enableBackgroundActions: false); S = Window.Surface; S.PadSourceFactory = () => Pad;
            Window.Show(); Window.Width = 1280; Window.Height = 720; S.FrozenTime = 5; S.ActionRequested += Asked.Add;
            // (the window does what is asked for only with its background work, but choosing a folder in the launcher needs none)
            S.ActionRequested += id => { if (S.FoldersHere && (id.StartsWith("pick:") || id == "bootstrap:browse")) typeof(MainWindow).GetMethod("Action", any)!.Invoke(Window, [id]); }; Step();
        }
        public T Get<T>(string field) => (T)typeof(ClassicSurface).GetField(field, any)!.GetValue(S)!;
        public void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, any)!.SetValue(S, value);
        public string Chosen => Get<string>("_setupSel");
        public List<(string Id, RectangleF R)> Hits => Get<List<(string Id, RectangleF R)>>("_hits");
        public void Step() { S.FrozenTime += 1 / 60.0; S.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (Window.CaptureRenderedFrame()) { } S.PollMenuPads(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (Window.CaptureRenderedFrame()) { } }
        public void Key(PhysicalKey key) { S.Focus(); Window.KeyPressQwerty(key, RawInputModifiers.None); Step(); }
        public void Press(string control) { Pad.Held.Add(control); Step(); Pad.Held.Remove(control); Step(); }
        public static bool Choice(string id) => id.StartsWith("pick:") || id.StartsWith("clear:") || id.StartsWith("opt:") || id.StartsWith("act:") || id.StartsWith("bootstrap:") || id is "setup:terms" or "setup:guide" or "project:choose" or "log";

        /// <summary>every choice of the page is reached from the first one with the arrows, or with a pad's</summary>
        public void Reach(string name, Action<string> go)
        {
            var all = Hits.Select(h => h.Id).Where(Choice).ToHashSet(); var seen = new HashSet<string> { Chosen }; var next = new Queue<string>(seen);
            while (next.TryDequeue(out string? at))
                foreach (string way in new[] { "up", "down", "left", "right" })
                {
                    if (at.StartsWith("opt:") && (way is "left" or "right")) continue;   // (these change the option)
                    Set("_setupSel", at); go(way); if (seen.Add(Chosen)) next.Enqueue(Chosen);
                }
            Set("_setupSel", Hits.First(h => Choice(h.Id)).Id);
            Check(all.IsSubsetOf(seen), $"setup, {name}: everything is reached" + (all.IsSubsetOf(seen) ? "" : ": not " + string.Join(", ", all.Except(seen))));
        }
        public void Clear(string name)
        {
            foreach (var (w, h) in new[] { (1280, 720), (960, 540), (960, 1040), (800, 1000) })
            {
                Window.Width = w; Window.Height = h; Step();
                var hits = Hits.Where(x => x.Id.Contains(':')).ToList();
                Check(hits.Count > 0 && hits.All(a => a.R.Left >= 0 && a.R.Right <= w && a.R.Bottom <= h && hits.All(b => a.Id == b.Id || a.Id == "opt:jobs" || b.Id == "opt:jobs" || !RectangleF.Inflate(a.R, -1, -1).IntersectsWith(b.R))), $"setup, {name}: nothing overlaps at {w}x{h}");
            }
            Window.Width = 1280; Window.Height = 720; Step();
        }
    }

    public static void Run(string temporary)
    {
        // a project of its own, not built yet
        string root = Path.Combine(temporary, "setup-pages", "OpenSmash"), games = Path.Combine(temporary, "setup-pages", "game"), keys = Path.Combine(temporary, "setup-pages", "keys");
        foreach (string folder in new[] { Path.Combine(root, "runtime"), Path.Combine(root, "tools"), Path.Combine(root, "config"), games, keys }) Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(keys, "prod.keys"), "synthetic"); File.WriteAllText(Path.Combine(games, "made up.nca"), "synthetic");

        var first = new Page(["--first-run"], root);
        try { FirstStart(first, temporary); } finally { first.Window.Close(); }
        Gone(temporary);
        Emulator(root, temporary);
        var p = new Page(["--project", root], root);
        try { Files(p, root, games, keys); Build(p, root); } finally { p.Window.Close(); }
        AtRandom(root);
        Check(XInputPadSource.Controls(0x1000 | 0x0002, 0, 200).SetEquals(["south", "dpdown", "righttrigger"]) && XInputPadSource.Controls(0, 0, 0).Count == 0, "setup: XInput's bits are the right buttons");
    }

    // An install that was moved by hand, or whose drive is away: said over the first page, with its folder to choose.
    static void Gone(string temporary)
    {
        string elsewhere = Path.Combine(temporary, "setup-gone", "Downloads"), gone = Path.Combine(temporary, "setup-gone", "OpenSmash");
        Directory.CreateDirectory(elsewhere);
        string? before = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR"), pictures = Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT");
        Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", Path.Combine(temporary, "setup-gone", "settings"));
        try
        {
            OpenSmash.Core.InstallFolder.Remember(gone);
            var p = new Page([], elsewhere);
            try
            {
                string Of(string field) => typeof(ClassicSurface).GetProperty("_modal", any)!.GetValue(p.S) is { } asked ? (string)asked.GetType().GetField(field)!.GetValue(asked)! : "";
                Check(Of("Title") == "OpenSmash can't be found" && Of("Yes") == "Choose folder" && Of("No") == "Install again" && Of("Body").Contains(gone), "setup: an install that is gone is said before a new one is made");
                p.S.Activate("modal:yes"); Check(!p.S.HasPrompt && p.S.IsFirstRun, "setup: its yellow answer closes it");
                foreach (string language in new[] { "de", "es", "fr", "ja", "ko", "zh-CN", "en" })
                {
                    OpenSmash.Launcher.UiLocale.Select(language);
                    typeof(MainWindow).GetMethod("AskGone", any)!.Invoke(p.Window, ["D:\\Games and programs\\Super Smash Bros\\OpenSmash"]); p.S.FrozenTime += 2; p.Step();
                    var answers = p.Hits.Where(h => h.Id is "modal:yes" or "modal:no").ToList();
                    Check(answers.Count == 2 && answers.All(a => a.R.Left >= 0 && a.R.Top >= 0 && a.R.Right <= 1280 && a.R.Bottom <= 720), "setup: an install that is gone, both answers are on the page: " + language);
                    if (pictures != null) { Directory.CreateDirectory(pictures); using var frame = p.Window.CaptureRenderedFrame(); frame?.Save(Path.Combine(pictures, "gone-" + language + ".png")); }
                    p.S.Activate("modal:no"); Check(p.S.IsFirstRun && !p.S.HasPrompt, "setup: the first page is there behind it: " + language);
                }
            }
            finally { OpenSmash.Launcher.UiLocale.Select("en"); p.Window.Close(); }
            var asked = new Page(["--first-run"], elsewhere);
            try { Check(!asked.S.HasPrompt, "setup: a first start that was asked for asks nothing"); } finally { asked.Window.Close(); }
        }
        finally { Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", before); }
    }

    // The mark lands first; a press then opens the page at once and does nothing on it.
    static void Opening(Page p)
    {
        p.S.WipeWhenFrozen = true; p.S.StartEntrance(); p.S.FrozenTime += .5; p.Step(); int asked = p.Asked.Count;
        try
        {
            p.Key(PhysicalKey.Enter); Check(p.Asked.Count == asked && p.S.CurrentView == "installer:bootstrap", "setup opening: a press while the mark is there chooses nothing");
            string chosen = p.Chosen; p.S.FrozenTime += .5; p.Step(); p.Key(PhysicalKey.ArrowUp); Check(p.Chosen != chosen, "setup opening: the page takes the keys right after it");
        }
        finally { p.S.WipeWhenFrozen = false; p.S.FrozenTime += 5; p.Step(); }
    }

    // What the real scripts print: parts with a size, errors written for a console, lines longer than the page.
    static void LongLines(Page p)
    {
        Check(ClassicSurface.ForThePage("ERROR: apt-get update failed (see above). Fix that, then run this again.") == "apt-get update failed (see the log). Fix that, then resume.", "setup: a script's error reads as the page's own");
        p.S.ReceiveInstallLine("  part 3.1: 5 of 18 MB"); var run = Get(p).Last(); Check(run.Done == 5 && run.Total == 18, "setup: a part being fetched shows its size");
        p.S.ReceiveInstallLine("  part 3.1: 18.0 MB in 1s"); Check(Get(p).Last().Total == 0, "setup: and no longer once it is there");
        string word = "synthetic", line = "ERROR " + string.Join(' ', Enumerable.Repeat(word, 60)); p.S.ReceiveInstallLine(line);
        var rows = typeof(ClassicSurface).GetMethod("LogRows", any)!; var all = (List<(string Text, string Whole)>)rows.Invoke(p.S, [80])!; var own = all.Where(r => r.Whole == line).ToList();
        Check(own.Count > 1 && own.All(r => r.Text.Length <= 80) && own.Sum(r => r.Text.Split(' ').Count(w => w == word)) == 60, "setup log: a long line goes on in the next rows, every word of it");
        p.Set("_logScroll", 10); p.S.ReceiveInstallLine(line); rows.Invoke(p.S, [80]); Check(p.Get<int>("_logScroll") == 10 + own.Count, "setup log: what is being read stays in place while more comes in"); p.Set("_logScroll", 0); p.Set("_errMsg", "");
        static List<(double Done, double Total)> Get(Page p) => p.Get<System.Collections.IList>("_steps").Cast<object>().Select(s => ((double)s.GetType().GetField("Done")!.GetValue(s)!, (double)s.GetType().GetField("Total")!.GetValue(s)!)).ToList();
    }

    // Keys, clicks and what a download or a build says, at random over the setup pages (RandomChecks.cs has the others): nothing may end the launcher.
    static void AtRandom(string root)
    {
        int Given(string name, int usual) => int.TryParse(Environment.GetEnvironmentVariable(name), out int n) ? n : usual;
        int seed = Given("OPENSMASH_TEST_SEED", 1), steps = Given("OPENSMASH_TEST_STEPS", 300); var random = new Random(seed); var seen = new HashSet<string>();
        Key[] keys = [Key.Up, Key.Down, Key.Left, Key.Right, Key.Up, Key.Down, Key.Left, Key.Right, Key.Enter, Key.Enter, Key.Escape, Key.PageUp, Key.PageDown, Key.Tab, Key.Space, Key.Back, Key.A];
        string[] lines = ["[1/3] Check this PC", "[2/3] Build the game", "[3/3] Shaders", "  part 1.0: 3 of 18 MB", "  part 1.0: 18.0 MB in 1s", "[####----]  15%  about 1 h 05 min left  (compiling the game: 1,204 of 2,660 files)",
            "ERROR: synthetic (see above). " + new string('x', 400), "", "##ssbu {\"ev\":\"error\",\"msg\":\"Synthetic.\",\"hint\":\"Hint.\"}", "SHADER_PRIORITY?", "[9/2] no such step"];
        foreach (string[] start in new[] { new[] { "--first-run" }, ["--project", root] })
        {
            var last = new Queue<string>(); var p = new Page(start, root); var s = p.S; s.WipeWhenFrozen = true; if (random.Next(2) == 0) s.StartEntrance();
            s.ActionRequested += id => { if (id is "act:install" or "act:resume") s.BeginInstall(); else if (id == "bootstrap:download") s.StartBootstrap(); };
            void Did(string what) { last.Enqueue(s.CurrentView + ": " + what); if (last.Count > 12) last.Dequeue(); }
            try
            {
                for (int i = 0; i < steps; i++)
                {
                    seen.Add(s.CurrentView); int what = random.Next(100);
                    if (what < 45) { var key = keys[random.Next(keys.Length)]; Did(key.ToString()); s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); }
                    else if (what < 70 && p.Hits.Where(h => !h.Id.StartsWith("window") && h.Id is not ("close" or "min" or "max") && h.R.Width > 1).ToList() is { Count: > 0 } spots)
                    {
                        var (id, at) = spots[random.Next(spots.Count)]; var point = new Avalonia.Point(at.X + at.Width / 2, at.Y + at.Height / 2); Did("click " + id);
                        p.Window.MouseMove(point); p.Window.MouseDown(point, MouseButton.Left); p.Step(); p.Window.MouseUp(point, MouseButton.Left);
                    }
                    else if (what < 74) { Did("wheel"); p.Window.MouseWheel(new(400, 300), new Avalonia.Vector(0, random.Next(-3, 4))); }
                    else if (what < 78) { string pad = new[] { "south", "east", "dpup", "dpdown", "leftshoulder", "north" }[random.Next(6)]; Did("pad " + pad); p.Press(pad); }
                    else if (what < 81) { Did("another size"); (p.Window.Width, p.Window.Height) = random.Next(3) switch { 0 => (960, 540), 1 => (800, 1000), _ => (1280, 720) }; }
                    else if (what < 83) { Did("a question"); s.Confirm("Question", "Words.", () => { }, "Go", "Stay"); }
                    else if (s.IsFirstRun)
                    {
                        if (what < 86) { Did("stopped"); s.FinishBootstrap("Synthetic trouble.\n\nCode"); } else { Did("progress"); s.BootstrapProgress(new BootstrapProgress(new[] { "download", "verify", "extract", "launcher" }[random.Next(4)], random.Next(100), random.Next(-1, 100))); }
                    }
                    else if (what < 85) { Did("build"); s.BeginInstall(); }
                    else if (what < 87) { Did("end"); s.EndInstall(random.Next(2)); }
                    else { string line = lines[random.Next(lines.Length)]; Did(line); s.ReceiveInstallLine(line); }
                    p.Step(); s.FrozenTime += random.Next(3) switch { 0 => 0, 1 => .05, _ => .5 };
                }
            }
            catch (Exception e) { throw new Exception($"FAIL setup at random, {seed}, after: {string.Join(", ", last)}\n{e}"); }
            finally { p.Window.Close(); }
        }
        Check(seen.Count(v => v.StartsWith("installer")) >= 3, $"setup: {2 * steps} random keys, clicks and messages do not end the launcher ({string.Join(", ", seen)})");
    }

    static void FirstStart(Page p, string temporary)
    {
        p.S.SetBootstrapParent(temporary); p.Step();
        Check(p.Chosen == "bootstrap:download", "setup: the first start has Download chosen");
        Check(MainWindow.DownloadTrouble(new System.Net.Http.HttpRequestException("No such host is known.")).Contains("internet connection")
            && MainWindow.DownloadTrouble(new System.Net.Http.HttpRequestException("", null, System.Net.HttpStatusCode.NotFound)).Contains("404")
            && MainWindow.DownloadTrouble(new UnauthorizedAccessException("Access to the path is denied.")).Contains("Choose another")
            && MainWindow.DownloadTrouble(new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28)).Contains("drive is full")
            && MainWindow.DownloadTrouble(new InvalidDataException("The download was interrupted. Try again.")) == "The download was interrupted. Try again.", "setup: a stopped download says what to do");
        Opening(p); p.Set("_setupSel", "bootstrap:download"); p.Step();
        p.S.SpaceForTest = _ => 5; p.Step(); p.Clear("folder without room"); p.S.SpaceForTest = _ => 500; p.S.SlowDriveForTest = _ => "exFAT"; p.Step(); p.Clear("folder on an exFAT drive"); p.S.SlowDriveForTest = null; p.Step();
        p.Clear("folder"); p.Reach("folder", w => p.Key(Arrow(w))); p.Reach("folder with a pad", w => p.Press("dp" + w));
        p.Press("east"); Check(p.S.HasPrompt && !p.Asked.Contains("close"), "setup: a pad's back asks before it closes the launcher"); p.Press("east"); Check(!p.S.HasPrompt, "setup: and back again stays");
        p.Set("_setupSel", "bootstrap:browse"); p.Asked.Clear(); p.Press("south"); Check(p.Asked.Contains("bootstrap:browse"), "setup: a pad's confirm asks for the folder");
        Check(p.S.FolderAt == temporary, "setup: a pad gets the folders on the screen, from the one chosen before"); p.Press("start"); Check(p.S.FolderAt == null && p.S.BootstrapParent == temporary, "setup: Start takes the open folder");
        p.S.StartBootstrap(); p.S.BootstrapProgress(new BootstrapProgress("download", 25, 100)); p.Step();
        Check(p.Chosen == "bootstrap:cancel", "setup: the download has Cancel chosen"); p.Clear("download");
        p.Asked.Clear(); p.Key(PhysicalKey.Escape); Check(p.Asked.Contains("bootstrap:cancel") && !p.Asked.Contains("close"), "setup: Esc cancels a download");
        p.Asked.Clear(); p.S.CancellingBootstrap(); p.Step(); p.Press("south"); Check(p.Chosen == "bootstrap:cancel" && p.Asked.Count == 0, "setup: a download being cancelled is not cancelled twice"); p.Clear("download being cancelled");
        p.S.FinishBootstrap(note: "Download cancelled. Nothing was changed."); p.Step(); Check(p.Chosen == "bootstrap:download" && p.Get<string>("_bootstrapError") == "" && p.Get<string>("_help").StartsWith("Download cancelled"), "setup: a cancelled download is not an error");
        // (what is in the folder already)
        string places = Path.Combine(temporary, "setup-places"), taken = Path.Combine(places, "taken"), here = Path.Combine(places, "here"); Directory.CreateDirectory(Path.Combine(taken, "OpenSmash")); File.WriteAllText(Path.Combine(taken, "OpenSmash", "other.txt"), "synthetic");
        foreach (string d in new[] { "runtime", "tools" }) Directory.CreateDirectory(Path.Combine(here, "OpenSmash", d)); File.WriteAllText(Path.Combine(here, "OpenSmash", "tools", "os_mods.py"), "");
        p.S.SetBootstrapParent(taken); p.Step(); p.Asked.Clear(); p.Set("_setupSel", "bootstrap:download"); p.Press("south"); Check(p.Chosen == "bootstrap:browse" && p.Asked.Count == 0, "setup: a folder with other files in it is not downloaded into"); p.Clear("folder with other files");
        p.S.SetBootstrapParent(here); p.Step(); Check(p.S.BootstrapHere, "setup: an OpenSmash that is there already is opened"); p.S.SetBootstrapParent(Directory.CreateDirectory(Path.Combine(places, "empty")).FullName); p.Step(); Check(!p.S.BootstrapHere, "setup: and an empty place is free");   // (not the run's own folder: in the whole run that is an OpenSmash itself, which is opened now)
        p.S.FinishBootstrap("Synthetic connection failure."); p.Step(); p.Clear("stopped download"); p.Reach("stopped download", w => p.Key(Arrow(w)));
        p.Asked.Clear(); p.Key(PhysicalKey.Escape); Check(p.Asked.Contains("close"), "setup: Esc closes the first start");
    }

    // A controller chooses a folder in the launcher (FolderBoard.cs), since it cannot use the system's window.
    static void Folders(Page p, string keys)
    {
        string over = Path.GetDirectoryName(keys)!; for (int n = 0; n < 9; n++) Directory.CreateDirectory(Path.Combine(over, "more " + n));
        string At() => p.Get<string>("_hover");
        p.Set("_setupSel", "pick:keys"); p.Press("south"); Check(p.S.FolderAt == keys && At() == "folder:use", "folders: open at the keys chosen before, ready to take them");
        p.Press("dpright"); p.Press("east"); Check(p.S.FolderAt == over && At().StartsWith("folder:row:"), "folders: back goes up, to the row of the folder that was left");
        foreach (var (w, h) in new[] { (1280, 720), (960, 540), (800, 1000) })
        {
            p.Window.Width = w; p.Window.Height = h; p.Step(); var hits = p.Hits.Where(x => x.Id.StartsWith("folder:") && x.Id != "folder:block").ToList();
            Check(hits.Count == 8 && hits.All(a => a.R.Left >= 0 && a.R.Right <= w && a.R.Top >= 0 && a.R.Bottom <= h && hits.All(b => a.Id == b.Id || !RectangleF.Inflate(a.R, -1, -1).IntersectsWith(b.R))), $"folders: nothing overlaps at {w}x{h}");
        }
        p.Window.Width = 1280; p.Window.Height = 720; p.Step();
        for (int n = 0; n < 14; n++) p.Press("dpdown"); Check(At() == "folder:use" && p.Hits.Any(h => h.Id == "folder:row:11"), "folders: Down goes through the whole list, then to the answers");
        p.Press("dpleft"); Check(At() == "folder:cancel", "folders: Left is Cancel"); p.Press("dpup"); Check(At() == "folder:row:11", "folders: Up goes back to the list");
        p.Press("south"); Check(p.S.FolderAt == Path.Combine(over, "OpenSmash"), "folders: confirm opens one"); p.Press("east"); p.Press("start"); Check(p.S.FolderAt == null && p.S.FolderOf("keys") == keys, "folders: Start takes the open one, and the keys in it are found");
        p.Press("south"); p.Press("east"); Check(p.S.FolderAt == over && At() == "folder:row:1", "folders: the one with the keys is chosen first"); p.Press("south"); p.Press("south"); Check(p.S.FolderAt == null && p.S.FolderOf("keys") == keys, "folders: confirm twice takes it");
        p.Press("south"); for (int n = 0; n < 40 && p.S.FolderAt != ""; n++) p.Press("east"); Check(p.S.FolderAt == "" && p.Hits.All(h => h.Id != "folder:use"), "folders: at the top are this computer's places, and none is taken there");
        p.Press("east"); Check(p.S.FolderAt == null && p.S.FolderOf("keys") == keys, "folders: back from there changes nothing"); p.Step();
    }

    // An emulator on this PC: its folders are filled in. (The other checks see none, whatever the PC they run on has.)
    static void Emulator(string root, string temporary)
    {
        string home = Path.Combine(temporary, "setup-emulator"), eden = Path.Combine(home, "data", "eden"), keys = Path.Combine(eden, "keys");
        string game = Path.Combine(eden, "nand", "user", "Contents", "registered"), firmware = Path.Combine(eden, "nand", "system", "Contents", "registered");
        foreach (string folder in new[] { keys, game, firmware }) Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(keys, "prod.keys"), "synthetic"); foreach (string folder in new[] { game, firmware }) File.WriteAllText(Path.Combine(folder, "synthetic.nca"), "synthetic");
        var none = ClassicSurface.EmulatorsIn; ClassicSurface.EmulatorsIn = (Path.Combine(home, "data"), home);
        try
        {
            var p = new Page(["--project", root], root);
            try { Check(p.S.FolderOf("game") == game && p.S.FolderOf("keys") == keys && p.S.FolderOf("firmware") == firmware, "setup: an emulator's folders are filled in"); } finally { p.Window.Close(); }
        }
        finally { ClassicSurface.EmulatorsIn = none; }
    }

    static void Files(Page p, string root, string games, string keys)
    {
        Check(p.S.CurrentView == "installer:setup" && p.Chosen == "pick:game", "setup: the files begin at the game files");
        p.Clear("files"); p.Reach("files", w => p.Key(Arrow(w))); p.Reach("files with a pad", w => p.Press("dp" + w));
        p.S.SetFolder("game", games); p.S.SetFolder("keys", keys); p.S.SetFolder("firmware", games); p.Step(); p.Clear("chosen files"); p.Reach("chosen files", w => p.Key(Arrow(w)));
        var here = p.S.Project!;
        typeof(ClassicSurface).GetProperty("Project")!.SetValue(p.S, new Project(root, DesktopPlatform.Windows)); p.Step(); p.Clear("files on Windows"); p.Reach("files on Windows", w => p.Key(Arrow(w)));
        typeof(ClassicSurface).GetProperty("Project")!.SetValue(p.S, here); p.Step();

        Folders(p, keys);
        p.Key(PhysicalKey.PageDown); Check(p.Chosen == "opt:shortcuts", "setup: PgDn opens the options"); p.Clear("options"); p.Reach("options", w => p.Key(Arrow(w)));
        p.Set("_setupSel", "opt:shortcuts"); bool was = p.Get<bool>("_optShortcuts");
        PhysicalKey Other() => p.Get<bool>("_optShortcuts") ? PhysicalKey.ArrowLeft : PhysicalKey.ArrowRight;
        p.Key(Other()); Check(p.Get<bool>("_optShortcuts") == was, "setup: Left and Right alone change no option"); p.Set("_setupSel", "opt:shortcuts"); p.Press("south"); p.Key(Other()); Check(p.Get<bool>("_optShortcuts") == was && p.Chosen == "opt:shortcuts", "setup: a held option is not changed yet"); p.Press("east"); Check(p.Get<bool>("_optShortcuts") == was && p.Chosen == "opt:shortcuts", "setup: back leaves it as it was");
        p.Press("south"); p.Key(Other()); p.Press("south"); Check(p.Get<bool>("_optShortcuts") != was, "setup: confirm keeps the other answer"); p.Key(PhysicalKey.Enter); p.Key(Other()); p.Key(PhysicalKey.Enter); Check(p.Get<bool>("_optShortcuts") == was, "setup: and so does Enter");
        Check(p.S.Jobs == 0, "setup: the compiler jobs start on Auto, the setup's own choice");
        p.Set("_jobs", 3); p.Set("_setupSel", "opt:jobs"); p.Press("dpright"); Check(p.Get<int>("_jobs") == 3 && p.Chosen == "opt:jobs", "setup: the arrows alone leave the compiler jobs as they are"); p.Press("south"); p.Press("dpright"); p.Press("east"); Check(p.Get<int>("_jobs") == 3, "setup: back puts them back"); p.Press("south"); p.Press("dpright"); Check(p.Get<int>("_jobs") == 4, "setup: Right is one more compiler job"); p.Key(PhysicalKey.ArrowLeft); p.Key(PhysicalKey.ArrowLeft); p.Key(PhysicalKey.ArrowLeft); p.Key(PhysicalKey.ArrowLeft); Check(p.Get<int>("_jobs") == 0 && (string)typeof(ClassicSurface).GetProperty("JobsShown", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p.S)! == "Auto", "setup: below one is Auto, and nothing under it"); p.Clear("jobs on Auto"); p.Key(PhysicalKey.Enter);
        p.Press("leftshoulder"); Check(p.Chosen == "pick:game", "setup: a pad's L goes back to the files");
        var row = p.Hits.First(h => h.Id == "pick:keys").R; p.Window.MouseMove(new Avalonia.Point(row.X + 40, row.Y + row.Height / 2)); p.Step(); p.Step(); Check(p.Chosen == "pick:keys", "setup: the pointer chooses the row under it");
        p.Window.MouseMove(new Avalonia.Point(4, 400)); p.Step(); Check(p.Chosen == "pick:keys", "setup: the row stays chosen when the pointer leaves");
        // what is missing is chosen instead of a box that says so
        void Need(string row, string what) { p.S.Activate("act:install"); p.Step(); Check(p.Chosen == row && !p.S.HasPrompt && !p.Asked.Contains("act:install"), "setup: Build goes to " + what); }
        p.Asked.Clear(); p.Key(PhysicalKey.PageDown); p.S.SetFolder("game", Path.Combine(games, "gone")); Need("pick:game", "the missing game files"); p.S.SetFolder("game", games);
        void Scan(string json) { using var doc = System.Text.Json.JsonDocument.Parse(json); p.S.ShowFileCheck(doc.RootElement); p.Step(); }
        string Rows() => string.Join(", ", ((System.Collections.IEnumerable)p.Get<object>("_modalShown").GetType().GetField("Files")!.GetValue(p.Get<object>("_modalShown"))!).Cast<object>().Select(f => $"{Part(f, "Label")} {Part(f, "Value")} {Part(f, "File")} {Part(f, "Ok")}"));
        static object? Part(object f, string name) => f.GetType().GetProperty(name)!.GetValue(f);
        Scan("""{"program":{},"summary":["the game (base): 1.0.0 - abc.nca in Game [1].nsp (encrypted, will be decrypted)","the game's update: 13.0.5 - def.nca in Update.nsp (a patch over the base)","DLC: 11 add-on contents"]}""");
        Check(Rows() == "Game 1.0.0 Game [1].nsp True, Update 13.0.5 Update.nsp True, DLC 11  True", "setup: Check files lists the game, its update and its DLC: " + Rows()); p.Key(PhysicalKey.Enter);
        Scan("""{"program":null,"problem":"this folder has the game's update, but not the game itself.","summary":["the game's update: 13.0.5 - def.nca in Update.nsp (a patch over the base)"]}""");
        Check(Rows() == "Game Missing  False, Update 13.0.5 Update.nsp True", "setup: Check files says what is missing: " + Rows()); p.Key(PhysicalKey.Enter); Check(p.Chosen == "pick:game", "setup: after a check that failed, the game's folder is chosen");
        Known(p, games, keys, Need);
        p.S.SetFolder("game", games);
        p.S.SetFolder("keys", games); Need("pick:keys", "the missing keys"); p.S.SetFolder("keys", keys);
        // the name is never asked for: one chosen before is kept, else a neutral one
        Check(!p.Hits.Any(h => h.Id.Contains("name")) && System.Text.RegularExpressions.Regex.IsMatch(p.S.Username, "^Player[1-9][0-9]{3}$") && p.S.Username == p.S.Username, "setup: no name is asked for, a neutral one stands in (" + p.S.Username + ")");
        p.Set("_ownName", "Chosen"); Check(p.S.Username == "Chosen", "setup: a name chosen before is kept"); p.Set("_ownName", "");
        p.Set("_setupSel", "act:install"); p.Asked.Clear(); p.Press("south"); Check(p.Asked.Contains("act:install"), "setup: a pad starts the build");
    }

    // The installer's own check, which runs by itself once both folders are there: what it found stays on the page, and the build is off while
    // something it needs is missing.
    static void Known(Page p, string games, string keys, Action<string, string> need)
    {
        const string Shut = "\"(2 files under title keys that are not in title.keys, skipped)\"", Nothing = "\"No game files (.nca, .nsp or .xci) found here.\"", Base = "\"the game (base): 1.0.0 - abc.nca in Game.nsp (encrypted, will be decrypted)\"", Dlc = "\"DLC: 11 add-on contents\""; static string Update(string v) => $"\"the game's update: {v} - def.nca in Update.nsp (a patch over the base)\"";
        void Tell(bool ok, string problem, params string[] lines) { string contents = lines.Any(l => l.Contains("No game files")) ? "" : "{}", unread = lines.Any(l => l.Contains("could not be read") || l.Contains("title.keys")) ? "\"a.nca: synthetic\"" : ""; using var doc = System.Text.Json.JsonDocument.Parse($"{{\"contents\":[{contents}],\"unread\":[{unread}],\"program\":{(ok ? "{}" : "null")},\"problem\":\"{problem}\",\"summary\":[{string.Join(",", lines)}]}}"); p.S.KnowFiles(doc.RootElement); p.Step(); }
        string Says() => p.Get<string>("_gameStatus"); bool Off() => p.Get<Dictionary<string, string>>("_cant").ContainsKey("act:install");
        int asked = 0; p.S.FilesChosen = () => asked++;
        try
        {
            p.S.SetFolder("game", games); p.S.CheckFolders(); p.S.CheckFolders(); p.Step(); Check(asked == 1 && Says() == "Folder found" && !Off(), "setup: a chosen folder is looked into, once: " + asked);
            p.S.CheckingFiles = true; p.Step(); Check(Says() == "Checking your game files\u2026" && !Off(), "setup: the page says so while it is, and the build can be asked for");
            p.S.PreparingCheck = true; p.Step(); Check(Says() == "Getting ready to check your game files\u2026" && !Off(), "setup: and that it gets ready first, where Python is not there yet: " + Says()); p.S.BuildWaits = true; Check(Says() == "The build starts after this check\u2026", "setup: Build pressed meanwhile: said too: " + Says()); p.S.BuildWaits = false; p.S.PreparingCheck = false; Check(Says() == "Checking your game files\u2026", "setup: then that it checks"); p.S.CheckingFiles = false;
            Check(Says() == "Folder found" && !Off(), "setup: a check that could not run changes nothing");
            foreach (var (what, told, lines) in new[] {
                ("the update alone", "Update 13.0.5 found, but the game itself is missing", new[] { Update("13.0.5") }), ("DLC alone", "The game itself is missing here", new[] { Dlc }),
                ("an older update", "Update 13.0.4 found, but 13.0.5 is needed", new[] { Base, Update("13.0.4") }), ("no update", "Game found, but the update 13.0.5 is missing", new[] { Base, Dlc }),
                ("another game", "The files here are of other games", new[] { "\"None of them is Super Smash Bros. Ultimate's.\"", "\"(1 other game here, ignored)\"" }), ("not one file opened", "Unreadable files: damaged, or old keys", new[] { Nothing, "\"(3 files could not be read: keys missing or too old?)\"" }), ("parts of the game alone, some not opened", "Game: missing, damaged, or old keys", new[] { Shut }), ("the update, and a file not opened", "Game: missing, damaged, or old keys", new[] { Update("13.0.5"), Shut }),
                ("the game, and an update not opened", "Update 13.0.5: missing, damaged, or old keys", new[] { Base, Dlc, Shut }), ("an older update, and a file not opened", "Update 13.0.5: missing, damaged, or old keys", new[] { Base, Update("13.0.4"), Shut }), ("another game, and a file not opened", "Game: missing, damaged, or old keys", new[] { "\"None of them is Super Smash Bros. Ultimate's.\"", Shut }),
                ("nothing it can read", "No game files in this folder", new[] { Nothing }) })
            {
                p.S.SetFolder("game", games); Tell(false, "synthetic", lines);
                Check(Says() == told && Off() && !p.S.HasPrompt && p.S.FolderOf("game") == games, $"setup: {what}: said on the page, without a box, and the build is off: {Says()}");
                p.Asked.Clear(); need("pick:game", "what is wrong with the game files"); Check(p.Get<string>("_help") == told, "setup: and the help line says it too: " + p.Get<string>("_help"));
                p.S.CheckFolders(); Check(Says() == told, "setup: it stays said");
            }
            asked = 0; p.S.SetFolder("game", games); p.Step(); Check(asked == 1 && !Off(), "setup: the same folder chosen again is looked into again");
            Tell(true, "", Base, Update("13.0.5"), Dlc); Check(Says() == "Game and update 13.0.5 found, 11 DLC" && !Off(), "setup: all there: " + Says());
            Tell(true, "", Base, Update("13.0.5")); Check(Says() == "Game and update 13.0.5 found, no DLC", "setup: DLC may be missing: " + Says());
            Tell(true, "", "\"the game (base): 13.0.5 - abc.nca in Game.xci (readable in place)\""); Check(Says() == "Game and update 13.0.5 found, no DLC", "setup: a game that has the update in it: " + Says());
            Tell(false, "synthetic", Update("13.0.4")); Check(Off(), "setup: a bad answer"); p.S.ForgetFiles(); p.S.CheckFolders(); p.Step(); Check(!Off() && Says() == "Folder found", "setup: and a check after it that could not run leaves the build on: " + Says());
            // the longest of these lines, whole in every language and window: beside the folder's name and "Browse" (InstallerArtwork.cs PaintPathRow)
            string language = OpenSmash.Launcher.UiLocale.Language; using (var picture = new OpenSmash.Visuals.Bitmap(8, 8)) using (var g = OpenSmash.Visuals.Graphics.FromImage(picture))
            {
                var priv = BindingFlags.Instance | BindingFlags.NonPublic; var fit = typeof(ClassicSurface).GetMethod("FitNav", priv)!; var word = typeof(ClassicSurface).GetMethod("WordWidth", priv)!; var cut = new List<string>(); float least = 99;
                foreach (string code in new[] { "en", "de", "es", "fr", "ja", "ko", "zh-CN" }) foreach (var (w, h) in new[] { (1280, 720), (960, 540), (960, 1040), (800, 1000) })
                {
                    OpenSmash.Launcher.UiLocale.Select(code); p.Window.Width = w; p.Window.Height = h; p.S.SetFolder("game", games); p.Step(); float z = p.Get<float>("_s"); var row = p.Hits.First(x => x.Id == "pick:game").R;
                    float button = Math.Max(150 * z, Math.Max((float)word.Invoke(p.S, ["Browse", 19 * z])!, (float)word.Invoke(p.S, ["Clear", 19 * z])!) + 38 * z * 1.1f + 30 * z), room = row.Width - 22 * z - button - 22 * z - (Math.Min(330 * z, row.Width * .34f) + row.Height * .21f + 18 * z) - 22 * z;
                    foreach (var lines in new[] { null, new[] { Nothing, Shut }, [Update("13.0.5"), Shut], [Base, Shut] })
                    {
                        if (lines == null) { p.S.CheckingFiles = p.S.BuildWaits = true; } else { p.S.CheckingFiles = p.S.BuildWaits = false; Tell(false, "synthetic", lines); }
                        var (font, text) = ((OpenSmash.Visuals.Font, string))fit.Invoke(p.S, [g, Says(), 14 * z, room, false])!; least = Math.Min(least, font.Size / z);
                        if (text != Says()) cut.Add($"{code} {w}x{h}: {text}");
                    }
                }
                OpenSmash.Launcher.UiLocale.Select(language); p.Window.Width = 1280; p.Window.Height = 720; p.S.SetFolder("game", games); p.Step();
                Check(cut.Count == 0, $"setup: what is wrong with the files is read whole in every language (smallest letters {least:0.0}): " + string.Join(" / ", cut));
            }
            // an emulator's folder that setup found by itself
            p.S.SetFolder("game", games); p.Set("_gameFound", true); Tell(false, "synthetic", "\"(2 files under title keys that are not in title.keys, skipped)\""); Check(p.S.FolderOf("game") == "", "setup: one with parts of the game alone is not proposed: " + Says()); p.Get<HashSet<string>>("_noGameIn").Clear();
            p.S.SetFolder("game", games); p.Set("_gameFound", true); Tell(false, "synthetic", Nothing, "\"(3 files could not be read: keys missing or too old?)\""); Check(p.S.FolderOf("game") == games && p.Get<HashSet<string>>("_noGameIn").Count == 0 && Off(), "setup: with keys that open nothing it stays, as nothing is known of it: " + Says()); p.S.SetFolder("game", games);
                        Tell(false, "synthetic", Update("13.0.5")); Check(p.S.FolderOf("game") == games, "setup: a folder the player chose stays, with what is wrong");
            p.S.SetFolder("game", games); p.Set("_gameFound", true); Tell(false, "synthetic", Update("13.0.5"));
            Check(p.S.FolderOf("game") == "" && Says().StartsWith("Your emulator's folder does not have the game itself"), "setup: an emulator's folder without the game is not proposed: " + Says());
            p.S.SetFolder("game", games); p.Set("_gameFound", true); Tell(false, "synthetic", Base, Update("13.0.4")); Check(p.S.FolderOf("game") == games && Off(), "setup: one that has the game and an older update stays, and says so");
        }
        finally { p.S.FilesChosen = null; p.S.SetFolder("game", games); p.S.SetFolder("keys", keys); p.Get<HashSet<string>>("_noGameIn").Clear(); }
    }

    // The lines of a first install as the three systems print them (0.6.4: a Linux PC, this Windows PC, a Mac): the percentage goes on with
    // the files and the shaders that are done, and never stands at the end of a step while most of its work is still to come.
    static void Bars(Page p)
    {
        var here = p.S.Project!; void On(DesktopPlatform system) => typeof(ClassicSurface).GetProperty("Project")!.SetValue(p.S, new Project(AccountChecks.Repo(), system));   // (the names of the steps come from the setup's own scripts)
        double Say(params string[] lines) { foreach (string line in lines) p.S.ReceiveInstallLine(line); return p.S.Progress; }
        static string Bar(int percent, string what) => $"[{new string('#', percent * 30 / 100).PadRight(30, '-')}] {percent,3}%  {what}";
        string? Left() => p.Get<System.Collections.IList>("_steps").Cast<object>().Where(s => (string)s.GetType().GetField("State")!.GetValue(s)! == "run").Select(s => s.GetType().GetField("Left")!.GetValue(s)?.ToString()).LastOrDefault();
        void Climbs(string system, double[] at, double most)
        {
            var steps = at.Zip(at.Skip(1), (a, b) => b - a).ToList(); string all = string.Join(" ", at.Select(a => (a * 100).ToString("0.0")));
            Check(steps.All(d => d > .004) && steps.Max() < most && at[^1] < 1, $"setup: on {system} the percentage moves with what is done, without a stop or a jump: {all}");
        }
        string Compiled(int n) => $"(compiling game: {n} of 664 files)";
        try
        {
            On(DesktopPlatform.Linux); p.S.BeginInstall(); Say("[8/8] Build the game", "[9/9] Build the game (build-linux/ssbu)", Bar(0, "estimating the time left"));
            var linux = new List<double> { Say(Bar(22, "about 2 min left  (writing the C code: lua2cpp_tantan, 93 of 101 modules)")) }; Check(Left() == null, "setup: the C's own time left is not the build's");
            linux.Add(Say(Bar(69, "under a minute left  (writing the C code: lua2cpp_szerosuit, 92 of 101 modules)"))); linux.Add(Say(Bar(100, "done"))); Check(linux[^1] < .35, "setup: with the C written the compiling is still to come (" + linux[^1] + ")");
            Say("  compiling it for Linux:", "instruction set: avx2 (this processor has AVX2)", Bar(0, "estimating the time left"), "runtime: 1/1 compiled, 0s"); Check(p.S.Progress == linux[^1], "setup: the second bar begins where the first one ended");
            foreach (var (percent, files) in new[] { (12, 48), (28, 117), (40, 173), (52, 233), (64, 295), (76, 371), (92, 523) }) linux.Add(Say(Bar(percent, "about 5 min left  " + Compiled(files))));
            Check(Left() == "300", "setup: and the build's time left is shown again"); linux.Add(Say(Bar(94, "under a minute left  (linking)"), Bar(100, "done"))); Climbs("Linux", [.. linux], .11);
            Check(linux[^1] < .65, "setup: Linux's shaders, made after the build, have their part left (" + linux[^1] + ")"); p.S.EndInstall(1);

            On(DesktopPlatform.Windows); p.S.BeginInstall(); Say("[9/10] Build the game"); var windows = new List<double> { p.S.Progress };
            foreach (var (percent, files) in new[] { (24, 0), (49, 23), (62, 115), (70, 246), (81, 427) }) windows.Add(Say(Bar(percent, $"about 2 min left  (compiling the game: {files} of 817 files)")));
            windows.Add(Say(Bar(100, "done"))); windows.Add(Say("testing the plugins in the game \u2014 46%, under a minute left")); windows.Add(Say("testing the plugins in the game \u2014 88%, under a minute left"));
            Say("[10/10] Shaders"); windows.Add(Say(Bar(100, "6 of 6 shaders"), Bar(7, "110 of 7,429 shaders, estimating the time left"), Bar(100, "7,429 of 7,429 shaders")));
            foreach (string made in new[] { "2,799", "6,799", "14,467", "20,034", "25,868" }) windows.Add(Say(made + " of 27,958 pipelines")); Climbs("Windows", [.. windows], .15); p.S.EndInstall(1);

            On(DesktopPlatform.MacOS); p.S.BeginInstall(); Say("[7/9] Build the game"); var mac = new List<double> { p.S.Progress };
            mac.Add(Say(Bar(50, "estimating the time left  (writing the C code: main, 1 of 101 modules)"))); mac.Add(Say(Bar(100, "done"), "  compiling it for macOS:")); mac.Add(Say("game: 64/128 compiled, 9s")); mac.Add(Say("game: 128/128 compiled, 12s"));
            foreach (int made in new[] { 900, 2600, 4400, 6300, 8100 }) mac.Add(Say($"[metal] shaders: {made} of 9000")); Climbs("a Mac", [.. mac], .2); p.S.EndInstall(1);
        }
        finally { On(here.Platform); typeof(ClassicSurface).GetProperty("Project")!.SetValue(p.S, here); }
    }

    // The scripts say their steps one at a time, and the game's build numbers its own inside the installer's.
    static void Steps(Page p, string root)
    {
        Bars(p);
        string script = p.S.Project!.PathIn("tools", p.S.Project.Platform switch { DesktopPlatform.Windows => "install_opensmash.ps1", DesktopPlatform.MacOS => "mac/install_mac.py", _ => "linux/install_linux.py" });
        string build = p.S.Project.PathIn("tools", "build_game.py"); Directory.CreateDirectory(Path.GetDirectoryName(script)!); bool had = File.Exists(script), hadBuild = File.Exists(build);
        if (!had) File.WriteAllText(script, "step(\"[1/3] Check this PC\")\nstep('[2/3] Build the game')\nstep(\"[3/3] The fonts: your firmware's (dump)\")\n");
        if (!hadBuild) File.WriteAllText(build, "log(\"\\n[1/3] Check the tools\")\nlog(\"\\n[2/3] Your folders\")\nlog(f\"\\n[3/3] Build the game ({exe})\")\n");
        string Rows() => string.Join("|", ((System.Collections.IEnumerable)typeof(ClassicSurface).GetField("_steps", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p.S)!).Cast<object>().Select(step => step.GetType().GetField("Title")!.GetValue(step) + ":" + step.GetType().GetField("State")!.GetValue(step)));
        try
        {
            if (had || hadBuild) return;
            p.S.BeginInstall(); p.S.ReceiveInstallLine("[1/3] Check this PC");
            Check(Rows() == "Check this PC:run|Build the game:wait|The fonts: your firmware's:wait", "setup: the steps to come have their names");
            p.S.ReceiveInstallLine("[2/3] Build the game"); Check(p.S.Progress < .1, "setup: the short steps before the build are a small part of it all");
            p.S.ReceiveInstallLine("[1/3] Check the tools"); Check(Rows() == "Check the tools:run|Your folders:wait|Build the game:wait", "setup: the build's own steps take the page");
            p.S.ReceiveInstallLine("[3/3] Build the game (build/ssbu)"); p.S.ReceiveInstallLine("[####--------------------------]  15%  about 1 h 05 min left  (writing the C code: synthetic_module, 101 of 101 modules)");
            Check(p.S.Progress is > .02 and < .2, "setup: the share done is the build's own, not the C code's"); p.Step();
            p.S.ReceiveInstallLine("[###############---------------]  50%  about 25 min left  (compiling the game: 1,204 of 2,660 files)"); double half = p.S.Progress; Check(half > (OperatingSystem.IsMacOS() ? .12 : .2) && half < .62, "setup: half of the build is about half of it all (less on a Mac, where the shaders after it are the longer part) (" + half + ")"); p.Clear("build with its files");
            p.S.ReceiveInstallLine("[3/3] The fonts: your firmware's (dump)"); Check(Rows() == "Check this PC:done|Build the game:done|The fonts: your firmware's:run" && p.S.Progress > (OperatingSystem.IsLinux() ? .5 : .8), "setup: after the build the installer's own steps are back (on Linux the shaders are still to come) (" + p.S.Progress + ")");
            p.S.EndInstall(1); p.Step();
            // a first setup's time left has the shaders in it, which come after the build; once they were made they take seconds
            string prepared = p.S.Project.PathIn("dump", "shadercache", "prepared.json"); if (File.Exists(prepared)) return;
            double Later(params string[] lines)
            {
                p.S.BeginInstall(); foreach (string line in lines) p.S.ReceiveInstallLine(line);
                object now = ((System.Collections.IEnumerable)typeof(ClassicSurface).GetField("_steps", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p.S)!).Cast<object>().Last(step => (string)step.GetType().GetField("State")!.GetValue(step)! == "run");
                double more = (double)typeof(ClassicSurface).GetMethod("ShadersToCome", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(p.S, [now])!; p.S.EndInstall(1); return more;
            }
            double first = Later("[1/3] Check this PC", "[2/3] Build the game"), before = Later("[1/3] Check this PC");
            string made = p.S.Project.PathIn("dump"), under = Path.GetDirectoryName(prepared)!; bool dump = Directory.Exists(made), cache = Directory.Exists(under);
            Directory.CreateDirectory(under); File.WriteAllText(prepared, "{}");
            double again = Later("[1/3] Check this PC", "[2/3] Build the game"); File.Delete(prepared);
            if (!cache) Directory.Delete(under); if (!dump) Directory.Delete(made);   // (they count for the room a build needs)
            Check((p.S.Project.Platform == DesktopPlatform.MacOS ? first == 0 : first is > 200 and < 400) && before == 0 && again == 0, $"setup: the shaders are in a first setup's time left ({first}, {before}, {again})");
        }
        finally { if (!had) File.Delete(script); if (!hadBuild) File.Delete(build); }
    }

    // A stop the player asked for, a full drive, and too little room for a build.
    static void Trouble(Page p)
    {
        string First() => p.Get<System.Collections.IList>("_steps").Cast<object>().Select(s => (string)s.GetType().GetField("State")!.GetValue(s)!).First();
        p.S.BeginInstall(); p.S.ReceiveInstallLine("[1/2] Synthetic step"); p.Step(); p.Asked.Clear(); p.S.StoppingInstall(); p.Step(); p.Press("south");
        Check(p.Chosen == "act:stop" && !p.Asked.Contains("act:stop"), "setup: a build being stopped is not stopped twice"); p.Clear("build being stopped");
        p.S.EndInstall(130); p.Step(); Check(p.Chosen == "act:resume" && First() == "stop" && p.Get<string>("_errMsg") == "", "setup: the player's own stop is not an error"); p.Clear("build the player stopped");
        p.S.BeginInstall(); p.S.ReceiveInstallLine("[1/2] Synthetic step"); p.S.ReceiveInstallLine("OSError: [Errno 28] No space left on device"); p.S.ReceiveInstallLine("ERROR: synthetic (see above)"); p.S.EndInstall(1); p.Step();
        Check(First() == "fail" && p.Get<string>("_errShown").StartsWith("The drive is full") && p.S.InstallFailureInfo().Error.Contains("synthetic"), "setup: a full drive is said plainly, and the report keeps the error");
        // (the question about the shaders waits under the one about stopping, whichever came first)
        var answers = new List<string>(); p.S.InputRequested += answers.Add; p.S.BeginInstall();
        p.S.ReceiveInstallLine("SHADER_PRIORITY?"); p.S.Confirm("Stop the build?", "Words.", () => { }, "Stop", "Keep going"); p.S.Confirm("Stop the build?", "Words.", () => { }, "Stop", "Keep going"); p.Key(PhysicalKey.Escape); Check(p.S.HasPrompt && answers.Count == 0, "setup: Keep going brings the shader question back"); p.S.Activate("modal:yes"); Check(!p.S.HasPrompt && answers.SequenceEqual(["high"]), "setup: which is then answered");
        p.S.Confirm("Stop the build?", "Words.", () => { }, "Stop", "Keep going"); p.S.ReceiveInstallLine("SHADER_PRIORITY?"); p.S.Activate("modal:no"); Check(p.S.HasPrompt && answers.Count == 1, "setup: and it does not take the place of an open question"); p.S.Activate("modal:mid"); Check(answers.SequenceEqual(["high", "medium"]), "setup: nor is it lost");
        p.S.EndInstall(1); p.S.Navigate("setup"); p.Step();
        var here = p.S.Project!; typeof(ClassicSurface).GetProperty("Project")!.SetValue(p.S, new Project(here.Root, DesktopPlatform.Windows)); bool could = p.S.SaveDiskSupported; p.S.SaveDiskSupported = true;
        if (p.S.SaveDiskOn) p.S.Activate("opt:save_disk");   // (on by default since 0.6.4: the question is for who turned it off)
        p.S.SpaceForTest = _ => 500; Check(!p.S.AskForSpace(), "setup: with room there is no question");
        p.S.SpaceForTest = _ => 40; p.Asked.Clear();   // (less than the 45 GB with whole copies, more than the 8 to 18 GB without)
        Check(p.S.AskForSpace() && p.S.HasPrompt, "setup: a drive without room is asked about before the build"); p.S.Activate("modal:no"); Check(!p.S.SaveDiskOn, "setup: Go back changes nothing");
        p.S.AskForSpace(); p.S.Activate("modal:yes"); Check(p.S.SaveDiskOn && !p.S.AskForSpace(), "setup: Save space makes it fit");
        p.S.SpaceForTest = _ => 5; Check(p.S.AskForSpace(), "setup: far too little room is told"); p.S.Activate("modal:yes"); p.S.Activate("opt:save_disk"); Check(!p.S.SaveDiskOn, "setup: Save disk space is one of the options");
        p.S.SpaceForTest = _ => 500; p.S.SaveDiskSupported = could; typeof(ClassicSurface).GetProperty("Project")!.SetValue(p.S, here); p.Step();
    }

    static void Build(Page p, string root)
    {
        Steps(p, root);
        p.S.BeginInstall(); p.Step(); Check(p.Chosen == "act:stop", "setup: the build has Stop chosen"); p.Clear("build without steps");
        string[] titles = ["Check the tools", "Install the Python packages", "Your folders", "Copy the game's program", "The fonts: your firmware's", "Connect your game data", "Turn on your DLC", "Take out the fighters", "Build the game"];
        for (int n = 0; n < titles.Length; n++) p.S.ReceiveInstallLine($"[{n + 1}/9] {titles[n]}");
        for (int n = 0; n < 90; n++) p.S.ReceiveInstallLine($"synthetic line {n}");
        LongLines(p);
        p.Step(); p.Clear("build"); p.Reach("build", w => p.Key(Arrow(w)));
        p.Asked.Clear(); p.Key(PhysicalKey.Escape); Check(p.Asked.Contains("act:stop"), "setup: Esc asks about stopping");
        if (p.S.HasPrompt) { p.Key(PhysicalKey.Escape); Check(!p.S.HasPrompt && p.S.CurrentView == "installer:build", "setup: Esc answers no"); }
        p.Press("rightshoulder"); Check(p.Chosen == "log", "setup: a pad's R opens the log"); p.Clear("log");
        p.Press("dpup"); Check(p.Get<int>("_logScroll") == 3, "setup: Up scrolls the log"); p.Press("dpdown"); p.Press("dpdown"); Check(p.Chosen != "log", "setup: Down at the log's end goes to the buttons");
        p.Key(PhysicalKey.PageUp); p.S.ReceiveInstallLine("ERROR synthetic failure"); p.S.EndInstall(1); p.Step();
        Check(p.Chosen == "act:resume", "setup: a stopped build has Resume chosen"); p.Clear("stopped build"); p.Reach("stopped build", w => p.Key(Arrow(w)));
        p.Press("east"); Check(p.S.CurrentView == "installer:setup", "setup: back goes to the files");
        var project = p.S.Project!; Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic test fixture");
        p.S.BeginInstall(); p.S.EndInstall(0); p.Step(); Check(p.Chosen == "act:continue", "setup: a finished build has Continue chosen"); p.Clear("finished build");
        File.Delete(project.GameExecutable); Trouble(p); File.WriteAllText(project.GameExecutable, "synthetic test fixture");
        // (Windows) neither the download nor the build of the Vulkan part worked: said on the page and once at the end, nothing asked
        if (project.Platform == DesktopPlatform.Windows)
        {
            const string No = "  (no prebuilt ssbu_glslang.dll: HTTP Error 404: Not Found; building it here)", Failed = "  glslang could not be set up (no internet): Vulkan will have no shader translator, so Direct3D 11 draws. Run python tools\\glslang_lib.py to see why.";
            VulkanPart Part() => p.Get<VulkanPart>("_vulkan"); string dll = project.PathIn("build", "ssbu_glslang.dll"); Directory.CreateDirectory(Path.GetDirectoryName(dll)!); if (File.Exists(dll)) File.Delete(dll);
            p.S.BeginInstall(); p.S.ReceiveInstallLine("[1/2] Check this PC"); p.S.ReceiveInstallLine("[2/2] Build the game"); p.S.ReceiveInstallLine(No); Check(!Part().Missing, "setup: a download that failed says nothing yet, as it is built here then");
            p.S.ReceiveInstallLine(Failed); p.Step(); Check(Part().Missing && !p.S.HasPrompt, "setup: without the Vulkan part the page says so and asks nothing"); p.Clear("no Vulkan part");
            p.S.EndInstall(0); p.S.SayNoVulkan(); Check(p.S.HasPrompt, "setup: and once at the end"); p.S.Alert("another", "message"); p.S.Activate("modal:no"); Check(p.S.HasPrompt, "setup: before other messages, which come after it"); p.S.Activate("modal:no"); Check(!p.S.HasPrompt, "setup: then it is over");
            p.S.BeginInstall(); p.S.ReceiveInstallLine(Failed); File.WriteAllText(dll, "x"); p.S.ReceiveInstallLine("  ssbu_glslang.dll: the prebuilt one of glslang-1"); Check(!Part().Missing, "setup: the second try brought it"); p.S.EndInstall(0); p.S.SayNoVulkan(); Check(!p.S.HasPrompt, "setup: nothing is said then"); File.Delete(dll);
        }
        // the page rests during a build, and is heard like the other menus
        p.S.BeginInstall(); p.Step(); double Rest(double since, bool front = true) => (double)typeof(ClassicSurface).GetMethod("SetupPace", any)!.Invoke(p.S, [since, front])!;
        p.Key(PhysicalKey.ArrowRight); Check(Rest(.1) == 0, "setup: the build page is drawn in full while it is used"); p.S.FrozenTime += 4; Check(Rest(1.3) == 1 && Rest(60) == 1 && Rest(5, false) == 1, "setup: and once a second as soon as it is left alone");
        var heard = new List<MenuSound>(); MenuSounds.Heard = heard.Add; p.S.WipeWhenFrozen = true;
        try
        {
            p.S.FrozenTime += 1; p.Key(PhysicalKey.ArrowLeft); Check(heard.SequenceEqual([MenuSound.Move]), "setup: moving is heard once (" + string.Join(" ", heard) + ")");
            heard.Clear(); p.S.FrozenTime += 1; p.Key(PhysicalKey.PageDown); Check(heard.SequenceEqual([MenuSound.Page]), "setup: another tab is heard (" + string.Join(" ", heard) + ")");
            heard.Clear(); p.S.FrozenTime += 1; p.S.EndInstall(0); p.Step(); Check(heard.SequenceEqual([MenuSound.Land]), "setup: the end of the build is heard (" + string.Join(" ", heard) + ")");
        }
        finally { MenuSounds.Heard = _ => { }; p.S.WipeWhenFrozen = false; }
        p.S.Navigate("setup"); p.Step(); p.Clear("rebuild"); p.Reach("rebuild", w => p.Key(Arrow(w)));
        p.Press("east"); Check(!p.S.IsInstaller && p.S.CurrentView == "play", "setup: back leaves the rebuild page for Play");
    }

    static PhysicalKey Arrow(string way) => way switch { "up" => PhysicalKey.ArrowUp, "down" => PhysicalKey.ArrowDown, "left" => PhysicalKey.ArrowLeft, _ => PhysicalKey.ArrowRight };
}
