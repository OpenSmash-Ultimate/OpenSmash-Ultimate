using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The signs of the buttons (PadSigns.cs): the ones of what is in the player's hands, each naming the button that really does it.
// Simulated controllers; that a real one is told apart by its type is SDL's work.
static class PadSignChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL signs: " + what); Console.WriteLine("PASS signs: " + what); }

    sealed class Hands : IPadSource
    {
        public string Problem => ""; public List<PadDevice> List = []; public Dictionary<uint, HashSet<string>> Held = [];
        public IReadOnlyList<PadDevice> Pads() => List.ToList();
        public ISet<string> Pressed(uint id) => Held.TryGetValue(id, out var held) ? new HashSet<string>(held) : [];
        public void Dispose() { }
    }

    static readonly PadDevice Pro = new(1, "Pro Controller", "switchpro", "pro"), Joy = new(2, "Joy-Con (L)", "joyconleft", "joy"), Cube = new(3, "GameCube Controller Adapter", "gamecube", "cube"),
        X360 = new(4, "XInput Controller #1", "xbox360", "x360"), One = new(5, "Xbox Series X Controller", "xboxone", "one"), Four = new(6, "PS4 Controller", "ps4", "four"), Five = new(7, "DualSense", "ps5", "five"), Any1 = new(8, "USB Gamepad", "standard", "any");
    static readonly PadDevice[] Kinds = [Pro, Joy, Cube, X360, One, Four, Five, Any1];

    public static void Run(string temporary)
    {
        // What each of them has for confirm, back, the chosen thing and search. These are written out: they are what a player reads.
        foreach (var (pad, want) in new[] { (Pro, "A B X Y"), (Cube, "A B Y X"), (X360, "A B Y X"), (One, "A B Y X") })
            Check(string.Join(" ", new[] { Key.Enter, Key.Escape, Key.Space, Key.F3 }.Select(k => ClassicSurface.SignOn(pad, ClassicSurface.ControlFor(pad, k)).Text)) == want, $"{pad.Name} has {want} for confirm, back, the chosen thing and search");
        Check(ClassicSurface.ControlFor(Five, Key.Enter) == "south" && ClassicSurface.ControlFor(Five, Key.Escape) == "east" && ClassicSurface.ControlFor(Joy, Key.Enter) == "east", "a PlayStation's cross confirms and its circle goes back, a Joy-Con's right button confirms");
        var means = typeof(ClassicSurface).GetMethod("PadMeaning", Any)!; int asked = 0;
        foreach (var pad in Kinds) foreach (var key in new[] { Key.Enter, Key.Escape, Key.Space, Key.F3, Key.F10, Key.PageUp, Key.PageDown, Key.Home, Key.End })
            if (ClassicSurface.ControlFor(pad, key) is { Length: > 0 } control && control != "cstick") { asked++; if (means.Invoke(null, [pad, control]) is not Key does || does != key) throw new Exception($"FAIL signs: {pad.Name}: {control} is shown for {key}, but does {means.Invoke(null, [pad, control])}"); }
        Check(asked > 60, $"every sign is that of the button that does it ({asked} on {Kinds.Length} kinds of controller)");

        string root = Path.Combine(temporary, "sign-checks");
        foreach (string d in new[] { "tools", "runtime", "build", "mods" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        window.Show(); var s = window.Surface; s.FrozenTime = 50; string language = UiLocale.Preference;
        var pads = new Hands(); pads.List.AddRange([Pro, One]);
        try
        {
            s.PadSourceFactory = () => pads; typeof(ClassicSurface).GetMethod("DropMenuPads", Any)!.Invoke(s, null);
            void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
            object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
            void Frame(double later = .02) { s.FrozenTime += later; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using var _ = window.CaptureRenderedFrame(); }
            void Press(PadDevice pad, string control) { pads.Held[pad.Id] = [control]; s.PollMenuPads(); pads.Held.Remove(pad.Id); s.FrozenTime += .02; s.PollMenuPads(); }
            void Type(Key key) => s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s });
            string Shown() => string.Join(" ", s.Hints().SelectMany(h => h.Signs).Select(t => t.Set).Distinct());
            string Words() => string.Join(", ", s.Hints().Select(h => string.Join("/", h.Signs.Select(t => t.Text)) + " " + h.What));

            // from one thing in the hands to the next
            s.SetMods("{\"mods\":[{\"name\":\"one\",\"title\":\"One\",\"enabled\":true},{\"name\":\"two\",\"title\":\"Two\",\"enabled\":false}]}");
            s.Navigate("mods"); Set("_modBar", ""); Set("_sel", 2); s.PollMenuPads(); Frame();
            window.MouseMove(new(600, 600)); window.MouseMove(new(640, 640)); Frame(); Check(s.Hints().Length == 0 && s.HintsPainted.Shown.Length == 0, "none after the mouse");
            Set("_sel", 2); Press(Pro, "leftstick"); Frame(); Check(Shown() == "Nintendo", "a button of a controller brings its own at once, one the menus don't use too");
            Check(Words().Contains("X Remove"), "Nintendo: X removes a mod (" + Words() + ")");
            Press(One, "leftstick"); Check(Shown() == "Xbox" && Words().Contains("Y Remove"), "the other controller's: Xbox, Y removes a mod");
            Type(Key.Down); Check(Shown() == "Keys", "a key brings the key caps"); Press(One, "dpup"); Check(Shown() == "Xbox", "and the controller its own again");
            Type(Key.LeftAlt); Check(Shown() == "Xbox", "Alt alone is no reason to change"); Type(Key.H); Check(Shown() == "Keys", "a letter is"); Press(One, "dpup");
            for (int i = 1; i < 8; i++) { window.MouseMove(new(640 + i % 2, 640 + i % 3)); s.PollMenuPads(); if (Shown() != "Xbox") throw new Exception("FAIL signs: a trembling mouse takes the controller's signs away"); }
            Check(true, "a mouse that trembles on the table takes nothing away"); window.MouseMove(new(700, 660)); Check(s.Hints().Length == 0, "one that is moved does");
            // (as after a game: the hidden window forgot the mouse, and hears of it where it rests as it shows again)
            Press(One, "leftstick"); Set("_pointerWas", null); s.BackInSight(); window.MouseMove(new(500, 400)); window.MouseMove(new(500, 400)); Check(Shown() == "Xbox", "back after a game over a mouse that rests: still the controller's"); window.MouseMove(new(520, 400)); Check(s.Hints().Length == 0, "until it is moved");
            // (as the launcher opens over a mouse that lies still)
            Press(One, "leftstick"); Set("_pointerWas", null); Set("_mouseStarts", Avalonia.VisualExtensions.PointToScreen(s, new Avalonia.Point(500, 400))); window.MouseMove(new(500, 400)); Check(Shown() == "Xbox", "opened over a mouse that lies still: it chooses nothing"); window.MouseMove(new(520, 400)); Check(s.Hints().Length == 0 && Get("_mouseStarts") == null, "until it is moved, here too");
            Press(One, "leftstick"); pads.List.Remove(One); s.FrozenTime += 1.1; s.PollMenuPads(); Check(Shown() == "Nintendo", "that controller is unplugged: those of the one still there");
            pads.List.Clear(); s.FrozenTime += 1.1; s.PollMenuPads(); Check(Shown() == "Keys", "that one as well: the keyboard's");
            pads.List.Add(One); s.FrozenTime += 1.1; s.PollMenuPads(); Check(Shown() == "Keys", "one that is only plugged in changes nothing before it is used");

            // what a screen reader says
            var name = typeof(ClassicSurface).GetMethod("SignName", Any)!; string Said(PadDevice pad, string control) => (string)name.Invoke(null, [ClassicSurface.SignOn(pad, control)])!;
            Check((Said(Five, "south"), Said(Five, "north"), Said(Five, "start"), Said(One, "start"), Said(Pro, "start"), Said(Cube, "cstick"), Said(Joy, "north")) == ("Cross", "Triangle", "Options", "Menu", "Plus button", "C-stick", "Top face button"), "every one has a name for a screen reader, also where a picture is on it");
            foreach (var pad in Kinds) foreach (string c in new[] { "south", "east", "west", "north", "start", "leftshoulder", "rightshoulder", "lefttrigger", "righttrigger" }) if (Said(pad, c).Trim() == "") throw new Exception($"FAIL signs: {pad.Name} {c} has no name");

            // every page, with everything one can hold, in every language and the narrowest windows
            void Use(PadDevice? pad) { pads.List.Clear(); if (pad != null) pads.List.Add(pad); Set("_menuScanAt", -1d); Set("_usedPad", pad); Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", Any)!, pad == null ? 1 : 2)); Set("_keys", true); }
            (string Name, Action Open)[] pages =
            [
                ("play", () => s.Navigate("play")), ("a menu of Play", () => { s.Navigate("play"); s.OpenPlayMenu("vanilla"); }), ("the Mods menu", () => s.Navigate("mods_home")), ("mods", () => { s.Navigate("mods"); Set("_modBar", ""); Set("_sel", 2); }),
                ("news", () => s.Navigate("news")), ("settings", () => { s.Navigate("settings"); s.Activate("tab:0"); Set("_sideColumn", false); }), ("profile", () => s.Navigate("profile")), ("presets", () => s.Navigate("presets")),
                ("a question", () => { s.Navigate("mods"); s.Confirm("Remove these mods?", "The files are deleted.", () => { }, "Remove"); }),
            ];
            int seen = 0; var orders = new HashSet<string>(); var keys = new Dictionary<Key, int> { [Key.Enter] = 0, [Key.Escape] = 1, [Key.Space] = 2, [Key.Delete] = 2, [Key.F3] = 3, [Key.F10] = 4, [Key.PageUp] = 5, [Key.Home] = 6 };
            foreach (string code in UiLocale.Codes.Skip(1))
            {
                UiLocale.Select(code); if (Environment.GetEnvironmentVariable("SSBU_UI_LANGUAGE") is not (null or "") && UiLocale.Language != code) continue;
                foreach (var (w, h) in new[] { (640, 360), (640, 900), (1280, 720) })
                {
                    (window.Width, window.Height) = (w, h);
                    foreach (var (page, open) in pages)
                    {
                        open();
                        foreach (var pad in new[] { null, Pro, Cube, X360, Five })
                        {
                            Use(pad); Frame(); var (all, (shown, end, room)) = (s.Hints(), s.HintsPainted); string where = $"{page} at {w} x {h} in {code} with {pad?.Name ?? "the keyboard"}"; seen++;
                            if (shown.Length == 0 && all.Length > 0 || end > room + .5f) throw new Exception($"FAIL signs: {where}: {shown.Length} of {all.Length}, to {end:0} of {room:0}");
                            if (all.Except(shown, new ByWhat()).Any(gone => shown.Any(stays => stays.Keep < gone.Keep))) throw new Exception($"FAIL signs: {where}: a more important one was left out");
                            if (all.Any(q => q.Signs.Any(t => t.Set == SignSet.Keys) != (pad == null))) throw new Exception($"FAIL signs: {where}: signs of something else");
                            Key KeyOf(Sign t) => pad == null ? t.Control switch { "Esc" => Key.Escape, "Del" => Key.Delete, "PgUp" => Key.PageUp, _ => Key.Enter } : t.Control == "cstick" ? Key.Home : (Key)means.Invoke(null, [pad, t.Control])!;
                            int[] order = [.. all.Select(q => keys[KeyOf(q.Signs[0])])]; if (!order.SequenceEqual(order.Order())) throw new Exception($"FAIL signs: {where}: another order than elsewhere");
                        }
                        if (s.HasPrompt) s.Activate("modal:no");
                    }
                }
            }
            Check(seen >= 3 * 5 * pages.Length, $"they fit in the narrowest windows and every language, in one order, the least important left out first ({seen} pages)");

            // back in a box is named as the answer that it gives
            pages[^1].Open(); Use(One); var asks = s.Hints(); string no = (string)Get("_modalShown")!.GetType().GetField("No", Any)!.GetValue(Get("_modalShown"))!;
            Check(asks.Length == 2 && asks[1].What == no && asks[1].Signs[0].Text == "B", $"B in a question is its answer {no}"); s.PollMenuPads(); Press(One, "east"); Check(!s.HasPrompt, "and gives it");

            // confirm is shown only where it does something
            UiLocale.Select("en"); (window.Width, window.Height) = (1280, 720); Use(One); s.SetNews([]); s.Navigate("news"); Frame();
            Check(!Words().Contains("Select"), "no confirm on a page with nothing to choose (" + Words() + ")");
            Check(s.SignSvg(Key.Enter) is var svg && svg.StartsWith("<svg") && svg.Contains("aria-label=\"A\"") && ReferenceEquals(svg, s.SignSvg(Key.Enter)), "the pages of the web view get the same one as a picture with a name");
        }
        finally { UiLocale.Select(language); s.PadSourceFactory = null; window.Close(); }
    }
    sealed class ByWhat : IEqualityComparer<ClassicSurface.Hint> { public bool Equals(ClassicSurface.Hint? a, ClassicSurface.Hint? b) => a?.What == b?.What; public int GetHashCode(ClassicSurface.Hint h) => h.What.GetHashCode(); }
}
