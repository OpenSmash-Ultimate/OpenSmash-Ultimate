using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// What goes on around a controller while something else happens (2026-12-25): a second controller, one unplugged, a button
// still held, a page that changes by itself, a file that cannot be written. One check for each fault that was found, and
// a few for what was tried and held. Alone: --pad-faults (one case needs a user other than root, and says SKIP without).
static class PadFaultChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    // Several pads, each with its own buttons and sticks.
    sealed class ManyPads : IPadSource
    {
        public string Problem => "";
        public List<PadDevice> List = [];
        public Dictionary<uint, HashSet<string>> Held = [];
        public Dictionary<uint, (int X, int Y)> L = [];
        public IReadOnlyList<PadDevice> Pads() => List.ToList();
        public ISet<string> Pressed(uint id) => new HashSet<string>(Held.GetValueOrDefault(id) ?? []);
        public (int X, int Y) Stick(uint id, bool right) => right ? (0, 0) : L.GetValueOrDefault(id);
        public void Dispose() { }
    }

    // Profile's Replays: a match recorded since comes in above the one that is chosen, and the upper button must still ask about that one.
    static void Replays(string temporary)
    {
        string root = Path.Combine(temporary, "pad-fault-replays"), install = ReplayPageChecks.Install(Path.Combine(root, "arena"), 6);
        foreach (string d in new[] { "tools", "runtime", "build", "mods" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show();
        var s = window.Surface; s.FrozenTime = 50; s.ArenaSupported = true; s.Community.AccountMode = s.Community.Enabled = true; s.Community.RankedAsked = s.Community.TopMasteryAsked = true; s.Community.IconBytes = ProfileChecks.StandIn;
        var today = ClassicSurface.Today; ClassicSurface.Today = () => new DateTime(2026, 3, 14);
        try
        {
            object? Get(string field) => typeof(ClassicSurface).GetField(field, any)!.GetValue(s);
            void Draw(double after) { s.FrozenTime += after; s.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
            void Read() { for (int i = 0; i < 400 && !s.ReplayWork.IsCompleted; i++) { Thread.Sleep(10); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); } Avalonia.Threading.Dispatcher.UIThread.RunJobs(); s.ReplayWork.GetAwaiter().GetResult(); }
            void Press(Key key) { s.RaiseEvent(new KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = key, Source = s }); Draw(.02); }
            string Chosen() => typeof(ClassicSurface).GetProperty("ReplayToDelete", any)!.GetValue(s) is ReplayFile r ? Path.GetFileName(r.Path) : "";
            s.Arena.State = ReplayPageChecks.State(install); s.Navigate("profile"); Draw(1); s.Activate("comp:tab:replays"); Read(); Draw(1);
            for (int i = 0; i < 12 && !((string)Get("_profSel")!).StartsWith("comp:replay:"); i++) Press(Key.Down);
            Press(Key.Down); Press(Key.Down); string on = Chosen();
            Check(on != "", "(a recorded match is chosen: " + Get("_profSel") + ")");
            ReplaySample.Write(Path.Combine(install, "build", "saves", "replays", "newest.ssbv"), new() { Name = "Player", Fighter = "fox" }, new() { Name = "Late", Fighter = "wolf" }, new DateTime(2026, 3, 14, 23, 30, 0), seed: 99, most: 300, me: 0, winner: 0, stage: "end");
            s.ReplaysLook(); Read(); Draw(1);
            Check(Chosen() == on, $"replays: a match recorded since comes in above, and the one that was chosen is still the one a delete asks about ({on} -> {Chosen()})");
        }
        finally { ClassicSurface.Today = today; window.Close(); }
    }

    public static void Run(string root)
    {
        Replays(root);
        var project = new Project(root, Project.CurrentPlatform);
        if (!project.IsBuilt) { Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic test fixture"); }
        string ini = project.ConfigFile("controllers.ini"); string? saved = File.Exists(ini) ? File.ReadAllText(ini) : null;
        var window = new MainWindow([], root, enableBackgroundActions: false);
        try
        {
            window.Show(); window.Width = 1280; window.Height = 720;
            var s = window.Surface; s.FrozenTime = 5;
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            object? Get(string field) => typeof(ClassicSurface).GetField(field, any)!.GetValue(s);
            void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, any)!.SetValue(s, value);
            var tabs = ((Array)Get("_settingsTabs")!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
            int Tab(string name) => Array.IndexOf(tabs, name);
            string Open() => (bool)Get("_settingsOpen")! ? tabs[(int)Get("_settingsTab")!] : "";
            string Row() => ((Array)typeof(ClassicSurface).GetMethod("GetVisibleSettings", any)!.Invoke(s, [])!).GetValue((int)Get("_sel")!) is { } r ? (string)r.GetType().GetField("Key")!.GetValue(r)! : "";

            ManyPads pads = new(); PadDevice one = new(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801"), two = new(6, "XInput Controller #2", "xbox360", "0300fa67380700002647000000027801");
            void Step(double t = 1 / 60.0) { s.FrozenTime += t; s.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } s.Remap?.Poll(); s.Sticks?.Poll(); s.PollMenuPads(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
            void Hold(PadDevice pad, string control) { if (!pads.Held.TryGetValue(pad.Id, out var held)) pads.Held[pad.Id] = held = []; held.Add(control); }
            void LetGo(PadDevice pad, string control) => pads.Held.GetValueOrDefault(pad.Id)?.Remove(control);
            void Press(PadDevice pad, string control) { Hold(pad, control); Step(); LetGo(pad, control); Step(); }
            void With(params PadDevice[] list) { pads = new(); pads.List.AddRange(list); s.PadSourceFactory = () => pads; Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", any)!, 2)); Set("_usedPad", list.FirstOrDefault()); typeof(ClassicSurface).GetMethod("DropMenuPads", any)!.Invoke(s, []); s.Navigate("play"); s.Navigate("settings"); Step(); Step(); }
            void ToRow(string tab, string row) { s.Activate("tab:" + Tab(tab)); Step(); Set("_sideColumn", false); Step(); for (int i = 0; i < 20; i++) Press(one, "dpup"); for (int i = 0; i < 20 && Row() != row; i++) Press(one, "dpdown"); Check(Open() == tab && Row() == row, $"(reached {row} on {tab}, it is {Row()} on {Open()})"); }

            // a button that is already down when its controller turns up is no press
            With(); s.Navigate("play"); for (int i = 0; i < 80; i++) Step();
            pads.List.Add(one); Hold(one, "south"); for (int i = 0; i < 80; i++) Step();
            Check(s.CurrentView == "play" && !s.StartingGame && (string)Get("_playOpen")! == "" && !s.HasPrompt, "a controller that turns up with a button held (pressed to wake it) presses nothing");
            LetGo(one, "south"); Step(); Press(one, "south"); Check((string)Get("_playOpen")! != "" || s.StartingGame || s.HasPrompt, "pressed again, the button counts");

            // a direction held through a confirm or a back is not carried on into what comes after it
            foreach (string end in new[] { "south", "east" })
            {
                With(one); ToRow("Game", "volume"); string volume = s.GetSetting("volume");
                Press(one, "south"); Check(Get("_editRow") as string == "volume", "(the volume is held)");
                Hold(one, "dpleft"); for (int i = 0; i < 40; i++) Step();
                Hold(one, end); Step(); LetGo(one, end); for (int i = 0; i < 20; i++) Step();
                Check(Open() == "Game" && !s.InColumn && Row() == "volume", $"Left held while {(end == "south" ? "confirm keeps" : "back puts back")} the volume does not go on to the categories");
                LetGo(one, "dpleft"); Step(); Press(one, "dpleft"); Check(s.InColumn, "let go and pressed again, Left goes to the categories");
                s.ChangeSetting("volume", volume);
            }

            // a setting held on one page is not held on the next
            With(one); ToRow("Game", "volume"); Press(one, "south"); s.Navigate("mods"); Step();
            Press(one, "rightshoulder"); Check(s.CurrentView != "mods", "a page opened while a setting was held: the shoulder buttons change the page (" + s.CurrentView + ")");

            // a name being typed is closed before the triggers turn the page under it
            With(one); s.ChangeSetting("lobby", "auto"); ToRow("Online", "name"); string name = s.GetSetting("name");
            Set("_keys", false); s.Activate("set:" + Array.FindIndex(((Array)Get("_settings")!).Cast<object>().ToArray(), r => (string)r.GetType().GetField("Key")!.GetValue(r)! == "name")); Step();
            if (Get("_editingKey") as string == "name")
            {
                Press(one, "righttrigger"); Check(Open() != "Online" && Get("_editingKey") == null, "a trigger pressed while a name is typed closes its text box with the page (" + Open() + ", " + Get("_editingKey") + ")");
            }
            else Console.WriteLine("SKIP the text box did not open: " + Get("_editingKey") + " board " + s.BoardText);
            s.ChangeSetting("name", name);

            // Presets: the triggers on a mod of a preset, after the last mod was deleted outside the launcher
            With(one); s.Navigate("presets"); Step(); s.Activate("ps:new"); Step(); s.Activate("ps:ask:save"); Step(); Step();
            Check(s.CurrentView == "presets" && !s.HasPrompt, "(a preset is there)");
            Set("_presetFocus", "ps:mod:0"); Step();
            string threw = ""; try { Press(one, "righttrigger"); Press(one, "lefttrigger"); } catch (Exception e) { threw = e.GetBaseException().GetType().Name; }
            Check(threw == "", "presets: a trigger on a mod that is no longer there does nothing " + threw);

            // SSBU Arena says in the background that it has an update: its page gets a row, and the row chosen on another page stays chosen
            var arena = ArenaChecks.States(); bool ranked = s.ArenaSupported; s.ArenaSupported = true;
            try
            {
                s.Arena.State = arena["ready"]; s.ArenaSettingsUpdate(); tabs = ((Array)Get("_settingsTabs")!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
                Check(tabs.Contains("SSBU Arena"), "(SSBU Arena has its page: " + string.Join(", ", tabs) + ")");
                foreach (string page in new[] { tabs[Tab("SSBU Arena") - 2], tabs[^1] == "SSBU Arena" ? tabs[0] : tabs.Skip(Tab("SSBU Arena") + 1).First(n => n is not ("Update" or "DLC" or "Storage" or "Controls")) })
                {
                    With(one); s.Activate("tab:" + Tab(page)); Step(); Set("_sideColumn", false); Step(); Press(one, "dpdown"); Press(one, "dpdown"); string on = Row();
                    s.Arena.State = arena[s.Arena.State == arena["ready"] ? "update-available" : "ready"]; s.ArenaSettingsUpdate(); Step();
                    Check(Open() == page && Row() == on, $"SSBU Arena's rows change while {page} is open: {on} stays chosen ({Open()}, {Row()})");
                }
            }
            finally { s.ArenaSupported = ranked; s.Arena.State = new(); s.ArenaSettingsUpdate(); tabs = ((Array)Get("_settingsTabs")!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray(); }

            // the Windows launcher's "controllers in the background: off" in a file that cannot be written (read-only, or held by another program)
            File.WriteAllText(ini, "[general]\nkeyboard_player = 3\nbackground = 0\n"); string folder = Path.GetDirectoryName(ini)!;
            // (Windows refuses to replace a read-only file; elsewhere the folder has to refuse the new one)
            if (OperatingSystem.IsWindows()) File.SetAttributes(ini, FileAttributes.ReadOnly); else File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            bool refused; try { File.WriteAllText(ini + ".try", ""); File.Move(ini + ".try", ini + ".try2"); File.Delete(ini + ".try2"); refused = OperatingSystem.IsWindows(); } catch (UnauthorizedAccessException) { refused = true; }
            try
            {
                if (!refused) Console.WriteLine("SKIP a read-only config folder can be written here (run as root?)");
                else
                {
                    s.Navigate("play"); Step(); s.Navigate("settings"); Step(); Step();
                    Check(!s.HasPrompt && s.GetSetting("keyboard_player") == "3", "Settings open with a controllers.ini of the Windows launcher that cannot be written: no error box, and its values are read");
                }
            }
            finally { if (OperatingSystem.IsWindows()) File.SetAttributes(ini, FileAttributes.Normal); else File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); if (s.HasPrompt) s.Activate("modal:yes"); Step(); }

            // the keyboard on the screen: back deletes, and on an empty box a press of its own closes it without saving
            With(one); ToRow("Online", "name"); name = s.GetSetting("name"); s.ChangeSetting("name", "ab"); Step();
            Press(one, "south"); Check(s.BoardText == "ab", "(the keyboard is open with the name)");
            for (int i = 0; i < 6; i++) Press(one, "east"); Check(s.BoardText == "" && Open() == "Online", "keyboard on the screen: back pressed quickly deletes to the end and neither closes it nor leaves the page");
            Step(1); Press(one, "east"); Check(s.BoardText == null && Open() == "Online" && s.GetSetting("name") == "ab", "keyboard on the screen: back on the empty box closes it, and the name is as it was (" + s.GetSetting("name") + ")");
            s.ChangeSetting("name", name);

            // Controls in a very narrow window: the opened sticks are painted (their size was clamped between 40 and less than 40)
            With(one); window.Width = 400; window.Height = 900; Step(); s.Activate("tab:" + Tab("Controls")); Step(); Set("_sideColumn", false); Step();
            string narrow = ""; try { s.Activate("sticks:open"); Step(); Step(); } catch (Exception e) { narrow = e.GetBaseException().Message; }
            window.Width = 1280; window.Height = 720; Step();
            Check(narrow == "", "Controls at 400 pixels wide: the opened sticks are painted " + narrow);

            // Mods: one of the buttons over the list is chosen, the last mod goes (removed outside the launcher), and for a controller that bar is then empty
            With(one); s.Navigate("mods"); Step(); Set("_modBar", "modshow:" + Get("_modShow")); Step();
            string empty = ""; try { Press(one, "dpleft"); Press(one, "dpright"); Press(one, "dpdown"); Press(one, "dpup"); } catch (Exception e) { empty = e.GetBaseException().Message; }
            Check(empty == "", "Mods without a mod while a button over the list is chosen, a controller's arrows: nothing is thrown " + empty);

            // News without a post (none arrived yet, or no connection): a trigger's jump has nowhere to go
            With(one); s.Activate("nav:news"); Step(); Set("_news", new List<Notice>()); Step();
            string none = ""; try { Press(one, "righttrigger"); Press(one, "lefttrigger"); } catch (Exception e) { none = e.GetBaseException().Message; }
            Check(none == "", "News without a post, a trigger: nothing is thrown " + none);

            // Controls with a button's box chosen, in low and wide windows: the line from the box to the button on the drawing is painted
            With(one); window.Width = 1280; window.Height = 720; Step(); s.Activate("tab:" + Tab("Controls")); Step(); Set("_sideColumn", false); Step();
            string low = "";
            foreach (var (w, h) in new[] { (3000, 400), (2400, 300), (1600, 420), (1280, 360), (1100, 300), (1920, 1080) })
                foreach (string way in new[] { "dpdown", "dpright", "dpdown", "dpleft" })
                    try { window.Width = w; window.Height = h; Step(); Press(one, way); Step(); } catch (Exception e) { low = w + "x" + h + ", " + Get("_remapFocus") + ": " + e.GetBaseException().Message; }
            window.Width = 1280; window.Height = 720; Step();
            Check(low == "", "Controls in low and wide windows with a box chosen: every frame is painted " + low);

            // two controllers: the one whose slider is held is unplugged, and the other one's back button must not write into its own section
            File.WriteAllText(ini, "[general]\nkeyboard_player = 0\n");
            With(one, two); s.Activate("tab:" + Tab("Controls")); Step(); Set("_sideColumn", false); Step(); Step();
            Check(s.OnPadPage && s.Sticks?.Selected?.Id == one.Id, "(Controls shows the first controller: " + s.Sticks?.Selected?.Name + ")");
            s.Sticks!.SetDeadzone(0, 20); s.Activate("sticks:open"); Step(); Set("_keys", true); Set("_remapFocus", "sticks:dz:0"); Step();
            Press(one, "south"); Check(Get("_editRow") as string == "sticks:dz:0", "(the first controller's dead zone is held)");
            pads.List.Remove(one); var gone = System.Diagnostics.Stopwatch.StartNew(); for (int i = 0; i < 90 || gone.ElapsedMilliseconds < 1300; i++) Step();   // (that page looks for controllers once in a real second)
            Check(s.Sticks.Selected?.Id != one.Id, "(the first controller is gone)");
            int before = s.Sticks.Selected == null ? -1 : s.Sticks.Deadzone[0];
            Press(two, "east"); Press(two, "dpright"); Press(two, "dpright");
            Check(s.Sticks.Selected == null || s.Sticks.Deadzone[0] == before, $"the held controller unplugged: back and Right leave the other controller's dead zone alone ({before} -> {(s.Sticks.Selected == null ? -1 : s.Sticks.Deadzone[0])})");
            Check(Get("_editRow") == null, "and nothing is held any more");
        }
        finally
        {
            window.Close();
            if (saved != null) File.WriteAllText(ini, saved); else if (File.Exists(ini)) File.Delete(ini);
        }
    }
}
