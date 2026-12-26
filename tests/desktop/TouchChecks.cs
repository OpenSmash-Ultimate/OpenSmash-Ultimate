using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;
using Spot = System.Drawing.RectangleF;

// A finger or a pen in place of a mouse, in a window as large as a Steam Deck's screen (Visuals/Touch.cs). Alone: --touch;
// "--touch sizes" lists what is smaller there than a fingertip.
static class TouchChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static int failures;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + "touch: " + what); if (!ok) failures++; }

    public static void Run(string temporary, bool sizes = false)
    {
        failures = 0; string root = Path.Combine(temporary, "touch-checks");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 800 }; window.Show();
        var s = window.Surface; s.FrozenTime = 50; s.HdrSupported = false; s.ArenaSupported = false;
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
        object? Call(string method, params object?[] with) => typeof(ClassicSurface).GetMethod(method, Any)!.Invoke(s, with);
        void Frame(double later = .7) { s.FrozenTime += later; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } Dispatcher.UIThread.RunJobs(); }
        List<(string Id, Spot R)> Hits() => ((List<(string, Spot)>)Get("_hits")!).ToList();
        bool There(string id) => Hits().Any(h => h.Id == id);
        Avalonia.Point In(Spot r, double x = .5, double y = .5) => new(r.X + r.Width * x, r.Y + r.Height * y);
        Avalonia.Point At(string id) { var r = Hits().LastOrDefault(h => h.Id == id); if (r.Id == null) throw new Exception($"touch: no {id} on {s.CurrentView}: " + string.Join(" ", Hits().Select(h => h.Id))); return In(r.R); }
        // (a finger is never quite still)
        void TapAt(Avalonia.Point p, double wobble = 0) { var f = window.TouchBegin(p); if (wobble != 0) window.TouchMove(f, p + new Avalonia.Point(wobble, -wobble)); window.TouchEnd(f, p + new Avalonia.Point(wobble, -wobble)); Frame(); Frame(); }
        void Tap(string id) => TapAt(At(id));
        void Drag(Avalonia.Point from, double dx, double dy, int steps = 8, double pause = .02)
        {
            var f = window.TouchBegin(from);
            for (int i = 1; i <= steps; i++) { s.FrozenTime += pause; window.TouchMove(f, from + new Avalonia.Point(dx * i / steps, dy * i / steps)); Dispatcher.UIThread.RunJobs(); }
            s.FrozenTime += .3; window.TouchEnd(f, from + new Avalonia.Point(dx, dy)); Frame(); Frame();   // (held still before it is lifted: no swing)
        }
        void ByPad() { Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", Any)!, 2)); Set("_keys", true); Set("_hover", ""); Frame(); }
        string Value(string key) => ((Dictionary<string, string>)Get("_iniValues")!).GetValueOrDefault(key, "");
        int Row(string key) => Array.FindIndex(((Array)Get("_settings")!).Cast<object>().ToArray(), r => (string)r.GetType().GetField("Key")!.GetValue(r)! == key);
        string Lit() => (string)Get("_hover")!;
        bool ToRow(string key)
        {   // (opens the settings page the row is on, scrolled until it is there)
            s.Navigate("settings"); Frame();
            for (int tab = 0; tab < ((Array)Get("_settingsTabs")!).Length; tab++)
            {
                s.Activate("tab:" + tab); Frame(); Set("_settingsScroll", 0f); Frame();
                for (int i = 0; i < 30; i++) { if (Hits().Any(h => h.Id.StartsWith($"set:{Row(key)}") || h.Id == "vol:" + key)) return true; float was = (float)Get("_settingsScroll")!; Set("_settingsScroll", was + 60f); Frame(); if ((float)Get("_settingsScroll")! == was) break; }
            }
            return false;
        }
        var asked = new List<string>(); s.ActionRequested += asked.Add; int moved = 0;
        // (a real window move takes the pointer: here it is only counted)
        var drag = typeof(ClassicSurface).GetField("DragRequested", Any)!; drag.SetValue(s, (Action<PointerPressedEventArgs>)(_ => moved++));

        // ---- taps ----
        s.Navigate("play"); Frame(); ByPad(); string first = ((string[])typeof(ClassicSurface).GetProperty("PlayChoices", Any)!.GetValue(s)!).Last();
        Tap(first); Check((string)Get("_playOpen")! != "" || asked.Count > 0, $"a tap on Play's {first} opens it, also right after a controller");
        Check(Lit() == "", "nothing stays lit after it: " + Lit());
        s.OpenPlayMenu(""); Frame();
        Tap("nav:news"); Check(s.CurrentView == "news" && Lit() == "", $"a tap in the top bar goes to that page and leaves nothing lit: {s.CurrentView} {Lit()}");
        var edge = Hits().Last(h => h.Id == "nav:settings").R; var near = new Avalonia.Point(edge.Right - 2, edge.Y + edge.Height / 2);
        { var f = window.TouchBegin(near); window.TouchMove(f, near + new Avalonia.Point(6, 0)); window.TouchEnd(f, near + new Avalonia.Point(6, 0)); Frame(); } Check(s.CurrentView == "settings", "a tap that slips over a button's edge by six pixels is one: " + s.CurrentView);
        s.Navigate("play"); Frame(); { var f = window.TouchBegin(At("nav:news")); for (int i = 0; i < 20; i++) Frame(.1); Check(s.CurrentView == "play", "a long press does nothing while it lasts"); window.TouchEnd(f, At("nav:news")); Frame(); Check(s.CurrentView == "news", "and is a tap when it ends"); }
        s.Navigate("play"); Frame();
        {
            var a = window.TouchBegin(At("nav:news")); var b = window.TouchBegin(At("nav:mods")); window.TouchMove(b, At("nav:mods") + new Avalonia.Point(3, 0)); window.TouchEnd(b, At("nav:mods")); Frame();
            Check(s.CurrentView == "play", "a second finger does nothing: " + s.CurrentView); window.TouchEnd(a, At("nav:news")); Frame();
            Check(s.CurrentView == "news", "and the first one's tap stays its own: " + s.CurrentView);
        }
        s.Navigate("play"); Frame(); { var f = window.TouchBegin(At("nav:news")); window.TouchMove(f, new(700, 500)); window.TouchEnd(f, new(700, 500)); Frame(); Check(s.CurrentView == "play" && Lit() == "" && (string)Get("_pressed")! == "", "a finger that slides off a button presses nothing"); }
        s.Navigate("play"); Frame(); { var f = window.TouchBegin(At("nav:news")); Dispatcher.UIThread.RunJobs(); ((IPointer)Get("_finger")!).Capture(null); window.TouchEnd(f, At("nav:news")); Frame(); Check(s.CurrentView == "play" && (string)Get("_pressed")! == "", "a touch the system takes away (a palm, a gesture of its own) presses nothing"); }

        // ---- question boxes ----
        bool yes = false; s.Confirm("Question", "Words", () => yes = true); Frame(); Tap("modal:yes"); Check(yes && !s.HasPrompt, "a question's answer is tapped");
        s.Confirm("Question", "Words", () => { }); Frame(); Tap("modal:no"); Check(!s.HasPrompt, "and Cancel");

        // ---- Settings ----
        var rowsWere = ClassicSurface.RowsOf; ClassicSurface.RowsOf = DesktopPlatform.Windows;   // (the longest Graphics page: on Linux, without Renderer and Graphics card, no page moves far enough to drag)
        s.Navigate("settings"); Frame(); int page = 0; for (; page < 20; page++) { s.Activate("tab:" + page); Frame(); if ((float)Get("_settingsMaxScroll")! > 100) break; }
        var before = ((Dictionary<string, string>)Get("_iniValues")!).ToDictionary();
        bool Same() => ((Dictionary<string, string>)Get("_iniValues")!).OrderBy(v => v.Key).SequenceEqual(before.OrderBy(v => v.Key));
        float Scroll() => (float)Get("_settingsScroll")!; Set("_settingsScroll", 0f); Frame();
        var choice = Hits().First(h => h.Id.StartsWith("set:") && h.Id.Contains(":opt:") && h.R.Y > 350); Drag(In(choice.R), 4, -90);
        Check(Math.Abs(Scroll() - 90) < 3, $"a finger moves Settings with it: {Scroll()} of 90"); Check(Same() && !s.HasPrompt, "and the choice it began on stays as it was"); Check(Lit() == "", "nothing lit after it: " + Lit());
        moved = 0; Drag(new(1262, 500), 0, 60); Check(Scroll() < 40 && moved == 0, $"also from an empty place, and the window is not moved: {Scroll()}, {moved}");
        Set("_settingsScroll", 0f); Frame(); { var f = window.TouchBegin(In(choice.R)); for (int i = 1; i < 6; i++) { s.FrozenTime += .016; window.TouchMove(f, In(choice.R) - new Avalonia.Point(0, 12 * i)); } window.TouchEnd(f, In(choice.R) - new Avalonia.Point(0, 60)); float let = Scroll(); for (int i = 0; i < 30; i++) { Call("Tick"); Frame(.03); } Check(Scroll() > let + 20, $"let go in motion, it runs on a little: {let} to {Scroll()}"); float end = Scroll(); for (int i = 0; i < 10; i++) { Call("Tick"); Frame(.1); } Check(Scroll() == end, "and comes to rest"); }
        s.Confirm("Question", "Words", () => { }); Frame(); float under = Scroll(); Drag(new(640, 700), 0, -80); Check(Scroll() == under && s.HasPrompt, "under a question the page stays where it is"); s.Activate("modal:no"); Frame();

        Check(ToRow("volume"), "the volume is on a page");
        {
            var bar = Hits().Last(h => h.Id == "vol:volume").R; string was = Value("volume"); int scrolls = (int)(float)Get("_settingsMaxScroll")!;
            Drag(In(bar, .3), 2, scrolls > 0 ? 40 : -60); Check(Value("volume") == was, $"a finger that scrolls over the volume leaves it: {was} to {Value("volume")}");
            bar = Hits().Last(h => h.Id == "vol:volume").R; Drag(In(bar, .2), bar.Width * .4, 5); int now = int.Parse(Value("volume")); Check(now is > 40 and < 80, "dragged along, it follows the finger: " + now);
            bar = Hits().Last(h => h.Id == "vol:volume").R; TapAt(In(bar, .25)); int tapped = int.Parse(Value("volume")); Check(tapped is > 10 and < 40, "tapped, it goes there: " + tapped);
        }

        // ---- the choices of a row: over, under and between them a tap is theirs, a click is the row's ----
        {
            Spot[] Parts(string key) => Hits().Where(h => h.Id.StartsWith($"set:{Row(key)}:")).Select(h => h.R).OrderBy(r => r.X).ToArray();
            string On(Avalonia.Point p) => (string)Call("TouchAt", p)!; string Under(Avalonia.Point p) => (string)Call("HitAt", p)!;
            var wrong = new List<string>(); int rows = 0, choices = 0; double thin = 99, was = 99;
            foreach (int tab in Enumerable.Range(0, ((Array)Get("_settingsTabs")!).Length))
            {
                s.Navigate("settings"); Frame(); s.Activate("tab:" + tab); Frame(); Frame();
                foreach (var row in Hits().Where(h => h.Id.StartsWith("set:") && h.Id.Count(c => c == ':') == 1).ToArray())
                {
                    var parts = Hits().Where(h => h.Id.StartsWith(row.Id + ":")).OrderBy(h => h.R.X).ToArray(); if (parts.Length == 0) continue; rows++;
                    if (Hits().Any(h => h.Id == "setscroll") && row.R.Bottom > 730) continue;   // (cut off by the end of the page)
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var r = parts[i].R; choices++; was = Math.Min(was, r.Height); int high = 0; for (double y = row.R.Top + .5; y < row.R.Bottom; y++) if (On(new(r.X + r.Width / 2, y)) == parts[i].Id) high++;
                        thin = Math.Min(thin, high); if (high < row.R.Height - 1.5) wrong.Add($"{parts[i].Id}: {high} of {row.R.Height}");
                        if (Under(new(r.X + r.Width / 2, row.R.Top + 2)) != row.Id || Under(new(r.X + r.Width / 2, row.R.Bottom - 2)) != row.Id) wrong.Add($"{parts[i].Id}: the mouse's area is another one too");
                        if (i > 0) { double middle = (parts[i - 1].R.Right + r.Left) / 2; foreach (double y in new[] { row.R.Top + 2.0, row.R.Y + row.R.Height / 2.0, row.R.Bottom - 2.0 }) if (On(new(middle - 1, y)) != parts[i - 1].Id || On(new(middle + 1, y)) != parts[i].Id) wrong.Add($"{parts[i].Id}: the gap before it is not shared"); }
                    }
                    if (On(new(parts[0].R.Left - 3, row.R.Y + row.R.Height / 2)) != row.Id) wrong.Add(row.Id + ": beside its choices it is not the row");
                }
            }
            const double mm = 25.4 * 7 / 1509.4; Check(wrong.Count == 0 && choices > 10, $"a finger has the row's whole height for each of {choices} choices in {rows} rows: {thin * mm:0.0} mm, drawn {was * mm:0.0}{string.Concat(wrong.Take(8).Select(w => "\n  " + w))}");

            var switches = ((Array)Get("_settings")!).Cast<object>().Where(r => (bool)typeof(ClassicSurface).GetMethod("IsSwitch", Any | BindingFlags.Static)!.Invoke(null, [r])! && r.GetType().GetField("Action")!.GetValue(r) == null).Select(r => (string)r.GetType().GetField("Key")!.GetValue(r)!).ToArray();
            string? key = switches.FirstOrDefault(k => ToRow(k) && Parts(k).Length == 2 && Hits().Last(h => h.Id == $"set:{Row(k)}").R is { Y: > 200, Bottom: < 700 }); if (key == null) throw new Exception("touch: no row with Off and On");
            var line = Hits().Last(h => h.Id == $"set:{Row(key)}").R; var two = Parts(key); double Mid(Spot r) => r.X + r.Width / 2;
            string Shown() => (string)Call("GetSetting", key)!; TapAt(new(Mid(two[1]), line.Top + 2)); string on = Shown(); TapAt(new(Mid(two[1]), line.Bottom - 2)); Check(Shown() == on, $"{key}: a tap over On and one under it both say On ({on}, {Shown()})");
            TapAt(new(Mid(two[0]), line.Top + 2)); string off = Shown(); TapAt(new(Mid(two[0]), line.Bottom - 2)); Check(off != on && Shown() == off, $"{key}: and Off the same ({off}, {Shown()})");
            void Click(double x, double y) { window.MouseMove(new(x, y)); window.MouseDown(new(x, y), MouseButton.Left); window.MouseUp(new(x, y), MouseButton.Left); Frame(); Frame(); }
            Click(Mid(two[0]), line.Top + 2); Check(Shown() == on, $"{key}: a click of the mouse there is on the row, as before ({Shown()})"); TapAt(new(Mid(two[0]), line.Y + line.Height / 2)); Check(Shown() == off, "and a tap on the drawn Off is Off");
            bool saves = s.SaveDiskSupported; s.SaveDiskSupported = true; var names = ((Array)Get("_settingsTabs")!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray(); s.Navigate("settings"); Frame(); s.Activate("tab:" + Array.IndexOf(names, "Storage")); Frame(); Frame();
            var disk = Hits().Last(h => h.Id == "storage:save_disk").R; var answers = ((Dictionary<string, (Spot No, Spot Yes)>)Get("_twoWays")!)["storage:save_disk"];
            foreach (var (answer, want) in new[] { (answers.Yes, true), (answers.No, false) }) { bool all = true; foreach (double y in new[] { disk.Top + 2.0, disk.Bottom - 2.0, disk.Top + 2.0 }) { TapAt(new(Mid(answer), y)); all &= s.SaveDiskOn == want; } Check(all, $"Save disk space: over and under {(want ? "On" : "Off")} a tap says {(want ? "On" : "Off")}, however often"); }
            s.SaveDiskSupported = saves;
        }

        // ---- the keyboard on the screen ----
        void Types(string where, string id, Func<string> read, string text = "abc")
        {
            if (Hits().All(h => h.Id != id)) { Check(false, $"{where}: no {id}"); return; }
            Tap(id); Check(s.BoardText != null, $"{where}: a tap on the text box brings the keyboard on the screen"); if (s.BoardText == null) { Dispatcher.UIThread.RunJobs(); s.Focus(); return; }
            while (s.BoardText is { Length: > 0 }) Tap("key:delete");
            foreach (char c in text) Tap("key:" + c); Check(s.BoardText == text, $"{where}: its keys are tapped: {s.BoardText}"); Tap("key:done"); Check(s.BoardText == null && read() == text, $"{where}: Done writes it: {read()}");
        }
        Check(ToRow("name"), "the name is on a page"); Types("Settings", $"set:{Row("name")}" + (There($"set:{Row("name")}") ? "" : ":dd"), () => Value("name"));
        {
            Call("OpenBoard", "Name", "", 32, false, (Action<string>)(_ => { }), false); Frame(); Frame();
            var a = window.TouchBegin(At("key:a")); var b = window.TouchBegin(At("key:s")); window.TouchEnd(a, At("key:a")); window.TouchEnd(b, At("key:s")); Frame();
            Check(s.BoardText == "as", "two thumbs type two letters, also when the second is down before the first is up: " + s.BoardText); s.Activate("key:cancel"); Frame();
        }
        var mods = Enumerable.Range(0, 60).Select(i => new { name = "Mod " + i, title = "Mod " + i, enabled = true }).ToArray(); s.SetMods(JsonSerializer.Serialize(new { mods })); s.Navigate("mods"); Frame(); Frame();
        if (There("modfind")) Types("Mods", "modfind", () => (string)Get("_modFind")!); Set("_modFind", ""); Call("ModsRefilter", true); Frame(); Frame();
        s.Navigate("rooms"); Frame(); if (s.CurrentView == "rooms" && There("rooms:field:1")) Types("Yuzu rooms", "rooms:field:1", () => ((TextBox)Get("_roomNick")!).Text ?? "");
        s.Navigate("play"); Frame(); s.OpenPlayMenu("vanilla/room/code"); Frame(); Frame(); Check(There("play:room:code"), "Room code is open"); { Tap("play:room:code"); Check(s.BoardText != null, "Room code: a tap brings the keyboard on the screen"); if (s.BoardText != null) s.Activate("key:cancel"); Frame(); }

        s.Navigate("presets"); Frame(); s.Activate("ps:new"); Frame(); Types("New preset", "ps:ask:name", () => ((TextBox)Get("_presetName")!).Text ?? ""); Set("_presetAsk", ""); Frame();

        // ---- lists ----
        void List(string name, Func<double> at, Avalonia.Point from, double by = -150) { double was = at(); Drag(from, 0, by); Check(at() > was, $"{name} goes with the finger: {was} to {at()}"); double now = at(); Drag(from, 0, -by); Check(at() < now, $"{name}: and back: {at()}"); }
        s.Navigate("mods"); Frame(); Frame(); List("Mods", () => (int)Get("_modScroll")!, new(500, 600)); Check(!s.HasPrompt && !((System.Collections.IList)Get("_mods")!).Cast<object>().Any(m => !(bool)(m.GetType().GetProperty("Enabled")?.GetValue(m) ?? m.GetType().GetField("Enabled")!.GetValue(m)!)), "and no mod was switched by it");
        s.SetNews(Enumerable.Range(0, 24).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = string.Concat(Enumerable.Repeat("Some words of this post. ", 8)) }).ToList()); s.Navigate("news"); Frame(); Frame();
        List("News", () => (float)Get("_newsScroll")!, new(500, 600)); Check(!(bool)Get("_newsOpen")!, "and no post was opened by it");
        Tap(Hits().First(h => h.Id.StartsWith("news:")).Id); Check((bool)Get("_newsOpen")!, "a post is opened by a tap"); int post = (int)Get("_newsSel")!;
        Drag(new(700, 420), -200, 10); Check((int)Get("_newsSel")! == post + 1, "a swipe to the left turns to the next post, one at a time: " + Get("_newsSel")); Frame(); Drag(new(500, 420), 200, 10); Check((int)Get("_newsSel")! == post, "and to the right back: " + Get("_newsSel"));

        string files = Path.Combine(temporary, "touch-files"); foreach (int i in Enumerable.Range(10, 40)) Directory.CreateDirectory(Path.Combine(files, "Folder " + i));
        s.Navigate("play"); Frame(); _ = s.ChooseFiles("Files", [".zip"], false, files); for (int i = 0; i < 200 && !There("folder:row:3"); i++) { Thread.Sleep(10); Frame(); }
        int First() => (int)Get("_folders")!.GetType().GetField("First")!.GetValue(Get("_folders"))!; List("a folder's list", () => First(), At("folder:row:4"));
        Tap("folder:row:2"); for (int i = 0; i < 100 && There("folder:row:3"); i++) { Thread.Sleep(10); Frame(); } Check(Get("_folders") != null && !There("folder:row:3"), "a folder is opened by a tap"); Tap("folder:cancel"); Check(Get("_folders") == null, "and the list closed");
        if (ToRow("language")) { string id = Hits().Last(h => h.Id.StartsWith($"set:{Row("language")}")).Id; Tap(id); Frame(); if (Get("_openDropdownKey") != null) { Set("_ddFirst", 0); Frame(); string? seventh = Hits().LastOrDefault(h => h.Id.StartsWith($"set:{Row("language")}:opt:5")).Id; if (seventh != null) { string was = Value("language"); Drag(At(seventh), 0, -120); Check((int)Get("_ddFirst")! >= 0 && Value("language") == was && Get("_openDropdownKey") != null, $"an open list goes with the finger, nothing is chosen: {Get("_ddFirst")}"); } Set("_openDropdownKey", null); Frame(); } }
        var c = s.Community; c.Enabled = c.AccountMode = c.AccountPage = true; c.Me = new OpenSmash.Core.Profile { Username = "Player", Tag = 7 }; s.Navigate("profile"); Frame(); s.Activate("comp:tab:mastery"); Frame(); if (!(bool)Get("_fighterPickOpen")!) s.Activate("comp:fighter"); Frame(); Frame();
        if ((bool)Get("_fighterPickOpen")!) { var row = Hits().Where(h => h.Id.StartsWith("comp:pick:")).Skip(5).First(); List("the fighters", () => (int)Get("_fighterFirst")!, In(row.R)); Check((bool)Get("_fighterPickOpen")!, "and none was chosen");
            var bars = Hits().Where(h => h.Id.StartsWith("comp:bar:")).OrderBy(h => h.R.Y).ToArray(); var high = In(bars[0].R); var f = window.TouchBegin(high); Frame(.05); for (int i = 1; i <= 5; i++) { window.TouchMove(f, high + new Avalonia.Point(0, 30 * i)); Frame(.05); } window.TouchEnd(f, high + new Avalonia.Point(0, 150)); Frame(); Check((int)Get("_fighterFirst")! > 5, "their bar is dragged the way it lies: " + Get("_fighterFirst"));
            s.Activate("comp:fighter"); Frame(); }

        // ---- the window ----
        s.Navigate("play"); Frame(); moved = 0; var free = new Avalonia.Point(Hits().Where(h => h.Id.StartsWith("nav:")).Max(h => h.R.Right) + 12, 20); if (Hits().Any(h => h.R.Contains((float)free.X, (float)free.Y))) free = new(420, 4 + 8); { var f = window.TouchBegin(free); window.TouchEnd(f, free); } Frame(); Check(moved == 1, "the top bar still moves the window: " + moved);

        // ---- a pen: a mouse that shakes ----
        {
            var pen = new Avalonia.Input.Pointer(9001, PointerType.Pen, true); ulong time = 1; s.Navigate("play"); Frame(); edge = Hits().Last(h => h.Id == "nav:news").R; var on = new Avalonia.Point(edge.X + 2, edge.Y + edge.Height / 2);
            PointerPointProperties P(bool down, PointerUpdateKind kind) => new(down ? RawInputModifiers.LeftMouseButton : RawInputModifiers.None, kind);
            s.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, s, pen, window, on, time++, P(false, PointerUpdateKind.Other), KeyModifiers.None)); Check(Lit() == "nav:news", "a pen over a button lights it as a mouse does");
            s.RaiseEvent(new PointerPressedEventArgs(s, pen, window, on, time++, P(true, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None)); var off = on - new Avalonia.Point(6, 0);
            s.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, s, pen, window, off, time++, P(true, PointerUpdateKind.Other), KeyModifiers.None));
            s.RaiseEvent(new PointerReleasedEventArgs(s, pen, window, off, time++, P(false, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left)); Frame(); Check(s.CurrentView == "news", "and a tap of it that slips by six pixels is one: " + s.CurrentView);
        }

        // ---- and the mouse is as it was ----
        s.Navigate("play"); Frame(); window.MouseMove(At("nav:news")); Frame(); Check(Lit() == "nav:news", "a mouse lights what it is over"); window.MouseDown(At("nav:news"), MouseButton.Left); window.MouseUp(At("nav:news"), MouseButton.Left); Frame(); Check(s.CurrentView == "news" && Lit() == "nav:news", "and it stays lit under it");

        if (sizes) Sizes(s, window, Frame, Hits, Get, Set, Call);
        // ---- setup, last: the install is taken away ----
        ClassicSurface.RowsOf = rowsWere;
        window.Close(); File.Delete(game); var fresh = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 800 }; fresh.Show(); window = fresh; s = fresh.Surface; s.FrozenTime = 900; s.Navigate("setup"); Frame(); Frame(); Frame(); if (sizes) Sizes(s, window, Frame, Hits, Get, Set, Call);
        if (s.IsInstaller && There("setup:name")) Types("Setup", "setup:name", () => s.Username); else Check(false, $"setup is open: {s.CurrentView} " + string.Join(" ", Hits().Select(h => h.Id)));
        s.BeginInstall(); for (int i = 0; i < 200; i++) s.ReceiveInstallLine("Line " + i); Frame(); Call("SetupTab", 1); Frame(); Frame(); Check(There("log"), "the log is open"); { double was = (int)Get("_logScroll")!; Drag(At("log"), 0, 120); Check((int)Get("_logScroll")! > was, "the log goes with the finger: " + Get("_logScroll")); }
        fresh.Close(); Dispatcher.UIThread.RunJobs();
        if (failures > 0) throw new Exception($"FAIL touch: {failures} checks");
    }

    // A Steam Deck shows 1280 x 800 on 7.0 inches (7.4 on the later one): 151 mm across, 0.118 mm a pixel.
    static void Sizes(ClassicSurface s, MainWindow window, Action<double> frame, Func<List<(string Id, Spot R)>> hits, Func<string, object?> get, Action<string, object?> set, Func<string, object?[], object?> call)
    {
        const double mm = 25.4 * 7 / 1509.4;
        var small = new Dictionary<string, string>();
        // (a choice of Settings: as high as the row it is in, Visuals/Touch.cs)
        Spot Taken(string id, Spot r)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^set:\d+:")) return r; float x = r.X + r.Width / 2, y = r.Y + r.Height / 2, top = y, foot = y;
            bool At(float at) => (string)call("TouchAt", [new Avalonia.Point(x, at)])! == id; while (At(top - 1)) top--; while (At(foot + 1)) foot++; return new(r.X, top, r.Width, foot - top + 1);
        }
        void Look(string where) { frame(.7); frame(.7);   // (a tilted tile is many strips)
            foreach (var (id, drawn) in hits().GroupBy(h => h.Id).Select(h => (h.Key, h.Select(p => p.R).Aggregate(Spot.Union)))) if (Taken(id, drawn) is var r && Math.Min(r.Width, r.Height) * mm < 7) small.TryAdd(System.Text.RegularExpressions.Regex.Replace(id, @"\d+", "#"), $"{r.Width * mm:0.0} x {r.Height * mm:0.0} mm  {where}"); }
        if (!s.IsInstaller)
        {
            foreach (string page in new[] { "play", "news", "mods", "presets", "setup_modding", "profile", "rooms" }) { s.Navigate(page); Look(page); }
            s.Navigate("play"); foreach (string menu in new[] { "vanilla", "mods", "vanilla/room", "vanilla/room/code" }) { s.OpenPlayMenu(menu); Look("play/" + menu); }
            s.Navigate("news"); s.Activate("news:0"); Look("news post"); s.Navigate("settings");
            var tabs = ((Array)get("_settingsTabs")!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
            for (int i = 0; i < tabs.Length; i++) { s.Activate("tab:" + i); Look("settings " + tabs[i]); }
            s.Confirm("Question", "Words", () => { }); Look("question"); s.Activate("modal:no"); call("OpenBoard", ["Name", "", 32, false, (Action<string>)(_ => { }), false]); Look("keyboard"); s.Activate("key:cancel");
        }
        else Look("setup");
        foreach (var (id, size) in small.OrderBy(e => e.Value.Split(" mm")[0].Split(" x ").Min(double.Parse))) Console.WriteLine($"SMALL {size}  {id}");   // (each on the first page it is seen on)
    }
}
