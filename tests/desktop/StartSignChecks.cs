using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The yellow button of a box and of a page's corner: with a controller Start presses it, and it has Start's sign on it exactly then
// (StartPress in PadSigns.cs). A plain question has none, and Start answers none.
static class StartSignChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL start sign: " + what); Console.WriteLine("PASS start sign: " + what); }

    sealed class Hands : IPadSource
    {
        public string Problem => ""; public List<PadDevice> List = []; public HashSet<string> Held = [];
        public IReadOnlyList<PadDevice> Pads() => List.ToList();
        public ISet<string> Pressed(uint id) => new HashSet<string>(Held);
        public void Dispose() { }
    }
    static readonly PadDevice[] Kinds = [new(1, "Pro Controller", "switchpro", "pro"), new(2, "Joy-Con (L)", "joyconleft", "joy"), new(3, "GameCube Controller Adapter", "gamecube", "cube"), new(4, "XInput Controller #1", "xbox360", "x360"), new(5, "DualSense", "ps5", "five")];

    /// <param name="pictures">a folder for a picture of every place, or null</param>
    public static void Run(string temporary, string? pictures = null)
    {
        string root = Path.Combine(temporary, "start-sign"), folders = Path.Combine(root, "shared");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "shared" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "data_location.py"), "import time\ntime.sleep(1)\nprint('dump: made-up')\n");   // (slow, as Python can be to start on Windows)
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), ""); File.WriteAllText(Path.Combine(folders, "one.json"), "{}");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        window.Show(); var s = window.Surface; s.FrozenTime = 50; string language = UiLocale.Preference; var pads = new Hands();
        void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        void Step(double later = .3) { s.FrozenTime += later; s.PollMenuPads(); s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using var _ = window.CaptureRenderedFrame(); }
        void Press(string control) { pads.Held.Add(control); Step(.02); pads.Held.Clear(); Step(.02); }
        // 0: the mouse, 1: the keys, 2: a controller
        void Use(int what, PadDevice? pad = null) { pads.List.Clear(); if (pad != null) pads.List.Add(pad); Set("_menuScanAt", -1d); Set("_usedPad", pad); Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", Any)!, what)); Set("_keys", what > 0); Step(); }
        var asked = new List<string>();
        try
        {
            s.PadSourceFactory = () => pads; typeof(ClassicSurface).GetMethod("DropMenuPads", Any)!.Invoke(s, null);
            // (what a press asks of the window is only written down: nothing is downloaded or moved here)
            typeof(ClassicSurface).GetField("ActionRequested", Any)!.SetValue(s, null); s.ActionRequested += asked.Add;
            s.SetMods("{\"mods\":[{\"name\":\"one\",\"title\":\"One\",\"enabled\":true},{\"name\":\"two\",\"title\":\"Two\",\"enabled\":false}]}");
            LaunchPresets Sets() => (LaunchPresets)Get("_presets")!;
            void Close() { Set("_board", null); Set("_modalShown", null); Set("_presetAsk", ""); Set("_folders", null); Set("_newModsPrompt", false); Set("_checkModsPrompt", false); s.Navigate("play"); Step(); asked.Clear(); }
            void Settings(string page) { s.Navigate("settings"); Step(); var tabs = (System.Collections.IList)Get("_settingsTabs")!; for (int i = 0; i < tabs.Count; i++) if ((string)tabs[i]!.GetType().GetField("Name", Any)!.GetValue(tabs[i])! == page) s.Activate("tab:" + i); }
            void Named(string name) { s.Navigate("presets"); Step(); s.Activate("ps:new"); Set("_board", null); Step(); ((Avalonia.Controls.TextBox)Get("_presetName")!).Text = name; }
            // (Storage asks a program where the folders are, and its button is grey until that has answered)
            void Found() { Step(.01); for (var most = System.Diagnostics.Stopwatch.StartNew(); ((string)Get("_storageText")! == "" || (bool)Get("_storageBusy")!) && most.Elapsed.TotalSeconds < 60;) { Thread.Sleep(20); Step(.01); } }
            Task<string[]>? chosen = null;

            (string Name, string Button, bool Told, Action Open, Func<bool> Done)[] places =
            [
                ("the name of a new preset", "ps:ask:save", true, () => Named("Friday"), () => !s.HasPrompt && Sets().Presets.Any(p => p.Name == "Friday")),
                ("the mods to add to it", "ps:ask:add", true, () => { if (Sets().Presets.Count == 0) Sets().Add("Friday", [], null); s.Navigate("presets"); Step(); s.Activate("ps:sel:" + Sets().Presets[0].Id); Sets().Presets[0].Mods.Clear(); s.Activate("ps:add"); Step(); ((HashSet<string>)Get("_pickOn")!).Add("two"); }, () => !s.HasPrompt && Sets().Presets[0].Mods.Count > 0),
                ("a list of files", "folder:use", true, () => { s.Navigate("mods"); chosen = s.ChooseFiles("Install shared mods", [".json"], true, folders); for (int i = 0; i < 40 && Rows() == 0; i++) { Thread.Sleep(10); Step(); } s.Activate("folder:row:0"); }, () => chosen!.IsCompleted && chosen.Result.Length == 1),
                ("the game files that were found", "modal:yes", false, () => s.ShowFileCheck(System.Text.Json.JsonDocument.Parse("{\"summary\":[\"the game (base): 1.0.0 - program in made-up.nsp (part)\"],\"program\":{}}").RootElement), () => !s.HasPrompt),
                ("mods that are new in the folder", "newmods:build", true, () => { _ = s.ShowNewMods(["One", "Two"]); }, () => !(bool)Get("_newModsPrompt")!),
                ("the updates of mods", "check_prompt:install", true, () => { s.ShowModCheck("One", [("1", "2", "One")]); }, () => asked.Contains("mods:update")),
                ("a Yuzu room", "rooms:connect", false, () => s.Navigate("rooms"), () => asked.Count > 0 || (bool)Get("_roomError")!),
                ("DLC", "dlc:files", false, () => Settings("DLC"), () => asked.Contains("dlc:files")),
                ("Storage", "storage:move", false, () => { Settings("Storage"); Found(); }, () => asked.Contains("storage:move")),
                ("Update", "update:check", false, () => Settings("Update"), () => asked.Contains("update:check")),
                ("the pages of setup", "act:install", false, () => s.Navigate("setup"), () => (string)Get("_setupNeed")! != ""),
            ];
            int Rows() => Get("_folders") is { } f ? ((System.Collections.ICollection)f.GetType().GetField("Rows", Any)!.GetValue(f)!).Count : 0;

            if (pictures != null) Directory.CreateDirectory(pictures);
            foreach (var (name, button, told, open, done) in places)
            {
                Close(); Use(2, Kinds[3]); open(); Step(1); Step(1); int drawn = 0;
                foreach (var pad in Kinds)
                {
                    Use(2, pad); Step(1); if (s.StartPainted != button) throw new Exception($"FAIL start sign: {name} with {pad.Name}: it is on \"{s.StartPainted}\""); drawn++;
                    if (s.Hints().Any(h => h.Signs.Any(t => t.Control is "start" or "back")) != told) throw new Exception($"FAIL start sign: {name} with {pad.Name}: the help bar says otherwise");
                }
                foreach (string code in UiLocale.Codes.Skip(1)) foreach (var (w, h) in new[] { (640, 360), (700, 900), (1280, 720) })
                {
                    UiLocale.Select(code); (window.Width, window.Height) = (w, h); Step(1); if (s.StartPainted != button) throw new Exception($"FAIL start sign: {name} at {w} x {h} in {code}: none"); drawn++;
                    if (pictures != null) { Step(1); using var frame = window.CaptureRenderedFrame(); frame!.Save(Path.Combine(pictures, $"{button.Replace(':', '-')}-{w}-{code}.png")); }
                }
                UiLocale.Select("en"); (window.Width, window.Height) = (1280, 720);
                Use(1); if (s.StartPainted != "") throw new Exception($"FAIL start sign: {name}: it stays for the keyboard");
                Use(0); if (s.StartPainted != "") throw new Exception($"FAIL start sign: {name}: it stays for the mouse");
                Use(2, Kinds[3]); asked.Clear(); Press("start"); Step(1);
                Check(done(), $"{name}: Start presses {button}, which has its sign on it with every controller, in every language and window ({drawn}), and none for the mouse or the keyboard");
            }

            // where it does nothing there is no sign, and nothing happens
            Close(); Use(2, Kinds[3]); int had = Sets().Presets.Count; Named(" "); Step(1); Press("start"); Check(s.StartPainted == "" && (string)Get("_presetAsk")! == "new" && Sets().Presets.Count == had, "a preset without a name: Save is grey, without the sign, and Start is refused");
            Close(); s.Confirm("Remove these mods?", "The files are deleted.", () => asked.Add("yes"), "Remove"); Step(1); Press("start"); Check(s.StartPainted == "" && s.HasPrompt && asked.Count == 0, "a plain question has no sign, and Start does not answer it");
            Close(); Press("start"); Check(s.HasPrompt, "on Play, Start asks whether to close"); Press("start"); Check(s.HasPrompt && !asked.Contains("close"), "and pressed twice it closes nothing");
            Close(); Settings("DLC"); Step(1); s.Navigate("news"); pads.Held.Add("start"); s.PollMenuPads(); pads.Held.Clear(); s.FrozenTime += .02; s.PollMenuPads(); Check(!asked.Contains("dlc:files"), "Start on a page that is not painted yet does not press the one of the page before");
            Close(); Settings("Storage"); Found(); Set("_storageBusy", true); Step(1); Press("start"); Check(s.StartPainted == "" && !asked.Contains("storage:move"), "Storage while it looks for the folders: its button is grey, without the sign, and Start moves nothing");
            Set("_storageBusy", false); Step(1); Check(s.StartPainted == "storage:move", "and has the sign as soon as they are found");
            // a name typed on the keyboard of the screen, and saved: Start twice
            Close(); s.Navigate("presets"); Step(); s.Activate("ps:new"); Step(); ((Avalonia.Controls.TextBox)Get("_presetName")!).Text = ""; Step(); Set("_hover", "ps:ask:name"); Press("south"); Check(s.BoardText != null, "the name is typed on the keyboard of the screen");
            foreach (char c in "abc") s.Activate("key:" + c); Press("start"); Step(1); Check(s.BoardText == null && s.StartPainted == "ps:ask:save", "Start there is Done, and then Save has the sign"); Press("start"); Step(1); Check(!s.HasPrompt && Sets().Presets.Any(p => p.Name == "abc"), "and the second Start saves it");
        }
        finally { UiLocale.Select(language); s.PadSourceFactory = null; window.Close(); }
    }
}
