using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Controllers that are not one healthy controller (2026-12-25): worn sticks, throttles and pedals that rest at an end, stuck
// buttons, one controller that shows up twice, several players at once, odd names, many at a time. Alone: --odd-pads (a minute).
// The last part goes through the real SDL2 with controllers SDL makes up itself, and says SKIP where it is not installed.
static class OddPadChecks
{
    static readonly List<string> Wrong = [];
    static void Check(bool ok, string message) { Console.WriteLine((ok ? "PASS " : "FAIL ") + message); if (!ok) Wrong.Add(message); }

    // Several controllers, each with its own buttons and both sticks.
    sealed class OddPads : IPadSource
    {
        public string Problem => "";
        public List<PadDevice> List = [];
        public Dictionary<uint, HashSet<string>> Held = [];
        public Dictionary<uint, (int X, int Y)> L = [], R = [];
        public IReadOnlyList<PadDevice> Pads() => List.ToList();
        public ISet<string> Pressed(uint id) => new HashSet<string>(Held.GetValueOrDefault(id) ?? []);
        public (int X, int Y) Stick(uint id, bool right) => (right ? R : L).GetValueOrDefault(id);
        public void Dispose() { }
    }
    static PadDevice Pad(uint id, string name = "XInput Controller #1", string type = "xbox360") => new(id, name, type, $"0300fa67380700002647000000{id:x2}7801");

    public static void Run(string root)
    {
        Wrong.Clear(); Names(); Sdl(root);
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
            string Open() => (bool)Get("_settingsOpen")! ? tabs[(int)Get("_settingsTab")!] : "";
            string At() => $"{s.CurrentView}/{Open()}/{s.InColumn}/{Get("_sel")}/{Get("_playOpen")}/{Get("_editRow")}/{s.HasPrompt}/{(s.OnPadPage ? s.RemapFocus : "")}";
            string Signs() => (Get("_usedPad") as PadDevice)?.Type + " " + Get("_used");

            OddPads pads = new(); PadDevice one = Pad(5), two = Pad(6, "XInput Controller #2"), pro = Pad(7, "Pro Controller", "switchpro"), stick = Pad(8, "Flight Throttle", "standard");
            void Draw() { s.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
            void Poll(double t = 1 / 60.0) { s.FrozenTime += t; s.Remap?.Poll(); s.Sticks?.Poll(); s.PollMenuPads(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }   // (a reading alone: a minute is 3600 of them)
            void Step(double t = 1 / 60.0) { Poll(t); Draw(); }
            void Wait(double seconds) { for (int i = 0; i < seconds * 60; i++) Poll(); Draw(); }
            HashSet<string> Of(PadDevice pad) => pads.Held.TryGetValue(pad.Id, out var held) ? held : pads.Held[pad.Id] = [];
            void Press(PadDevice pad, params string[] controls) { Of(pad).UnionWith(controls); Step(); Of(pad).ExceptWith(controls); Step(); Step(.1); }
            void With(Action<OddPads>? how, params PadDevice[] list)
            {
                if (s.HasPrompt) s.Activate("modal:no");
                pads = new(); pads.List.AddRange(list); how?.Invoke(pads); s.PadSourceFactory = () => pads; Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", any)!, 2)); Set("_usedPad", list.FirstOrDefault());
                typeof(ClassicSurface).GetMethod("DropMenuPads", any)!.Invoke(s, []); s.Navigate("play"); Step(); s.Navigate("settings"); Step();
            }
            void ToPage(string tab) { s.Activate("tab:" + Array.IndexOf(tabs, tab)); Step(); Set("_sideColumn", false); Set("_sel", typeof(ClassicSurface).GetMethod("GetVisibleSettings", any) == null ? 0 : 1); Set("_keys", true); Step(); Wait(.5); }
            var random = new Random(4); int Noise(int by) => random.Next(-by, by + 1);

            // ---- a worn stick ----
            foreach (int percent in new[] { 10, 20, 35 })
                foreach (var (x, y) in new[] { (1, 0), (0, 1), (-1, -1) })
                {
                    int far = 32767 * percent / 100; With(p => p.L[5] = p.R[5] = (x * far, y * far), one); ToPage("Game"); string at = At(); double woken = (double)Get("_wokenAt")!;
                    for (int i = 0; i < 600; i++) { pads.L[5] = pads.R[5] = (x * far + Noise(900), y * far + Noise(900)); Poll(); }
                    bool still = At() == at && (double)Get("_wokenAt")! == woken;
                    pads.L[5] = (0, 32767); Step(); Step(); pads.L[5] = (x * far, y * far); string moved = At(); Wait(3);
                    Check(still && moved != at && At() == moved, $"a stick that rests {percent} % off to ({x}, {y}): nothing moves or is painted by itself, one push is one step ({at} -> {moved} -> {At()}, painted {(double)Get("_wokenAt")! - woken:0.0})");
                }
            With(null, one); ToPage("Controls"); Wait(2);
            {
                double woken = (double)Get("_wokenAt")!; for (int i = 0; i < 300; i++) { pads.L[5] = (4000 + Noise(1000), Noise(1000)); Poll(); }
                Check((double)Get("_wokenAt")! - woken < 1, $"Controls: a stick that trembles by 3 % does not keep the page painting ({(double)Get("_wokenAt")! - woken:0.0} s)");
                woken = (double)Get("_wokenAt")!; pads.L[5] = (12000, 0); Poll(); Check((double)Get("_wokenAt")! > woken, "Controls: and one that is pushed is shown at once");
            }

            // ---- what rests at an end ----
            foreach (var (name, how) in new (string, Action<OddPads>)[] {
                ("left stick's X at -1", p => p.L[8] = (-32768, 0)), ("left stick's Y at +1", p => p.L[8] = (0, 32767)), ("right stick's Y at -1", p => p.R[8] = (0, -32768)), ("both sticks at -1", p => p.L[8] = p.R[8] = (-32768, -32768)),
                ("D-pad down stuck", p => p.Held[8] = ["dpdown"]), ("confirm and a trigger stuck", p => p.Held[8] = ["south", "righttrigger"]) })
            {
                With(how, stick, one); ToPage("Game"); string at = At(); Set("_usedPad", one); Wait(3);
                Check(At() == at && Get("_usedPad") == (object)one, $"{name} from the start: nothing moves by itself, and the signs stay ({at} -> {At()}, {Signs()})");
                Press(one, "dpdown"); string next = At(); pads.L[5] = (0, -32000); Step(); pads.L[5] = default; Step();
                Check(next != at && At() == at, $"{name}: the healthy controller beside it still moves the menu ({at} -> {next} -> {At()})");
                // (the same thing with a D-pad and buttons of its own)
                pads.List.Remove(one); Step(1.1); at = At(); string way = name.Contains("D-pad") ? "dpup" : "dpdown";
                if (!name.Contains("D-pad")) { Press(stick, way); next = At(); Wait(2); Check(next != at && At() == next, $"{name}: its own D-pad moves one step, and nothing goes on after it ({at} -> {next} -> {At()})"); }
                else { pads.L[8] = (0, -32000); Step(); pads.L[8] = default; next = At(); Wait(2); Check(next != at && At() == next, $"{name}: its own stick moves one step ({at} -> {next} -> {At()})"); }
            }
            With(null, one); ToPage("Game"); { string at = At(); pads.L[5] = (0, 32767); Wait(1.5); pads.L[5] = default; Step(); Check(At() != at, "a stick that was at rest when it came is not affected: held, it goes on through the rows"); }

            // (SDL gives a throttle that has not moved yet as 0, and its true place at the first touch)
            With(null, stick, one); ToPage("Game"); pads.L[8] = (0, 32767); pads.R[8] = (0, 32767); Step(); Step();
            {
                Press(one, "dpup"); string at = At(); Wait(2); Check(At() == at, $"a throttle that jumps to its end when touched: the healthy controller's direction ends its walk ({at} -> {At()})");
                pads.L[8] = pads.R[8] = default; Step(); pads.L[8] = pads.R[8] = (0, 32767); Wait(PadPushes.Longest + 1); double woken = (double)Get("_wokenAt")!; at = At(); for (int i = 0; i < 1800; i++) Poll();
                Check(At() == at && (double)Get("_wokenAt")! == woken, $"and alone it is taken for no push after a while: the launcher comes to rest ({at} -> {At()}, {(double)Get("_wokenAt")! - woken:0.0})");
            }

            {   // (500 mods take 40 seconds at the 12 rows a second a held direction goes)
                var held = new PadPushes(); bool goes = true; for (double t = 0; t <= 45; t += 1 / 60.0) goes &= held.Read([(one, "Down")], t) == one;
                Check(goes, "a direction that a player holds for 45 seconds, down a long list, goes on to its end");
            }

            // ---- Browse mods' scrolling by the right stick ----
            With(null, one);
            {
                int Push() => (int)typeof(ClassicSurface).GetMethod("ScrollPush", any)!.Invoke(s, [one])!;
                void Reads(int y, double seconds) { for (int i = 0; i < seconds * 60; i++) { pads.R[5] = (0, y + Noise(900)); Poll(); Push(); } pads.R[5] = (0, y); }
                void Fresh() => ((System.Collections.IDictionary)Get("_scrollRests")!).Clear();
                Reads(0, 1); pads.R[5] = (0, 9000); Check(Push() == 9000, "scrolling: a healthy stick pushed a little scrolls");
                Reads(9800, 6); int slow = Push(); Reads(0, .2); int let = Push();
                Check(slow > 8000 && Math.Abs(let) < 1000, $"scrolling: a healthy stick held still 30 % down for six seconds goes on scrolling, and let go the page stands ({slow}, {let})");
                Fresh(); Reads(11400, 5); Check(Math.Abs(Push()) < 7000, $"scrolling: a stick that rests 35 % down does not scroll for ever ({Push()})");
                Reads(32000, 6); Check(Push() > 18000, $"scrolling: pushed down it scrolls, for as long as it is held ({Push()})"); Reads(11400, .1); Check(Math.Abs(Push()) < 7000, "scrolling: and let go it stops at once"); Reads(-32000, .1); Check(Push() < -30000, "scrolling: and up");
            }

            // ---- one controller that shows up twice (Steam Input, vJoy), its copy up to three readings late ----
            foreach (int late in new[] { 0, 1, 2 })
                foreach (var (copy, letters) in new[] { (two, false), (Pad(9, "Steam Virtual Gamepad", "switchpro"), true), (Pad(9, "Steam Virtual Gamepad", "switchpro"), false) })
                {   // (the copy keeps the letters, or where the buttons are)
                    string Same(string c) => letters ? c switch { "south" => "east", "east" => "south", _ => c } : c;
                    void Both(string c) { for (int i = 0; i < 6 + late; i++) { if (i == 0) Of(one).Add(c); if (i == late) Of(copy).Add(Same(c)); if (i == 5) Of(one).Remove(c); if (i == 5 + late) Of(copy).Remove(Same(c)); Step(); } Step(.2); }
                    With(null, one, copy); s.Navigate("play"); Step(1); Set("_sel", 0); Step(); string home = At(); Both("south"); string into = At(); string signs = Signs();
                    bool opened = (string)Get("_playOpen")! != "" && !s.StartingGame && !s.HasPrompt; Both("east"); string back = At();
                    Check(opened && back == home, $"every press comes twice ({copy.Type}{(letters ? " by letters" : "")}, {late} late): confirm opens one menu, back closes one ({home} -> {into} -> {back})");
                    Check(signs == "xbox360 Pad" && Signs() == signs, $"every press comes twice ({copy.Type}{(letters ? " by letters" : "")}, {late} late): the signs are the first one's throughout ({signs}, {Signs()})");
                    ToPage("Game"); s.Navigate("settings"); Step(); string at = s.CurrentView; Both("rightshoulder"); string beside = s.CurrentView; Both("leftshoulder"); Check(s.CurrentView == at && beside != at, $"every press comes twice ({copy.Type}{(letters ? " by letters" : "")}, {late} late): a shoulder button goes one page on ({at} -> {beside} -> {s.CurrentView})");
                }

            // ---- two at once ----
            foreach (bool apart in new[] { false, true })
            {
                With(null, one, two); s.Navigate("play"); Step(1); s.Activate("nav:play"); Step(); string home = At();
                Press(one, "start"); Check(s.HasPrompt, "(the question whether to close is asked)"); Set("_hover", "modal:yes"); Step(); bool closed = false; void Heard(string id) => closed |= id == "close"; s.ActionRequested += Heard;
                Of(one).Add("south"); Of(apart ? two : one).Add("east"); Step(); Of(one).Clear(); Of(two).Clear(); Step(); Step(.2); s.ActionRequested -= Heard;
                Check(!closed && !s.HasPrompt && At() == home, $"confirm and back in the same reading{(apart ? ", from two players" : "")}: the question is only taken away ({At()}, closed {closed})");
            }
            With(null, one, two); ToPage("Game"); { string at = At(); Of(one).Add("dpdown"); Of(two).Add("dpup"); Step(); string next = At(); Of(two).Clear(); Step(); Of(one).Clear(); Step(); Check(next != at, $"two players push opposite ways: the first one's counts, and nothing is stuck after ({at} -> {next} -> {At()})"); }

            // ---- one that joins meanwhile ----
            With(null, one); ToPage("Game");
            { string at = At(); int moves = 0; Of(one).Add("dpdown"); Step(); Of(one).Clear(); Step(); Of(one).Add("dpup"); pads.List.Add(two); Of(two).Add("south"); Step(1.1); Of(one).Clear(); Step(); if (At() == at) moves++; Check(moves == 1, $"another controller turns up in the moment of a press: the press counts, the one held on the new one does not ({at} -> {At()})"); }
            With(null, one); s.Navigate("play"); Step(1); Press(one, "start"); { string at = At(); pads.List.Insert(0, two); Of(two).Add("south"); Wait(1.5); Check(At() == at && s.HasPrompt, "one that turns up with a button held while a question is asked answers nothing"); Of(two).Clear(); Step(); Press(two, "east"); Check(!s.HasPrompt, "and let go and pressed, its back button takes the question away"); }
            // (asleep and awake again: another number, the same controller)
            With(null, one, pro); ToPage("Game"); Press(pro, "dpdown"); { pads.List.Remove(pro); var again = pro with { Id = 17 }; pads.List.Insert(0, again); Of(again).Add("east"); string at = At(); Wait(1.5); Check(At() == at && Signs() == "switchpro Pad", $"one that slept comes back under another number: its signs stay and its waking press does nothing ({Signs()})"); Of(again).Clear(); Step(); Press(again, "dpdown"); Check(At() != at, "and it moves the menu again"); }

            // ---- no sticks, all directions ----
            With(null, one); ToPage("Game");
            { string at = At(); Of(one).UnionWith(["dpup", "dpdown", "dpleft", "dpright"]); Wait(1); Check(At() == at, "all four directions at once: nothing"); Of(one).Clear(); Step(); Of(one).Add("dpdown"); Step(); at = At(); Of(one).Add("dpup"); Step(); Of(one).Remove("dpdown"); Step(); string up = At(); Of(one).Clear(); Step(); Check(up != at, $"a leverless box: Up pressed while Down is held, then Down let go: up ({at} -> {up})"); }

            // ---- held for a minute, everywhere ----
            foreach (string view in new[] { "play", "news", "profile", "settings", "mods", "presets" })
                foreach (string way in new[] { "dpdown", "dpright", "dpup", "dpleft" })
                {
                    With(null, one); s.Navigate(view); if (view == "settings") ToPage(tabs[1]); Step(1); string threw = "", at = "", end = "";
                    try { Of(one).Add(way); for (int i = 0; i < 3600; i++) { Poll(); if (i % 60 == 0) Draw(); if (i == 1800) at = At(); } end = At(); Of(one).Clear(); Step(); } catch (Exception e) { threw = e.GetBaseException().Message; }
                    Check(threw == "" && at == end && s.CurrentView == view && !s.HasPrompt, $"{view}: {way} held for a minute comes to rest on the page ({at}, {end}) {threw}");
                }

            // ---- names and numbers ----
            var odd = new (string What, string Name)[] { ("no name", ""), ("spaces", "   "), ("300 letters", string.Concat(Enumerable.Repeat("Ultra Wireless Pad ", 16))), ("other alphabets", "手柄 コントローラー قبضة 게임패드"), ("line breaks", "Pad\r\n[device default]\nA = none"), ("a # in it", "XInput Controller #"), ("signs", "🎮 Pad\u0001\u0007") };
            foreach (var (what, name) in odd)
            {
                string threw = ""; File.WriteAllText(ini, "[general]\nkeyboard_player = 0\n");
                try
                {
                    With(null, Pad(11, name, "standard"), one); ToPage("Controls"); Step(); s.Activate("remap:pads"); Step(); Picture("name-" + what.Replace(' ', '-').Replace("#", "no")); s.Activate("remap:pads"); Step(); s.Remap!.Choose(0); s.Remap!.Write("A", "north");
                    var all = PadProfile.Sections(File.ReadAllText(ini)); Check(all.Count == 2 && s.Remap.Effective("A") == "north", $"{what}: a bind is written and read, and the name adds no section ({string.Join(" | ", all.Keys)})");
                }
                catch (Exception e) { threw = e.GetBaseException().ToString(); }
                Check(threw == "", $"{what}: Controls and its list are painted {threw}");
            }
            foreach (var (w, h) in new[] { (1280, 720), (700, 900) })
            {
                window.Width = w; window.Height = h; With(null, [.. Enumerable.Range(20, 16).Select(i => Pad((uint)i, $"XInput Controller #{i - 19}"))]); ToPage("Controls"); Step(); s.Activate("remap:pads"); Step(); Picture($"sixteen-{w}");
                var hits = ((List<(string Id, System.Drawing.RectangleF R)>)Get("_hits")!).Where(t => t.Id.StartsWith("remap:pad:")).ToList(); float low = hits.Count == 0 ? 0 : hits.Max(t => t.R.Bottom);
                Check(hits.Any(t => t.Id == "remap:pad:keyboard") && low <= h, $"sixteen controllers at {w}x{h}: the whole list is inside the window (it ends at {low:0} of {h})"); s.Activate("remap:pads"); Step();
            }
            window.Width = 1280; window.Height = 720;
            void Picture(string name) { if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is not { Length: > 0 } to) return; Directory.CreateDirectory(Path.GetDirectoryName(to)!); s.FrozenTime += 1; Draw(); using var frame = window.CaptureRenderedFrame(); frame!.Save(Path.Combine(Path.GetDirectoryName(to)!, name + ".png")); }
        }
        finally
        {
            window.Close();
            if (saved != null) File.WriteAllText(ini, saved); else if (File.Exists(ini)) File.Delete(ini);
        }
        if (Wrong.Count > 0) throw new Exception($"{Wrong.Count} of the odd controllers' checks failed:\n" + string.Join("\n", Wrong));
    }

    static void Names()
    {
        PadDevice a = Pad(1, "XInput Controller #1"), b = Pad(1, "XInput Controller #2") with { Id = 2 }; var ask = PadNames.Ask;
        try
        {
            foreach (var (gave, shown) in new[] { ("", "XInput Controller #1"), (new string('x', 300), "XInput Controller #1"), ("Pico", "Pico") })
            { PadNames.Forget(); PadNames.Ask = (_, _) => gave; string got = PadNames.Of(a, [a]); Check(got == shown, $"Windows' name of {gave.Length} letters: shown as {shown} ({got.Length} letters)"); }
            Check(PadNames.Of(a, [a, b]) == "Pico #1" && PadNames.Of(b, [a, b]) == "Pico #2", "two of the same have their numbers");
            Check(new PadLayout("", Pad(1, "8BitDo", "standard")) is var other && other.Face("A") == "east" && other.Face("L") == "" && new PadLayout("", a).Face("A") == "" && new PadLayout("", Pad(1, "Pro", "switchpro")).Face("A") == "", "the four buttons of a controller of no known make are drawn, those with letters are not");
        }
        finally { PadNames.Ask = ask; PadNames.Forget(); }
    }

    // ---- the real SDL2 with controllers it makes up (SDL_JoystickAttachVirtual) ----
    [DllImport("libSDL2-2.0.so.0")] static extern int SDL_JoystickAttachVirtual(int type, int axes, int buttons, int hats);
    [DllImport("libSDL2-2.0.so.0")] static extern int SDL_JoystickDetachVirtual(int index);
    [DllImport("libSDL2-2.0.so.0")] static extern IntPtr SDL_JoystickFromInstanceID(int id);
    [DllImport("libSDL2-2.0.so.0")] static extern int SDL_JoystickSetVirtualAxis(IntPtr pad, int axis, short value);
    [DllImport("libSDL2-2.0.so.0")] static extern int SDL_JoystickSetVirtualButton(IntPtr pad, int button, byte value);
    static void Sdl(string root)
    {
        using var source = new Sdl2PadSource("libSDL2-2.0.so.0", root);
        if (OperatingSystem.IsWindows() || source.Problem != "") { Console.WriteLine("SKIP SDL2's own controllers: " + source.Problem); return; }
        try
        {
            int before = source.Pads().Count;
            int plain = SDL_JoystickAttachVirtual(1, 6, 15, 0); if (plain < 0) { Console.WriteLine("SKIP SDL2 makes no controllers up here"); return; }
            SDL_JoystickAttachVirtual(1, 6, 0, 0); SDL_JoystickAttachVirtual(1, 6, 128, 1); SDL_JoystickAttachVirtual(1, 0, 10, 0); SDL_JoystickAttachVirtual(2, 4, 10, 0); SDL_JoystickAttachVirtual(6, 3, 12, 1);
            var all = source.Pads(); Check(all.Count == before + 4, $"SDL2: controllers with 0, 15 and 128 buttons and one without axes are taken, a wheel and a guitar are not ({all.Count - before})");
            foreach (var pad in all) Check(source.Pressed(pad.Id).Count == 0 && source.Stick(pad.Id, false) == (0, 0) && source.Stick(pad.Id, true) == (0, 0), $"SDL2: {pad.Id} rests");
            var first = all[before]; IntPtr joy = SDL_JoystickFromInstanceID((int)first.Id);
            void Trigger(int value) => SDL_JoystickSetVirtualAxis(joy, 4, (short)value);
            int Presses(Func<int, int> at, int readings) { int n = 0; bool was = source.Pressed(first.Id).Contains("lefttrigger"); for (int i = 0; i < readings; i++) { Trigger(at(i)); bool now = source.Pressed(first.Id).Contains("lefttrigger"); if (now && !was) n++; was = now; } return n; }
            // (SDL's axis of a trigger goes from -32768 to 32767, the controller's from 0)
            int Raw(double part) => (int)(part * 65535) - 32768;
            Check(Presses(i => Raw(.05 + .15 * (i % 2)), 200) == 0, "SDL2: a trigger that rests at 5 to 20 % is not pressed");
            Check(Presses(i => Raw(i % 2 == 0 ? .47 : .51), 200) <= 1, $"SDL2: a trigger that trembles round its half way is pressed once ({Presses(i => Raw(i % 2 == 0 ? .47 : .51), 200) + 0} on)");
            Check(Presses(_ => Raw(0), 2) == 0 && Presses(_ => Raw(1), 2) == 1 && Presses(_ => Raw(0), 2) == 0 && Presses(_ => Raw(.6), 2) == 1, "SDL2: a healthy one counts each time");
            SDL_JoystickSetVirtualButton(joy, 0, 1); Check(source.Pressed(first.Id).Contains("south"), "SDL2: a button is read");
        }
        finally { for (int i = 7; i >= 0; i--) SDL_JoystickDetachVirtual(i); }
    }
}
