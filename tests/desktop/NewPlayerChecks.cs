using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// What someone meets who has just got the launcher: no mods, no controller, questions answered after using the mouse.
static class NewPlayerChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    const string CodePatches = "{\"name\":\":code_patches\",\"title\":\"ARCropolis code patches\",\"enabled\":true,\"online\":\"match\"}";
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "new-player-checks");
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        var project = new Project(root, Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        window.Show();
        var s = window.Surface; s.FrozenTime = 50;
        T Get<T>(string field) => (T)typeof(ClassicSurface).GetField(field, Any)!.GetValue(s)!;
        void Frame() { s.FrozenTime += .5; s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } }
        void Press(Key key) { s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); Frame(); }
        void Mouse() { typeof(ClassicSurface).GetField("_keys", Any)!.SetValue(s, false); typeof(ClassicSurface).GetField("_hover", Any)!.SetValue(s, ""); }
        try
        {
            // No mods: the code patches' switch does not stand in for one.
            s.SetMods("{\"mods\":[" + CodePatches + "]}");
            Check(!s.HasMods && Get<System.Collections.ICollection>("_mods").Count == 0, "no mods: the code patches alone are not listed as one");
            s.SetMods("{\"mods\":[" + CodePatches + ",{\"name\":\"a\",\"title\":\"A mod\",\"enabled\":true}]}");
            Check(s.HasMods && Get<System.Collections.ICollection>("_mods").Count == 2, "with a mod the code patches are listed beside it");
            s.Navigate("mods"); Frame();
            Check(Get<int[]>("_modCounts").SequenceEqual([1, 1, 0, 0]), "one mod is counted as one, as Play and Presets do, and the code patches are no warning");
            _ = s.ShowNewMods(["A skin"]); Frame(); Press(Key.Enter); Press(Key.Enter); Check(!s.HasPrompt, "a mod found in the folder is added with Enter");
            s.SetMods("{\"mods\":[]}");
            s.Navigate("mods"); Frame();
            typeof(MainWindow).GetMethod("CheckMods", Any)!.Invoke(window, []); Frame();
            Check(s.HasPrompt && !s.OperationRunning, "no mods: Check says there are none, and runs nothing"); Press(Key.Escape);
            typeof(MainWindow).GetMethod("ShareModList", Any)!.Invoke(window, [true]); Frame();
            Check(s.HasPrompt, "no mods: Save file says there are none, before it asks where to"); Press(Key.Escape);

            // Enter after the mouse: what it would press is shown first, then pressed.
            int yes = 0;
            s.Confirm("A question", "With two answers.", () => yes++); Mouse(); Frame();
            Press(Key.Enter); Check(s.HasPrompt && Get<string>("_hover") == "modal:no", "a question after the mouse: Enter shows what is chosen");
            Press(Key.Enter); Check(!s.HasPrompt && yes == 0, "a question after the mouse: the second Enter presses it");
            var build = s.ShowPluginPrompt(false, "The game has changed.", game: true, play: false); Mouse(); Frame();
            var hits = Get<List<(string Id, System.Drawing.RectangleF R)>>("_hits");
            Check(hits.Any(h => h.Id == "plugin_prompt:build") && !hits.Any(h => h.Id == "plugin_prompt:play"), "an update asked for outside a start offers no Play");
            Press(Key.Enter); Press(Key.Enter); Check(build.IsCompleted && build.Result == "build", "Enter twice takes the update");
            var start = s.ShowPluginPrompt(false, "The game has changed."); Frame();
            Check(Get<List<(string Id, System.Drawing.RectangleF R)>>("_hits").Any(h => h.Id == "plugin_prompt:play"), "a start that is held up can go on without the update"); Press(Key.Escape);
            Check(start.IsCompleted, "the question is answered with Escape");

            // The shaders' question does not hold a build up when nobody is there.
            var answers = new List<string>(); s.InputRequested += answers.Add;
            try
            {
                s.BeginInstall();
                s.ReceiveInstallLine("SHADER_PRIORITY?"); s.TickShaderQuestion(DateTime.UtcNow.AddSeconds(30)); Check(answers.Count == 0 && s.HasPrompt, "shaders: half a minute is waited"); s.TickShaderQuestion(DateTime.UtcNow.AddSeconds(61));
                Check(answers.SequenceEqual(["low"]) && !s.HasPrompt, "shaders: nobody answers, it goes on with Low");
                answers.Clear(); s.ReceiveInstallLine("SHADER_PRIORITY?"); s.Activate("modal:yes"); s.TickShaderQuestion(DateTime.UtcNow.AddSeconds(61));
                Check(answers.SequenceEqual(["high"]), "shaders: an answer is given once");
            }
            finally { s.InputRequested -= answers.Add; }
        }
        finally { window.Close(); }
    }

    /// <summary>A start without a controller asks how to play, and remembers the answer.</summary>
    public static void NoController(string temporary)
    {
        string root = Path.Combine(temporary, "no-controller-checks");
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        var project = new Project(root, Project.CurrentPlatform);
        File.WriteAllText(project.ConfigFile("controllers.ini"), "[general]\nkeyboard_player = 0\n");   // (it is player 1's where nothing is written)
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        var pads = new PadMenuChecks.FakePads(); var s = window.Surface; s.FrozenTime = 50; s.PadSourceFactory = () => pads;   // (before the window's own timer opens this PC's)
        window.Show(); typeof(ClassicSurface).GetMethod("DropMenuPads", Any)!.Invoke(s, []);
        Task<bool> Ask() { var asked = (Task<bool>)typeof(MainWindow).GetMethod("SomethingToPlayWith", Any)!.Invoke(window, [project])!; Dispatcher.UIThread.RunJobs(); return asked; }
        void Settle(Task<bool> asked) { var until = DateTime.UtcNow.AddSeconds(10); while (!asked.IsCompleted && DateTime.UtcNow < until) { Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } Thread.Sleep(5); } }
        MainWindow.AsksForController = true;
        try
        {
            var asked = Ask(); Check(asked is { IsCompleted: true, Result: true } && !s.HasPrompt, "controllers not read yet: the start is not held up");
            pads.List.Add(new OpenSmash.Launcher.PadDevice(5, "XInput Controller #1", "xbox360", ""));
            s.FrozenTime += 2; s.PollMenuPads(); asked = Ask(); Check(asked is { IsCompleted: true, Result: true }, "a controller: the start is not held up");
            pads.List.Clear(); s.FrozenTime += 2; s.PollMenuPads();
            asked = Ask(); Check(s.HasPrompt, "no controller, and the keyboard is no player: asked"); s.Activate("modal:no"); Settle(asked); Check(!asked.Result, "Back does not start");
            asked = Ask(); s.Activate("modal:mid"); Settle(asked); Check(asked.Result, "Start anyway starts");
            asked = Ask(); Check(asked is { IsCompleted: true, Result: true }, "Start anyway is remembered"); File.Delete(project.ConfigFile("no_controller_ok.txt"));
            asked = Ask(); s.Activate("modal:yes"); Settle(asked); Check(asked.Result && s.GetSetting("keyboard_player") == "1", "Use the keyboard makes it player 1");
            asked = Ask(); Check(asked is { IsCompleted: true, Result: true }, "with the keyboard as a player nothing is asked");
        }
        finally { MainWindow.AsksForController = false; }
        // (0.6.4) direct rooms: said once, before the first online start of either game; until then, and unsaved, both relay
        string relay = project.ConfigFile(OnlineSettings.RoomsRelayFile); int told = 0;
        Task<bool> Rooms() { var asked = (Task<bool>)typeof(MainWindow).GetMethod("RoomsAnswered", Any)!.Invoke(window, [root])!; Dispatcher.UIThread.RunJobs(); if (!asked.IsCompleted) told++; return asked; }
        MainWindow.AsksAboutRooms = true;
        try
        {
            File.WriteAllText(project.ConfigFile("online_server.txt"), "auto\n");
            Check(OperatingSystem.IsWindows() is false || WindowsStart.RoomsQuestion(project), "rooms: --play without a window opens the window for the question");
            Check(!s.RoomsAsked && s.GetSetting("rooms_relay") == "on" && !s.ArenaSharedValues().ContainsKey("rooms_relay"), "rooms: not asked yet: the relay, and nothing sent to SSBU Arena");
            var asked = Rooms(); Check(s.HasPrompt, "rooms: asked before the first online start"); using (window.CaptureRenderedFrame()) { }
            s.Activate("modal:no"); Settle(asked); Check(!asked.Result && !File.Exists(relay), "rooms: Back does not start and is no answer");
            asked = Rooms(); s.Navigate("settings"); Settle(asked);
            Check(asked is { IsCompleted: true, Result: false } && !s.HasPrompt && !File.Exists(relay), "rooms: closed by another page is Back, and the start ends");
            asked = Rooms(); s.Activate("modal:mid"); Settle(asked);
            Check(asked.IsCompleted && asked.Result && File.ReadAllText(relay).Trim() == "on" && s.GetSetting("rooms_relay") == "on" && s.ArenaSharedValues()["rooms_relay"] == "on", "rooms: Always use the relay, saved and for SSBU Arena too");
            asked = Rooms(); Check(asked is { IsCompleted: true, Result: true } && !s.HasPrompt, "rooms: asked once");
            File.Delete(relay); asked = Rooms(); s.Activate("modal:yes"); Settle(asked);
            Check(asked.Result && File.ReadAllText(relay).Trim() == "off" && s.GetSetting("rooms_relay") == "off" && s.ArenaSharedValues()["rooms_relay"] == "off", "rooms: OK, play: direct, saved and for SSBU Arena too");
            Check(!OperatingSystem.IsWindows() || !WindowsStart.RoomsQuestion(project), "rooms: --play starts without a window once it was answered");
            s.ChangeSetting("rooms_relay", "on"); Check(File.ReadAllText(relay).Trim() == "on", "rooms: changed in Settings at any time");
            File.Delete(relay); Directory.CreateDirectory(relay);   // (nothing can be written there)
            asked = Rooms(); s.Activate("modal:yes"); Settle(asked);
            Check(asked.Result && !s.RoomsAsked && !s.HasPrompt && !s.ArenaSharedValues().ContainsKey("rooms_relay"), "rooms: an answer that cannot be saved: the start goes on, both games on the relay"); Directory.Delete(relay);
            File.WriteAllText(project.ConfigFile("online_server.txt"), "off\n"); Check(!OperatingSystem.IsWindows() || !WindowsStart.RoomsQuestion(project), "rooms: nothing is asked offline");
        }
        finally { MainWindow.AsksAboutRooms = false; window.Close(); }
    }
}
