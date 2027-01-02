using System.Drawing;
using Avalonia.Automation.Peers;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;
using Place = OptionEdgeChecks.Place;

// What is on a page but cannot be used now (Visuals/CantUse.cs): the pointer, the keys, a controller and a finger can stand on it, the
// help bar says why, a press is heard as a refusal and asks for nothing, and a screen reader is told. Everything is looked at before
// the first fault is reported (--cant-use runs only this; OPENSMASH_TEST_SCREENSHOT: pictures).
static class CantUseChecks
{
    const string Busy = "OpenSmash is busy: wait for it to finish.", Game = "Close the game first.";
    static readonly List<string> Failed = [];
    static void Check(bool ok, string message, string found = "") { Console.WriteLine((ok ? "PASS " : "FAIL ") + message + (ok || found == "" ? "" : "   (" + found + ")")); if (!ok) Failed.Add(message); }

    static RectangleF Hit(Place p, string id) => ((List<(string Id, RectangleF R)>)p.Get("_hits")).LastOrDefault(h => h.Id == id).R;
    static string Help(Place p) => (string)p.Get("_help");
    static readonly List<MenuSound> Heard = []; static readonly List<string> Asked = [];

    public static void Run(string temporary)
    {
        temporary = Path.Combine(temporary, "cant-use"); Directory.CreateDirectory(temporary); Failed.Clear();
        Environment.SetEnvironmentVariable("SSBU_UI_LANGUAGE", null); UiLocale.Select("en"); MenuSounds.Heard = Heard.Add;
        try
        {
            foreach (var part in new Action<string>[] { Buttons, Tiles, Pad, Rows, Finger, Words, Reader, Volume, Keys })
                try { part(temporary); } catch (Exception e) { Check(false, part.Method.Name + " ended early", (e.InnerException ?? e).ToString()); }
        }
        finally { MenuSounds.Heard = _ => { }; UiLocale.Select("en"); }
        if (Failed.Count > 0) throw new Exception($"FAIL {Failed.Count} of the things that cannot be used now:\n" + string.Join("\n", Failed));
    }

    static Place Open(string temporary, string name) { var p = new Place(temporary, name); p.S.WipeWhenFrozen = p.S.ShaderRebuildSupported = true;   /* (macOS has no Rebuild shaders; its button is checked on every OS) (sounds are off with a stopped clock) */ p.S.ActionRequested += Asked.Add; return p; }

    // By the mouse and by the keys: what the help bar says there, and what a press does.
    static void Refused(Place p, string where, string id, string why)
    {
        var at = Hit(p, id); if (at.IsEmpty) { Check(false, $"{where}: {id} is there for the pointer"); return; }
        double scale = (double)p.Get("_pixelScale"); var to = new Avalonia.Point((at.X + at.Width / 2) / scale, (at.Y + at.Height / 2) / scale); int moved = 0; void Drag(PointerPressedEventArgs _) => moved++;
        p.Window.MouseMove(new(640, 712), RawInputModifiers.None); p.Window.MouseMove(to, RawInputModifiers.None); p.Frame(); p.Frame(); string said = Help(p);
        Check(said == why, $"{where}: with the mouse on {id} the help bar says why", said);
        p.S.DragRequested += Drag; Heard.Clear(); Asked.Clear(); p.Window.MouseDown(to, MouseButton.Left, RawInputModifiers.None); p.Window.MouseUp(to, MouseButton.Left, RawInputModifiers.None); p.S.DragRequested -= Drag;
        Check(Asked.Count == 0 && moved == 0 && !p.S.HasPrompt && ((double)p.Get("_bumpAt") == p.S.FrozenTime && (p.S.GameRunning || Heard.SequenceEqual([MenuSound.Bump]))), $"{where}: a click on {id} is refused, and heard so", string.Join(" ", Asked) + " " + string.Join(" ", Heard) + (moved > 0 ? " the window was moved" : ""));
        p.Frame();
    }

    static void Buttons(string temporary)
    {
        using var p = Open(temporary, "buttons");
        foreach (var (state, why, on) in new (string, string, Action<bool>)[] { ("a job runs", Busy, v => p.S.OperationRunning = v), ("the game is open", Game, v => p.S.GameRunning = v) })
        {
            p.Tab("Update"); p.S.SetUpdateResult("available", "", "", "", 3); p.Frame(); Check(!Hit(p, "update:apply").IsEmpty && Point(p, "update:apply") != why, $"{state}: before, Update can be pressed");
            on(true); p.Frame();
            foreach (string id in new[] { "update:apply", "update:build" }) Refused(p, state, id, why);
            Point(p, "update:build"); p.Shot(state.Replace(' ', '-') + "-update");
            p.Tab("Storage"); p.S.SetStorageResult("dump: /made/up\nbuild: /made/up"); p.Frame();
            foreach (string id in new[] { "storage:move", "storage:shaders" }) Refused(p, state, id, why);
            Point(p, "storage:move"); p.Shot(state.Replace(' ', '-') + "-storage"); on(false);
        }
        p.Tab("DLC"); p.S.BeginDlc(); p.Frame(); foreach (string id in new[] { "dlc:files", "dlc:folder" }) Refused(p, "DLC is read", id, Busy); p.S.EndDlc("");
        File.Delete(new Project(p.Root, Project.CurrentPlatform).GameExecutable); p.Tab("Storage"); p.S.SetStorageResult("dump: /made/up"); p.Frame(); if (p.S.CurrentView == "settings") Refused(p, "no game yet", "storage:shaders", "Set up the game first");
        // (Enter without anything chosen started an update that was refused in silence)
        using var q = Open(temporary, "enter"); q.Tab("Update"); q.S.SetUpdateResult("available", "", "", "", 3); q.S.OperationRunning = true; q.S.Focus(); q.Frame(); q.Press(PhysicalKey.ArrowRight); q.Window.MouseMove(new(640, 712), RawInputModifiers.None); q.Frame();
        Asked.Clear(); q.Press(PhysicalKey.Enter); q.Press(PhysicalKey.Enter); Check(!Asked.Any(a => a.StartsWith("update:")), "Enter on Update asks for no update while a job runs", string.Join(" ", Asked));
    }
    static string Point(Place p, string id)
    {
        var at = Hit(p, id); double scale = (double)p.Get("_pixelScale"); p.Window.MouseMove(new(640, 712), RawInputModifiers.None); p.Window.MouseMove(new((at.X + at.Width / 2) / scale, (at.Y + at.Height / 2) / scale), RawInputModifiers.None); p.Frame(); p.Frame(); return Help(p);
    }

    static void Tiles(string temporary)
    {
        using var p = Open(temporary, "tiles"); p.S.Navigate("play"); p.S.OpenPlayMenu("vanilla"); p.Frame(); p.Frame();
        Check(Point(p, "play:vanilla") == "Start the game without mods and their plugins.", "Play: a choice that can be taken says what it does", Help(p));
        foreach (var (state, why, on) in new (string, string, Action<bool>)[] { ("a job runs", Busy, v => p.S.OperationRunning = v), ("the game is open", Game, v => p.S.GameRunning = v) })
        {
            on(true); foreach (string menu in new[] { "vanilla", "mods" }) { p.S.OpenPlayMenu(menu); p.Frame(); p.Frame(); foreach (string id in new[] { "play:" + menu, $"play:{menu}:room" }) Refused(p, state, id, why); }
            Point(p, "play:mods"); p.Shot(state.Replace(' ', '-') + "-play"); on(false);
        }
    }

    // A controller stands on the grey buttons too, and learns the same.
    static void Pad(string temporary)
    {
        using var p = Open(temporary, "pad"); var pads = new PadMenuChecks.FakePads(); var pad = new PadDevice(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801"); pads.List.Add(pad); p.S.StopMenuPads(); p.S.PadSourceFactory = () => pads;
        void Press(string control) { p.S.FrozenTime += .4; pads.Held.Add(control); p.S.PollMenuPads(); Dispatcher.UIThread.RunJobs(); pads.Held.Remove(control); p.S.PollMenuPads(); Dispatcher.UIThread.RunJobs(); p.Frame(); p.S.PollMenuPads(); p.Frame(); }
        string Told(string sign) => p.S.Hints().FirstOrDefault(h => h.Signs.Any(q => ClassicSurface.SignName(q) == sign))?.What ?? "";
        p.Tab("Update"); p.S.SetUpdateResult("available", "", "", "", 3); p.Frame(); p.S.PollMenuPads(); Press("dpright"); Press("dpleft"); Press("dpright");
        Check(!p.S.InColumn && Told("A") == "Select", "controller: into Update, and its button can be pressed", (string)p.Get("_hover") + ", " + Told("A"));
        p.S.OperationRunning = true; p.Frame(); p.Frame(); var seen = new Dictionary<string, string>();
        foreach (string way in new[] { "dpup", "dpleft", "dpleft", "dpdown", "dpright", "dpup" })
        {
            string on = (string)p.Get("_hover"); if (p.S.InColumn) { Press("dpright"); continue; }
            seen[on] = Help(p) + "/" + Told("A"); Press(way);
        }
        foreach (string id in new[] { "update:apply", "update:build" }) Check(seen.GetValueOrDefault(id) == Busy + "/", $"controller: {id} can be stood on while a job runs, says why, and no A in the help bar", string.Join("; ", seen));
        if (p.S.InColumn) Press("dpright"); for (int i = 0; i < 4 && (string)p.Get("_hover") is not ("update:apply" or "update:build"); i++) Press(i % 2 == 0 ? "dpdown" : "dpleft");
        Asked.Clear(); Heard.Clear(); string at = (string)p.Get("_hover"); Press("south"); Check(Asked.Count == 0 && Heard.Contains(MenuSound.Bump) && (string)p.Get("_hover") == at, "controller: A there is refused, heard so, and stays there", at + ": " + string.Join(" ", Asked) + " " + string.Join(" ", Heard)); p.Shot("controller-update");
        // (with nothing chosen yet, one that can be pressed comes first)
        p.S.Navigate("play"); p.Frame(); p.S.Navigate("settings"); p.Tab("Update"); if (!p.S.InColumn) Press("dpleft"); Press("dpright"); p.Frame(); Check((string)p.Get("_hover") is "update:check" or "update:report", "controller: Update opened while a job runs starts on a button that works", "on: " + p.Get("_hover") + (p.S.InColumn ? ", in the column" : ""));
        p.S.OperationRunning = false; p.S.PadSourceFactory = null;
    }

    static void Rows(string temporary)
    {
        using var p = Open(temporary, "rows"); p.S.ChangeSetting("lobby", "offline"); p.Tab("Online");
        string id = "set:" + ((Array)p.Get("_settings")).Cast<object>().ToList().IndexOf(p.Row("net_ping")); Refused(p, "offline", id, "Not used offline."); Check(p.Get("_openDropdownKey") == null, "a grey row opens nothing");
        p.S.Navigate("rooms"); p.Frame(); p.S.GetType().GetField("_roomBusy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(p.S, true); p.Frame();
        foreach (string room in new[] { "rooms:field:0", "rooms:eden", "rooms:save", "rooms:check", "rooms:connect" }) Refused(p, "Yuzu room connects", room, Busy); p.Shot("yuzu-room");
    }

    // (nothing stays under a finger that is gone; but the reason has to be read)
    static void Finger(string temporary)
    {
        using var p = Open(temporary, "finger"); p.Tab("Storage"); p.S.SetStorageResult("dump: /made/up"); p.S.OperationRunning = true; p.Frame(); var at = Hit(p, "storage:shaders"); double scale = (double)p.Get("_pixelScale"); var to = new Avalonia.Point((at.X + at.Width / 2) / scale, (at.Y + at.Height / 2) / scale);
        var finger = p.Window.TouchBegin(to); p.Frame(); p.Window.TouchEnd(finger, to); p.Frame(); p.Frame(); Check(Help(p) == Busy, "a finger: after a tap on a grey button its reason stays in the help bar", Help(p));
        p.S.OperationRunning = false;
    }

    static void Words(string temporary)
    {
        foreach (string language in UiLocale.Codes.Where(c => c is not ("en" or "auto")))
        {
            UiLocale.Select(language); string[] bare = [.. new[] { Busy, Game, "Set up the game first", "Connect a controller.", "Silent while Volume is 0." }.Where(t => UiLocale.Text(t) == t)];
            Check(bare.Length == 0, "every reason is there in " + language, string.Join(" ", bare));
        }
        UiLocale.Select("en");
    }

    // A screen reader is told of them, that they are off, and why.
    static void Reader(string temporary)
    {
        using var p = Open(temporary, "reader"); var peer = ControlAutomationPeer.CreatePeerForElement(p.S); Dispatcher.UIThread.RunJobs();
        AutomationPeer? One(string id) { p.Frame(); p.S.TellReader(); Dispatcher.UIThread.RunJobs(); return peer.GetChildren().FirstOrDefault(c => c.GetAutomationId() == id); }
        void Off(string where, string id, string name, string why) { var it = One(id); Check(it != null && it.GetName().StartsWith(name) && !it.IsEnabled() && it.GetHelpText() == why, $"reader: {where}: {name} is off, and why", it == null ? "not told of" : $"{it.GetName()}, {(it.IsEnabled() ? "on" : "off")}, {it.GetHelpText()}"); }
        void On(string where, string id) { var it = One(id); Check(it?.IsEnabled() == true, $"reader: {where}: {id} is on", it == null ? "not told of" : "off"); }
        p.Tab("Storage"); p.S.SetStorageResult("dump: /made/up"); On("Storage", "storage:shaders"); p.S.OperationRunning = true; Off("a job runs", "storage:shaders", "Rebuild shaders", Busy); Off("a job runs", "storage:move", "Move to another drive", Busy);
        p.S.Navigate("play"); p.S.OpenPlayMenu("vanilla"); p.Frame(); Off("a job runs", "play:vanilla", "Play", Busy); On("a job runs", "play:vanilla:pad"); p.S.OperationRunning = false; On("the job is done", "play:vanilla");
        p.S.Navigate("settings"); p.S.ChangeSetting("lobby", "offline"); p.Tab("Online"); string id = "set:" + ((Array)p.Get("_settings")).Cast<object>().ToList().IndexOf(p.Row("net_ping")); Off("offline", id, (string)p.Row("net_ping").GetType().GetField("Label")!.GetValue(p.Row("net_ping"))!, "Not used offline.");
        One(id)!.SetFocus(); p.Frame(); p.S.TellReader(); Dispatcher.UIThread.RunJobs(); Check(One(id)!.HasKeyboardFocus(), "reader: it can go to a grey row and stays there");
        One(id)!.GetProvider<Avalonia.Automation.Provider.IInvokeProvider>()!.Invoke(); Check(p.Get("_openDropdownKey") == null, "reader: a press there does nothing");

        // nothing on any page is without a name
        void Named(string where)
        {
            p.Frame(); p.Frame(); p.S.TellReader(); Dispatcher.UIThread.RunJobs();
            string[] nameless = [.. ((List<(string Id, RectangleF R)>)p.Get("_hits")).Select(h => h.Id).Distinct().Where(i => !i.EndsWith(":block") && p.S.Spoken(i) && p.S.Tell(i).Name.Trim() == "")];
            Check(nameless.Length == 0, "reader: everything has a name: " + where, string.Join(" ", nameless));
        }
        foreach (string tab in ((Array)p.Get("_settingsTabs")).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!)) { p.S.Navigate("settings"); p.Tab(tab); Named(tab); p.S.OperationRunning = true; Named(tab + ", a job runs"); p.S.OperationRunning = false; }
        foreach (string menu in new[] { "", "vanilla", "mods", "hdr", "vanilla/room", "vanilla/room/code" }) { p.S.Navigate("play"); p.S.OpenPlayMenu(menu); Named("Play " + menu); }
        foreach (string page in new[] { "news", "profile", "rooms" }) { p.S.Navigate(page); Named(page); }
        p.S.Navigate("settings"); p.Tab("Display & Graphics"); foreach (var row in ((Array)p.Get("_settings")).Cast<object>().Where(r => ((Array)r.GetType().GetField("Values")!.GetValue(r)!).Length > 2).Take(8).ToArray()) { string key = (string)row.GetType().GetField("Key")!.GetValue(row)!; p.OpenRow(key); if ((p.Get("_openDropdownKey") as string) != key) continue; Named("the open list of " + key); p.Press(PhysicalKey.Escape); }
        // a list of controllers that is longer than the page
        var pads = new PadMenuChecks.FakePads(); for (int i = 0; i < 24; i++) pads.List.Add(new PadDevice((uint)(5 + i), $"XInput Controller #{i + 1}", "xbox360", $"0300fa67380700002647000000{i:x2}7801")); p.S.StopMenuPads(); p.S.PadSourceFactory = () => pads;
        p.Tab("Controls"); for (int i = 0; i < 20; i++) { p.S.FrozenTime += .1; p.S.PollMenuPads(); p.Frame(); } p.S.Activate("remap:pads"); Named("the list of 24 controllers");
        Check(((List<(string Id, RectangleF R)>)p.Get("_hits")).Count(h => h.Id.StartsWith("remap:pad:")) > 3, "reader: the list of controllers is open"); Check(p.S.Tell("remap:pad:0").On == true && p.S.Tell("remap:pad:1").On == false && p.S.Tell("remap:pad:0").Name != p.S.Tell("remap:pad:1").Name && p.S.Tell("remap:pads").Name.Contains(p.S.Tell("remap:pad:0").Name), "reader: which controller is which, and which one is used", string.Join("; ", new[] { "remap:pads", "remap:pad:0", "remap:pad:1" }.Select(i => p.S.Tell(i).ToString()))); p.Shot("many-controllers");
    }

    // The menus' sounds are as loud as the game (MenuSounds.cs): at 0 there are none, whatever their row says.
    static void Volume(string temporary)
    {
        using var p = Open(temporary, "volume"); p.Tab("Game"); string id = "set:" + ((Array)p.Get("_settings")).Cast<object>().ToList().IndexOf(p.Row("menu_sounds"));
        string With(string volume, string sounds) { p.S.ChangeSetting("volume", volume); p.S.ChangeSetting("menu_sounds", sounds); p.Frame(); return Point(p, id); }
        Check(With("50", "on") == "", "Menu sounds: nothing to say while they are heard", Help(p)); Check(With("0", "off") == "", "Menu sounds: nor while they are off", Help(p));
        Check(With("0", "on") == "Silent while Volume is 0.", "Menu sounds: on, with Volume at 0, the help bar says that they are silent", Help(p)); p.Shot("menu-sounds");
        // (an install from before the 25: the game's row says what the game does, the menus are at a quarter until Volume is set here)
        double Loud() => (double)p.S.GetType().GetProperty("SoundVolume", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(p.S)!;
        string display = p.S.Project!.ConfigFile("display.ini"), was = File.Exists(display) ? File.ReadAllText(display) : "";
        string own = p.S.Project!.ConfigFile("launcher.ini"), wasOwn = File.Exists(own) ? File.ReadAllText(own) : ""; File.Delete(own);
        void Reads(string ini) { File.WriteAllText(display, ini); p.Call("ReadSettings"); }
        string Now() => Loud() + ", " + p.S.GetSetting("volume");
        foreach (string old in new[] { "overlay = 0\n", "volume = 100\n" }) { Reads(old); Check(Now() == .25 + ", 100", $"Menu sounds: a quarter as loud until Volume was set here once, and the game's Volume stays 100 ({old.Trim()})", Now()); }
        Reads("volume = 60\n"); Check(Loud() == .6, "Menu sounds: who had set a Volume keeps it", Now());
        p.S.ChangeSetting("volume", "100"); Check(Loud() == 1, "Menu sounds: Volume set to 100 is 100", Now()); p.Call("ReadSettings"); Check(Loud() == 1, "Menu sounds: and is still when it is read again", Now());
        Reads("volume = 40\n"); Check(Loud() == .4, "Menu sounds: they follow what the game's own menu wrote", Now());
        File.WriteAllText(own, wasOwn); Reads(was); NewVolume(Path.Combine(temporary, "new volume"));
    }

    // A new install: Volume is 25 before the setup, during it, and in the file the game finds at its first start; then as the player likes.
    static void NewVolume(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "tools")); Directory.CreateDirectory(Path.Combine(root, "runtime")); File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        var project = new Project(root, DesktopPlatform.Windows); string display = Path.Combine(root, "display.ini"); const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        (double Loud, string Shown) Opened() { var s = new ClassicSurface(); s.SetProject(new Project(root, DesktopPlatform.Windows)); return ((double)typeof(ClassicSurface).GetProperty("SoundVolume", Any)!.GetValue(s)!, s.GetSetting("volume")); }
        void Set(string volume) { var s = new ClassicSurface(); s.SetProject(new Project(root, DesktopPlatform.Windows)); s.ChangeSetting("volume", volume); }
        Check(Opened() == (.25, "25") && !File.Exists(display), "Volume: 25 at the very first opening, before anything is there", Opened().ToString());
        File.WriteAllText(display, "ui_language = it\n"); Check(Opened() == (.25, "25"), "Volume: and with a language chosen first", Opened().ToString());
        FirstVolume.Write(project); Check(IniFile.Value(display, null, "volume") == "25" && IniFile.Value(display, null, "ui_language") == "it", "Volume: the setup writes 25 before the game starts, and keeps the rest", File.ReadAllText(display));
        Set("80"); FirstVolume.Write(project); Check(IniFile.Value(display, null, "volume") == "80", "Volume: one set during the setup stays", File.ReadAllText(display));
        // (the game started: it copied the file into config/)
        string config = Path.Combine(root, "config"); Directory.CreateDirectory(config); File.WriteAllText(Path.Combine(config, "version.ini"), "version = 1\n"); File.WriteAllText(Path.Combine(config, "display.ini"), "volume = 25\n");
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "game");
        Check(Opened() == (.25, "25"), "Volume: 25 after the setup, in the row and in the menus", Opened().ToString());
        Set("100"); Check(Opened() == (1, "100"), "Volume: set to 100 it is 100, also after the launcher was opened again", Opened().ToString());
        File.Delete(project.GameExecutable); File.WriteAllText(Path.Combine(config, "display.ini"), "overlay = 1\n"); FirstVolume.Write(project);
        Check(IniFile.Value(Path.Combine(config, "display.ini"), null, "volume") == null && Opened().Shown == "100", "Volume: an install the game had started in is never changed, also with its game gone", Opened().ToString());
    }

    // Without a mouse and without a controller: every thing of a page is reached by the arrows, Tab leaves the choice where it is, and
    // after a question the keyboard is back on the page.
    static void Keys(string temporary)
    {
        using var p = Open(temporary, "keys"); var s = p.S; s.HdrSupported = true;
        s.SetNews([.. Enumerable.Range(0, 5).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = "Words." })]);
        object? Focused() => p.Window.FocusManager!.GetFocusedElement();
        void Home() { while (s.HasPrompt) { p.Press(PhysicalKey.Escape); } s.Navigate("play"); p.Frame(); }
        var pages = new List<(string Name, Action Open)>
        {
            ("Play", () => { }), ("Vanilla", () => s.OpenPlayMenu("vanilla")), ("Modded", () => s.OpenPlayMenu("mods")), ("HDR", () => s.OpenPlayMenu("hdr")), ("a private room", () => s.OpenPlayMenu("vanilla/room")), ("the room's code", () => s.OpenPlayMenu("vanilla/room/code")),
            ("Vanilla while a job runs", () => { s.OpenPlayMenu("vanilla"); s.OperationRunning = true; }),
            ("News", () => s.Navigate("news")), ("a post", () => { s.Navigate("news"); p.Frame(); s.Activate("news:2"); }), ("Profile", () => s.Navigate("profile")), ("Yuzu room", () => s.Navigate("rooms")), ("setup", () => s.Navigate("setup")), ("setup's options", () => { s.Navigate("setup"); p.Frame(); s.Activate("setup:tab:1"); }),
        };
        foreach (string tab in ((Array)p.Get("_settingsTabs")).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!)) pages.Add(("Settings, " + tab, () => { s.Navigate("settings"); p.Tab(tab); }));
        pages.Add(("Update while a job runs", () => { s.Navigate("settings"); p.Tab("Update"); s.SetUpdateResult("available", "", "", "", 3); s.OperationRunning = true; }));
        PhysicalKey[] ways = [PhysicalKey.ArrowDown, PhysicalKey.ArrowRight, PhysicalKey.ArrowUp, PhysicalKey.ArrowLeft];
        foreach (var (name, open) in pages)
        {
            Home(); open(); s.Focus(); p.Frame(); p.Frame(); string place = s.CurrentView; bool Column() => place == "settings" && s.InColumn; string At() => Column() ? "tab" : s.ReaderAt(); var seen = new HashSet<string>(); var lost = new List<string>(); var random = new Random(3);
            bool grey(string id) => id.StartsWith("set:") && !(bool)p.Call("SettingOn", ((Array)p.Get("_settings")).GetValue(int.Parse(id.Split(':')[1])))!;
            string[] Never() => [.. ((List<(string Id, RectangleF R)>)p.Get("_hits")).Select(h => h.Id).Distinct().Where(id => s.Spoken(id) && !id.EndsWith(":block") && !id.StartsWith("nav:") && !id.StartsWith("tab") && !id.StartsWith("setup:tab") && !id.StartsWith("vol:") && !id.StartsWith("news:open") && !id.Contains(":opt:") && !id.StartsWith("keys:key:") && id is not ("keys:less" or "news:before" or "news:after" or "jobs:-" or "jobs:+" or "min" or "max" or "close" or "brand" or "play:back" or "job:strip" or "prog:log")).Where(id => !seen.Contains(id) && !grey(id))];
            // (a way not yet tried from where one is comes first: chance alone went 22 times to a button and never once left from there)
            var tried = new HashSet<(string, int)>(); int Untried() { string at = At(); int from = random.Next(4), way = Enumerable.Range(0, 4).Select(n => (from + n) % 4).FirstOrDefault(n => !tried.Contains((at, n)), from); tried.Add((at, way)); return way; }
            for (int i = 0; i < 1200 && (i < 40 || Never().Length > 0); i++)
            {
                p.Press(Column() ? PhysicalKey.ArrowRight : ways[i < 48 ? i / 12 : Untried()]); if (s.CurrentView != place) { lost.Add("the arrows left it"); break; }
                seen.Add(At());
                if (i % 20 == 5 && Focused() is not Avalonia.Controls.TextBox) { string at = At(); p.Press(PhysicalKey.Tab); if (Focused() is Avalonia.Controls.TextBox ? !At().StartsWith("rooms:field:") : At() != at || Focused() != s) { lost.Add($"Tab went from {at} to {At()} ({Focused()?.GetType().Name})"); s.Focus(); } }
                if (Focused() is Avalonia.Controls.TextBox) { p.Press(place == "rooms" ? PhysicalKey.ArrowDown : PhysicalKey.Escape); if (Focused() != s) { lost.Add("the keys stay in a text box"); s.Focus(); } }
            }
            string[] never = Never(); Check(never.Length == 0, $"keys: everything on {name} is reached by the arrows ({seen.Count})", "not " + string.Join(" ", never)); Check(lost.Count == 0, $"keys: Tab and Esc lose nothing on {name}", string.Join("; ", lost.Distinct()));
            s.OperationRunning = false; while (s.CurrentView == "setup" && s.HasPrompt) p.Press(PhysicalKey.Escape);
        }
        (string, Action)[] boxes = [("a question", () => s.Confirm("Delete it?", "It can't be undone.", () => { }, "Delete")), ("a message", () => s.Alert("Files ready", "All there.")), ("Rebuild", () => _ = s.ShowRebuildPrompt()), ("Shaders", () => _ = s.ShowShaderPrompt()), ("Update", () => _ = s.ShowUpdatePrompt()), ("Plugins", () => _ = s.ShowPluginPrompt(false, "Words."))];
        foreach (var (name, ask) in boxes)
            foreach (var way in new[] { PhysicalKey.Escape, PhysicalKey.Enter })
            {
                Home(); s.Navigate("settings"); p.Tab("Game"); s.Focus(); p.Press(PhysicalKey.ArrowRight); p.Press(PhysicalKey.ArrowDown); string at = s.ReaderAt(); ask(); p.Frame(); p.Frame();
                var answers = ((List<(string Id, RectangleF R)>)p.Get("_hits")).SkipWhile(h => !h.Id.EndsWith(":block")).Select(h => h.Id).Where(i => !i.EndsWith(":block")).Distinct().ToArray(); var seen = new HashSet<string>();
                for (int i = 0; i < 16; i++) { p.Press(ways[i % 4 == 3 ? 0 : i / 4]); seen.Add((string)p.Get("_hover")); }
                p.Press(PhysicalKey.Tab); bool kept = Focused() == s && seen.Contains((string)p.Get("_hover"));
                p.Press(way); if (way == PhysicalKey.Enter && s.HasPrompt) p.Press(way); bool closed = !s.HasPrompt; string back = s.ReaderAt(); p.Press(PhysicalKey.ArrowDown); if (s.ReaderAt() == back) p.Press(PhysicalKey.ArrowUp);
                Check(answers.All(seen.Contains) && kept, $"keys: every answer of {name} is reached", string.Join(" ", answers.Except(seen)) + (kept ? "" : " Tab loses it")); Check(closed && Focused() == s && (back == at || way == PhysicalKey.Enter) && (s.CurrentView != "settings" || s.ReaderAt() != back), $"keys: {name}, {way}: the page has the keyboard again, where it was", $"{at}, {back}, {s.ReaderAt()}, {Focused()?.GetType().Name}, {(closed ? "" : "still open")}");
            }
    }
}
