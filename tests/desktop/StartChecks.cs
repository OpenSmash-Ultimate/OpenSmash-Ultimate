using System.Diagnostics;
using System.Text.Json;
using OpenSmash.Core.Arena;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// From Play to the game and back (MainWindow.Play.cs, Visuals/GameStart.cs, Core/GameFiles.cs, GameExitReport.cs), with a script in the
// game's place, on Windows a small program (WindowsStandIn.cs). The starts themselves on Linux and Windows; the rest everywhere.
static class StartChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    internal const string Mods = """
import json,sys,pathlib,time
root=pathlib.Path(__file__).resolve().parent.parent
cmd=sys.argv[1]
with (root/'calls.txt').open('a') as f:f.write(' '.join(sys.argv[1:])+'\n')
if cmd=='status':
 end=time.time()+(float((root/'slow').read_text()) if (root/'slow').exists() else 0)
 while time.time()<end and (root/'slow').exists():time.sleep(.05)
 print((root/'status.json').read_text())
elif cmd=='apply' and (root/'fail-apply').exists():print('LOG working');print('RESULT '+json.dumps({'ok':False,'error':'The mod Example is damaged.'}));sys.exit(1)
else:
 if cmd=='switch':
  st=json.loads((root/'status.json').read_text())
  for m in st['mods']:
   if m['name'] in sys.argv[2:-1]:m['enabled']=sys.argv[-1]=='on'
  (root/'status.json').write_text(json.dumps(st))
 if cmd in ('apply','vanilla') and (root/'slow-apply').exists():time.sleep(float((root/'slow-apply').read_text()))
 print('RESULT '+json.dumps({'ok':True}))
""";
    internal const string Game = """
cd "$(dirname "$0")/../.."
case "$(cat game)" in
 plays) sleep .3; echo "[gfx] window ready (stand-in)"; sleep 2; exit 0;;
 held) echo "[gfx] window ready (stand-in)"; while [ -f held ]; do sleep .1; done; exit 0;;
 crashes) sleep .1; echo "[gfx] window ready (stand-in)"; sleep .6; mkdir -p reports; echo "*** host exception c0000005 at 1 - in plugin example (example+0x10)" > reports/crash_1.txt; exit 139;;
 stops) echo "*** stopped during start: cannot open the game's RomFS at /gone/data.arc"; exit 3;;
 refuses) echo "Some libraries the game needs are not installed:"; echo "libexample.so"; exit 1;;
 hangs) sleep 61.5 & echo $! > child; wait;;
esac
""";

    // SSBU Arena's side of a Ranked start: its lines (docs/ARENA.md 3.2), and the ticket it was given
    const string Arena = """
#!/bin/sh
cd "$(dirname "$0")"
say() { echo "{\"v\":2,\"ev\":\"$1\",$2}"; }
say start '"op":"play","pid":1'
say progress '"phase":"check","title":"Checking the game files","percent":null'
[ -f hang ] && { sleep 61.5 & echo $! > child; wait; }
[ -f fail ] && { say error '"ok":false,"code":54,"error":"game_code","msg":"x","action":"repair-code"'; exit 54; }
if [ -f shaders ]; then
 say progress '"phase":"shaders","title":"Compiling the shaders","percent":10,"eta_s":729'; while [ -f shaders ]; do sleep .1; done
 say progress '"phase":"shaders","title":"Compiling the shaders","percent":98.5,"eta_s":3'; sleep .6
fi
say progress '"phase":"launch","title":"Starting SSBU Arena","percent":null'; sleep 1.2; while [ -f hold ]; do sleep .1; done
say play '"state":"game_started","online":false,"pid":1'; sleep 2
say play '"state":"game_exited","exit_code":0'; sleep .4
say done '"ok":true,"code":0,"result":"played","exit_code":0,"secs":1'
""";

    public static void Run(string temporary, string? pictures)
    {
        string root = Path.Combine(temporary, "start-checks");
        if (pictures != null) Directory.CreateDirectory(pictures);
        foreach (string d in new[] { "tools/linux", "runtime", "build", "mods/example", "config", "dump/modules", "dump/skyline" }) Directory.CreateDirectory(Path.Combine(root, d));
        string In(string file) => Path.Combine(root, file);
        void Put(string file, string text) => File.WriteAllText(In(file), text);
        Put("tools/os_mods.py", Mods); Put("tools/linux/play.sh", Game); Put("mods/mods.json", "{\"mods\":{\"example\":{}}}");
        Put("status.json", "{\"mods\":[{\"name\":\"example\",\"title\":\"Example\",\"enabled\":true}],\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}");
        Put("dump/skyline/plugins.json", "{\"a\":{\"module\":\"example\",\"mod\":\"example\"}}");
        Put("data.arc", ""); Put("dump/modules/romfs.cfg", In("data.arc") + "\n0\n");
        var p = new Project(root, Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(p.GameExecutable)!); if (OperatingSystem.IsWindows()) WindowsStandIn.Make(p.GameExecutable); else File.WriteAllText(p.GameExecutable, "stand-in");

        // what the game needs
        Check(GameFiles.Look(p) == null, "start: a whole game has nothing missing");
        Put("dump/modules/romfs.cfg", "layered\n" + In("old/dump/modules/map") + "\n" + In("elsewhere/data.arc") + "\n");
        Check(GameFiles.Look(p) is { Away: true } away && away.Path == In("elsewhere/data.arc"), "start: the game's own file on a drive that is gone is named; what lies in dump/modules is left to the game");
        File.Delete(In("dump/modules/romfs.cfg")); Check(GameFiles.Look(p) is { Away: false }, "start: missing game data is found before the start");
        Put("dump/modules/romfs.cfg", In("data.arc") + "\n0\n");

        // what is said about its end
        string log = In("some.log"); File.WriteAllText(log, "one\n*** stopped during boot: cannot read x\n  more\n");
        GameEnd? End(int code, bool opened, bool windows) => GameExitReport.Describe(code, log, opened, windows);
        Check(End(0, true, true) == null && End(1, true, true) == null && End(-1, false, true) == null && End(143, false, false) == null && End(130, true, false) == null, "end: closed, or ended in Task Manager: nothing is said");
        Check(End(1, false, true)!.Title == "The game didn't start" && End(3, true, true)! is { Title: "The game stopped", Body: "Cannot read x.", Small: "Exit code 3" }, "end: the game's own reason is what is said");
        Check(End(unchecked((int)0xC0E90002), false, true)!.Body == SmartAppControl.Advice, "end: Smart App Control is named, with what to do");
        bool windows = OperatingSystem.IsWindows();
        if (!OperatingSystem.IsLinux() && !windows) { Console.WriteLine("note: the starts themselves are checked on Linux and Windows"); return; }

        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1440, Height = 810 };
        window.Show(); var s = window.Surface; s.HdrSupported = s.ArenaSupported = true;
        T Get<T>(string field) => (T)typeof(ClassicSurface).GetField(field, Any)!.GetValue(s)!;
        Task Act(string id) => (Task)typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [id])!;
        s.ActionRequested += id => _ = Act(id);   // (as the window does with its background actions on)
        object? Modal() => typeof(ClassicSurface).GetField("_modalShown", Any)!.GetValue(s);
        string Said(string part) => Modal() is { } m ? (string)m.GetType().GetField(part)!.GetValue(m)! : "";
        // (one that ended and waits to be collected is still listed)
        bool Alive(int pid) { if (windows) { try { using var one = Process.GetProcessById(pid); return !one.HasExited; } catch (ArgumentException) { return false; } } try { return !File.ReadAllText($"/proc/{pid}/status").Contains("State:\tZ"); } catch (IOException) { return false; } }
        // (as tools/data_location.py leaves one)
        void Link(string at, string to) { if (!windows) { Directory.CreateSymbolicLink(at, to); return; } using var made = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", at, to]) { CreateNoWindow = true, RedirectStandardOutput = true })!; made.WaitForExit(); }
        int pictured = 0; bool closing = false;
        void Frame(string? name = null)
        {
            Dispatcher.UIThread.RunJobs(); if (closing || !window.IsVisible) return; s.InvalidateVisual(); using var frame = window.CaptureRenderedFrame();
            if (name != null && pictures != null) frame!.Save(Path.Combine(pictures, $"start-{++pictured}-{name}.png"));
        }
        void Until(Func<bool> done, string what, double seconds = 40)
        {
            var clock = Stopwatch.StartNew();
            double painted = -1;
            // (a picture four times a second: without a graphics card one takes long, and the start itself has to get its turn)
            while (!done()) { if (clock.Elapsed.TotalSeconds > painted + .25) { Frame(); painted = clock.Elapsed.TotalSeconds; } else Dispatcher.UIThread.RunJobs(); if (clock.Elapsed.TotalSeconds > seconds) throw new TimeoutException($"start: {what} (starting {s.StartingGame}, stopping {s.StartStopping}, running {s.GameRunning}, working {s.OperationRunning}, says \"{Said("Title")}\")"); Thread.Sleep(8); }
        }
        void For(double seconds) { var clock = Stopwatch.StartNew(); Until(() => clock.Elapsed.TotalSeconds > seconds, "", seconds + 9); }
        void Press(Key key) { s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); }
        Task Play(string game) { Until(() => !s.OperationRunning, "nothing else runs"); Put("game", game); File.Delete(In("calls.txt")); s.SetLaunchMode("mods"); return Act("play"); }
        string Calls() => File.Exists(In("calls.txt")) ? File.ReadAllText(In("calls.txt")) : "";
        void Over(Task play, string what) { Until(() => play.IsCompleted, what); play.GetAwaiter().GetResult(); Frame(); }
        try
        {
            s.Navigate("play"); s.OpenPlayMenu("mods"); For(.5);

            Put("slow", "60"); var play = Play("plays");
            Check(s.StartingGame && !s.GameRunning, "start: the starting screen is there with the press, not after the checks");
            Until(() => Get<List<(string Id, System.Drawing.RectangleF R)>>("_hits").Any(h => h.Id == "play:stop"), "Cancel"); Check(Get<List<(string Id, System.Drawing.RectangleF R)>>("_hits").Any(h => h.Id == "play:stop"), "start: it can be stopped"); Frame("checking");
            File.Delete(In("slow"));
            Until(() => !window.IsVisible, "hidden while the game runs"); Check(s.GameRunning && !s.StartingGame, "start: the launcher hides once the game's window is there");
            bool Looks() => Get<DispatcherTimer>("_menuTimer").IsEnabled;
            Check(!Looks() && Get<object?>("_menuPads") == null, "start: no controller is read behind the game");
            Until(() => window.IsVisible, "back after the game"); Over(play, "over");
            Check(!s.HasPrompt && s.CurrentView == "play" && Get<string>("_playOpen") == "mods", "end: back on the menu it was started from, and nothing said"); Check(Looks(), "end: controllers are looked for again");
            Check(File.Exists(In("build/work/start_seconds.txt")), "start: how long it took is kept for the next one's ring");
            For(.6); Frame("back");
            void Own(string method) => typeof(MainWindow).GetMethod(method, Any)!.Invoke(window, null);
            window.WindowState = WindowState.Maximized; Own("HideWindow"); window.WindowState = WindowState.Normal; Own("ShowAfterGame");
            Check(window.IsVisible && window.WindowState == WindowState.Maximized, "end: a maximized launcher comes back maximized");
            For(.2); window.WindowState = WindowState.Minimized; Own("HideWindow"); Own("ShowAfterGame");
            Check(window.IsVisible && window.WindowState == WindowState.Maximized, "end: a maximized launcher that was minimized meanwhile comes back maximized: " + window.WindowState);
            window.WindowState = WindowState.Normal; window.Width = 1440; window.Height = 810; For(.2);

            window.Width = 1200; window.Height = 675; For(.2); var place = window.Position; Own("HideWindow"); Own("ShowAfterGame"); For(.2);
            Check(window.Width == 1200 && window.Position == place, "end: the launcher keeps its size and place, and does not start over"); window.Width = 1440; window.Height = 810; For(.2);

            if (pictures == null) { window.Width = 960; window.Height = 540; }   // (drawn faster)

            // a question in the middle of it: seen, answered, and the start goes on
            string fine = File.ReadAllText(In("status.json")); Put("status.json", fine.Replace("\"needs_refresh\":\"\"", "\"needs_refresh\":\"plugin DLL stale\""));
            play = Play("plays"); Until(() => s.HasPrompt, "asks"); For(.6); Frame("question"); s.Activate("plugin_prompt:play");
            Check(!s.HasPrompt && s.StartingGame, "start: a question of the start is answered on top of it"); Over(play, "played after the question");
            Put("status.json", fine);

            if (windows)
            {   // a game that shows its window before its log says so, and one that starts itself again from its own settings
                play = Play("window"); Until(() => !window.IsVisible, "hidden behind the game's window"); Over(play, "its window closed"); Check(window.IsVisible && !s.HasPrompt, "start: the game's own window is seen, without a word in its log");
                File.Delete(In("window")); play = Play("restarts"); int again = 0; Until(() => { try { return int.TryParse(File.ReadAllText(In("window")), out again); } catch (IOException) { return false; } }, "started again");   // (it may still be writing it)
                Check(!window.IsVisible && s.GameRunning, "start: a game that starts itself again keeps the launcher away"); Over(play, "the second one ended"); Check(!Alive(again) && window.IsVisible && !s.HasPrompt, "end: the launcher is back when the second one ends");
            }

            // the game's news asks for a page of the launcher: that page is seen, not the starting screen, and the game keeps the controllers
            Put("held", ""); play = Play("held"); Until(() => !window.IsVisible, "hidden for the news"); Directory.CreateDirectory(NewsExport.Folder(p.PathIn("build"))); File.WriteAllText(Path.Combine(NewsExport.Folder(p.PathIn("build")), NewsExport.PageRequestFile), "ranked\n");
            window.NewsPageRequest(); For(.7); Frame("news-page");
            Check(window.IsVisible && s.GameRunning && !Get<bool>("_startOn") && Get<string>("_playOpen") == "arena" && Get<object?>("_menuPads") == null, $"news: a page the game asks for is seen while it runs (visible {window.IsVisible}, running {s.GameRunning}, starting screen {Get<bool>("_startOn")}, menu \"{Get<string>("_playOpen")}\")"); File.Delete(In("held"));
            Over(play, "over after the news"); Check(window.IsVisible && !s.HasPrompt, "news: and the launcher stays after the game");

            // stopped: while it is prepared, and while the game hangs
            Put("slow", "60"); play = Play("plays"); For(.9); Press(Key.Escape); Check(s.StartStopping, "start: Esc stops it"); For(.2); Frame("stopping"); File.Delete(In("slow")); Over(play, "stopped");
            Check(!s.StartingGame && !s.HasPrompt && !Calls().Contains("apply"), "start: stopped before anything was changed, without a word");
            play = Play("hangs"); Until(() => File.Exists(In("child")), "hangs"); For(1.2); int child = int.Parse(File.ReadAllText(In("child"))); Frame("hanging");
            s.Activate("play:stop"); Over(play, "a hanging start stopped"); For(.3);
            Check(!s.GameRunning && !s.HasPrompt && !Alive(child), "start: a game that never opens its window is ended with what it started");

            // it ends badly
            play = Play("crashes"); Over(play, "crashed"); For(.4); Frame("crashed");
            Check(Said("Title") == "The game stopped" && Said("Body").Contains("example") && Said("Yes") == "Turn off the mod", "end: a crash in a mod names it");
            s.Activate("modal:yes"); Until(() => Calls().Contains("disable example"), "turned off"); Until(() => !s.OperationRunning, "done"); Check(true, "end: and turns it off");
            Directory.Delete(In("reports"), true);
            play = Play("stops"); Over(play, "stopped by itself"); For(.4); Frame("did-not-start");
            string told = Said("Title") + " / " + Said("Body") + " / " + Said("Yes");
            Check(Said("Title") == "The game didn't start" && Said("Body").StartsWith("Cannot open the game's RomFS") && Said("Yes") == "Play again", "end: a start that failed says the game's own reason (" + told + ")");
            Put("game", "plays"); s.Activate("modal:yes"); Check(s.StartingGame, "end: Play again starts it again"); Until(() => !s.GameRunning && !s.StartingGame, "played again");
            play = Play("refuses"); Over(play, "refused"); Check(windows ? Said("Title") == "The game didn't start" && Said("Small") == "Exit code 1" : Said("Body").Contains("libexample.so"), "end: what the start script says is shown"); s.Activate("modal:no");
            Put("fail-apply", ""); play = Play("plays"); Over(play, "mods failed"); Check(Said("Body") == "The mod Example is damaged.", "start: mods that could not be prepared: the reason, not the tool's output"); s.Activate("modal:no"); File.Delete(In("fail-apply"));

            // Modded with a preset (MainWindow.Presets.cs): its mods are on while the game runs, and the player's own are back however it ends
            string onAsBefore = File.ReadAllText(In("status.json")); Put("status.json", onAsBefore.Replace("\"enabled\":true", "\"enabled\":false"));
            var sets = new LaunchPresets(); var set = sets.Add("Set", ["example"], null); sets.Default = set.Id; sets.Save(root); s.Navigate("mods"); s.Navigate("play"); LaunchPresets Sets() => LaunchPresets.Load(root);
            bool ModOn() => JsonDocument.Parse(File.ReadAllText(In("status.json"))).RootElement.GetProperty("mods")[0].GetProperty("enabled").GetBoolean();
            void Home(string how) { Until(() => !s.OperationRunning && !ModOn() && Sets().Base == null, "the own mods after " + how); Check(Sets() is { Base: null, Applied: null } && Sets().Default == set.Id && Calls().Contains("switch example on"), "preset: the own mods are back after " + how); File.Delete(In("calls.txt")); }
            File.Delete(In("calls.txt")); play = Play("held"); Put("held", ""); Until(() => !window.IsVisible, "hidden while the preset is played"); Check(ModOn() && Sets().Base is { Mods.Count: 0 }, "preset: its mod is on while the game runs"); File.Delete(In("held")); Over(play, "the preset was played"); Home("a game that was closed"); Check(!s.HasPrompt, "preset: and nothing is said");
            play = Play("stops"); Over(play, "a preset, stopped by itself"); Check(s.HasPrompt, "preset: a start that failed says why"); s.Activate("modal:no"); Home("a start that failed");
            Put("fail-apply", ""); play = Play("plays"); Over(play, "a preset whose mods failed"); s.Activate("modal:no"); File.Delete(In("fail-apply")); Home("mods that could not be prepared");
            play = Play("hangs"); Until(() => File.Exists(In("child")), "a preset hangs"); For(.2); s.Activate("play:stop"); Over(play, "a preset, stopped by hand"); File.Delete(In("child")); Home("a start that was stopped"); Check(!s.HasPrompt, "preset: which says nothing");
            play = Play("crashes"); Over(play, "a preset crashed"); Check(Said("Yes") == "Take out of preset", "preset: a crash in one of its mods offers to take it out (" + Said("Yes") + ")"); Home("a crash");
            s.Activate("modal:yes"); Check(Sets().Find(set.Id)!.Mods.Count == 0 && !ModOn(), "preset: and does so, with Your mods as it was"); if (Directory.Exists(In("reports"))) Directory.Delete(In("reports"), true);
            File.Delete(LaunchPresets.PathIn(root)); s.Navigate("mods"); s.Navigate("play"); Put("status.json", onAsBefore);

            // what is not there, and a game already open
            File.Move(p.GameExecutable, p.GameExecutable + ".away"); play = Play("plays"); Over(play, "missing"); For(.4); Frame("missing");
            Check(Said("Title") == "Game files are missing" && !s.StartingGame, "start: a missing game is said"); s.Activate("modal:no"); File.Move(p.GameExecutable + ".away", p.GameExecutable);
            string elsewhere = In("other-drive"); Directory.Move(In("dump"), elsewhere); Link(In("dump"), elsewhere); Directory.Move(elsewhere, elsewhere + "-unplugged");
            play = Play("plays"); Over(play, "drive gone"); For(.4); Frame("drive-gone"); Check(Said("Body").Contains(elsewhere), "start: a drive that is not there is named (" + Said("Title") + " / " + Said("Body") + ")"); s.Activate("modal:yes");
            Directory.Move(elsewhere + "-unplugged", elsewhere);
            string work = In("save/" + typeof(CompleteSave).GetField("User", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null) + ".work." + Environment.ProcessId);
            Directory.CreateDirectory(work); play = Play("plays"); Over(play, "already open"); Check(Said("Title") == "The game is already open", "start: a second game is not started over the first"); s.Activate("modal:yes"); Directory.Delete(work);

            // pressed while the mods folder is looked at
            Put("slow", ".6"); Put("game", "plays"); var look = (Task)typeof(MainWindow).GetMethod("CheckExternalChanges", Any)!.Invoke(window, [false, true])!;
            play = Act("play"); Check(play.IsCompleted && s.StartingGame, "start: Play pressed during the look at the mods is seen at once"); s.Activate("play:stop"); Over(look, "looked");
            Check(!s.StartingGame && !s.GameRunning, "start: and can be taken back");
            look = (Task)typeof(MainWindow).GetMethod("CheckExternalChanges", Any)!.Invoke(window, [false, true])!; play = Act("play"); Over(look, "played after the look"); Check(!s.HasPrompt && !s.StartingGame, "start: it goes on after the look");
            File.Delete(In("slow"));

            // Ranked: SSBU Arena's start on the same screen
            string install = In("ssbu-arena"); Directory.CreateDirectory(install); string exe = Path.Combine(install, "SSBU-Arena.exe");
            if (windows) WindowsStandIn.Make(exe); else { Put("ssbu-arena/SSBU-Arena.exe", Arena); File.SetUnixFileMode(exe, (UnixFileMode)0b111_101_101); }
            Put("install_path.txt", install);
            var arena = new ArenaHandoff(root, new ArenaOptions { InstallPathFile = In("install_path.txt"), CacheDir = In("arena-cache"), Windows = true }); window.ArenaAttach(root, arena);
            // (a script has no version for the hand-off to read: it is told that its install is ready)
            var ready = ArenaCard.FromInstall(ArenaLine.Parse(JsonSerializer.Serialize(new { v = 1, ev = "status", installed = true, ready = true, version = "0.2.81", install_dir = install, exe, protocol = 2, commands = new[] { "play" } })), SemVer.Parse("0.2.81"), exe, null);
            Task Ranked()
            {
                typeof(ArenaHandoff).GetMethod("Set", Any)!.Invoke(arena, [ready]); Until(() => s.Arena.State == ready, "SSBU Arena is ready");
                s.Navigate("play"); s.OpenPlayMenu("arena"); return window.ArenaAction("arena:offline");
            }
            // (a player's own buttons in both games: SSBU Arena's files stay as they are, byte for byte)
            const string pad = "030003f05e0400008e02000000007200"; string pads = p.ConfigFile("controllers.ini"), padsBefore = File.Exists(pads) ? File.ReadAllText(pads) : "";
            Directory.CreateDirectory(In("ssbu-arena/build/config"));
            Put("ssbu-arena/build/config/controllers.ini", $"[keyboard]\nA = Z\n\n[device {pad}]\nmap.A = east\ndeadzone = 0.10\n"); Put("ssbu-arena/build/config/graphics.ini", "window = windowed\nvolume = 70\n");
            Directory.CreateDirectory(Path.GetDirectoryName(pads)!); File.WriteAllText(pads, $"[keyboard]\nA = K\n[device {pad}]\nA = south\ndeadzone = 20\nouter_zone = 90\n");
            string Theirs() => string.Join("\n", Directory.GetFiles(In("ssbu-arena/build"), "*", SearchOption.AllDirectories).Order().Select(f => f + "\n" + File.ReadAllText(f)));
            string theirs = Theirs();
            play = Ranked(); Check(s.StartingGame && s.StartRanked, "ranked: the starting screen is there with the press"); For(1.6); Frame("ranked");
            Until(() => !window.IsVisible, "hidden while Ranked runs"); Check(!s.StartingGame, "ranked: the launcher hides behind the game");
            Until(() => window.IsVisible, "back after Ranked"); Over(play, "ranked over"); Check(!s.StartingGame && !s.StartRanked && !s.HasPrompt && s.CurrentView == "play", "ranked: back on its menu"); For(.5);
            Check(Theirs() == theirs, "ranked: SSBU Arena's own settings files are as they were"); if (padsBefore == "") File.Delete(pads); else File.WriteAllText(pads, padsBefore);
            Frame("ranked-back");
            Put("ssbu-arena/shaders", ""); Put("ssbu-arena/hold", ""); play = Ranked(); Until(() => s.Arena.State.Progress?.Phase == "shaders", "shaders"); For(.8); Frame("ranked-shaders");
            Check(!s.StartingGame && !s.GameRunning, "ranked: minutes of shaders leave the launcher free"); File.Delete(In("ssbu-arena/shaders")); Until(() => s.StartingGame, "the start goes on"); File.Delete(In("ssbu-arena/hold")); Over(play, "played after the shaders");
            Check(true, "ranked: and the starting screen is back for the start itself");
            Put("ssbu-arena/fail", ""); play = Ranked(); Over(play, "ranked failed"); For(.4); Frame("ranked-failed"); Check(!s.StartingGame && s.Arena.State.Kind == ArenaStateKind.Error, "ranked: a start that failed says why on its menu"); File.Delete(In("ssbu-arena/fail"));
            Put("ssbu-arena/hang", ""); play = Ranked(); Until(() => File.Exists(In("ssbu-arena/child")), "ranked hangs"); For(.5); child = int.Parse(File.ReadAllText(In("ssbu-arena/child")));
            Press(Key.Escape); Check(s.StartStopping, "ranked: Esc stops it"); Over(play, "ranked stopped"); For(.3);
            Check(!s.StartingGame && !s.HasPrompt && !Alive(child) && s.Arena.State.Cancelled, "ranked: SSBU Arena and what it started are ended"); File.Delete(In("ssbu-arena/hang"));
            play = Ranked(); s.Activate("play:stop"); Over(play, "ranked stopped at once"); Check(!s.StartingGame && window.IsVisible && s.Arena.State.Play?.GamePid == null, "ranked: stopped at once, no game comes");

            // the launcher is closed while the game starts
            File.Delete(In("child")); play = Play("hangs"); Until(() => File.Exists(In("child")), "hangs again"); For(.2); child = int.Parse(File.ReadAllText(In("child")));
            closing = true; window.Close(); Until(() => !window.IsVisible, "closed"); Over(play, "closed while starting"); For(.2); Check(!Alive(child), "start: closing the launcher leaves no half-started game behind");

            // started with --play: one game, not one after another
            Put("game", "plays"); File.Delete(In("calls.txt")); var once = new MainWindow(["--play"], root, enableBackgroundActions: false); once.Show();
            void Wait(double seconds) { var clock = Stopwatch.StartNew(); while (clock.Elapsed.TotalSeconds < seconds) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(8); } }
            Wait(8); Check(once.IsVisible && !once.Surface.GameRunning && !once.Surface.StartingGame && Calls().Split("apply").Length == 2, "start: --play plays once"); once.Close();
        }
        finally { if (!closing && window.IsVisible) { s.GameRunning = s.StartingGame = false; window.Close(); } if (windows && new DirectoryInfo(In("dump")).LinkTarget != null) Directory.Delete(In("dump")); }   // (.NET does not delete a folder with a junction in it)
    }
}
