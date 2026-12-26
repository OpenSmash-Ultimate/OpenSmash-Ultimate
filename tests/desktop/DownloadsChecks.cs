using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// Mods > Downloads (Visuals/DownloadsArtwork.cs) and the queue behind it (MarketplaceBridge.cs): what Browse mods asks for goes in
// as the page would send it, and an os_mods.py of ours stands in for the tool. It downloads nothing: it says 42 % and waits for a file.
static class DownloadsChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    const string FakeTool = """
import json,sys,pathlib,time
root=pathlib.Path(__file__).resolve().parent.parent
index=root/'mods'/'mods.json'
state=json.loads(index.read_text())
cmd=sys.argv[1]
if cmd=='status':
 print(json.dumps({'mods':[{'name':n,'title':n,'enabled':True,'gamebanana':m['id'],'file_id':m['file']} for n,m in state['mods'].items()]}));sys.exit()
with (root/'calls.txt').open('a') as f:f.write(' '.join(sys.argv[1:])+'\n')
if cmd in ('install','update'):
 id=sys.argv[2];half=root/'mods'/'.new-mod';half.mkdir(exist_ok=True);(half/'part').write_text('x')
 print('LOG percent 42',flush=True)
 while not (root/('go-'+id)).exists():time.sleep(.02)
 for p in half.iterdir():p.unlink()
 half.rmdir()
 if (root/('go-'+id)).read_text()=='bad':
  print('RESULT '+json.dumps({'ok':False,'error':'The file is damaged. Try again.'}));sys.exit()
 name='mod-'+id;(root/'mods'/name).mkdir(exist_ok=True)
 state=json.loads(index.read_text());state['mods'][name]={'id':id,'file':sys.argv[3] if len(sys.argv)>3 else '1'};index.write_text(json.dumps(state))
 print('LOG percent 100');print('RESULT '+json.dumps({'ok':True,'names':[name]}));sys.exit()
if cmd=='build' and (root/'slow-build').exists():
 print('LOG compiling',flush=True)
 time.sleep(30)
print('RESULT '+json.dumps({'ok':True}))
""";

    /// <param name="pictures">a folder for pictures of the page and of the strip under the Mods menu, or null</param>
    public static void Run(string temporary, string? pictures)
    {
        string root = Path.Combine(temporary, "downloads");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config", "skyline/plugins" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), FakeTool); File.WriteAllText(Path.Combine(root, "mods", "mods.json"), "{\"mods\":{}}");
        var project = new Project(root, Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic fixture");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        try
        {
            window.Show(); window.Width = 1280; window.Height = 720;
            var s = window.Surface; s.FrozenTime = 5; var told = new List<string>(); s.MarketplaceTold = told.Add;
            object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
            void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
            object? Of(string property) => typeof(ClassicSurface).GetProperty(property, Any)!.GetValue(s);
            Task Do(string method, params object?[] with) => (Task)typeof(MainWindow).GetMethod(method, Any)!.Invoke(window, with)!;
            s.ActionRequested += id => { if (id.StartsWith("mods:stop")) _ = Do("Action", id); };
            void Frame() { s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
            var pads = new PadMenuChecks.FakePads(); pads.List.Add(new(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801")); s.PadSourceFactory = () => pads;
            typeof(ClassicSurface).GetMethod("DropMenuPads", Any)!.Invoke(s, []);
            void Step(double t = 1 / 60.0) { s.FrozenTime += t; Frame(); s.PollMenuPads(); Frame(); }
            void Press(string control) { Step(1); pads.Held.Add(control); Step(); pads.Held.Remove(control); Step(); }
            void Picture(string name) { if (pictures == null) return; Directory.CreateDirectory(pictures); s.FrozenTime += 1; Frame(); s.FrozenTime += 1; s.InvalidateVisual(); using var p = window.CaptureRenderedFrame(); p!.Save(Path.Combine(pictures, name + ".png")); }
            void Until(Func<bool> done, string what)
            {   // (timers go off only in the loop)
                for (var clock = Stopwatch.StartNew(); !done();) { if (clock.Elapsed.TotalSeconds > 20) throw new TimeoutException("downloads: " + what); using var over = new CancellationTokenSource(15); Dispatcher.UIThread.MainLoop(over.Token); }
            }
            string Hints() => string.Join(",", s.Hints().Select(h => h.What));
            string Queue() => string.Join(",", s.ModQueue.Select(j => j.Name)); string Label() => (string)Of("DownloadsLabel")!;
            string Focus() { string at = (string)Get("_dlFocus")!; return s.ModNow is { } now && at == "dl:job:" + now.Key ? now.Name : s.ModQueue.FirstOrDefault(j => at == "dl:job:" + j.Key)?.Name ?? s.ModsDone.Where(d => at == "dl:done:" + d.Job.Key).Select(d => "done:" + d.Job.Name).FirstOrDefault() ?? at; }
            void Ask(string id, string name, string type = "install", string old = "") { _ = Do("MarketplaceMessage", JsonSerializer.Serialize(new { type, modId = id, fileId = id + "0", name, oldFile = old }), false, false); Dispatcher.UIThread.RunJobs(); }
            void Go(string id, string how = "ok") => File.WriteAllText(Path.Combine(root, "go-" + id), how);
            string Calls() => File.Exists(Path.Combine(root, "calls.txt")) ? string.Join(",", File.ReadAllLines(Path.Combine(root, "calls.txt"))) : "";
            string State(string id) => told.LastOrDefault(t => t.Contains(".status(") && t.Contains($"\"modId\":\"{id}\"")) is { } t ? JsonDocument.Parse(t[(t.IndexOf(".status(") + 8)..^2]).RootElement.GetProperty("state").GetString()! : "";
            string[] Hits() => [.. ((List<(string Id, System.Drawing.RectangleF R)>)Get("_hits")!).Select(h => h.Id).Distinct()];

            // nothing yet: the strip says so, opens the page, and B leads back to it
            s.Navigate("mods_home"); Step(1); Picture("mods-menu-pale"); Press("dpdown"); Press("dpdown"); string[] choices = (string[])Of("MenuChoices")!; string Chosen() => choices[(int)Get("_sel")!];
            Check(choices[^1] == "act:downloads" && Label() == "Downloads" && Chosen() == "act:downloads" && (string)Get("_help")! == "See what is downloading and what is waiting.", $"downloads: the strip is reached under the Mods menu ({Chosen()}, {Label()})");
            Press("dpright"); Check(Chosen() == "act:downloads" && Label() == "Downloads", "downloads: Right does nothing on it"); Picture("mods-menu-idle");
            Press("south"); Step(1); Check(s.CurrentView == "mods_downloads" && Hints() == "Back" && !Hits().Any(h => h.StartsWith("dl:")), "downloads: it opens the page, which is empty (" + Hints() + ")"); Picture("downloads-empty");
            Press("north"); Press("dpdown"); Check(!s.HasPrompt && Focus() == "", "downloads: nothing to press there"); Press("east"); Step(1); Check(s.CurrentView == "mods_home" && Chosen() == "act:downloads", "downloads: B is back on the strip (" + Chosen() + ")");

            // one runs, the others wait in their order; the same one twice is one
            Ask("1", "Dry Bowser"); Until(() => (float)Get("_loadProgress")! > 0, "the first one's progress"); Check(s.ModNow?.Name == "Dry Bowser" && s.OperationRunning && Label() == "Downloading Dry Bowser  \u00B7  42%", "downloads: the strip says what is downloading and how far (" + Label() + ")");
            Ask("2", "Shadow Knight Marth"); Ask("3", "Night Stage"); Ask("4", "A mod with a long name that a narrow window has no room for at all, whatever it does"); Ask("3", "Night Stage"); Ask("1", "Dry Bowser");
            Check(Queue().StartsWith("Shadow Knight Marth,Night Stage,A mod") && s.ModQueue.Count == 3 && State("2") == "waiting" && State("3") == "waiting" && !told.Any(t => t.Contains("\"error\"")) && Calls() == "install 1 10", "downloads: a second install waits its turn (" + Queue() + ")");
            Check(Label() == "Downloading Dry Bowser  \u00B7  42%  \u00B7  3 waiting", "downloads: and the strip counts them (" + Label() + ")"); Picture("mods-menu-job"); Set("_sel", 0); Step(1); Picture("mods-menu-job-pale"); Set("_sel", 5); Step(1);
            Ask("9", "Dry Bowser", "remove"); Check(State("9") == "error" && s.ModQueue.Count == 3, "downloads: a removal is not put in the queue"); told.Clear();

            Press("south"); Step(1); Check(Focus() == "Dry Bowser" && Hints() == "Back,Stop", "downloads: the page starts on the one that runs (" + Focus() + ": " + Hints() + ")");
            Press("dpdown"); Press("dpdown"); Check(Focus() == "Night Stage" && Hints() == "Back,Remove", "downloads: down goes along the ones that wait (" + Focus() + ": " + Hints() + ")");
            Press("south"); Check(Queue().Contains("Night Stage") && !s.HasPrompt, "downloads: confirm changes nothing"); Picture("downloads-queue");
            Press("north"); Check(!s.HasPrompt && Queue().StartsWith("Shadow Knight Marth,A mod") && State("3") == "gone" && Focus().StartsWith("A mod"), "downloads: Y takes one out at once, and Browse mods hears of it (" + Queue() + ")");
            Ask("3", "Night Stage"); Ask("5", "Broken Mod");

            // done: the next begins by itself
            Go("1"); Until(() => s.ModNow?.Name == "Shadow Knight Marth", "the second one's start"); Check(s.ModsDone[0] is { Job.Name: "Dry Bowser", Outcome: "Installed", Ok: true } && Directory.Exists(Path.Combine(root, "mods", "mod-1")) && State("1") == "done" && s.ModQueue.Count == 3, "downloads: when one is done the next begins by itself");
            Until(() => (float)Get("_loadProgress")! > 0, "the second one's progress");

            // stopped: asked first, and what it left is gone, the launcher stays, and the queue goes on
            Set("_dlFocus", ""); Set("_dlAt", 0); Step(1); Check(Focus() == "Shadow Knight Marth" && Directory.Exists(Path.Combine(root, "mods", ".new-mod")), "(the second one runs)"); Press("north"); Check(s.HasPrompt && Hints().Contains("Keep going"), "downloads: Y on the one that runs asks first (" + Hints() + ")"); Picture("downloads-stop");
            Press("east"); Check(!s.HasPrompt && s.ModNow?.Name == "Shadow Knight Marth", "downloads: Keep going keeps it");
            Press("north"); s.Activate("modal:yes"); Check((bool)Of("OperationRunning")! && s.ModStopping, "downloads: it is being stopped");
            Until(() => s.ModNow?.Name.StartsWith("A mod") == true, "the one after the stopped one"); Check(s.ModsDone[0] is { Job.Name: "Shadow Knight Marth", Outcome: "Stopped", Ok: false } && State("2") == "gone" && !Directory.Exists(Path.Combine(root, "mods", "mod-2")) && window.IsVisible, "downloads: a stopped one is told of, nothing of it is there, and the queue goes on");
            Until(() => (float)Get("_loadProgress")! > 0, "the third one's progress");

            // an answer that comes too late, a game in between, and one that fails
            Press("north"); Check(s.HasPrompt, "(asked again)"); s.GameRunning = true; Go("4"); Until(() => s.ModNow == null, "the third one's end"); Step(); Check(!s.HasPrompt, "downloads: the question goes when its install is done");
            for (int i = 0; i < 20; i++) { using var over = new CancellationTokenSource(15); Dispatcher.UIThread.MainLoop(over.Token); }
            Check(s.ModNow == null && s.ModQueue.Count == 2 && Label() == "Downloads  \u00B7  2 waiting", "downloads: while a game runs the queue waits (" + Label() + ")"); s.GameRunning = false; Go("3"); Go("5", "bad");
            Until(() => s.ModNow == null && s.ModQueue.Count == 0, "the end of the queue"); Check(s.ModsDone[0] is { Job.Name: "Broken Mod", Ok: false, Outcome: "The file is damaged. Try again." } && s.ModsDone[1] is { Job.Name: "Night Stage", Ok: true } && State("5") == "error", "downloads: then it goes on, and one that failed says why (" + s.ModsDone[0].Outcome + ")");
            Check(Calls() == "install 1 10,install 2 20,install 4 40,install 3 30,install 5 50", "downloads: in their order (" + Calls() + ")"); Check(!s.OperationRunning && !StoppedModJob.Left(root), "downloads: nothing is left running, nor a note");
            Step(1); Check(Hits().Count(h => h.StartsWith("dl:done:")) == 5 && !Hints().Contains("Remove") && !Hints().Contains("Stop"), "downloads: five are done, with nothing to do to them");

            // an update whose mod was removed while it waited
            File.Delete(Path.Combine(root, "go-5")); Ask("5", "Broken Mod"); s.ModQueue.Add(new("1", "11", "Dry Bowser", JsonSerializer.Serialize(new { type = "update", modId = "1", fileId = "11", name = "Dry Bowser", oldFile = "99" }))); Go("5"); Until(() => s.ModNow == null && s.ModQueue.Count == 0, "the update of a mod that is gone");
            Check(s.ModsDone[0] is { Ok: false, Outcome: "This mod is no longer installed." } && !Calls().Contains("update"), "downloads: an update of a mod that is gone says so");

            // all three parts at once, and in every size and language
            File.Delete(Path.Combine(root, "go-2")); Ask("2", "Shadow Knight Marth"); Until(() => (float)Get("_loadProgress")! > 0, "a job for the pictures"); Ask("6", "Classic Menu"); Ask("7", "Retro Announcer"); s.Navigate("mods_home"); Step(1); Picture("mods-menu-two"); s.Activate("act:downloads"); Step(1); Picture("downloads-all");
            foreach (var (w, h) in new[] { (1280, 720), (960, 540), (700, 900) })
            {
                (window.Width, window.Height) = (w, h); Step(1); s.Navigate("mods_home"); Set("_sel", 5); Step(1); Picture($"mods-menu-{w}x{h}"); s.Activate("act:downloads"); Step(1); Picture($"downloads-{w}x{h}");
                var seen = new HashSet<string>(); for (int i = 0; i < 12; i++) { Step(1); seen.Add((string)Get("_dlFocus")!); if (!Hits().Contains((string)Get("_dlFocus")!)) throw new Exception($"FAIL downloads: {Focus()} is picked and not on the page at {w}x{h}"); Press("dpdown"); }
                Check(seen.Count == 3 + s.ModsDone.Count, $"downloads: every row is reached and in sight at {w}x{h} ({seen.Count})");
            }
            string language = OpenSmash.Launcher.UiLocale.Preference;
            try { foreach (string to in new[] { "de", "es", "fr", "ja", "ko", "zh-CN" }) { OpenSmash.Launcher.UiLocale.Select(to); (window.Width, window.Height) = (960, 540); Step(1); s.Navigate("mods_home"); Step(1); Picture("mods-menu-" + to); s.Activate("act:downloads"); Step(1); Picture("downloads-" + to); Press("dpdown"); Step(1); Picture("downloads-waiting-" + to); } }
            finally { OpenSmash.Launcher.UiLocale.Select(language); }

            // the menu's pictures are not made anew at every percent
            (window.Width, window.Height) = (1280, 720); s.Navigate("mods_home"); Step(1); Step(1); int Made() => ((System.Collections.ICollection)Get("_scenes")!).Count; int had = Made();
            for (int i = 43; i < 60; i++) { s.SetOperationProgress("Downloading Shadow Knight Marth", i / 100f); Step(); } Check(Made() <= had + 1, $"downloads: a percent makes no new pictures of the menu ({had}, then {Made()})");

            // the mouse has a cross on the row it is on
            s.Navigate("mods_downloads"); Step(1); var row = ((List<(string Id, System.Drawing.RectangleF R)>)Get("_hits")!).Last(h => h.Id == "dl:job:" + s.ModQueue[0].Key).R; double scale = (double)Get("_pixelScale")!;
            window.MouseMove(new((row.X + 200) / scale, (row.Y + row.Height / 2) / scale)); Step(1); Step(); var cross = ((List<(string Id, System.Drawing.RectangleF R)>)Get("_hits")!).Last(h => h.Id.StartsWith("dl:out:")).R; Picture("downloads-mouse");
            var spot = new Avalonia.Point((cross.X + cross.Width / 2) / scale, (cross.Y + cross.Height / 2) / scale); window.MouseMove(spot); Step(); window.MouseDown(spot, MouseButton.Left); window.MouseUp(spot, MouseButton.Left); Step(1); Check(Queue() == "Retro Announcer", "downloads: the mouse takes one out by its cross (" + Queue() + ")");

            // closing anyway drops the queue
            bool closed = false; window.Closed += (_, _) => closed = true; window.Close(); Check(!closed && s.HasPrompt, "downloads: closing asks while one installs"); s.Activate("modal:yes"); Until(() => closed, "Close anyway");
            Check(s.ModQueue.Count == 0 && !Directory.Exists(Path.Combine(root, "mods", ".new-mod")) && !StoppedModJob.Left(root) && !Calls().Contains("install 7"), "downloads: Close anyway drops the queue and leaves nothing half done");
        }
        finally { window.Close(); }
        ClosingDuringABuild(root);
    }

    /// <summary>The game being built again for its plugins, or after an update, takes minutes: the launcher can be closed, asked first, and what it ran ends.</summary>
    static void ClosingDuringABuild(string root)
    {
        File.WriteAllText(Path.Combine(root, "slow-build"), "");
        var window = new MainWindow([], root, enableBackgroundActions: false); bool closed = false; window.Closed += (_, _) => closed = true;
        try
        {
            window.Show(); var s = window.Surface;
            void Until(Func<bool> done, string what) { var clock = Stopwatch.StartNew(); while (!done()) { if (clock.Elapsed.TotalSeconds > 20) throw new Exception("FAIL not in time: " + what); Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); } }
            var build = (Task)typeof(MainWindow).GetMethod("ModCommand", Any)!.Invoke(window, ["build", null, true, null])!;
            Until(() => File.ReadAllLines(Path.Combine(root, "calls.txt")).Contains("build"), "the build");
            window.Close(); Check(!closed && s.HasPrompt, "a build of the game: closing asks first");
            s.Activate("modal:no"); Check(!closed && !s.HasPrompt && !build.IsCompleted, "a build of the game: Keep going lets it go on");
            var clock = Stopwatch.StartNew(); window.Close(); s.Activate("modal:yes"); Until(() => closed, "closing during a build");
            Until(() => build.IsCompleted, "the build's end"); Check(build.IsCanceled && clock.Elapsed.TotalSeconds < 15, "a build of the game: Stop ends it and closes the launcher");
        }
        finally { File.Delete(Path.Combine(root, "slow-build")); if (!closed) window.Close(); }
    }
}
