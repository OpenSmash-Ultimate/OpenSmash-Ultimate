using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The launcher with a controller (PadMenu.cs, PadBoard.cs) and its button pages with the keys: simulated pads, no controller needed.
static class PadMenuChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    internal sealed class FakePads : IPadSource
    {
        public string Problem => "";
        public List<PadDevice> List = new();
        public HashSet<string> Held = new();
        public (int X, int Y) L, R;
        public bool Disposed;
        public IReadOnlyList<PadDevice> Pads() => List.ToList();
        public Dictionary<uint, string[]> HeldBy = new();   // (what another pad than the first holds)
        public ISet<string> Pressed(uint id) => id == List[0].Id ? new HashSet<string>(Held) : new HashSet<string>(HeldBy.GetValueOrDefault(id) ?? []);
        public (int X, int Y) Stick(uint id, bool right) => id != List[0].Id ? (0, 0) : right ? R : L;
        public void Dispose() => Disposed = true;
    }

    // Pads that take their time, as SDL does on Windows, and note which thread asks them.
    sealed class SlowPads : IPadSource
    {
        public readonly HashSet<int> Threads = []; public int Wait; public bool Disposed; public string Problem { get; init; } = "";
        public readonly List<PadDevice> List = [new(7, "Slow pad", "xboxone", "")];
        void Asked() { Threads.Add(Environment.CurrentManagedThreadId); Thread.Sleep(Wait); if (Fail) throw new IOException("unplugged"); }
        public IReadOnlyList<PadDevice> Pads() { Asked(); return List.ToList(); }
        public ISet<string> Pressed(uint id) { Asked(); return new HashSet<string> { "south" }; }
        public (int X, int Y) Stick(uint id, bool right) { Asked(); return right ? (3, 4) : (1, 2); }
        public void Dispose() { Asked(); Disposed = true; } public volatile bool Fail;
    }
    // PadThread.cs: opening a pad does not hold the window up.
    static void OwnThread()
    {
        SlowPads slow = new(); using var go = new ManualResetEventSlim();
        var clock = System.Diagnostics.Stopwatch.StartNew(); double Took() { double ms = clock.Elapsed.TotalMilliseconds; clock.Restart(); return ms; }
        var pads = new PadThread(() => { go.Wait(); return slow; });
        Check(pads.Opening && pads.Pads().Count == 0 && pads.Pressed(7).Count == 0, "controllers: while they are being opened there are none, without waiting");
        go.Set(); Check(pads.Problem == "" && !pads.Opening && pads.Pads().Count == 1, "controllers: a page that asks why waits until they are open");
        bool Reads() { for (int i = 0; i < 200; i++) { if (pads.Pressed(7).Contains("south")) return true; Thread.Sleep(5); } return false; }
        Check(Reads() && pads.Stick(7, false) == (1, 2) && pads.Stick(7, true) == (3, 4), "controllers: buttons and both sticks are read");
        slow.List.Add(new(8, "Another", "xboxone", "")); slow.Wait = 600; Took(); var during = pads.Pads(); bool held = pads.Pressed(7).Contains("south"); double took = Took();
        Check(during.Count == 1 && held && took < 400, $"controllers: while another is opened the first answers as it was ({took:0} ms)");
        slow.Wait = 0; int seen = 1; for (int i = 0; i < 400 && seen == 1; i++) { Thread.Sleep(5); seen = pads.Pads().Count; }
        Check(seen == 2, "controllers: then it is there");
        slow.Fail = true; pads.Pads(); Thread.Sleep(20); slow.Fail = false;
        Check(Reads() && pads.Pads().Count == 2, "controllers: an error while they are read neither ends the launcher nor the reading");
        pads.Dispose(); pads.Dispose();
        Check(slow.Disposed && slow.Threads.Count == 1 && !slow.Threads.Contains(Environment.CurrentManagedThreadId), "controllers: opened, read and closed on one thread, closed when Dispose is back");
        using var none = new PadThread(() => new SlowPads { Problem = "not there" }); Check(none.Problem == "not there", "controllers: why there are none is passed on");
        using var broken = new PadThread(() => throw new ArgumentException("x")); Check(broken.Problem.EndsWith("x") && broken.Pads().Count == 0, "controllers: a project folder that is gone is a reason, not a crash");
    }

    public static void Run(string root)
    {
        OwnThread();
        var project = new Project(root, Project.CurrentPlatform);
        if (!project.IsBuilt) { Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic test fixture"); }
        string ini = project.ConfigFile("controllers.ini"); string? saved = File.Exists(ini) ? File.ReadAllText(ini) : null;
        bool side = ClassicSurface.SettingsSide; ClassicSurface.SettingsSide = false;
        var window = new MainWindow([], root, enableBackgroundActions: false);
        try
        {
            window.Show(); window.Width = 1280; window.Height = 720;
            var s = window.Surface; s.FrozenTime = 5;
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            object? Get(string field) => typeof(ClassicSurface).GetField(field, any)!.GetValue(s);
            void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, any)!.SetValue(s, value);
            string Hover() => (string)Get("_hover")!;
            var tabs = ((Array)Get("_settingsTabs")!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
            int Tab(string name) => Array.IndexOf(tabs, name);
            string Open() => (bool)Get("_settingsOpen")! ? tabs[(int)Get("_settingsTab")!] : "";
            string Row() => ((Array)typeof(ClassicSurface).GetMethod("GetVisibleSettings", any)!.Invoke(s, [])!).GetValue((int)Get("_sel")!) is { } r ? (string)r.GetType().GetField("Key")!.GetValue(r)! : "";
            var asked = new List<string>(); s.ActionRequested += id => { asked.Add(id); };

            FakePads pads = new(); PadDevice pro = new(3, "Pro Controller #2", "switchpro", "030000007e0500000920000000006800"), cube = new(4, "GameCube Controller Adapter", "gamecube", "030000007e0500003703000000016800"), xbox = new(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801");
            void Step(double t = 1 / 60.0) { s.FrozenTime += t; s.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } s.Remap?.Poll(); s.PollMenuPads(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
            void Press(string control) { pads.Held.Add(control); Step(); pads.Held.Remove(control); Step(); }
            void Key(PhysicalKey key) { s.Focus(); window.KeyPressQwerty(key, RawInputModifiers.None); Step(); }
            void With(PadDevice pad) { pads = new(); pads.List.Add(pad); s.PadSourceFactory = () => pads; Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", any)!, 2)); typeof(ClassicSurface).GetMethod("DropMenuPads", any)!.Invoke(s, []); s.Navigate("play"); s.Navigate("settings"); Step(); Step(); }

            // each kind of pad: its own confirm and back
            foreach (var (pad, yes, back) in new[] { (pro, "east", "south"), (cube, "south", "west"), (xbox, "south", "east") })
            {
                With(pad);
                Press(yes); Check(Open() != "", $"pad menu, {pad.Type}: confirm opens the chosen tile");
                Press(back); Check(Open() == "" && s.CurrentView == "settings", $"pad menu, {pad.Type}: back returns to the tiles");
                Press(back); Check(s.CurrentView == "play", $"pad menu, {pad.Type}: back on the tiles goes to Play");
            }

            // the stick: one step at once, then again and again while it is held
            With(xbox); ((System.Collections.IDictionary)Get("_rowLast")!).Clear(); s.Activate("tab:" + Tab("Display & Graphics")); Step(); Set("_sel", typeof(ClassicSurface).GetMethod("SectionStart", any)!.Invoke(s, [Tab("Display & Graphics")])); Step();   // (from the top: the page comes back on the row used last, and Up goes round, so that a number of presses may end anywhere)
            int first = (int)Get("_sel")!;
            pads.L = (0, 30000); Step(); int one = (int)Get("_sel")!; Check(one > first && one <= first + 2, $"pad menu: the stick moves one row (from {first} to {one})");
            for (int i = 0; i < 12; i++) Step(); Check((int)Get("_sel")! == one, "pad menu: a stick held shortly stays there");
            for (int i = 0; i < 30; i++) Step(); Check((int)Get("_sel")! > one + 1, "pad menu: held on, it goes on");
            pads.L = (0, 0); Step(); Press("dpup");
            Press("righttrigger"); string next = Open(); Press("lefttrigger");
            Check(next != "Display & Graphics" && Open() == "Display & Graphics", "pad menu: the triggers go to the next page and back");
            var pages = new HashSet<string>(); for (int i = 0; i < 12; i++) Press("lefttrigger"); for (int i = 0; i < 12; i++) { pages.Add(Open()); Press("righttrigger"); }
            Check(pages.SetEquals(tabs), "pad menu: they reach every page: " + string.Join(", ", pages));

            // rows: a switch or choice, the slider, a list
            s.Activate("tab:" + Tab("Game")); Step(); for (int i = 0; i < 12; i++) Press("dpup"); for (int i = 0; i < 12 && Row() != "volume"; i++) Press("dpdown");
            string volume = s.GetSetting("volume"); Press("dpleft"); Press("dpright"); Check(Row() == "volume" && s.GetSetting("volume") == volume, "pad menu: the arrows alone leave the volume as it is"); Press("south"); Press("dpleft"); Press("south"); Check(Row() == "volume" && s.GetSetting("volume") != volume, "pad menu: confirm, Left and confirm move it"); s.ChangeSetting("volume", volume);
            s.Activate("tab:" + Tab("Display & Graphics")); Step(); for (int i = 0; i < 14; i++) Press("dpup"); for (int i = 0; i < 14 && Row() != "pacing"; i++) Press("dpdown");
            Press("south"); bool open = (string?)Get("_openDropdownKey") == "pacing"; Press("east");
            Check(open && Get("_openDropdownKey") == null && Open() == "Display & Graphics", "pad menu: confirm opens a list, back only closes the list");
            // (the pages beside this one have their pictures made while nothing moves, Controls' too: that must not let go of a held row)
            for (int i = 0; i < 14 && Row() != "window"; i++) Press("dpup"); s.WipeWhenFrozen = true; Press("south"); for (int i = 0; i < 90; i++) Step();
            Check(Row() == "window" && (string?)Get("_editRow") == "window", "pad menu: a held row is held until it is let go"); Press("east"); s.WipeWhenFrozen = false;

            // a text box: the keyboard on the screen
            s.ChangeSetting("lobby", "auto"); s.Activate("tab:" + Tab("Online")); Step(); for (int i = 0; i < 14; i++) Press("dpup"); for (int i = 0; i < 14 && Row() != "name"; i++) Press("dpdown");
            Check(Row() == "name", "pad menu: Your name is reached"); string name = s.GetSetting("name");
            Press("south"); Check(s.BoardText == name && Hover() == "key:q", "pad board: confirm on Your name opens it with the name");
            for (int i = 0; i < 70 && s.BoardText != ""; i++) Press("east"); Check(s.BoardText == "", "pad board: back takes letters away and the keyboard stays");   // (one more on the empty box closes it: PadFaultChecks.cs)
            Press("south"); Press("dpright"); Press("south"); Press("dpdown"); Press("south"); Press("leftshoulder"); Press("south"); Press("north"); Press("south");
            Check(s.BoardText == "qwsS S", "pad board: letters, capitals and a space: " + s.BoardText);
            Press("start"); Check(s.BoardText == null && s.GetSetting("name") == "qwsS S", "pad board: the start button is done and saves");
            Press("south"); s.Activate("key:delete"); Key(PhysicalKey.Escape); Check(s.BoardText == null && s.GetSetting("name") == "qwsS S", "pad board: Esc leaves the name as it was");
            s.ChangeSetting("name", name);

            // Update and Storage: buttons, with a pad and with the keys
            foreach (bool withPad in new[] { true, false })
            {
                void Go(string pad, PhysicalKey key) { if (withPad) Press(pad); else Key(key); }
                string by = withPad ? "pad" : "keys";
                s.Navigate("play"); s.Navigate("settings"); Step();
                s.SetUpdateResult("available", "", "", "", 2); s.Activate("tab:" + Tab("Update")); asked.Clear(); Step();
                Go("dpup", PhysicalKey.ArrowUp); Go("south", PhysicalKey.Enter);
                for (int i = 0; i < 4 && Hover() != "update:build"; i++) { Go("dpup", PhysicalKey.ArrowUp); if (Hover() != "update:build") Go("dpleft", PhysicalKey.ArrowLeft); }
                Check(Open() == "Update" && Hover() == "update:build", $"{by}: Update: every button is reached: {Open()} {Hover()}");
                asked.Clear(); Go("south", PhysicalKey.Enter); Check(asked.SequenceEqual(["update:build"]), $"{by}: Update: confirm presses the chosen button");
                s.SaveDiskSupported = true; s.SetStorageResult("dump: x"); s.Activate("tab:" + Tab("Storage")); Step(); bool was = s.SaveDiskOn;
                Go("dpdown", PhysicalKey.ArrowDown); while (Hover() != "storage:save_disk") Go("dpup", PhysicalKey.ArrowUp);
                void Turn() { Go("south", PhysicalKey.Enter); Go(s.SaveDiskOn ? "dpleft" : "dpright", s.SaveDiskOn ? PhysicalKey.ArrowLeft : PhysicalKey.ArrowRight); }
                Go("dpright", PhysicalKey.ArrowRight); while (Hover() != "storage:save_disk") Go("dpup", PhysicalKey.ArrowUp); Check(s.SaveDiskOn == was, $"{by}: Storage: an arrow alone does not switch Save disk space");
                Turn(); Go("dpdown", PhysicalKey.ArrowDown); Check(Hover() == "storage:save_disk" && s.SaveDiskOn == was, $"{by}: Storage: it is held, and nothing is written yet"); Go("east", PhysicalKey.Escape); Check(s.SaveDiskOn == was && Open() == "Storage", $"{by}: Storage: back leaves Save disk space as it was");
                Turn(); Go("south", PhysicalKey.Enter); Check(s.SaveDiskOn != was, $"{by}: Storage: Save disk space is switched"); Turn(); Go("south", PhysicalKey.Enter); Check(s.SaveDiskOn == was, $"{by}: Storage: and back");
                Go("dpdown", PhysicalKey.ArrowDown); string at = Hover(); if (at != "storage:move") Go("dpright", PhysicalKey.ArrowRight);
                if (Hover() != "storage:move") Go("dpdown", PhysicalKey.ArrowDown);
                asked.Clear(); Go("south", PhysicalKey.Enter); Check(at.StartsWith("storage:") && asked.SequenceEqual(["storage:move"]), $"{by}: Storage: the main button is reached: {string.Join(',', asked)}");
                // a question over the page
                int yes = 0; s.Confirm("Question", "Text", () => yes++); Step();
                Check(Hover() == "modal:no", $"{by}: a question starts on its way out");
                Go("south", PhysicalKey.Enter); Check(yes == 0 && !s.HasPrompt, $"{by}: confirm there answers no");
                s.Confirm("Question", "Text", () => yes++); Step(); Go("dpright", PhysicalKey.ArrowRight); Go("south", PhysicalKey.Enter); Check(yes == 1 && !s.HasPrompt, $"{by}: Right, then confirm answers yes");
                s.Confirm("Question", "Text", () => yes++); Step(); Go("east", PhysicalKey.Escape); Check(yes == 1 && !s.HasPrompt && s.CurrentView == "settings", $"{by}: back answers no");
            }

            // the button layout: a button given to another, by the pad alone
            With(pro); s.Activate("tab:" + Tab("Controls")); Step(); Step(); Check(s.OnPadPage && s.Remap?.Selected == pro, "pad menu: Controls is the controller itself"); Check(s.RemapFocus != "", "pad layout: something is chosen at once");
            void To(string id)
            {
                var seen = new HashSet<string>(); var from = new Queue<string>(); from.Enqueue(s.RemapFocus);
                while (from.TryDequeue(out var f)) foreach (string way in new[] { "dpup", "dpdown", "dpleft", "dpright" }) { Set("_remapFocus", f); Press(way); if (seen.Add(s.RemapFocus)) from.Enqueue(s.RemapFocus); }
                Check(seen.Contains(id), "pad layout: reaches " + id); Set("_remapFocus", id); Step();
            }
            // a button that moves nothing in the menus goes to its own box; left and right keep their height across the drawing
            Check(s.RemapFocus == "remap:set:ZL", "pad layout: it opens on the first box at the left (" + s.RemapFocus + ")");
            Press("dpright"); Check(s.RemapFocus == "remap:set:ZR", "pad layout: right of ZL is ZR, across the drawing (" + s.RemapFocus + ")"); Press("dpleft"); Check(s.RemapFocus == "remap:set:ZL", "pad layout: and left of it ZL again");
            Press("rightshoulder"); Check(s.RemapFocus == "remap:set:R" && s.OnPadPage && s.Remap!.Capturing == null, "pad layout: a shoulder goes to its box (" + s.RemapFocus + ")");
            Press("back"); Check(s.RemapFocus == "remap:set:MINUS", "pad layout: the small left button goes to its box");
            Press("west"); Check(s.RemapFocus == "remap:set:Y", "pad layout: the left of the four goes to its box (" + s.RemapFocus + ")"); Press("dpright"); Check(s.RemapFocus == "remap:set:A", "pad layout: one step from there to A");
            Press("leftstick"); Check(s.RemapFocus == "sticks:open" && !(bool)Get("_sticksOpen")!, "pad layout: a stick's click goes to the sticks");
            Press("east"); Check((bool)Get("_sticksOpen")! && s.RemapFocus == "sticks:dz:0", "pad layout: the sticks open on the dead zone (" + s.RemapFocus + ")");
            { var stops = new HashSet<string>(); foreach (string way in new[] { "dpdown", "dpdown", "dpdown", "dpright", "dpdown", "dpdown", "dpdown", "dpup", "dpup", "dpup", "dpup" }) { Press(way); stops.Add(s.RemapFocus); } Check(!stops.Contains("sticks:done") && stops.Contains("sticks:range:1"), "pad layout: Done is no stop with a controller: back closes the sticks"); }
            Press("south"); Check(!(bool)Get("_sticksOpen")! && s.RemapFocus == "sticks:open", "pad layout: back closes them");
            {   // another controller's button shows that one, until one is picked from the list
                var second = new PadDevice(9, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801"); pads.List.Add(second); typeof(RemapState).GetMethod("Scan", any)!.Invoke(s.Remap, []); Set("_menuScanAt", -1.0); Step();
                pads.HeldBy[second.Id] = ["east"]; Step(); pads.HeldBy.Clear(); Step();
                Check(s.Remap!.Selected == second && s.OnPadPage && s.Remap.Capturing == null, "pad layout: a press on another controller shows that one, and does nothing else");
                Press("dpup"); Press("dpup"); Press("dpup"); Press("dpup"); Press("dpup"); Check(s.RemapFocus == "remap:pads", "pad layout: up from the top is the list of controllers (" + s.RemapFocus + ")");
                Check(s.Remap.Selected == pro, "pad layout: the first one's own press shows it again");
                Press("east"); Press("dpdown"); Press("east"); Check(s.Remap.Selected == second && !(bool)Get("_padsOpen")!, "pad layout: the other one picked from the list, with the first");
                Press("back"); Check(s.Remap.Selected == second && s.OnPadPage, "pad layout: once picked, the first one's buttons leave it");
                pads.List.Remove(second); typeof(RemapState).GetMethod("Scan", any)!.Invoke(s.Remap, []); Set("_menuScanAt", -1.0); Step();
            }
            To("remap:set:X"); Press("east");
            Check(s.Remap!.Capturing == "X", "pad layout: confirm waits for a button");
            Press("south"); Step();
            Check(s.Remap.Capturing == null && s.OnPadPage && File.ReadAllText(ini).Contains("X = south"), "pad layout: the back button can be the answer and does not leave the page");
            foreach (var (at, way, to) in new[] { ("UP", "dpdown", "DOWN"), ("DOWN", "dpup", "UP"), ("UP", "dpleft", "LEFT"), ("UP", "dpright", "RIGHT"), ("DOWN", "dpleft", "LEFT"), ("DOWN", "dpright", "RIGHT"), ("LEFT", "dpup", "UP"), ("LEFT", "dpdown", "DOWN"), ("LEFT", "dpright", "RIGHT"), ("RIGHT", "dpleft", "LEFT"), ("RIGHT", "dpup", "UP"), ("RIGHT", "dpdown", "DOWN") })
            { Set("_remapFocus", "remap:set:" + at); Press(way); Check(s.RemapFocus == "remap:set:" + to, $"pad layout: {way} from the D-pad's {at}: {to} ({s.RemapFocus})"); }
            foreach (string id in new[] { "remap:set:UP", "remap:set:DOWN", "remap:set:LEFT", "remap:set:RIGHT", "remap:set:ZL", "remap:set:MINUS", "remap:set:PLUS", "sticks:open" }) To(id);   // (Reset all and the file are no stops with a controller: Start resets)
            // (the sticks: pressed to open, a slider pressed to change)
            Press("east"); Check(s.RemapFocus == "sticks:dz:0", "pad layout: confirm opens the sticks (" + s.RemapFocus + ")");
            foreach (string id in new[] { "remap:set:RSTICK", "sticks:calibrate:0", "sticks:calibrate:1", "sticks:range:1", "remap:set:LSTICK" }) To(id);
            To("sticks:dz:0"); int dz = s.Sticks!.Deadzone[0]; Press("dpright"); Check(s.Sticks.Deadzone[0] == dz && s.RemapFocus != "sticks:dz:0", "pad layout: Right goes past a slider that was not pressed (" + s.RemapFocus + ")");
            Set("_remapFocus", "sticks:dz:0"); Press("east"); Press("dpright"); Press("dpright"); Check(s.Sticks.Deadzone[0] == dz + 2 && s.RemapFocus == "sticks:dz:0", "pad layout: pressed, Right moves it");
            Press("dpdown"); Check(s.RemapFocus == "sticks:dz:0", "pad layout: and Down does not leave it"); Press("south"); Check(s.Sticks.Deadzone[0] == dz && s.OnPadPage, "pad layout: back puts it back as it was");
            Press("east"); Press("dpright"); Press("east"); Press("dpdown"); Check(s.Sticks.Deadzone[0] == dz + 1 && s.RemapFocus == "sticks:range:0", "pad layout: confirm keeps it, and Down goes on (" + s.RemapFocus + ")"); Set("_remapFocus", "sticks:dz:0");
            Press("north"); Check(s.Sticks.IsDefault(true, 0), "pad layout: the upper button puts the slider back to its default"); Press("south"); Check(s.RemapFocus == "sticks:open" && s.OnPadPage, "pad layout: back closes the sticks (" + s.RemapFocus + ")");
            Check(!((List<(string Id, System.Drawing.RectangleF)>)Get("_hits")!).Any(h => h.Id.Contains(":clear:")), "pad layout: no Default to walk to");
            To("remap:set:X"); Press("north"); Check(!File.ReadAllText(ini).Contains("X = south") && s.RemapFocus == "remap:set:X" && !s.HasPrompt, "pad layout: and the chosen button");
            s.Remap.Write("X", "south"); s.Remap.Write("A", "north"); Press("start"); Check(s.HasPrompt && Hover() == "modal:no" && File.ReadAllText(ini).Contains("X = south"), "pad layout: start asks before everything is reset");
            Press("south"); Check(!s.HasPrompt && s.OnPadPage && File.ReadAllText(ini).Contains("X = south"), "pad layout: back leaves it as it is");
            Press("start"); Press("dpright"); Press("east"); Check(!s.HasPrompt && s.OnPadPage && !File.ReadAllText(ini).Contains("X = south") && !File.ReadAllText(ini).Contains("A = north"), "pad layout: Reset puts all of it back");
            Set("_remapFocus", "sticks:open"); Press("east"); Set("_remapFocus", "sticks:calibrate:0"); Press("east"); Check(s.Sticks.Measuring, "pad layout: confirm starts a calibration");
            string focus = s.RemapFocus; pads.L = (0, 30000); Step(); Step(); pads.L = (30000, 0); Step(); Check(s.RemapFocus == focus, "pad layout: rolling the stick moves nothing else");
            pads.L = (0, 0); Step(); Press("south"); Check(!s.Sticks!.Measuring && s.OnPadPage, "pad layout: back stops the calibration first");
            Press("south"); Check(s.RemapFocus == "sticks:open", "pad layout: then the sticks"); Press("south"); Check(s.CurrentView == "settings" && Open() == "" && s.Remap == null, "pad layout: back returns to the tiles");

            // the Yuzu room page
            s.Navigate("rooms"); Step(); Press("dpup");
            for (int i = 0; i < 8 && Hover() != "rooms:field:0"; i++) Press("dpup"); Check(Hover() == "rooms:field:0", "pad rooms: the server's box is reached");
            Press("east"); Check(s.BoardText != null, "pad rooms: it opens the keyboard"); s.Activate("key:q"); Press("start"); Check(s.RoomField("server").Text!.EndsWith("q") && Hover() == "rooms:field:0", "pad rooms: what is typed goes into the box");
            for (int i = 0; i < 3; i++) Press("dpdown"); Press("dpright"); Press("east"); Check(s.RoomProfile == "yuzu" && s.BoardText == null, "pad rooms: the choices under it are reached (" + Hover() + ")");
            s.RoomField("server").Text = ""; s.Activate("rooms:save"); Step(); Check(s.CurrentView == "rooms" && s.RoomStatus.StartsWith("Enter a server"), "rooms: Save without a server says what is missing");

            // where there is nothing further, the choice leans that way once (Visuals/Feel.cs)
            bool Leans(string way) { double was = (double)Get("_bumpAt")!; Step(.5); Press(way); return (double)Get("_bumpAt")! != was; }
            if (s.BoardText != null) s.Activate("key:cancel"); s.Navigate("settings"); Step(); while (Open() != "") Press("south"); for (int i = 0; i < 4; i++) Press("dpup"); Press("dpleft");
            string leans = string.Join(" ", new[] { "dpup", "dpleft", "dpright", "dpright" }.Select(Leans)); Check(leans == "True True False True", "pad settings: a tile leans at the edge, and only there (" + s.CurrentView + " " + Hover() + " " + leans + ")");
            Press("dpleft"); Press("east"); int top = (int)Get("_sel")!; Check(Open() == "Game" && !Leans("dpup") && (int)Get("_sel")! > top + 1 && !Leans("dpdown") && (int)Get("_sel")! == top, "pad settings: the rows go round instead, up from the first and down from the last"); Press("dpdown");
            s.ChangeSetting("complete_save", "off");   // (with it on, the row under it is grey: RowStateChecks.cs)
            for (int i = 0; i < 9 && Row() != "unlock_fighters"; i++) Press("dpdown"); Check(Row() == "unlock_fighters" && !Leans("dpdown") && (int)Get("_sel")! == top && !Leans("dpup") && Row() == "unlock_fighters", "pad settings: and round from the last (" + Row() + ")"); string unlocked = s.GetSetting("unlock_fighters"); Check(Leans("dpleft") && Leans("dpright") && s.GetSetting("unlock_fighters") == unlocked, "pad settings: and a switch, which the arrows do not turn"); Press("south");

            // the pages outside Settings
            s.Navigate("play"); Step(); Step();
            Press("south"); Check(s.CurrentView == "play" && (string)Get("_playOpen")! == "", "pad play: back on the panels does nothing");
            Press("east"); Check((string)Get("_playOpen")! != "", "pad play: confirm opens a menu"); for (int i = 0; i < 60; i++) Step();
            Press("south"); Check((string)Get("_playOpen")! == "" && s.CurrentView == "play", "pad play: back closes it");
            Press("dpright"); Check((bool)Get("_keys")!, "pad play: the arrows move there");

            s.Navigate("mods"); Step();
            var held = (System.Collections.IList)Get("_mods")!; var mod = held.GetType().GetGenericArguments()[0]; held.Clear();
            foreach (string n in new[] { "one", "two" }) { var m = Activator.CreateInstance(mod, true)!; foreach (var (field, value) in new (string, object)[] { ("Name", n), ("Title", n), ("Enabled", true) }) mod.GetField(field, any)!.SetValue(m, value); held.Add(m); }
            typeof(ClassicSurface).GetMethod("BuildModLines", any)!.Invoke(s, []); Step();
            for (int i = 0; i < 3; i++) Press("dpup"); Press("dpdown"); Press("dpdown"); asked.Clear(); Press("east"); Check(asked.SequenceEqual(["mods:set"]), "pad mods: confirm turns the chosen mod on or off: " + string.Join(", ", asked));
            asked.Clear(); Press("north"); Check(asked.SequenceEqual(["act:remove"]), "pad mods: the upper button removes it: " + string.Join(", ", asked)); 
            Press("dpleft"); Press("dpleft"); var hits = ((List<(string Id, System.Drawing.RectangleF R)>)Get("_hits")!).Select(h => h.Id).ToArray();
            Check((string)Get("_modPart")! == "" && !hits.Any(h => h.StartsWith("modremove:") || h.StartsWith("modfolder:")) && Leans("dpleft"), "pad mods: a mod's row has no x and no folder to stop at (" + Get("_modPart") + ")");
            Press("dpup"); string bar = (string)Get("_modBar")!; asked.Clear(); if (bar == "") { Press("dpup"); bar = (string)Get("_modBar")!; } Press("north"); Check(bar != "" && asked.Count == 0, "pad mods: over the list the upper button removes nothing (" + bar + ")");
            Press("dpdown"); s.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Left, Source = s }); Step(); hits = ((List<(string Id, System.Drawing.RectangleF R)>)Get("_hits")!).Select(h => h.Id).ToArray();
            Check((string)Get("_modPart")! == "remove" && hits.Any(h => h.StartsWith("modremove:")) && hits.Any(h => h.StartsWith("modfolder:")), "pad mods: the keyboard still has both (" + Get("_modPart") + ")");
            asked.Clear(); Press("dpdown"); Press("east"); Check((string)Get("_modPart")! == "" && !asked.Contains("act:remove"), "pad mods: back on a controller, confirm switches and does not remove: " + string.Join(", ", asked));
            s.Navigate("mods"); Step();
            s.ShowSharePrompt(); Step(); Step(); Check(Hover() == "share_prompt:copy", "pad mods: the share question starts on its first button (" + Hover() + ")");
            Press("dpdown"); Check(Hover() == "share_prompt:paste", "pad mods: Down goes to the next (" + Hover() + ")"); Press("south"); Check(!s.HasPrompt && s.CurrentView == "mods", "pad mods: back closes it");

            s.Navigate("presets"); Step(); s.Activate("ps:new"); Step(); Check(s.HasPrompt, "pad presets: a new one asks its name");
            for (int i = 0; i < 4 && Hover() != "ps:ask:name"; i++) Press("dpup"); Check(Hover() == "ps:ask:name", "pad presets: the name is reached (" + Hover() + ")");
            Press("east"); string named = s.BoardText ?? ""; Check(named != "", "pad presets: it opens the keyboard"); s.Activate("key:q"); Press("start");
            Check(s.BoardText == null && s.HasPrompt && ((Avalonia.Controls.TextBox)Get("_presetName")!).Text == "q", "pad presets: what is typed takes the place of the suggested name"); Press("south"); Check(!s.HasPrompt && s.CurrentView == "presets", "pad presets: back closes the question");
            s.Activate("ps:new"); Step(); s.Activate("ps:ask:save"); Step(); Step(); int kept = ((LaunchPresets)Get("_presets")!).Presets.Count; string[] Places() => ((List<(string Id, System.Drawing.RectangleF R)>)Get("_hits")!).Select(h => h.Id).ToArray();
            Check(kept == 1 && !Places().Contains("ps:delete") && Places().Contains("ps:rename"), "pad presets: no Delete to walk to");
            Press("dpright"); Press("north"); Check(!((string)Get("_presetFocus")!).StartsWith("ps:sel:") && !s.HasPrompt, "pad presets: the upper button deletes nothing beside the list (" + Get("_presetFocus") + ")");
            for (int i = 0; i < 4 && !((string)Get("_presetFocus")!).StartsWith("ps:sel:"); i++) Press("dpleft");
            Press("north"); Step(); Check(s.HasPrompt && Hover() == "modal:no" && ((LaunchPresets)Get("_presets")!).Presets.Count == 1, "pad presets: on a preset it asks first, starting on Cancel (" + Hover() + ")");
            Press("east"); Check(!s.HasPrompt && ((LaunchPresets)Get("_presets")!).Presets.Count == 1, "pad presets: Cancel keeps it"); Press("north"); Step(); Press("dpright"); Press("east"); Check(!s.HasPrompt && ((LaunchPresets)Get("_presets")!).Presets.Count == 0, "pad presets: Delete deletes it");
            Press("south"); Check(s.CurrentView != "presets", "pad presets: then leaves the page");

            s.Navigate("news"); Step(); Press("dpright"); Press("south"); Check(s.CurrentView == "play", "pad news: back goes to Play");
            s.Navigate("profile"); Step(); Press("dpdown"); string on = Hover(); Check(on.StartsWith("comp:") || on.StartsWith("community:"), "pad profile: Down chooses a button (" + on + ")"); Press("south"); Check(s.CurrentView == "play", "pad profile: back goes to Play");
            Check((int)Get("_used")! == 2, "pad menu: the signs stay the pad's from page to page");

            // the private room's code (PlayRoom.cs)
            s.Navigate("play"); Step(); s.OpenRoomMenu("vanilla"); Step(1); s.Activate("play:room:join"); Step(1);
            Press("dpup"); Press("east"); Check(s.BoardText == "", "pad room: confirm on the code opens the keyboard, not the question of a wrong code");
            Check(Hover() == "key:0", "pad room: with the letters a code has, the first one chosen (" + Hover() + ")");
            s.Activate("key:z"); Check(s.BoardText == "", "pad room: the first letter is 0 to 7");
            foreach (char c in "3z00003f4") s.Activate("key:" + c); Step(); Press("start"); Check(s.BoardText == null && s.RoomCode == "3Z00003F4" && (int)Get("_sel")! == 0, "pad room: a part of a code can wait (" + s.RoomCode + ")");
            Press("east"); Check(s.BoardText == "3Z00003F4", "pad room: the keyboard goes on from there"); s.Activate("key:3"); Step(); Check(Hover() == "key:done", "pad room: the last letter leads to Done (" + Hover() + ")");
            Press("east"); Check(s.BoardText == null && s.RoomCode == "3Z000-03F43" && (int)Get("_sel")! == 2, "pad room: what is typed is the code, and Join is next (" + s.RoomCode + ")");
            Press("dpup"); Press("east"); Press("south"); s.Activate("key:4"); Press("start"); Check(s.RoomCode == "3Z000-03F44", "pad room: and changes it (" + s.RoomCode + ")");
            Press("dpup"); Press("east"); s.Activate("key:5"); Check(s.BoardText == "5", "pad room: over a whole code a new one begins (" + s.BoardText + ")"); s.Activate("key:cancel"); Check(s.RoomCode == "3Z000-03F44", "pad room: Cancel leaves the code as it was");
            Press("south"); Check((string)Get("_playOpen")! == "vanilla/room", "pad room: back goes up a menu"); s.Navigate("play"); Step();

            // the pads are free while a game runs
            s.GameRunning = true; Step(); Check(pads.Disposed, "pad menu: closed while a game runs"); s.GameRunning = false; pads.Disposed = false; Step(); Step();

            // Settings with the categories in a column (SettingsColumn.cs); all before this is with the tiles (OPENSMASH_SETTINGS=tiles)
            ClassicSurface.SettingsSide = true;
            try
            {
                With(pro); bool Column() => (bool)Get("_sideColumn")!;
                Check(Open() != "" && Column(), "column: Settings opens on it, with a category's options beside it");
                for (int i = 0; i < tabs.Length; i++) Press("dpup");
                Check(Open() == tabs[0] && s.CurrentView == "settings", "column: up stops at the first category");
                foreach (string tab in tabs.Skip(1)) { Press("dpdown"); Check(Open() == tab && Column(), "column: down shows " + tab); }
                s.Activate("tab:" + Tab("Display & Graphics")); Step(); Press("dpright"); string at = Row();
                Check(!Column() && Open() == "Display & Graphics", "column: right goes to the options"); Press("dpdown"); Check(Row() != at && !Column(), "column: down goes through them");
                Press("dpleft"); Check(Column() && Open() == "Display & Graphics", "column: left on a list goes back to the column");
                BackToTheCategories();
                Press("east"); Press("south"); Check(Column() && s.CurrentView == "settings", "column: back leaves the options first"); Press("south"); Check(s.CurrentView == "play", "column: then Settings");
                With(pro); s.Activate("tab:" + Tab("Storage")); Step(); Check(Hover() == "", "column: Storage's buttons wait"); Press("dpright"); Step(); Check(Hover().StartsWith("storage:"), "column: right goes to them");
                With(pro); s.Activate("tab:" + Tab("Controls")); Step(); Check(s.OnPadPage && Column() && s.Remap?.Selected == pro, "column: Controls shows the controller beside the categories");
                Press("dpright"); Check(!Column() && s.RemapFocus.StartsWith("remap:set:"), "column: right goes to it, on its first box (" + s.RemapFocus + ")");
                foreach (string c in new[] { "leftshoulder", "rightshoulder", "lefttrigger", "righttrigger" }) { Press(c); Check(s.OnPadPage && !Column(), "column: " + c + " can be tried without leaving the page"); }
                for (int i = 0; i < 4 && !Column(); i++) Press("dpleft"); Check(Column() && s.OnPadPage, "column: left goes back to the categories");
                Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", any)!, 0)); s.Navigate("play"); s.Navigate("remap"); Step();
                foreach (string c in new[] { "south", "east", "leftshoulder" }) { Press(c); Check(s.OnPadPage && !Column() && (int)Get("_used")! == 0, "column: opened with the mouse, " + c + " only lights up"); }
                Press("dpdown"); string to = s.RemapFocus; Check((int)Get("_used")! == 2 && to != "", "column: a direction goes on with the controller (" + to + ")"); Press("east"); Check(s.Remap!.Capturing != null || ((bool)Get("_sticksOpen")!) || (bool)Get("_padsOpen")!, "column: and confirm presses what is chosen");
                With(pro); s.Activate("tab:" + Tab("Display & Graphics")); Step(); Press("dpright"); Press("righttrigger"); Check(s.CurrentView == "settings" && Open() != "Display & Graphics", "column: a trigger in the options shows the next category");
                With(pro); s.Activate("tab:" + Tab("Display & Graphics")); Step(); Press("dpright"); Press("rightshoulder"); Check(s.CurrentView == "profile", "column: a shoulder in the options goes along the top bar"); s.Navigate("settings"); Step();
                With(pro); Step(); Press("rightshoulder"); Check(s.CurrentView == "profile", "column: and in the column"); With(pro);
                // Left from any row, whatever is chosen on it, is the way back and changes nothing (2026-12-24: it chose the left one of two first)
                void BackToTheCategories()
                {
                    string page = Open(); var rows = ((Array)Get("_settings")!).Cast<object>().ToArray(); T Of<T>(object row, string name) => (T)row.GetType().GetField(name)!.GetValue(row)!;
                    int switches = 0, choices = 0; s.ChangeSetting("lobby", "auto");
                    foreach (string tab in tabs.Where(t => t is not ("Controls" or "Update" or "DLC" or "Storage")))
                        foreach (bool byPad in new[] { true, false })
                        {
                            void Go(string pad, PhysicalKey key) { if (byPad) Press(pad); else Key(key); }
                            ((System.Collections.IDictionary)Get("_rowLast")!).Clear(); s.Activate("tab:" + Tab(tab)); Step(); if (!Column()) Press("south"); Press("dpright"); int first = (int)Get("_sel")!, n = 0;
                            while (true)
                            {
                                string key = Row(); var row = rows.First(r => Of<string>(r, "Key") == key); var values = Of<string[]>(row, "Values"); string kept = s.GetSetting(key);
                                bool pills = ((HashSet<string>)Get("_pillRows")!).Contains(key), onOff = (bool)typeof(ClassicSurface).GetMethod("IsSwitch", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [row])!;
                                if (onOff) { switches++; if (Of<bool>(row, "Slider") || Of<string?>(row, "Action") != null) throw new Exception("FAIL " + key); if (pills) Array.Reverse(values = (string[])values.Clone()); }   // (Off is at the left)
                                bool level = Of<bool>(row, "Slider");
                                if (pills || level)
                                {   // (held by the confirm: back puts it back, the confirm again keeps it)
                                    if (pills) choices++; if (level) { s.ChangeSetting(key, "5"); kept = "5"; values = ["0", "5"]; } string far = kept == values[0] ? values[^1] : values[0]; int steps = values.Length;
                                    void Far() { Go("east", PhysicalKey.Enter); for (int i = 0; i < steps; i++) Go(kept == values[0] ? "dpright" : "dpleft", kept == values[0] ? PhysicalKey.ArrowRight : PhysicalKey.ArrowLeft); Go("dpdown", PhysicalKey.ArrowDown); }
                                    Go("dpright", PhysicalKey.ArrowRight); if (s.GetSetting(key) != kept || Column()) throw new Exception("FAIL Right alone changes " + key);
                                    Far(); if (Row() != key || Column() || s.GetSetting(key) != kept) throw new Exception("FAIL " + key + " is not held");
                                    Go("south", PhysicalKey.Escape); if (Row() != key || Column() || s.GetSetting(key) != kept) throw new Exception("FAIL back does not put back " + key);
                                    Far(); Go("east", PhysicalKey.Enter); if (Row() != key || Column() || s.GetSetting(key) != far) throw new Exception($"FAIL {key} is {s.GetSetting(key)}, not {far}");
                                }
                                string now = s.GetSetting(key); Go("dpleft", PhysicalKey.ArrowLeft);
                                if (!Column() || Open() != tab || s.GetSetting(key) != now) throw new Exception($"FAIL Left on {key} ({(byPad ? "pad" : "keys")}): {now} is {s.GetSetting(key)}, on the categories: {Column()}");
                                if (values.Length > 0) s.ChangeSetting(key, level ? volume : kept);
                                Press("dpright"); n++; if (Row() != key) throw new Exception($"FAIL {Row()} is chosen on the way back in, not {key}"); Press("dpdown"); if ((int)Get("_sel")! < first + n) break;
                            }
                            Press("dpleft");
                        }
                    Check(switches >= 10 && choices >= 2, $"column: Left goes back from every row and changes none, by pad and keys ({switches} On or Off, {choices} with choices)");
                    s.Activate("tab:" + Tab(page)); Step(); if (!Column()) Press("south");
                }
                // the pointer: a category shows its options while it is on it, and the options keep them
                void Point(string id) { var r = ((System.Collections.IEnumerable)Get("_hits")!).Cast<(string Id, System.Drawing.RectangleF R)>().Last(h => h.Id == id).R; window.MouseMove(new Avalonia.Point(r.X + r.Width / 2, r.Y + r.Height / 2)); Step(); Step(); }
                Point("tab:" + Tab("Online")); Check(Open() == "Online" && Column(), "column: a category that is pointed at shows its options");
                Point("tab:" + Tab("Display & Graphics")); Check(Open() == "Display & Graphics", "column: and the next one its own");
                Point("set:" + Array.FindIndex(((Array)Get("_settings")!).Cast<object>().ToArray(), r => (string)r.GetType().GetField("Key")!.GetValue(r)! == "pacing")); Check(Open() == "Display & Graphics" && Row() == "pacing" && !Column(), "column: the options keep the category");
                // a name being typed: another category under the pointer neither ends the launcher nor takes the page away
                Point("tab:" + Tab("Online")); s.Activate("set:" + Array.FindIndex(((Array)Get("_settings")!).Cast<object>().ToArray(), r => (string)r.GetType().GetField("Key")!.GetValue(r)! == "name")); Step();
                Check((string?)Get("_editingKey") == "name", "column: a name is typed in its row");
                Point("tab:" + Tab("Privacy")); Check(Open() == "Online" && (string?)Get("_editingKey") == "name", "column: a category that is pointed at waits while a name is typed");
                s.Activate("tab:" + Tab("Privacy")); Step(); Check(Open() == "Privacy" && Get("_editingKey") == null, "column: a click on it ends the typing and shows it");
            }
            finally { ClassicSurface.SettingsSide = side; }
        }
        finally { window.Close(); if (saved == null) File.Delete(ini); else File.WriteAllText(ini, saved); }
    }
}
