using System.Reflection;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// For players who ask their system for less motion (Visuals/Calm.cs) and for those who have the window read to them (Visuals/Readers.cs).
static class AccessChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "access-checks");
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        Motion(root); Keyboard(root); Reader(root, false); Reader(root, true);
    }

    static MainWindow Open(string root, double at)
    {
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        window.Show(); window.Surface.FrozenTime = at; return window;
    }

    static void Motion(string root)
    {
        Check(SystemMotion.PlasmaStill(["[General]", "AnimationDurationFactor=0", "[KDE]", "AnimationDurationFactor=0"]) && !SystemMotion.PlasmaStill(["[KDE]", "AnimationDurationFactor=0.5"]) && !SystemMotion.PlasmaStill(["[General]", "AnimationDurationFactor=0"]), "KDE's animation speed is read from its own part of the file");
        var window = Open(root, 50); var s = window.Surface; s.WipeWhenFrozen = true;   // (the clock stands, and moves are painted all the same)
        try
        {
            s.SetMods("{\"mods\":[{\"name\":\"one\",\"title\":\"One\",\"enabled\":true},{\"name\":\"two\",\"title\":\"Two\",\"enabled\":false}]}");
            byte[] Picture(double later)
            {
                s.FrozenTime += later; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs();
                using var f = window.CaptureRenderedFrame()!; using var m = new MemoryStream(); f.Save(m); m.Position = 0;
                using var all = SkiaSharp.SKBitmap.Decode(m); return all.Bytes[..(all.RowBytes * (all.Height - 60))];   // (without the help line, whose words fade in)
            }
            // how many of the pictures in the third of a second after a change differ from the page an eternity later
            int Moves(Action change) { Picture(9); change(); var way = new[] { Picture(.02), Picture(.08), Picture(.1), Picture(.13) }; var rest = Picture(30); return way.Skip(1).Count(p => !p.SequenceEqual(rest)); }
            (string What, Action Do)[] changes =
            [
                ("Mods opens", () => s.Navigate("mods_home")), ("Your mods opens", () => s.Navigate("mods")), ("Settings opens", () => s.Navigate("settings")), ("Presets opens", () => s.Navigate("presets")), ("Play opens", () => s.Navigate("play")),
                ("a menu of Play opens", () => s.OpenPlayMenu("vanilla")), ("and closes", () => s.OpenPlayMenu("")), ("a question comes", () => s.Confirm("Delete it?", "It can't be undone.", () => { }, "Delete")),
                ("it goes, and a setting gets another value", () => { s.Activate("modal:no"); s.Navigate("settings"); s.Activate("tab:0"); Picture(9); s.ChangeSetting("menu_sounds", s.GetSetting("menu_sounds") == "on" ? "off" : "on"); }),
                ("something is refused", () => s.Refuse(Key.Right)),
            ];
            s.Calm = false; int before = changes.Count(c => Moves(c.Do) > 0); s.Activate("modal:no");
            s.Calm = true;
            foreach (var (what, act) in changes) Check(Moves(act) == 0, "with less motion nothing moves when " + what);
            s.Activate("modal:no");
            Check(before >= 5, $"which does move otherwise ({before} of {changes.Length})");
            Check((float)typeof(ClassicSurface).GetProperty("Breath", Any)!.GetValue(s)! == 0 && (float)typeof(ClassicSurface).GetProperty("Life", Any)!.GetValue(s)! == 0, "nothing breathes or floats then");
        }
        finally { window.Close(); }
    }

    // Without a mouse: a key shows at once where one is, on every page, and Tab leaves nothing behind that can't be seen.
    static void Keyboard(string root)
    {
        var window = Open(root, 50); var s = window.Surface;
        byte[] Picture() { s.FrozenTime += 2; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } s.FrozenTime += 2; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using var f = window.CaptureRenderedFrame()!; using var m = new MemoryStream(); f.Save(m); m.Position = 0; using var all = SkiaSharp.SKBitmap.Decode(m); return all.Bytes[..(all.RowBytes * (all.Height - 60))]; }
        void Press(PhysicalKey key) { window.KeyPressQwerty(key, RawInputModifiers.None); window.KeyReleaseQwerty(key, RawInputModifiers.None); Dispatcher.UIThread.RunJobs(); }
        try
        {
            s.SetMods("{\"mods\":[{\"name\":\"one\",\"title\":\"One\",\"enabled\":true},{\"name\":\"two\",\"title\":\"Two\",\"enabled\":false}]}");
            s.SetNews([.. Enumerable.Range(0, 4).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = "Words." })]);
            (string Page, Action Open)[] pages =
            [
                .. new[] { "play", "mods_home", "mods", "setup_modding", "news", "rooms", "settings" }.Select(v => (v, (Action)(() => s.Navigate(v)))),
                ("a menu of Play", () => { s.Navigate("play"); s.OpenPlayMenu("vanilla"); }), ("the controls", () => { s.Navigate("settings"); s.Activate("tab:2"); }), ("setup", () => s.Navigate("setup")),
                ("a question", () => s.Confirm("Delete it?", "It can't be undone.", () => { }, "Delete")),
            ];
            foreach (var (page, open) in pages)
            {
                open(); s.Focus(); window.MouseMove(new(900, 690)); window.MouseMove(new(904, 690)); var before = Picture();
                bool shown = false; foreach (var key in new[] { PhysicalKey.ArrowDown, PhysicalKey.ArrowRight, PhysicalKey.ArrowLeft }) { Press(key); shown |= !Picture().SequenceEqual(before); }
                Check(shown, "the arrows show where one is: " + page);
                Press(PhysicalKey.Tab); var at = window.FocusManager!.GetFocusedElement(); Check(at is Avalonia.Visual { IsEffectivelyVisible: true }, $"after Tab the keyboard is somewhere that can be seen: {page} ({at?.GetType().Name})");
            }
        }
        finally { window.Close(); }
    }

    static void Reader(string root, bool ranked)
    {   // (where Ranked is not there yet, Play opens on Vanilla, the last panel)
        var window = Open(root, 50); var s = window.Surface; s.ArenaSupported = ranked; string first = ranked ? "Ranked" : "Vanilla";
        int Things() => s.GetVisualChildrenCount();
        void Painted() { for (int i = 0; i < 2; i++) { s.FrozenTime += 2; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } Dispatcher.UIThread.RunJobs(); } }
        try
        {
            s.Focus(); s.Navigate("settings"); Painted(); int boxes = Things(); s.Navigate("play"); Painted();
            Check(Things() == boxes, "without a screen reader the window makes nothing for one");
            var peer = ControlAutomationPeer.CreatePeerForElement(s); Dispatcher.UIThread.RunJobs();
            void Look() { Painted(); s.TellReader(); Dispatcher.UIThread.RunJobs(); }
            List<AutomationPeer> All() { Look(); return [.. peer.GetChildren()]; }
            AutomationPeer? Focused() => peer.GetChildren().SingleOrDefault(p => p.HasKeyboardFocus());
            void Press(PhysicalKey key) { window.KeyPressQwerty(key, RawInputModifiers.None); window.KeyReleaseQwerty(key, RawInputModifiers.None); Look(); }

            s.SetMods("{\"mods\":[{\"name\":\"one\",\"title\":\"First mod\",\"enabled\":true},{\"name\":\"two\",\"title\":\"Second mod\",\"enabled\":false}]}");
            s.SetNews([new Notice { Id = "a", Title = "A post", Text = "Its words." }]);
            var pages = new List<(string Page, Action Open)>();
            foreach (string view in new[] { "play", "mods_home", "mods", "setup_modding", "presets", "mods_downloads", "progress", "news", "profile", "rooms", "settings" }) pages.Add((view, () => s.Navigate(view)));
            pages.Add(("progress with job", (Action)(() => { int j = s.ProgressJobs.Begin("build", "Build", Path.Combine(root, "a.log"), canCancel: true, step: "Compiling", fraction: .5f); s.ProgressJobs.Line(j, "line"); s.Navigate("progress"); })));
            foreach (string menu in new[] { "vanilla", "mods", "vanilla/room", "vanilla/room/code" }) pages.Add(("play " + menu, () => { s.Navigate("play"); s.OpenPlayMenu(menu); }));
            int tabs = ((Array)typeof(ClassicSurface).GetField("_settingsTabs", Any)!.GetValue(s)!).Length;
            for (int i = 0; i < tabs; i++) { int at = i; pages.Add(("settings " + at, () => { s.Navigate("settings"); s.Activate("tab:" + at); })); }
            pages.Add(("a question", () => s.Confirm("Delete it?", "It can't be undone.", () => { }, "Delete")));
            pages.Add(("setup", () => { s.Activate("modal:no"); s.Navigate("setup"); })); pages.Add(("setup's options", () => s.Activate("setup:tab:1")));
            var hits = (System.Collections.IList)typeof(ClassicSurface).GetField("_hits", Any)!.GetValue(s)!;
            foreach (var (page, open) in pages)
            {
                open(); var all = All(); string[] bare = [.. hits.Cast<(string Id, System.Drawing.RectangleF R)>().Select(h => h.Id).Distinct().Where(id => s.Spoken(id) && s.Tell(id).Name is var n && (n == "" || n == id))];
                Check(bare.Length == 0 && all.Count >= 3 && all.All(p => p.GetName() != "" && p.GetBoundingRectangle().Width >= 1), $"everything on {page} has a name and a place ({all.Count} things{(bare.Length > 0 ? ", not " + string.Join(" ", bare) : "")})");
                if (page == "a question") Check(all[0].GetName() == "Delete it? It can't be undone." && all.Skip(1).Select(p => p.GetName()).SequenceEqual(["Cancel", "Delete"]), "a question is read with its answers, and nothing under it");
            }
            typeof(ClassicSurface).GetField("_playWas", Any)!.SetValue(s, "");   // (Play as it opens at first, not on the panel it was left on)
            s.Navigate("play"); Look(); Check(Focused()?.GetName().StartsWith(first) == true, "the chosen panel has the keyboard: " + Focused()?.GetName());
            Press(ranked ? PhysicalKey.ArrowRight : PhysicalKey.ArrowLeft); string second = Focused()?.GetName() ?? ""; Check(second != "" && !second.StartsWith(first), "it goes along with the arrows: " + second);
            Press(PhysicalKey.PageDown); Check(Focused()?.GetName() == "Your mods", "on the Mods menu its button: " + Focused()?.GetName()); Press(PhysicalKey.Enter);
            var mod = Focused(); Check(mod?.GetName().StartsWith("First mod") == true && mod.GetAutomationControlType() == AutomationControlType.CheckBox && mod.GetProvider<IToggleProvider>()?.ToggleState == ToggleState.On, "a mod is a switch, and is said to be on");
            string asked = ""; s.ActionRequested += id => asked = id; mod!.GetProvider<IInvokeProvider>()!.Invoke(); Look();
            Check(asked != "", "the reader can press it: " + asked);
            s.Navigate("settings"); s.Activate("tab:0"); var row = All().First(p => p.GetAutomationControlType() == AutomationControlType.ComboBox); row.SetFocus(); Look();
            Check(Focused()?.GetName() == row.GetName(), "the reader can go to a row: " + row.GetName());
            s.Navigate("presets"); s.Activate("ps:new"); Look();
            Check(window.FocusManager!.GetFocusedElement() is Avalonia.Controls.TextBox && Focused()?.GetAutomationControlType() == AutomationControlType.Edit, "a text box keeps the keyboard");
            // work whose progress is not known yet has no figure: it was read as "-100%"
            s.Activate("ps:cancel"); s.Navigate("play"); s.SetOperationLabel("Updating OpenSmash"); s.OperationRunning = true; string words = All()[0].GetName();
            Check(words.Contains("Updating OpenSmash") && !words.Contains('%'), "work of unknown length is read without a figure: " + words);
            typeof(ClassicSurface).GetField("_loadProgress", Any)!.SetValue(s, .42f); words = All()[0].GetName();
            Check(words.Contains("Updating OpenSmash, 40%"), "a known one is read with it: " + words); s.OperationRunning = false;
        }
        finally { window.Close(); }
    }
}

static class VisualCount { internal static int GetVisualChildrenCount(this Avalonia.Visual v) => Avalonia.VisualTree.VisualExtensions.GetVisualChildren(v).Count(); }
