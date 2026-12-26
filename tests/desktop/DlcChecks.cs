using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// Settings > DLC (MainWindow.Dlc.cs, Visuals/DlcArtwork.cs): what the page says about the list the game reads
// (dump/modules/aoc.cfg), adding to it, and its place at every window size. Made-up files and a stand-in for tools/nca.py:
// no DLC, no keys. (The list's own reading: tests/launcher_settings/DlcTests.cs.)
static class DlcChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    public static void Run(string temporary, string? shots)
    {
        string root = Path.Combine(temporary, "dlc ' & project"), modules = Path.Combine(root, "dump", "modules"), keys = Path.Combine(temporary, "dlc keys");
        foreach (string dir in new[] { "runtime", "tools", "config" }) Directory.CreateDirectory(Path.Combine(root, dir));
        File.WriteAllText(Path.Combine(root, "config", "version.ini"), "version = 1");
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string exe = new Project(root, Project.CurrentPlatform).GameExecutable;
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!); File.WriteAllText(exe, "synthetic fixture");
        Directory.CreateDirectory(keys); File.WriteAllText(Path.Combine(keys, "prod.keys"), "synthetic = 00\n");

        var window = new MainWindow([], root, enableBackgroundActions: false);
        window.Show(); window.Width = 1440; window.Height = 810;
        var s = window.Surface; s.FrozenTime = 5; s.Navigate("settings"); s.FrozenTime = 15;
        FieldInfo Private(string name) => typeof(ClassicSurface).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var hits = (List<(string Id, System.Drawing.RectangleF R)>)Private("_hits").GetValue(s)!;
        string[] tabs = ((Array)Private("_settingsTabs").GetValue(s)!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
        void Render(string? name = null)
        {
            s.InvalidateVisual();
            using var frame = window.CaptureRenderedFrame();
            if (name == null || shots == null) return;
            Directory.CreateDirectory(shots); frame?.Save(Path.Combine(shots, name + ".png"));
        }
        void Finish(Task task)   // (its steps come back on this thread)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!task.IsCompleted && clock.Elapsed.TotalSeconds < 40) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
            Check(task.IsCompletedSuccessfully, "DLC: the read ended");
        }
        bool Has(string id) => hits.Any(h => h.Id == id);

        Check(tabs[^3..].SequenceEqual(new[] { "Update", "DLC", "Storage" }), "DLC: under Manage install, between Update and Storage as on Windows");
        s.Activate("tab:" + Array.IndexOf(tabs, "DLC")); Render(); s.FrozenTime += 2; Render("launcher-settings-dlc-none");
        Check(s.DlcCount == 0 && Has("dlc:files") && Has("dlc:folder"), "DLC: none on, both buttons there");
        var asked = new List<string>(); void Seen(string id) => asked.Add(id);
        s.ActionRequested += Seen;
        s.Activate("dlc:folder"); s.Focus();
        for (int i = 0; i < 2; i++) window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);   // (from the column into the page, then its main button)
        s.ActionRequested -= Seen;
        Check(asked.SequenceEqual(new[] { "dlc:folder", "dlc:files" }), "DLC: the buttons ask for a folder or files, Enter for files: " + string.Join(",", asked));

        // (the list written by something else - a build, by hand - is read again without a button)
        Directory.CreateDirectory(modules);
        string list = DlcList.File(root);
        File.WriteAllText(list, "# made up\n1 01006A800016F001 v0\n"); Render();
        Check(s.DlcCount == 1, "DLC: a list that appears is read");

        // adding: tools/nca.py's arguments, what it answers, and the build's "no DLC" mark removed
        File.WriteAllText(Path.Combine(root, "tools", "nca.py"), """
            import os, sys, time
            a = sys.argv[1:]
            out = a[a.index("--out") + 1]
            if a[1].endswith("broken.nsp"):
                raise SystemExit("made-up failure")
            if a[1].endswith("other.nsp"):
                print("no add-on content (DLC) of 01006A800016E000 in x: %s not changed" % out)
                raise SystemExit
            for _ in range(600):   # (until the check has looked at the page meanwhile)
                if os.path.exists(out + ".go"): break
                time.sleep(0.05)
            open(out + ".args", "w", encoding="utf-8").write("\n".join(a))
            with open(out, "w") as f:
                f.writelines("%d 01006A800016F%03X v0\n" % (i, i) for i in (1, 2, 3, 4, 7, 9, 10))
            print("found 7 add-on contents; wrote %s: 7 add-on contents (6 new)" % out)
            """);
        File.WriteAllText(Path.Combine(modules, "aoc.none"), "");
        string pack = Path.Combine(temporary, "made up.nsp"), folder = Path.Combine(temporary, "made up folder");
        var adding = window.DlcRead(root, [pack, folder], keys);
        s.FrozenTime += 2; Render("launcher-settings-dlc-reading");
        int pressed = 0; void Pressed(string id) => pressed++;   // (both stay there, greyed: CantUse.cs)
        s.ActionRequested += Pressed; s.Activate("dlc:files"); s.Activate("dlc:folder"); s.ActionRequested -= Pressed;
        Check(s.DlcBusy && pressed == 0 , "DLC: the buttons are off while it reads");
        File.WriteAllText(list + ".go", "");
        Finish(adding); s.FrozenTime += 2; Render("launcher-settings-dlc");
        Check(File.ReadAllLines(list + ".args").SequenceEqual(new[] { "aoc-cfg", pack, folder, "--keys", keys, "--out", list, "--app", DlcList.App, "--merge" }), "DLC: every picked path handed to tools/nca.py aoc-cfg --merge");
        Check(!s.DlcBusy && s.DlcCount == 7 && s.DlcAnswer.Contains('7') && s.DlcAnswer.Contains('6') && Has("dlc:files"), "DLC: added, counted and said: " + s.DlcAnswer);
        Check(!File.Exists(Path.Combine(modules, "aoc.none")), "DLC: the build's \"no DLC\" mark is gone");
        Finish(window.DlcRead(root, [Path.Combine(temporary, "other.nsp")], keys));
        Check(s.DlcCount == 7 && s.DlcAnswer == "No Super Smash Bros. Ultimate DLC found. Nothing was changed.", "DLC: another game's files change nothing");
        Finish(window.DlcRead(root, [Path.Combine(temporary, "broken.nsp")], keys)); s.FrozenTime += 2; Render("launcher-settings-dlc-error");
        Check(!s.DlcBusy && s.DlcCount == 7 && s.DlcAnswer == "made-up failure", "DLC: a failure says what the tool said");

        Finish(window.DlcRead(root, [pack], keys));
        foreach (var (w, h) in new[] { (1440, 810), (1280, 720), (960, 540), (960, 1040), (800, 1000) })
        {
            window.Width = w; window.Height = h; Render(); s.FrozenTime += 2; Render(); Render($"settings-{w}x{h}-dlc");
            var side = ((float X, float W, float OptX, float OptW))typeof(ClassicSurface).GetMethod("SideLayout", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, [w])!;
            var files = hits.Single(x => x.Id == "dlc:files").R; var pick = hits.Single(x => x.Id == "dlc:folder").R;   // (the main one is in the window's corner)
            Check(!files.IntersectsWith(pick) && pick.Left >= side.OptX && pick.Right <= side.OptX + side.OptW && pick.Bottom < h * 672 / 720f && files.Right <= w && files.Bottom <= h, $"{w} × {h}, DLC: the buttons are on the page, apart");
        }
        window.Close();
    }
}
